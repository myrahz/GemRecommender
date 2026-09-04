using System;
using System.Collections.Generic;
using System.Linq;

namespace GemRecommender;

// ── Plan model ───────────────────────────────────────────────────────────────

/// <summary>How an entry differs from the previous stage.</summary>
public enum StageChange
{
    Unchanged,
    Added,    // new this stage
    TierUp,   // new this stage, superseding a lower-tier family sibling
    Expired,  // dropped out because maxCharLevel passed
}

/// <summary>One gem on a stage board.</summary>
/// <param name="StageRank">
/// Cut order <b>on this board</b>: 1..N within each gem type, in build order. This is what
/// the board shows, because a stage is a snapshot of one level band — counting suppressed
/// lower tiers and gems that are still level-locked would leave gaps the player cannot act
/// on. 0 for an entry that is not on the board (an expiry).
/// </param>
/// <param name="Priority">
/// Rank within its own gem type across the <b>whole build</b> — 1 = the first "skill" (or
/// "support", or "spirit") entry in build.json. This is the order
/// <see cref="RecommendationEngine"/> hands gems out in, and each type is counted separately
/// because an uncut gem only ever competes against gems of its own type.
/// </param>
public record StageEntry(
    int         StageRank,
    int         Priority,
    GemEntry    Gem,
    int         Tier,
    StageChange Change,
    string?     ReplacesLabel,
    bool        ItemOnly);

/// <summary>A skill or spirit gem plus the supports planned into it at this stage.</summary>
public record StageSkill(
    int               StageRank,
    int               Priority,
    GemEntry          Gem,
    int               Tier,
    StageChange       Change,
    string?           ReplacesLabel,
    bool              ItemOnly,
    List<StageEntry>  Supports,
    bool              OverSocketed);

/// <summary>Uncut gems of one type+tier that must be cut during a stage.</summary>
public record UncutSpend(string Type, int Tier, int Count);

/// <summary>One level band of the progression.</summary>
public record ProgressionStage(
    int              Index,
    int              LevelFrom,
    int              LevelTo,
    int              MaxSkillTier,
    int              MaxSupportTier,
    int              MaxSupports,
    List<StageSkill> Skills,
    List<StageEntry> Orphans,
    List<StageEntry> Removed,
    List<UncutSpend> Spend,
    List<UncutSpend> Cumulative,
    int              AddedCount,
    int              RemovedCount)
{
    public string LevelLabel => LevelTo >= ProgressionPlanner.MaxLevel
        ? $"Lv {LevelFrom}+"
        : LevelFrom == LevelTo ? $"Lv {LevelFrom}" : $"Lv {LevelFrom}-{LevelTo}";
}

/// <summary>One step of a family chain, e.g. "Rage II takes over at Lv 10".</summary>
public record FamilyStep(int FromLevel, GemEntry Gem, int Tier);

/// <summary>A family's full I → II → III progression over character level.</summary>
public record FamilyLane(string BaseName, string? TargetSkill, List<FamilyStep> Steps);

public record PlanDiagnostic(string Severity, string GemId, string Message);

/// <summary>
/// One row of the build's full priority order — every gem in the build, ranked within its
/// own type. This is the same ordering the live recommender uses, so row 1 of "support" is
/// literally the gem an uncut support will be spent on first once it is eligible.
/// </summary>
/// <param name="ActiveTo">
/// Last character level at which this exact entry is the one on the board: its own
/// maxCharLevel, or one level below the point a higher-tier family sibling takes over.
/// 0 means it never appears — a sibling already outranks it the moment it unlocks.
/// </param>
public record PriorityGem(
    int      Priority,
    GemEntry Gem,
    int      Tier,
    int      AvailableAt,
    int      ActiveTo,
    bool     ItemOnly,
    string?  SupersededBy);

public record ProgressionPlan(
    List<ProgressionStage> Stages,
    List<FamilyLane>       Families,
    List<PlanDiagnostic>   Diagnostics,
    List<PriorityGem>      Priorities)
{
    public static ProgressionPlan Empty => new([], [], [], []);
}

// ── Planner ──────────────────────────────────────────────────────────────────

/// <summary>
/// Turns a build profile into a level-banded progression plan. Pure: no ExileCore, no
/// ImGui, no live game state. Everything it decides is derived from the profile, the CSV
/// database, and <see cref="GemRules"/> — the same rules the live recommender uses.
///
/// Stages come from *availability breakpoints*: the levels at which the plan actually
/// changes, being every gem's availability level plus every expiry. Availability comes
/// from <see cref="GemLevelResolver.RequiredLevelForGem"/>, so skill/spirit gems use the
/// game's own drop level while supports use their separate 1..5 tier table.
/// </summary>
public static class ProgressionPlanner
{
    public const int MaxLevel = 100;

    private sealed record Planned(
        int      Index,
        int      Priority,
        GemEntry Gem,
        int      Tier,
        int      AvailableAt,
        int      ExpiresAfter,
        bool     ItemOnly);

    // ── Entry point ──────────────────────────────────────────────────────────

    /// <param name="coalesceWindow">Merge breakpoints closer together than this many levels. 0 = off.</param>
    public static ProgressionPlan Build(
        BuildDefinition?       build,
        List<GemDatabaseEntry> database,
        GemLevelResolver       levels,
        int                    coalesceWindow = 0)
    {
        if (build?.Gems == null || build.Gems.Count == 0)
            return ProgressionPlan.Empty;

        levels ??= new GemLevelResolver();

        var planned     = ResolveGems(build, database, levels);
        if (planned.Count == 0) return ProgressionPlan.Empty;

        var families    = BuildFamilyGroups(planned);
        var breakpoints = BuildBreakpoints(planned, coalesceWindow);
        var stages      = BuildStages(planned, families, breakpoints, levels);
        var lanes       = BuildFamilyLanes(families);
        var diagnostics = Diagnose(planned, stages, database);
        var priorities  = BuildPriorityList(planned, families);

        return new ProgressionPlan(stages, lanes, diagnostics, priorities);
    }

    // ── Step 1: resolve tier + availability window per gem ───────────────────

    private static List<Planned> ResolveGems(
        BuildDefinition build, List<GemDatabaseEntry> database, GemLevelResolver levels)
    {
        // (name, type) → entry. Mirrors the lookup LoadSelectedBuild does.
        var byKey = new Dictionary<(string, string), GemDatabaseEntry>();
        foreach (var d in database)
        {
            var key = (d.GemName.ToLowerInvariant(), d.Type.ToLowerInvariant());
            byKey.TryAdd(key, d);
        }

        var result = new List<Planned>();

        // Priority is per gem type: an uncut support only ever competes with other supports,
        // so "support #1" and "skill #1" are both meaningful and unrelated. Counting here
        // rather than post-hoc keeps the rank tied to raw build order, which is exactly what
        // RecommendationEngine.SortByBuildOrder uses.
        var nextPriority = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < build.Gems.Count; i++)
        {
            var gem = build.Gems[i];
            if (string.IsNullOrWhiteSpace(gem.Id)) continue;

            byKey.TryGetValue((gem.Id.ToLowerInvariant(), gem.Type.ToLowerInvariant()), out var db);

            // Same rule as LoadSelectedBuild: the CSV tier is a floor the build may raise.
            var buildTier = gem.RequiredGemLevel ?? 1;
            var tier      = db is { Level: > 0 } ? Math.Max(buildTier, db.Level) : buildTier;
            var itemOnly  = db?.ItemOnly ?? gem.ItemOnly;

            var priority = nextPriority.GetValueOrDefault(gem.Type) + 1;
            nextPriority[gem.Type] = priority;

            result.Add(new Planned(
                Index:        i,
                Priority:     priority,
                Gem:          gem,
                Tier:         tier,
                AvailableAt:  Math.Max(1, Math.Max(
                                  gem.MinCharLevel,
                                  levels.RequiredLevelForGem(gem.Id, gem.Type, tier))),
                ExpiresAfter: gem.MaxCharLevel ?? MaxLevel,
                ItemOnly:     itemOnly));
        }

        return result;
    }

    // ── Step 2: family groups (over the whole build, matching the recommender) ─

    private static Dictionary<(string, string), List<Planned>> BuildFamilyGroups(List<Planned> planned)
        => planned
            .GroupBy(p => GemRules.FamilyKey(p.Gem))
            .Where(g => g.Count() > 1) // single-member groups are not families
            .ToDictionary(
                g => g.Key,
                // Highest tier first; build order breaks ties, as OrderByDescending's
                // stability does in BuildFamilySuppressedSet.
                g => g.OrderByDescending(p => p.Tier).ThenBy(p => p.Index).ToList());

    // ── Step 3: breakpoints ──────────────────────────────────────────────────

    private static List<int> BuildBreakpoints(List<Planned> planned, int coalesceWindow)
    {
        var raw = new SortedSet<int> { 1 };

        foreach (var p in planned)
        {
            if (p.AvailableAt is >= 1 and <= MaxLevel)
                raw.Add(p.AvailableAt);

            // The level at which an expiry takes effect.
            if (p.ExpiresAfter < MaxLevel && p.ExpiresAfter + 1 <= MaxLevel)
                raw.Add(p.ExpiresAfter + 1);
        }

        if (coalesceWindow <= 0) return [.. raw];

        var merged = new List<int>();
        foreach (var b in raw)
            if (merged.Count == 0 || b - merged[^1] > coalesceWindow)
                merged.Add(b);
        return merged;
    }

    // ── Step 4: stage boards ─────────────────────────────────────────────────

    private static List<ProgressionStage> BuildStages(
        List<Planned>                             planned,
        Dictionary<(string, string), List<Planned>> families,
        List<int>                                 breakpoints,
        GemLevelResolver                          levels)
    {
        var stages     = new List<ProgressionStage>();
        var prevKept   = new HashSet<int>();
        var cumulative = new Dictionary<(string Type, int Tier), int>();
        var byIndex    = planned.ToDictionary(p => p.Index);

        for (var s = 0; s < breakpoints.Count; s++)
        {
            var from = breakpoints[s];
            var to   = s + 1 < breakpoints.Count ? breakpoints[s + 1] - 1 : MaxLevel;

            // Boards are evaluated at the END of the band: "what you should have by Lv {to}".
            // With coalescing off this is identical to evaluating at `from` — every
            // availability and expiry is itself a breakpoint, so none falls strictly inside
            // a band. With coalescing on it is the difference between a correct board and
            // one that silently drops any gem unlocking inside the merged window, including
            // in the final stage.
            var eval = to;

            // Socket capacity grows with character level, so the cap is per stage rather
            // than one flat number for the whole build.
            var maxSupports = levels.MaxSupportsAtLevel(eval);

            // Everything obtainable and not yet expired by the end of this band.
            var active    = planned.Where(p => p.AvailableAt <= eval && p.ExpiresAfter >= eval).ToList();
            var activeIdx = active.Select(p => p.Index).ToHashSet();

            // Family suppression: within each family, only the highest tier available at
            // this level survives. Same walk as BuildFamilySuppressedSet, with "achievable
            // right now" replaced by "available at this level".
            var suppressed = new HashSet<int>();
            foreach (var group in families.Values)
            {
                var winner = group.FirstOrDefault(p => activeIdx.Contains(p.Index));
                if (winner == null) continue;
                foreach (var p in group)
                    if (p.Index != winner.Index && activeIdx.Contains(p.Index))
                        suppressed.Add(p.Index);
            }

            var kept    = active.Where(p => !suppressed.Contains(p.Index)).OrderBy(p => p.Index).ToList();
            var keptIdx = kept.Select(p => p.Index).ToHashSet();

            // ── Classify each kept gem against the previous stage ────────────
            var changes = new Dictionary<int, (StageChange Change, string? Replaces)>();
            foreach (var p in kept)
            {
                if (prevKept.Contains(p.Index))
                {
                    changes[p.Index] = (StageChange.Unchanged, null);
                    continue;
                }

                // New here — did it supersede a family sibling that was present before?
                string? replaces = null;
                if (families.TryGetValue(GemRules.FamilyKey(p.Gem), out var sibs))
                    replaces = sibs
                        .FirstOrDefault(x => x.Index != p.Index && prevKept.Contains(x.Index))
                        ?.Gem.Label;

                changes[p.Index] = replaces != null
                    ? (StageChange.TierUp, replaces)
                    : (StageChange.Added, null);
            }

            // ── Build the board ──────────────────────────────────────────────
            var skillsPlanned  = kept.Where(p => !GemRules.IsSupport(p.Gem)).ToList();
            var supportPlanned = kept.Where(p =>  GemRules.IsSupport(p.Gem)).ToList();
            var attached       = new HashSet<int>();
            var skills         = new List<StageSkill>();

            // Stage ranks are handed out in *board reading order* — skills top to bottom, and
            // each skill's supports as they are nested under it — with a separate counter per
            // gem type. Build order alone would not do: a support belonging to the first skill
            // on the board can sit anywhere in build.json, so numbering by build index makes
            // the first skill's supports read "(4) (5)" while "(1) (2)" appear further down.
            // Build order still decides the order *within* each group.
            var rankCounters = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            int NextRank(string type)
            {
                var rank = rankCounters.GetValueOrDefault(type) + 1;
                rankCounters[type] = rank;
                return rank;
            }

            foreach (var sk in skillsPlanned)
            {
                // Taken before the supports so a skill's number matches its row, not the
                // number of supports that happened to precede it.
                var skRank = NextRank(sk.Gem.Type);

                var sups = new List<StageEntry>();
                foreach (var sup in supportPlanned)
                {
                    if (!string.Equals(sup.Gem.TargetSkill, sk.Gem.Id, StringComparison.OrdinalIgnoreCase))
                        continue;
                    attached.Add(sup.Index);
                    var (ch, rep) = changes[sup.Index];
                    sups.Add(new StageEntry(
                        NextRank(sup.Gem.Type), sup.Priority, sup.Gem, sup.Tier, ch, rep, sup.ItemOnly));
                }

                var (skCh, skRep) = changes[sk.Index];
                skills.Add(new StageSkill(
                    skRank, sk.Priority, sk.Gem, sk.Tier, skCh, skRep, sk.ItemOnly,
                    sups, sups.Count > maxSupports));
            }

            // Supports whose target isn't on the board at this stage. Rendered below every
            // skill, so they continue the support numbering rather than interrupting it.
            var orphans = supportPlanned
                .Where(p => !attached.Contains(p.Index))
                .Select(p =>
                {
                    var (ch, rep) = changes[p.Index];
                    return new StageEntry(
                        NextRank(p.Gem.Type), p.Priority, p.Gem, p.Tier, ch, rep, p.ItemOnly);
                })
                .ToList();

            // Gems that dropped out through expiry (family replacements show as TierUp instead).
            var removed = prevKept
                .Where(i => !keptIdx.Contains(i))
                .Select(i => byIndex[i])
                .Where(p => p.ExpiresAfter < eval)
                .OrderBy(p => p.Index)
                // Rank 0: an expiry is no longer on the board, so it has no cut order here.
                .Select(p => new StageEntry(0, p.Priority, p.Gem, p.Tier, StageChange.Expired, null, p.ItemOnly))
                .ToList();

            // ── Uncut spend ──────────────────────────────────────────────────
            var spend = new Dictionary<(string Type, int Tier), int>();
            foreach (var p in kept)
            {
                var (ch, _) = changes[p.Index];
                if (ch is not (StageChange.Added or StageChange.TierUp)) continue;
                if (p.ItemOnly) continue; // granted by an item, costs no uncut gem

                var key = (p.Gem.Type.ToLowerInvariant(), p.Tier);
                spend[key]      = spend.GetValueOrDefault(key) + 1;
                cumulative[key] = cumulative.GetValueOrDefault(key) + 1;
            }

            stages.Add(new ProgressionStage(
                Index:        s,
                LevelFrom:    from,
                LevelTo:      to,
                MaxSkillTier:   GemLevelResolver.HighestSkillTierAtLevel(eval),
                MaxSupportTier: levels.HighestSupportTierAtLevel(eval),
                MaxSupports:    maxSupports,
                Skills:       skills,
                Orphans:      orphans,
                Removed:      removed,
                Spend:        Flatten(spend),
                Cumulative:   Flatten(cumulative),
                AddedCount:   changes.Count(c => c.Value.Change is StageChange.Added or StageChange.TierUp),
                RemovedCount: prevKept.Count(i => !keptIdx.Contains(i))));

            prevKept = keptIdx;
        }

        return stages;
    }

    private static List<UncutSpend> Flatten(Dictionary<(string Type, int Tier), int> src)
        => [.. src
            .OrderBy(kv => TypeRank(kv.Key.Type))
            .ThenBy(kv => kv.Key.Tier)
            .Select(kv => new UncutSpend(kv.Key.Type, kv.Key.Tier, kv.Value))];

    private static int TypeRank(string type) => type switch
    {
        "skill"   => 0,
        "spirit"  => 1,
        "support" => 2,
        _         => 3,
    };

    // ── Step 5: family lanes ─────────────────────────────────────────────────

    private static List<FamilyLane> BuildFamilyLanes(
        Dictionary<(string, string), List<Planned>> families)
    {
        var lanes = new List<FamilyLane>();

        foreach (var group in families.Values)
        {
            var steps  = new List<FamilyStep>();
            var levels = group.Select(p => p.AvailableAt).Distinct().OrderBy(x => x);

            foreach (var lvl in levels)
            {
                // group is tier-descending, so the first match is the winner at this level.
                var winner = group.FirstOrDefault(p => p.AvailableAt <= lvl && p.ExpiresAfter >= lvl);
                if (winner == null) continue;
                if (steps.Count > 0 && steps[^1].Gem.Id.Equals(winner.Gem.Id, StringComparison.OrdinalIgnoreCase))
                    continue;
                steps.Add(new FamilyStep(lvl, winner.Gem, winner.Tier));
            }

            // A family that never actually swaps is not a progression worth a lane.
            if (steps.Count < 2) continue;

            var first = group[0];
            lanes.Add(new FamilyLane(
                GemRules.GetFamilyBaseName(first.Gem.Id),
                first.Gem.TargetSkill,
                steps));
        }

        return [.. lanes.OrderBy(l => l.Steps[0].FromLevel).ThenBy(l => l.BaseName)];
    }

    // ── Step 6: full priority order ──────────────────────────────────────────

    /// <summary>
    /// Every gem in the build, grouped by type and ranked in build order — the same list
    /// the recommender walks down. Family siblings all get their own row: they are separate
    /// build entries competing for separate uncut gems, and each one's row says when it
    /// takes over and when a higher tier pushes it off the board.
    /// </summary>
    private static List<PriorityGem> BuildPriorityList(
        List<Planned>                              planned,
        Dictionary<(string, string), List<Planned>> families)
    {
        var rows = new List<PriorityGem>();

        foreach (var p in planned)
        {
            // Within a family, BuildStages keeps whichever member sorts first in the group —
            // tier-descending, build order breaking ties. So everything ahead of p in the
            // group outranks it, and the one that unlocks *soonest* is the one that actually
            // takes the slot away. Naming the top tier instead would skip the intermediate
            // step (Rage I -> Rage III, when Rage II takes over 8 levels earlier).
            string? supersededBy = null;
            var     supersededAt = int.MaxValue;

            if (families.TryGetValue(GemRules.FamilyKey(p.Gem), out var group))
            {
                var rank     = group.FindIndex(x => x.Index == p.Index);
                var takeover = group.Take(Math.Max(0, rank))
                                    .OrderBy(x => x.AvailableAt) // stable: ties keep tier order
                                    .FirstOrDefault();
                if (takeover != null)
                {
                    supersededBy = takeover.Gem.Label;
                    supersededAt = takeover.AvailableAt;
                }
            }

            var activeTo = Math.Min(p.ExpiresAfter,
                                    supersededAt == int.MaxValue ? MaxLevel : supersededAt - 1);

            rows.Add(new PriorityGem(
                Priority:     p.Priority,
                Gem:          p.Gem,
                Tier:         p.Tier,
                AvailableAt:  p.AvailableAt,
                // A window that closes before it opens means a higher tier is already
                // unlocked by the time this entry is — it never reaches a board.
                ActiveTo:     activeTo < p.AvailableAt ? 0 : activeTo,
                ItemOnly:     p.ItemOnly,
                SupersededBy: supersededBy));
        }

        return [.. rows
            .OrderBy(r => TypeRank(r.Gem.Type.ToLowerInvariant()))
            .ThenBy(r => r.Priority)];
    }

    // ── Step 7: diagnostics ──────────────────────────────────────────────────

    private static List<PlanDiagnostic> Diagnose(
        List<Planned>          planned,
        List<ProgressionStage> stages,
        List<GemDatabaseEntry> database)
    {
        var diags = new List<PlanDiagnostic>();

        var skillIds = planned
            .Where(p => !GemRules.IsSupport(p.Gem))
            .ToDictionary(p => p.Gem.Id.ToLowerInvariant(), p => p, StringComparer.OrdinalIgnoreCase);

        var dbNames = database
            .Select(d => d.GemName.ToLowerInvariant())
            .ToHashSet();

        // Exact duplicates. Family suppression keeps only one of them, so the extra copy is
        // dead weight the build editor gives no hint about.
        foreach (var dup in planned
                     .GroupBy(p => (p.Gem.Id.ToLowerInvariant(), p.Gem.TargetSkill?.ToLowerInvariant() ?? ""))
                     .Where(g => g.Count() > 1))
        {
            var first = dup.First();
            var where = string.IsNullOrWhiteSpace(first.Gem.TargetSkill)
                ? ""
                : $" on '{first.Gem.TargetSkill}'";
            diags.Add(new PlanDiagnostic("warn", first.Gem.Id,
                $"Listed {dup.Count()} times{where}. Only one copy is ever recommended; " +
                "the rest are ignored."));
        }

        foreach (var p in planned)
        {
            if (!dbNames.Contains(p.Gem.Id.ToLowerInvariant()))
                diags.Add(new PlanDiagnostic("warn", p.Gem.Id, "Not found in the gem database."));

            if (!GemRules.IsSupport(p.Gem)) continue;

            var target = p.Gem.TargetSkill;

            if (string.IsNullOrWhiteSpace(target))
            {
                diags.Add(new PlanDiagnostic("error", p.Gem.Id,
                    "Support has no targetSkill - it can never be recommended."));
                continue;
            }

            if (!skillIds.TryGetValue(target.ToLowerInvariant(), out var targetGem))
            {
                // A leading/trailing space is the common cause and is invisible in the editor.
                var trimmed = target.Trim();
                var hint = !trimmed.Equals(target, StringComparison.Ordinal)
                           && skillIds.ContainsKey(trimmed.ToLowerInvariant())
                    ? $" Whitespace in the name - '{trimmed}' would match."
                    : "";

                diags.Add(new PlanDiagnostic("error", p.Gem.Id,
                    $"targetSkill '{target}' is not a skill in this build.{hint} " +
                    "This support will never be recommended."));
                continue;
            }

            if (p.AvailableAt < targetGem.AvailableAt)
                diags.Add(new PlanDiagnostic("info", p.Gem.Id,
                    $"Available at Lv {p.AvailableAt} but '{targetGem.Gem.Label}' only at " +
                    $"Lv {targetGem.AvailableAt} - {targetGem.AvailableAt - p.AvailableAt} dead levels."));
        }

        // Socket pressure, reported once per skill at the first offending stage.
        var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var stage in stages)
            foreach (var sk in stage.Skills)
            {
                if (!sk.OverSocketed || !reported.Add(sk.Gem.Id)) continue;
                diags.Add(new PlanDiagnostic("warn", sk.Gem.Id,
                    $"{sk.Supports.Count} supports planned at {stage.LevelLabel}, but only " +
                    $"{stage.MaxSupports} sockets are available at that level."));
            }

        return diags;
    }
}

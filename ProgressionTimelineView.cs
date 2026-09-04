using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using ImGuiNET;

namespace GemRecommender;

/// <summary>
/// Settings-panel view for the progression timeline. Rendering only — everything it shows
/// comes from a <see cref="ProgressionPlan"/> computed by <see cref="ProgressionPlanner"/>.
///
/// The plan is recomputed only when the build instance or the two timeline settings change;
/// LoadSelectedBuild hands out a fresh BuildDefinition on every save, so a reference
/// comparison is enough to catch edits.
/// </summary>
public class ProgressionTimelineView(
    GemRecommenderSettings       settings,
    Func<BuildDefinition?>       getBuild,
    Func<List<GemDatabaseEntry>> getDatabase,
    Func<int>                    getCharacterLevel,
    Func<GemLevelResolver>       getLevelResolver)
{
    // ── Colours ───────────────────────────────────────────────────────────────
    private static readonly Vector4 ColGold    = new(1.00f, 0.75f, 0.20f, 1f);
    private static readonly Vector4 ColSkill   = new(0.35f, 0.65f, 1.00f, 1f);
    private static readonly Vector4 ColSupport = new(0.40f, 0.90f, 0.45f, 1f);
    private static readonly Vector4 ColSpirit  = new(0.80f, 0.45f, 1.00f, 1f);
    private static readonly Vector4 ColNone    = new(0.55f, 0.55f, 0.55f, 1f);
    private static readonly Vector4 ColWarn    = new(0.95f, 0.70f, 0.20f, 1f);
    private static readonly Vector4 ColErr     = new(0.95f, 0.30f, 0.30f, 1f);
    private static readonly Vector4 ColInfo    = new(0.55f, 0.75f, 0.95f, 1f);
    private static readonly Vector4 ColHere    = new(1.00f, 0.55f, 0.15f, 1f);
    private static readonly Vector4 ColPrio    = new(0.62f, 0.62f, 0.72f, 1f);
    private static readonly Vector4 ColDim     = new(0.38f, 0.38f, 0.42f, 1f);

    private static Vector4 TypeColor(string? type) => type?.ToLowerInvariant() switch
    {
        "skill"   => ColSkill,
        "support" => ColSupport,
        "spirit"  => ColSpirit,
        _         => ColNone,
    };

    private static uint U32(Vector4 c) => ImGui.ColorConvertFloat4ToU32(c);

    // ── Cache ─────────────────────────────────────────────────────────────────
    private ProgressionPlan  _plan = ProgressionPlan.Empty;
    private BuildDefinition? _cachedBuild;
    private int              _cachedCoalesce = -1;
    private int              _cachedLevelVersion = -1;
    private bool             _cached;

    private int  _selectedStage;
    private int  _tab;               // 0 Rail, 1 Stages, 2 Families, 3 Issues
    private int  _requestedTab = -1; // set when a rail column is clicked
    private bool _prioOnlyThisStage; // priority list: hide gems not on the open stage

    /// <summary>Forces a recompute on the next draw.</summary>
    public void Invalidate() => _cached = false;

    // ── Entry point ───────────────────────────────────────────────────────────

    public void Draw()
    {
        if (!ImGui.CollapsingHeader("Progression Timeline##timeline"))
            return;

        ImGui.Indent(10f);
        ImGui.Spacing();

        EnsurePlan();

        if (_plan.Stages.Count == 0)
        {
            ImGui.TextColored(ColNone, "No build loaded, or the build has no gems.");
            ImGui.Unindent(10f);
            return;
        }

        DrawControls();
        ImGui.Spacing();

        _selectedStage = Math.Clamp(_selectedStage, 0, _plan.Stages.Count - 1);

        // A hand-rolled tab strip rather than ImGui's tab bar: forcing a tab to be selected
        // (when a rail column is clicked) needs ImGuiTabItemFlags.SetSelected, whose only
        // overload also takes a `ref bool p_open` and so draws a close button on the tab.
        if (_requestedTab >= 0)
        {
            _tab          = _requestedTab;
            _requestedTab = -1;
        }

        var issueLabel = _plan.Diagnostics.Count > 0
            ? $"Issues ({_plan.Diagnostics.Count})"
            : "Issues";

        TabButton("Rail",     0); ImGui.SameLine();
        TabButton("Stages",   1); ImGui.SameLine();
        TabButton("Families", 2); ImGui.SameLine();
        TabButton(issueLabel, 3);

        ImGui.Separator();

        switch (_tab)
        {
            case 1:  DrawStageBoard();  break;
            case 2:  DrawFamilies();    break;
            case 3:  DrawDiagnostics(); break;
            default: DrawRail();        break;
        }

        ImGui.Unindent(10f);
    }

    private void TabButton(string label, int index)
    {
        var active = _tab == index;
        if (active)
        {
            ImGui.PushStyleColor(ImGuiCol.Button,        new Vector4(0.28f, 0.28f, 0.32f, 1f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.34f, 0.34f, 0.38f, 1f));
            ImGui.PushStyleColor(ImGuiCol.Text,          ColGold);
        }
        else
        {
            ImGui.PushStyleColor(ImGuiCol.Button,        new Vector4(0.16f, 0.16f, 0.18f, 1f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.24f, 0.24f, 0.27f, 1f));
            ImGui.PushStyleColor(ImGuiCol.Text,          ColNone);
        }

        if (ImGui.Button($"{label}##tab{index}")) _tab = index;
        ImGui.PopStyleColor(3);
    }

    private void EnsurePlan()
    {
        var build    = getBuild();
        var levels   = getLevelResolver();
        var coalesce = settings.TimelineCoalesceLevels.Value;

        if (_cached
            && ReferenceEquals(build, _cachedBuild)
            && coalesce == _cachedCoalesce
            && levels.Version == _cachedLevelVersion)
            return;

        _plan               = ProgressionPlanner.Build(build, getDatabase(), levels, coalesce);
        _cachedBuild        = build;
        _cachedCoalesce     = coalesce;
        _cachedLevelVersion = levels.Version;
        _cached         = true;
        _selectedStage  = Math.Clamp(_selectedStage, 0, Math.Max(0, _plan.Stages.Count - 1));
    }

    private void DrawControls()
    {
        var charLevel = getCharacterLevel();

        ImGui.TextColored(ColNone,
            $"{_plan.Stages.Count} stages  -  {_plan.Families.Count} family chains");

        if (charLevel > 0)
        {
            ImGui.SameLine();
            ImGui.TextColored(ColHere, $"  -  you are Lv {charLevel}");
        }

        var levels = getLevelResolver();
        ImGui.TextColored(ColNone,
            $"  support tiers  {string.Join(" / ", levels.SupportTierLevels)}" +
            (levels.MasterCount > 0 ? $"   -   {levels.MasterCount} MinLevel overrides" : ""));

        var coalesce = settings.TimelineCoalesceLevels.Value;
        ImGui.SetNextItemWidth(150f);
        if (ImGui.SliderInt("Merge stages within##tlmerge", ref coalesce, 0, 10, coalesce == 0 ? "off" : "%d levels"))
            settings.TimelineCoalesceLevels.Value = coalesce;

        ImGui.SameLine(0f, 16f);

        var (baseMax, steps) = levels.SocketRules;
        ImGui.TextDisabled("sockets  " + baseMax + string.Concat(
            steps.Select(x => $"  ->{x.Max}@Lv{x.Level}")));

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Supports a skill can hold, by character level.\n" +
                             "Used for offline planning only - the live recommender reads\n" +
                             "the real socket count off the skill.");
    }

    // ── Rail ──────────────────────────────────────────────────────────────────

    private void DrawRail()
    {
        const float colW    = 138f;
        const float height  = 178f;
        var         stages  = _plan.Stages;
        var         charLvl = getCharacterLevel();

        ImGui.Spacing();

        if (ImGui.BeginChild("##railscroll", new Vector2(0f, height), ImGuiChildFlags.None,
                             ImGuiWindowFlags.HorizontalScrollbar))
        {
            var origin = ImGui.GetCursorScreenPos();
            var dl     = ImGui.GetWindowDrawList();
            var lineY  = origin.Y + 46f;
            var totalW = colW * stages.Count;

            dl.AddLine(new Vector2(origin.X + 8f, lineY),
                       new Vector2(origin.X + totalW - 8f, lineY),
                       U32(new Vector4(0.45f, 0.45f, 0.45f, 1f)), 2f);

            for (var i = 0; i < stages.Count; i++)
            {
                var stage = stages[i];
                var colX  = origin.X + colW * i;

                ImGui.SetCursorScreenPos(new Vector2(colX, origin.Y));
                if (ImGui.InvisibleButton($"##railcol{i}", new Vector2(colW - 6f, height - 26f)))
                {
                    _selectedStage = i;
                    _requestedTab  = 1;
                }

                var hovered  = ImGui.IsItemHovered();
                var selected = i == _selectedStage;

                if (selected || hovered)
                    dl.AddRectFilled(
                        new Vector2(colX, origin.Y),
                        new Vector2(colX + colW - 6f, origin.Y + height - 26f),
                        U32(new Vector4(1f, 1f, 1f, selected ? 0.09f : 0.045f)), 4f);

                var isHere = charLvl > 0 && charLvl >= stage.LevelFrom && charLvl <= stage.LevelTo;

                // Level label + tier cap
                dl.AddText(new Vector2(colX + 8f, origin.Y + 4f),
                           U32(isHere ? ColHere : ColGold), stage.LevelLabel);
                dl.AddText(new Vector2(colX + 8f, origin.Y + 22f), U32(ColNone),
                           $"sk<=T{stage.MaxSkillTier}  su<=T{stage.MaxSupportTier}");

                // Node on the rail
                var nodeCol = isHere ? ColHere : selected ? ColGold : new Vector4(0.65f, 0.65f, 0.65f, 1f);
                dl.AddCircleFilled(new Vector2(colX + 14f, lineY), isHere ? 7f : 5f, U32(nodeCol));
                if (isHere)
                    dl.AddText(new Vector2(colX + 26f, lineY - 7f), U32(ColHere), "you");

                // Add / remove counts
                var y = origin.Y + 60f;
                if (stage.AddedCount > 0)
                {
                    dl.AddText(new Vector2(colX + 8f, y), U32(ColSupport), $"+{stage.AddedCount}");
                    y += 16f;
                }
                if (stage.RemovedCount > 0)
                {
                    dl.AddText(new Vector2(colX + 8f, y), U32(ColErr), $"-{stage.RemovedCount}");
                    y += 16f;
                }

                // Uncut spend for this stage
                if (stage.Spend.Count == 0)
                {
                    dl.AddText(new Vector2(colX + 8f, y), U32(ColNone), "no spend");
                }
                else
                {
                    foreach (var sp in stage.Spend.Take(4))
                    {
                        dl.AddText(new Vector2(colX + 8f, y), U32(TypeColor(sp.Type)),
                                   $"{ShortType(sp.Type)} T{sp.Tier} x{sp.Count}");
                        y += 16f;
                    }
                    if (stage.Spend.Count > 4)
                        dl.AddText(new Vector2(colX + 8f, y), U32(ColNone), $"+{stage.Spend.Count - 4} more");
                }

                if (hovered)
                {
                    ImGui.BeginTooltip();
                    ImGui.TextColored(ColGold, $"{stage.LevelLabel}  -  click to open");
                    ImGui.TextColored(ColNone,
                        $"{stage.Skills.Count} skills  -  " +
                        $"{stage.Skills.Sum(s => s.Supports.Count)} supports");
                    ImGui.EndTooltip();
                }
            }

            ImGui.SetCursorScreenPos(origin);
            ImGui.Dummy(new Vector2(totalW, height - 26f));
        }
        ImGui.EndChild();

        ImGui.TextColored(ColNone, "  Click a column to open that stage.");
    }

    private static string ShortType(string type) => type switch
    {
        "skill"   => "sk",
        "spirit"  => "sp",
        "support" => "su",
        _         => type,
    };

    // ── Stage board ───────────────────────────────────────────────────────────

    private void DrawStageBoard()
    {
        var stages = _plan.Stages;
        ImGui.Spacing();

        // Navigation
        var hasPrev = _selectedStage > 0;
        var hasNext = _selectedStage < stages.Count - 1;

        if (!hasPrev) ImGui.BeginDisabled();
        if (ImGui.ArrowButton("##stgprev", ImGuiDir.Left)) _selectedStage--;
        if (!hasPrev) ImGui.EndDisabled();

        ImGui.SameLine();
        ImGui.SetNextItemWidth(200f);
        var names = stages.Select(s => s.LevelLabel).ToArray();
        var idx   = _selectedStage;
        if (ImGui.Combo("##stgsel", ref idx, names, names.Length)) _selectedStage = idx;

        ImGui.SameLine();
        if (!hasNext) ImGui.BeginDisabled();
        if (ImGui.ArrowButton("##stgnext", ImGuiDir.Right)) _selectedStage++;
        if (!hasNext) ImGui.EndDisabled();

        ImGui.SameLine();
        ImGui.TextColored(ColNone, $"stage {_selectedStage + 1} of {stages.Count}");

        var stage = stages[_selectedStage];

        ImGui.Separator();

        // ── Header: spend + cumulative ───────────────────────────────────────
        ImGui.TextColored(ColGold, $"  {stage.LevelLabel}");
        ImGui.SameLine();
        ImGui.TextColored(ColNone,
            stage.MaxSupportTier > 0
                ? $"   uncut <= T{stage.MaxSkillTier} skill / T{stage.MaxSupportTier} support   -   {stage.MaxSupports} sockets"
                : $"   uncut <= T{stage.MaxSkillTier} skill, no support tier yet   -   {stage.MaxSupports} sockets");

        ImGui.Text("  Cut this stage:");
        if (stage.Spend.Count == 0)
        {
            ImGui.SameLine();
            ImGui.TextColored(ColNone, "nothing");
        }
        else
        {
            foreach (var sp in stage.Spend)
            {
                ImGui.SameLine();
                ImGui.TextColored(TypeColor(sp.Type), $" {sp.Type} T{sp.Tier} x{sp.Count} ");
            }
        }

        ImGui.Text("  Cumulative:");
        foreach (var sp in stage.Cumulative)
        {
            ImGui.SameLine();
            ImGui.TextColored(TypeColor(sp.Type), $" {sp.Type} T{sp.Tier} x{sp.Count} ");
        }

        ImGui.Separator();
        ImGui.Spacing();

        // ── Skill cards ──────────────────────────────────────────────────────
        foreach (var sk in stage.Skills)
        {
            DrawChangeBadge(sk.Change);
            ImGui.SameLine(0f, 4f);
            DrawPriorityTag(stage, sk.StageRank, sk.Priority, sk.Gem.Type);
            ImGui.SameLine(0f, 5f);
            ImGui.TextColored(TypeColor(sk.Gem.Type), $"{sk.Gem.Label}");
            ImGui.SameLine();
            ImGui.TextColored(ColNone, $"  {sk.Gem.Type} T{sk.Tier}");

            if (sk.ItemOnly)
            {
                ImGui.SameLine();
                ImGui.TextColored(ColWarn, "  [from item]");
            }
            if (sk.Change == StageChange.TierUp && sk.ReplacesLabel != null)
            {
                ImGui.SameLine();
                ImGui.TextColored(ColNone, $"  replaces {sk.ReplacesLabel}");
            }

            ImGui.Indent(18f);
            foreach (var sup in sk.Supports)
            {
                DrawChangeBadge(sup.Change);
                ImGui.SameLine(0f, 4f);
                DrawPriorityTag(stage, sup.StageRank, sup.Priority, sup.Gem.Type);
                ImGui.SameLine(0f, 5f);
                ImGui.TextColored(ColSupport, sup.Gem.Label);
                ImGui.SameLine();
                ImGui.TextColored(ColNone, $"  T{sup.Tier}");
                if (sup.Change == StageChange.TierUp && sup.ReplacesLabel != null)
                {
                    ImGui.SameLine();
                    ImGui.TextColored(ColNone, $"  replaces {sup.ReplacesLabel}");
                }
            }

            if (sk.OverSocketed)
                ImGui.TextColored(ColWarn,
                    $"[!] {sk.Supports.Count} supports - only {stage.MaxSupports} sockets at this level");

            ImGui.Unindent(18f);
            ImGui.Spacing();
        }

        // ── Expiries ─────────────────────────────────────────────────────────
        if (stage.Removed.Count > 0)
        {
            ImGui.Separator();
            ImGui.TextColored(ColNone, "  Dropped (maxCharLevel passed):");
            foreach (var r in stage.Removed)
            {
                ImGui.TextColored(ColErr, "  -");
                ImGui.SameLine(0f, 5f);
                ImGui.TextColored(ColNone, $"{r.Gem.Label}  (until Lv {r.Gem.MaxCharLevel})");
            }
        }

        // ── Orphans ──────────────────────────────────────────────────────────
        if (stage.Orphans.Count > 0)
        {
            ImGui.Separator();
            ImGui.TextColored(ColWarn, "  Supports with no home at this level:");
            foreach (var o in stage.Orphans)
            {
                ImGui.TextColored(ColWarn, "  [!]");
                ImGui.SameLine(0f, 4f);
                DrawPriorityTag(stage, o.StageRank, o.Priority, o.Gem.Type);
                ImGui.SameLine(0f, 5f);
                ImGui.TextColored(ColNone,
                    $"{o.Gem.Label}  ->  {(string.IsNullOrWhiteSpace(o.Gem.TargetSkill) ? "(no target)" : o.Gem.TargetSkill)}");
            }
        }

        // ── Full priority order ──────────────────────────────────────────────
        ImGui.Spacing();
        DrawPriorityList(stage);
    }

    /// <summary>
    /// The "(n)" prefix — cut order on the open stage. Deliberately a separate ImGui item so
    /// it gets its own hover box: the number alone says neither what pool it ranks within nor
    /// where the gem sits in the build as a whole.
    /// </summary>
    private void DrawPriorityTag(ProgressionStage stage, int stageRank, int priority, string? type)
    {
        if (stageRank <= 0) return; // not on this board (an expiry) — no cut order to show

        ImGui.TextColored(ColPrio, $"({stageRank})");

        if (!ImGui.IsItemHovered()) return;

        var t = string.IsNullOrWhiteSpace(type) ? "gem" : type.ToLowerInvariant();

        var onStage = stage.Skills.Count(s => s.Gem.Type.Equals(t, StringComparison.OrdinalIgnoreCase))
                    + stage.Skills.Sum(s => s.Supports.Count(
                          x => x.Gem.Type.Equals(t, StringComparison.OrdinalIgnoreCase)))
                    + stage.Orphans.Count(o => o.Gem.Type.Equals(t, StringComparison.OrdinalIgnoreCase));

        var inBuild = _plan.Priorities.Count(
            r => r.Gem.Type.Equals(t, StringComparison.OrdinalIgnoreCase));

        ImGui.SetTooltip(
            $"{t} {stageRank} of {onStage} at {stage.LevelLabel}\n" +
            $"build priority {priority} of {inBuild}  (row {priority} in the list below)\n" +
            "An uncut gem always goes to the lowest number still missing.");
    }

    // ── Full priority order ───────────────────────────────────────────────────

    /// <summary>
    /// Every gem in the build in the order the recommender will hand them out, one block per
    /// type. Rows not on <paramref name="stage"/>'s board are dimmed rather than hidden, so
    /// the numbers on the board above can be located in the full order at a glance.
    /// </summary>
    private void DrawPriorityList(ProgressionStage stage)
    {
        if (_plan.Priorities.Count == 0) return;

        ImGui.Separator();
        ImGui.TextColored(ColGold, "  Full priority order");
        ImGui.SameLine();
        ImGui.TextColored(ColNone, "   whole build - lower number is cut first");

        var onlyStage = _prioOnlyThisStage;
        ImGui.SameLine(0f, 20f);
        if (ImGui.Checkbox($"only {stage.LevelLabel}##prioonly", ref onlyStage))
            _prioOnlyThisStage = onlyStage;

        // (type, build priority) -> stage rank, for everything on this stage's board,
        // including supports with no home. What is *not* here is a suppressed family sibling
        // or a gem that has not unlocked yet. This is also what bridges the two numbering
        // systems: the board shows the "Stg" value, this list is ordered by "#".
        var onBoard = new Dictionary<(string, int), int>();
        foreach (var sk in stage.Skills)
        {
            onBoard[(sk.Gem.Type.ToLowerInvariant(), sk.Priority)] = sk.StageRank;
            foreach (var sup in sk.Supports)
                onBoard[(sup.Gem.Type.ToLowerInvariant(), sup.Priority)] = sup.StageRank;
        }
        foreach (var o in stage.Orphans)
            onBoard[(o.Gem.Type.ToLowerInvariant(), o.Priority)] = o.StageRank;

        // ScrollX rather than a stretch column: the settings panel is user-resizable and can
        // be narrower than the table, and squeezed columns clip gem names silently.
        const ImGuiTableFlags flags = ImGuiTableFlags.RowBg
                                    | ImGuiTableFlags.BordersInnerV
                                    | ImGuiTableFlags.SizingFixedFit
                                    | ImGuiTableFlags.ScrollX
                                    | ImGuiTableFlags.ScrollY;

        if (!ImGui.BeginTable("##priotable", 8, flags, new Vector2(0f, 300f)))
            return;

        ImGui.TableSetupScrollFreeze(2, 1);
        ImGui.TableSetupColumn("#",     ImGuiTableColumnFlags.WidthFixed, 30f);
        ImGui.TableSetupColumn("Stg",   ImGuiTableColumnFlags.WidthFixed, 32f);
        ImGui.TableSetupColumn("Gem",   ImGuiTableColumnFlags.WidthFixed, 190f);
        ImGui.TableSetupColumn("Into",  ImGuiTableColumnFlags.WidthFixed, 150f);
        ImGui.TableSetupColumn("Tier",  ImGuiTableColumnFlags.WidthFixed, 40f);
        ImGui.TableSetupColumn("From",  ImGuiTableColumnFlags.WidthFixed, 56f);
        ImGui.TableSetupColumn("Until", ImGuiTableColumnFlags.WidthFixed, 56f);
        ImGui.TableSetupColumn("Note",  ImGuiTableColumnFlags.WidthFixed, 250f);
        ImGui.TableHeadersRow();

        string? lastType = null;

        foreach (var row in _plan.Priorities)
        {
            var type   = row.Gem.Type.ToLowerInvariant();
            var active = onBoard.TryGetValue((type, row.Priority), out var stageRank);

            if (_prioOnlyThisStage && !active) continue;

            if (!string.Equals(type, lastType, StringComparison.Ordinal))
            {
                lastType = type;
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(2);
                ImGui.TextColored(TypeColor(type), type.ToUpperInvariant());
            }

            var nameCol = active ? TypeColor(type) : ColDim;
            var textCol = active ? ColNone        : ColDim;

            ImGui.TableNextRow();

            ImGui.TableSetColumnIndex(0);
            ImGui.TextColored(active ? ColPrio : ColDim, row.Priority.ToString());

            // The number the board prints for this gem, so a "(2)" up there can be found
            // down here without counting.
            ImGui.TableSetColumnIndex(1);
            if (active) ImGui.TextColored(ColGold, $"({stageRank})");

            ImGui.TableSetColumnIndex(2);
            ImGui.TextColored(nameCol, row.Gem.Label);
            if (ImGui.IsItemHovered() && active)
                ImGui.SetTooltip($"On the board at {stage.LevelLabel} as ({stageRank}).");

            ImGui.TableSetColumnIndex(3);
            ImGui.TextColored(textCol,
                string.IsNullOrWhiteSpace(row.Gem.TargetSkill) ? "-" : row.Gem.TargetSkill);

            ImGui.TableSetColumnIndex(4);
            ImGui.TextColored(textCol, $"T{row.Tier}");

            ImGui.TableSetColumnIndex(5);
            ImGui.TextColored(textCol, $"Lv {row.AvailableAt}");

            ImGui.TableSetColumnIndex(6);
            ImGui.TextColored(
                row.ActiveTo == 0 ? ColErr : textCol,
                row.ActiveTo == 0                          ? "never"
                : row.ActiveTo >= ProgressionPlanner.MaxLevel ? "-"
                : $"Lv {row.ActiveTo}");

            ImGui.TableSetColumnIndex(7);
            // A successor sharing this gem's own label is not a tier-up, it is the same
            // entry listed twice — only the first copy is ever recommended.
            var note = row.SupersededBy == null
                ? ""
                : row.SupersededBy.Equals(row.Gem.Label, StringComparison.OrdinalIgnoreCase)
                    ? "duplicate - an earlier entry always wins"
                    : $"then {row.SupersededBy}";

            if (row.ItemOnly) note = note.Length > 0 ? $"{note}   [from item]" : "[from item]";
            // A never-reachable row is worth flagging even when the open stage has dimmed it.
            if (note.Length > 0)
                ImGui.TextColored(row.ActiveTo == 0 ? ColWarn : textCol, note);
        }

        ImGui.EndTable();
    }

    private static void DrawChangeBadge(StageChange change)
    {
        switch (change)
        {
            case StageChange.Added:   ImGui.TextColored(ColSupport, "  +"); break;
            case StageChange.TierUp:  ImGui.TextColored(ColGold,    "  ^"); break;
            case StageChange.Expired: ImGui.TextColored(ColErr,     "  -"); break;
            default:                  ImGui.TextColored(ColNone,    "   "); break;
        }
    }

    // ── Family lanes ──────────────────────────────────────────────────────────

    private void DrawFamilies()
    {
        ImGui.Spacing();

        if (_plan.Families.Count == 0)
        {
            ImGui.TextColored(ColNone,
                "No family chains. Families are gems sharing a base name and target skill,");
            ImGui.TextColored(ColNone,
                "distinguished by a Roman-numeral suffix (Rage I / Rage II / Rage III).");
            return;
        }

        var axisMax = Math.Max(20, _plan.Families.Max(f => f.Steps[^1].FromLevel) + 6);
        var labelW  = 230f;
        var avail   = Math.Max(260f, ImGui.GetContentRegionAvail().X - labelW - 20f);

        // Level axis
        ImGui.Dummy(new Vector2(labelW, 1f));
        ImGui.SameLine();
        var axisOrigin = ImGui.GetCursorScreenPos();
        var dlAxis     = ImGui.GetWindowDrawList();
        foreach (var stage in _plan.Stages)
        {
            if (stage.LevelFrom > axisMax) break;
            var x = axisOrigin.X + avail * (stage.LevelFrom - 1) / (axisMax - 1);
            dlAxis.AddText(new Vector2(x - 4f, axisOrigin.Y), U32(ColNone), stage.LevelFrom.ToString());
        }
        ImGui.Dummy(new Vector2(avail, ImGui.GetTextLineHeight() + 4f));

        foreach (var lane in _plan.Families)
        {
            var label = lane.TargetSkill is { Length: > 0 }
                ? $"{lane.BaseName} -> {lane.TargetSkill}"
                : lane.BaseName;

            ImGui.TextColored(ColGold, Trunc(label, 34));
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(label);

            ImGui.SameLine(labelW);

            var origin = ImGui.GetCursorScreenPos();
            var dl     = ImGui.GetWindowDrawList();
            var y      = origin.Y + ImGui.GetTextLineHeight() * 0.5f;

            dl.AddLine(new Vector2(origin.X, y), new Vector2(origin.X + avail, y),
                       U32(new Vector4(0.35f, 0.35f, 0.35f, 1f)), 1f);

            for (var i = 0; i < lane.Steps.Count; i++)
            {
                var step = lane.Steps[i];
                var x    = origin.X + avail * (step.FromLevel - 1) / (float)(axisMax - 1);
                var col  = TypeColor(step.Gem.Type);

                dl.AddCircleFilled(new Vector2(x, y), 4f, U32(col));

                var suffix = RomanSuffix(step.Gem.Id);
                dl.AddText(new Vector2(x + 6f, origin.Y), U32(col),
                           $"{suffix} T{step.Tier}");

                if (i + 1 < lane.Steps.Count)
                {
                    var nx = origin.X + avail * (lane.Steps[i + 1].FromLevel - 1) / (float)(axisMax - 1);
                    dl.AddLine(new Vector2(x + 4f, y), new Vector2(nx - 4f, y), U32(col), 2f);
                }
                else
                {
                    dl.AddLine(new Vector2(x + 4f, y), new Vector2(origin.X + avail, y), U32(col), 2f);
                }
            }

            ImGui.Dummy(new Vector2(avail, ImGui.GetTextLineHeight() + 6f));
        }
    }

    private static string RomanSuffix(string gemId)
    {
        var b = GemRules.GetFamilyBaseName(gemId);
        return b.Length < gemId.Length ? gemId[(b.Length + 1)..] : gemId;
    }

    private static string Trunc(string s, int max)
        => s.Length <= max ? s : s[..(max - 1)] + "~";

    // ── Diagnostics ───────────────────────────────────────────────────────────

    private void DrawDiagnostics()
    {
        ImGui.Spacing();

        if (_plan.Diagnostics.Count == 0)
        {
            ImGui.TextColored(ColSupport, "  No issues found in this build.");
            return;
        }

        foreach (var group in new[] { "error", "warn", "info" })
        {
            var items = _plan.Diagnostics.Where(d => d.Severity == group).ToList();
            if (items.Count == 0) continue;

            var (col, tag) = group switch
            {
                "error" => (ColErr,  "[X]"),
                "warn"  => (ColWarn, "[!]"),
                _       => (ColInfo, "[i]"),
            };

            foreach (var d in items)
            {
                ImGui.TextColored(col, $"  {tag}");
                ImGui.SameLine();
                ImGui.TextColored(ColGold, d.GemId);
                ImGui.Indent(28f);
                ImGui.TextWrapped(d.Message);
                ImGui.Unindent(28f);
            }
            ImGui.Spacing();
        }
    }
}

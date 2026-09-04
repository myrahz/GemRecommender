using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace GemRecommender;

// The parts of .build import that need neither the game nor ImGui: reading a file's level
// band out of its name, and merging several files' skill lists into one. GemRecommender.cs
// keeps the rest — resolving metadata ids to gem names needs GameController.

/// <summary>
/// A character-level floor inferred from a .build file's name, plus the phrase that produced
/// it so the UI can show its work.
/// </summary>
public readonly record struct BuildFileLevelHint(int Level, string Detail);

/// <summary>
/// Reads the level band out of a .build file's <i>name</i>.
///
/// A levelling guide is exported as several files that each hold the complete setup for one
/// band — "lvl 1-14 - …", "lvl 15-32 - …", "ACT 3 - …", "INTERLUDES - …". Inside such a file
/// every skill still carries <c>level_interval [1,100]</c>, because the file <i>is</i> the
/// band: nothing in the JSON says when its contents apply. Without this, a gem that appears
/// only in the level-52 swap file imports as <c>minCharLevel 1</c> and gets recommended from
/// the first zone onwards.
///
/// Acts map onto the support tier table — act N → tier N — which is where the same
/// breakpoints already live (1 / 16 / 33 / 46 / 54 by default, configurable in settings).
/// Interludes are post-act-4, so tier 5.
///
/// A hint only ever <b>raises</b> a floor. A file that names no band returns null and the
/// import falls back to the interval in the JSON, exactly as before.
/// </summary>
public static class BuildFileNames
{
    private const RegexOptions Opts =
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;

    // "lvl 33-51", "Lv. 52", "level 65", "Lvl52". The START of a range is the floor, so only
    // the first number is captured. The trailing \b rejects 4+ digit runs outright rather
    // than reading the first three digits of one.
    private static readonly Regex ExplicitLevel = new(
        @"\b(?:levels?|lvls?|lv)\s*\.?\s*(\d{1,3})\b", Opts);

    // A bare leading range: "1-14 - Build name". Anchored to the start so a version number
    // ("0.5.5") or a "5-link" further along the title cannot match.
    private static readonly Regex LeadingRange = new(
        @"^[\s~\-_\[\(]*(\d{1,3})\s*[-–—]\s*(\d{1,3})\b", Opts);

    // "ACT 3", "Act III", "Acts 1". Requires the number, so a title merely containing the
    // word cannot match.
    private static readonly Regex Act = new(
        @"\bacts?\s*\.?\s*(\d|[ivx]+)\b", Opts);

    private static readonly Regex Interlude = new(@"\binterlude", Opts);

    // "END GAME", "Endgame", "end-game", or a bare "END".
    private static readonly Regex Endgame = new(@"\bend[\s_-]?game\b|\bend\b", Opts);

    // Splits the band marker from the build's own title:
    //     "ACT 3 - [0.5.5] Scorps Ultimate Plants"
    //      ^^^^^   ^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^
    //      band    title — identical in every file of the set
    // The dash must have spaces around it, so "lvl 1-14" is not mistaken for a separator.
    private static readonly Regex TitleSeparator = new(@"\s[-–—]\s", Opts);

    private const int InterludeTier = 5;

    // Where the skill/spirit tier curve tops out (tier 20 in GemRules), which is as late as a
    // gem gate can meaningfully be.
    private const int EndgameLevel = 90;

    /// <summary>
    /// The level floor <paramref name="name"/> implies, or null when it names no band.
    /// <paramref name="levels"/> supplies the act → level mapping; null falls back to the
    /// default support tier table.
    /// </summary>
    public static BuildFileLevelHint? LevelHint(string? name, GemLevelResolver? levels)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;

        // An explicit level is the most specific thing a name can say, so it outranks a band
        // keyword rather than being max()'d with it: "lvl 15-32" must stay 15 even if the
        // rest of the title also mentions act 2 (16).
        var m = ExplicitLevel.Match(name);
        if (m.Success && TryLevel(m.Groups[1].Value, out var explicitLevel))
            return new BuildFileLevelHint(explicitLevel, $"\"{Squash(m.Value)}\" in the name");

        m = LeadingRange.Match(name);
        if (m.Success
            && TryLevel(m.Groups[1].Value, out var from)
            && TryLevel(m.Groups[2].Value, out var to)
            && to >= from)
            return new BuildFileLevelHint(from, $"\"{Squash(m.Value)}\" in the name");

        m = Act.Match(name);
        if (m.Success)
        {
            var act = ActNumber(m.Groups[1].Value);
            if (act > 0)
            {
                var tier = Math.Clamp(act, 1, InterludeTier);
                return new BuildFileLevelHint(
                    TierLevel(levels, tier), $"\"{Squash(m.Value)}\" -> support tier {tier}");
            }
        }

        if (Interlude.IsMatch(name))
            return new BuildFileLevelHint(
                TierLevel(levels, InterludeTier), $"interludes -> support tier {InterludeTier}");

        // "end" is the one marker that is also an ordinary word in a build's TITLE — a set
        // named "[0.5] Djinn Sorceress End Game" would otherwise push every gem in every one
        // of its files to 90. So this pattern alone is confined to the band segment, where a
        // marker actually lives ("END GAME - <title>"), and ignores the title after it.
        m = Endgame.Match(BandSegment(name));
        if (m.Success)
            return new BuildFileLevelHint(EndgameLevel, $"\"{Squash(m.Value)}\" -> endgame");

        return null;
    }

    /// <summary>The part of a name before the " - " that introduces the build's own title.</summary>
    private static string BandSegment(string name)
    {
        var m = TitleSeparator.Match(name);
        return m.Success ? name[..m.Index] : name;
    }

    private static bool TryLevel(string text, out int level)
        => int.TryParse(text, out level) && level >= 1 && level <= 100;

    private static int TierLevel(GemLevelResolver? levels, int tier)
        => levels != null
            ? levels.SupportTierLevel(tier)
            : GemLevelResolver.DefaultSupportTierLevels[
                Math.Clamp(tier - 1, 0, GemLevelResolver.DefaultSupportTierLevels.Length - 1)];

    /// <summary>Act number from "3" or "III". 0 when it is neither.</summary>
    private static int ActNumber(string text)
    {
        if (int.TryParse(text, out var n)) return n;

        return text.ToLowerInvariant() switch
        {
            "i"   => 1,
            "ii"  => 2,
            "iii" => 3,
            "iv"  => 4,
            "v"   => 5,
            "vi"  => 6,
            _     => 0,
        };
    }

    /// <summary>Collapses whitespace so a matched phrase reads as one line in a tooltip.</summary>
    private static string Squash(string text)
        => Regex.Replace(text.Trim(), @"\s+", " ");
}

/// <summary>
/// Folds several .build files into one skill list.
///
/// A gem may appear in any number of the files, each carrying its own
/// <c>level_interval</c> and its own level floor (from
/// <see cref="BuildFileNames.LevelHint"/>). The merged entry spans them all: the earliest
/// start any file gives it, and the latest end.
/// </summary>
public static class DotBuildMerge
{
    /// <summary>One file's contribution: its skills plus the level floor its name implies.</summary>
    public readonly record struct Source(DotBuildFile Build, int Floor);

    // A hand-edited or truncated file can leave any of these JSON arrays null, which
    // Newtonsoft writes straight over the property initialiser. Empty is the honest reading.
    private static IEnumerable<T> OrEmpty<T>(List<T>? list) => list ?? (IEnumerable<T>)Array.Empty<T>();

    public static List<DotBuildSkill> MergeSkills(IEnumerable<Source> sources)
        => sources
            .SelectMany(src => OrEmpty(src.Build?.Skills).Select(s => (Skill: s, Floor: src.Floor)))
            .Where(x => x.Skill != null)
            .GroupBy(x => x.Skill.Id ?? "", StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var occurrences = group.ToList();

                // Supports inherit the floor of the file the parent skill was read from, so a
                // support that only shows up in a late-band file is gated like the file it
                // came from even when its skill spans every band.
                var supports = occurrences
                    .SelectMany(x => OrEmpty(x.Skill.SupportSkills)
                        .Where(s => s != null)
                        .Select(s => (Skill: s, Floor: x.Floor)))
                    .GroupBy(x => x.Skill.Id ?? "", StringComparer.OrdinalIgnoreCase)
                    .Select(sg => Fold(sg.Key, sg))
                    .ToList();

                var merged           = Fold(group.Key, occurrences);
                merged.SupportSkills = supports;
                return merged;
            })
            .ToList();

    /// <summary>
    /// One gem's interval across every occurrence: earliest start, latest end. Each
    /// occurrence's start is first raised to its own file's floor — but never past that
    /// occurrence's own end, so a floor cannot invert an interval it has no business touching.
    /// </summary>
    private static DotBuildSkill Fold(
        string id, IEnumerable<(DotBuildSkill Skill, int Floor)> occurrences)
    {
        var min = 0;
        var max = 0;
        var any = false;

        foreach (var (skill, floor) in occurrences)
        {
            var interval = skill.LevelInterval;
            var start    = interval != null && interval.Count > 0 ? interval[0] : 0;
            var end      = interval != null && interval.Count > 1 ? interval[1] : 100;
            if (floor > start) start = Math.Min(floor, end);

            if (!any || start < min) min = start;
            if (end   > max) max = end;
            any = true;
        }

        return new DotBuildSkill { Id = id, LevelInterval = [min, max] };
    }
}

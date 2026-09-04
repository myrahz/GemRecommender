using System;
using System.Collections.Generic;

namespace GemRecommender;

/// <summary>Where a gem's required level came from. Ordered by precedence, highest first.</summary>
public enum GemLevelSource
{
    MasterTable,  // MinLevel column in the CSV — hand-authored per-gem override
    SupportTable, // the configurable support tier table (supports only)
    TierTable,    // GemRules.SkillSpiritTierRequiredLevel (skill / spirit)
}

/// <summary>One resolved level plus enough provenance to debug it.</summary>
public record GemLevelInfo(int Level, GemLevelSource Source, string Detail);

/// <summary>
/// Answers "what character level do I need for this gem?".
///
/// The CSV `Tier` column is on a different scale per file, so there is no single curve:
///   skill / spirit — uncut gem level, a 1..20 scale ({1,3,5,7,9,11,13} and {4,8,14})
///   support        — uncut support gem level, a 1..5 scale of its own
///
/// Each maps through its own table:
///   skill / spirit — <see cref="GemRules.SkillSpiritTierRequiredLevel"/>
///   support        — the configurable support tier table (defaults 1 / 16 / 33 / 46 / 54)
///
/// An optional `MinLevel` column in the CSVs overrides either, per gem, for the cases that
/// do not follow their tier's curve.
///
/// <see cref="Version"/> increments whenever the answers change, so cached work recomputes.
/// </summary>
public class GemLevelResolver
{
    /// <summary>Support tier → minimum character level. Index = tier - 1.</summary>
    public static readonly int[] DefaultSupportTierLevels = [1, 16, 33, 46, 54];

    private Dictionary<string, int> _master = New();
    private int[] _supportTierLevels = [.. DefaultSupportTierLevels];

    // Support socket capacity by character level: you reach 3 supports at 33, 4 at 55,
    // 5 at 80, and hold _baseMaxSupports below the first threshold.
    private int _baseMaxSupports = 2;
    private (int Level, int Max)[] _socketRules = [(33, 3), (55, 4), (80, 5)];

    private static Dictionary<string, int> New() => new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Bumped whenever any source changes.</summary>
    public int Version { get; private set; }

    /// <summary>Number of gems with a hand-authored MinLevel override.</summary>
    public int MasterCount => _master.Count;

    // ── Population ────────────────────────────────────────────────────────────

    /// <summary>Per-gem overrides from the CSV MinLevel column.</summary>
    public void SetMasterLevels(IReadOnlyDictionary<string, int> levels)
    {
        var next = New();
        if (levels != null)
            foreach (var kv in levels)
                if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value > 0)
                    next[kv.Key] = kv.Value;

        _master = next;
        Version++;
    }

    /// <summary>
    /// Updates the level → support-socket-capacity rules. Returns true when anything changed.
    /// </summary>
    public bool UpdateSocketRules(int baseMax, int levelFor3, int levelFor4, int levelFor5)
    {
        var next = new[] { (levelFor3, 3), (levelFor4, 4), (levelFor5, 5) };

        // Compared element by element on purpose. SequenceEqual would bind to
        // System.MemoryExtensions' Span overload here (ValueTuple is IEquatable, and
        // `using System;` is enough to see it), which ExileCore2's in-process compiler does
        // not offer — it builds locally and then fails to load in game.
        var same = baseMax == _baseMaxSupports && next.Length == _socketRules.Length;
        if (same)
            for (var i = 0; i < next.Length; i++)
                if (next[i].Item1 != _socketRules[i].Level || next[i].Item2 != _socketRules[i].Max)
                {
                    same = false;
                    break;
                }

        if (same) return false;

        _baseMaxSupports = baseMax;
        _socketRules     = next;
        Version++;
        return true;
    }

    /// <summary>
    /// How many supports a skill can hold at <paramref name="charLevel"/>.
    ///
    /// Used for offline planning only. The live recommender reads the real socket count
    /// off the skill instead, so a genuinely empty socket is always usable whatever this
    /// says.
    /// </summary>
    public int MaxSupportsAtLevel(int charLevel)
    {
        var max = _baseMaxSupports;
        foreach (var (level, cap) in _socketRules)
            if (charLevel >= level && cap > max)
                max = cap;
        return max;
    }

    /// <summary>The socket rules, for display: base plus each (level, capacity) step.</summary>
    public (int BaseMax, (int Level, int Max)[] Steps) SocketRules => (_baseMaxSupports, _socketRules);

    /// <summary>Updates the support tier table. Returns true when anything actually changed.</summary>
    public bool UpdateSupportTierLevels(IReadOnlyList<int> levels)
    {
        if (levels == null || levels.Count == 0) return false;

        var changed = levels.Count != _supportTierLevels.Length;
        if (!changed)
            for (var i = 0; i < levels.Count; i++)
                if (levels[i] != _supportTierLevels[i]) { changed = true; break; }

        if (!changed) return false;

        _supportTierLevels = [.. levels];
        Version++;
        return true;
    }

    // ── Queries ───────────────────────────────────────────────────────────────

    /// <summary>Minimum character level to use an uncut support gem of this tier.</summary>
    public int SupportTierLevel(int tier)
        => _supportTierLevels.Length == 0
            ? 1
            : _supportTierLevels[Math.Clamp(tier - 1, 0, _supportTierLevels.Length - 1)];

    /// <summary>Resolved level plus the source that answered, for diagnostics.</summary>
    public GemLevelInfo Explain(string gemName, string gemType, int tier)
    {
        if (!string.IsNullOrWhiteSpace(gemName)
            && _master.TryGetValue(gemName, out var m) && m > 0)
            return new GemLevelInfo(m, GemLevelSource.MasterTable, "MinLevel column");

        return IsSupport(gemType)
            ? new GemLevelInfo(SupportTierLevel(tier), GemLevelSource.SupportTable, $"support tier {tier}")
            : new GemLevelInfo(GemRules.SkillSpiritTierLevel(tier), GemLevelSource.TierTable, $"tier {tier}");
    }

    /// <summary>Minimum character level at which <paramref name="gemName"/> can be obtained.</summary>
    public int RequiredLevelForGem(string gemName, string gemType, int tier)
        => Explain(gemName, gemType, tier).Level;

    /// <summary>
    /// Minimum character level to spend an "Uncut &lt;type&gt; Gem (Level n)" from the bag.
    /// That is the item's own gate, so it always comes from the tier scale and never from a
    /// individual gem's MinLevel override.
    /// </summary>
    public int RequiredLevelForUncut(string uncutType, int uncutLevel)
        => IsSupport(uncutType)
            ? SupportTierLevel(uncutLevel)
            : GemRules.SkillSpiritTierLevel(uncutLevel);

    /// <summary>Highest uncut skill/spirit gem tier usable at this character level.</summary>
    public static int HighestSkillTierAtLevel(int charLevel)
        => GemRules.HighestSkillSpiritTierAtLevel(charLevel);

    /// <summary>Highest uncut support gem tier usable at this character level.</summary>
    public int HighestSupportTierAtLevel(int charLevel)
    {
        var tier = 0;
        for (var i = 0; i < _supportTierLevels.Length; i++)
            if (charLevel >= _supportTierLevels[i])
                tier = i + 1;
        return tier;
    }

    public IReadOnlyList<int> SupportTierLevels => _supportTierLevels;

    private static bool IsSupport(string? type)
        => type != null && type.Equals("support", StringComparison.OrdinalIgnoreCase);
}

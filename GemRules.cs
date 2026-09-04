using System;
using System.Text.RegularExpressions;

namespace GemRecommender;

/// <summary>
/// Gem progression rules shared by the live recommender and the offline progression
/// planner. Single source of truth on purpose: if these two ever disagree about what a
/// family is or when a tier becomes usable, the timeline diagram is lying about what the
/// recommender will actually do.
/// </summary>
public static class GemRules
{
    /// <summary>Matches a trailing Roman-numeral tier suffix, e.g. " I", " II", " III", " IV".</summary>
    private static readonly Regex TierSuffixRegex = new(
        @" ([IVX]+)$", RegexOptions.Compiled);

    /// <summary>
    /// Minimum character level required to use an uncut <b>skill or spirit</b> gem of a
    /// given tier (index = tier - 1). This is a 1..20 scale and is authoritative.
    ///
    /// Support gems do NOT use this table — their tier is a 1..5 scale and resolving it
    /// here would read off the first five entries and make every support in the game look
    /// available by level 14. Supports go through
    /// <see cref="GemLevelResolver.SupportTierLevel"/> instead.
    ///
    /// Do not substitute <c>BaseItemType.DropLevel</c> for this: that field is the level an
    /// item begins *dropping* at, not the level it can be equipped at, and the two disagree.
    /// </summary>
    public static readonly int[] SkillSpiritTierRequiredLevel =
        [1, 3, 6, 10, 14, 18, 22, 26, 31, 36, 41, 46, 52, 58, 64, 66, 72, 78, 84, 90];

    /// <summary>
    /// Character level at which an uncut skill/spirit gem of <paramref name="tier"/>
    /// becomes usable. Not valid for support gems — see the remarks above.
    /// </summary>
    public static int SkillSpiritTierLevel(int tier)
        => SkillSpiritTierRequiredLevel[
               Math.Clamp(tier - 1, 0, SkillSpiritTierRequiredLevel.Length - 1)];

    /// <summary>Highest uncut skill/spirit gem tier usable at <paramref name="charLevel"/>.</summary>
    public static int HighestSkillSpiritTierAtLevel(int charLevel)
    {
        var tier = 1;
        for (var i = 0; i < SkillSpiritTierRequiredLevel.Length; i++)
            if (charLevel >= SkillSpiritTierRequiredLevel[i])
                tier = i + 1;
        return tier;
    }

    /// <summary>Gem id with any trailing Roman-numeral tier suffix removed.</summary>
    public static string GetFamilyBaseName(string gemId)
    {
        var m = TierSuffixRegex.Match(gemId);
        return m.Success ? gemId[..m.Index] : gemId;
    }

    /// <summary>
    /// Family identity: gems sharing a base name (Roman numeral stripped) *and* a target
    /// skill. The same support id aimed at a different skill is a different family.
    ///
    /// Deliberately does NOT trim TargetSkill — a whitespace typo must produce the same
    /// (broken) grouping the live recommender sees, so the planner can report it as a
    /// diagnostic instead of silently papering over it.
    /// </summary>
    public static (string Base, string Target) FamilyKey(GemEntry gem)
        => (GetFamilyBaseName(gem.Id).ToLowerInvariant(),
            gem.TargetSkill?.ToLowerInvariant() ?? "");

    public static bool IsSupport(GemEntry gem)
        => gem.Type.Equals("support", StringComparison.OrdinalIgnoreCase);

    public static bool IsSpirit(GemEntry gem)
        => gem.Type.Equals("spirit", StringComparison.OrdinalIgnoreCase);
}

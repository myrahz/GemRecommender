using System;
using System.Collections.Generic;
using System.Linq;

namespace GemRecommender;

/// <summary>
/// Attribute gating for recommendations.
///
///   Skill / spirit gems  a gem at level L needs enough of its attribute(s), per the table in
///                        <see cref="GemAttributes"/>. A hybrid needs a share of each.
///   Support gems         no level table. One support of a colour per 5 points of that
///                        attribute, counted across every skill.
///
/// Everything here is a no-op when the setting is off, when Data\gem_attributes.csv has not
/// been exported, or when the player's attributes could not be read.
/// </summary>
public partial class GemRecommender
{
    private bool AttributeCheckActive(PlayerState player)
        => Settings.CheckAttributeRequirements.Value
        && _gemAttributes.Count > 0
        && (player.Strength > 0 || player.Dexterity > 0 || player.Intelligence > 0);

    /// <summary>
    /// Why the player cannot use a skill/spirit gem at <paramref name="gemLevel"/>, or null when
    /// they can (or when the gem has no requirement / is not in the attribute data).
    /// </summary>
    private string? AttributeShortfall(GemEntry gem, int gemLevel, PlayerState player)
    {
        if (!AttributeCheckActive(player)) return null;
        if (!_gemAttributes.TryGetValue(gem.Id, out var pct) || pct.IsNone) return null;

        var need  = GemAttributes.RequiredFor(pct, gemLevel);
        var parts = new List<string>();
        if (need.Str > player.Strength)     parts.Add($"{need.Str} Str (you have {player.Strength})");
        if (need.Dex > player.Dexterity)    parts.Add($"{need.Dex} Dex (you have {player.Dexterity})");
        if (need.Int > player.Intelligence) parts.Add($"{need.Int} Int (you have {player.Intelligence})");

        return parts.Count == 0
            ? null
            : $"needs {string.Join(" and ", parts)} for Lv.{gemLevel}";
    }

    /// <summary>
    /// The best uncut gem the player's attributes can carry: highest level first. When none can
    /// be used but some exist, the pick is null and the reason comes from the lowest-level one,
    /// since that is the closest to being usable.
    /// </summary>
    private (UncutGemInfo? Pick, string? Reason) PickByAttributes(
        GemEntry gem, List<UncutGemInfo> candidates, PlayerState player)
    {
        if (candidates.Count == 0) return (null, null);

        foreach (var u in candidates.OrderByDescending(c => c.Level))
            if (AttributeShortfall(gem, u.Level, player) == null)
                return (u, null);

        var lowest = candidates.OrderBy(c => c.Level).First();
        return (null, AttributeShortfall(gem, lowest.Level, player));
    }

    /// <summary>
    /// Why one more support of this gem's colour will not fit, or null when it does. The count
    /// comes from the running socket copy, so supports allocated earlier in the same pass are
    /// included. A support being swapped out frees a place if it shares the colour.
    /// </summary>
    private string? SupportColourBlock(
        GemEntry gem,
        string? supportToRemove,
        Dictionary<string, EquippedSkillGemInfo> socketState,
        PlayerState player)
    {
        if (!AttributeCheckActive(player)) return null;
        if (!_gemAttributes.TryGetValue(gem.Id, out var pct)) return null;

        var colour = GemAttributes.SupportColour(pct);
        if (colour == null) return null;

        var have    = colour == "Str" ? player.Strength
                    : colour == "Dex" ? player.Dexterity
                    : player.Intelligence;
        var allowed = GemAttributes.SupportsAllowed(have);

        var used = 0;
        foreach (var skill in socketState.Values)
            foreach (var sup in skill.CurrentSupports)
                if (_gemAttributes.TryGetValue(sup, out var p) && GemAttributes.SupportColour(p) == colour)
                    used++;

        if (supportToRemove != null
            && _gemAttributes.TryGetValue(supportToRemove, out var removed)
            && GemAttributes.SupportColour(removed) == colour)
            used--;

        if (used < allowed) return null;

        return $"{colour} supports are full: {have} {colour} allows {allowed}, "
             + $"{used} in use - needs {(used + 1) * 5} {colour}";
    }

    private void AddAttributeBlock(
        List<RecommendationSlot> slots, GemEntry gem, bool isUpgrade, int currentLevel, string reason)
    {
        if (!Settings.ShowBlockedGems.Value) return;
        slots.Add(new RecommendationSlot(
            gem, null, isUpgrade, currentLevel, null, null, reason, BlockKind.Attributes));
    }
}

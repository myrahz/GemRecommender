using System;
using System.Collections.Generic;
using System.IO;

namespace GemRecommender;

/// <summary>
/// How much of each attribute a gem draws on, as percentages read from the game's gem table.
/// A pure gem is 100 in one slot; a hybrid is usually 50 / 50. A few gems use uneven splits.
/// All zeros means the gem has no attribute requirement (weapon basics, item-granted gems).
/// </summary>
public readonly record struct AttrPct(int Str, int Dex, int Int)
{
    public bool IsNone => Str <= 0 && Dex <= 0 && Int <= 0;
}

/// <summary>The attributes a gem needs at a given gem level.</summary>
public readonly record struct AttrNeed(int Str, int Dex, int Int);

/// <summary>
/// Gem attribute requirements.
///
/// Skill and spirit gems: the requirement depends on the gem's level. A pure gem uses the
/// single-attribute column, a 50/50 hybrid the (lower) per-attribute hybrid column.
///
/// Support gems work differently: they are not gated by level but by a count. For every 5
/// points of an attribute you may socket one support of that colour, across all skills.
/// </summary>
public static class GemAttributes
{
    // Index = gem level - 1. Gem level 1 needs nothing.
    private static readonly int[] Single =
        [4, 9, 14, 21, 28, 35, 41, 48, 57, 65, 74, 82, 92, 103, 113, 116, 126, 137, 147, 157];

    // Per-attribute requirement of a 50/50 hybrid gem.
    private static readonly int[] Hybrid =
        [4, 7, 9, 13, 17, 20, 24, 28, 32, 37, 41, 46, 51, 57, 62, 64, 70, 75, 80, 86];

    /// <summary>Supports of one colour you may socket for <paramref name="attribute"/> points.</summary>
    public static int SupportsAllowed(int attribute) => Math.Max(0, attribute) / 5;

    /// <summary>
    /// Requirement for one attribute at <paramref name="gemLevel"/>. 100 -> single column,
    /// 50 -> hybrid column. The game tables only give those two, so an uneven split (25/75,
    /// 33/34, 40/60 - about ten gems) is interpolated between them and is an estimate.
    /// </summary>
    public static int Required(int pct, int gemLevel)
    {
        if (pct <= 0) return 0;

        var i = Math.Clamp(gemLevel, 1, Single.Length) - 1;
        double single = Single[i], hybrid = Hybrid[i];

        if (pct >= 100) return (int)single;
        if (pct >= 50)  return (int)Math.Round(hybrid + (single - hybrid) * (pct - 50) / 50.0);
        return (int)Math.Round(hybrid * pct / 50.0);
    }

    public static AttrNeed RequiredFor(AttrPct pct, int gemLevel)
        => new(Required(pct.Str, gemLevel), Required(pct.Dex, gemLevel), Required(pct.Int, gemLevel));

    /// <summary>
    /// The attribute a support gem is coloured by - the one it draws on most. Null when the gem
    /// has no attribute. A true 50/50 hybrid support is counted against its first attribute
    /// (Str, then Dex, then Int); whether the game counts both is unverified.
    /// </summary>
    public static string? SupportColour(AttrPct pct)
    {
        if (pct.IsNone) return null;
        if (pct.Str >= pct.Dex && pct.Str >= pct.Int) return "Str";
        if (pct.Dex >= pct.Int)                       return "Dex";
        return "Int";
    }

    public static int Pick(AttrPct pct, string colour) => colour switch
    {
        "Str" => pct.Str,
        "Dex" => pct.Dex,
        _     => pct.Int,
    };

    // ── CSV (Name;Str;Dex;Int), written by the in-game export ────────────────

    public static Dictionary<string, AttrPct> LoadFromCsv(string path, out string? error)
    {
        error = null;
        var map = new Dictionary<string, AttrPct>(StringComparer.OrdinalIgnoreCase);

        if (!File.Exists(path))
        {
            error = $"File not found: {path}";
            return map;
        }

        try
        {
            foreach (var raw in File.ReadLines(path))
            {
                var parts = raw.Split(';');
                if (parts.Length < 4) continue;
                if (!int.TryParse(parts[1], out var s)
                    || !int.TryParse(parts[2], out var d)
                    || !int.TryParse(parts[3], out var n)) continue; // header row

                var name = parts[0].Trim();
                if (name.Length == 0) continue;

                // The game table repeats some names (Punch appears several times). The first
                // row with any requirement wins, otherwise the first row.
                var value = new AttrPct(s, d, n);
                if (!map.TryGetValue(name, out var existing) || (existing.IsNone && !value.IsNone))
                    map[name] = value;
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        return map;
    }
}

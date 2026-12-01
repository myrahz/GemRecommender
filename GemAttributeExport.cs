using System;
using System.IO;
using System.Text;

namespace GemRecommender;

/// <summary>
/// Dumps the game's own gem table so each gem's attribute requirement is read from the game
/// instead of being typed by hand.
///
/// ExileCore2's <c>SkillGemDat</c> only exposes the item and its gem effects. Each row in
/// memory is 250 bytes, and three 4-byte requirement *percentages* sit at the start of it:
///
///   +16  Strength      +20  Dexterity      +24  Intelligence
///
/// Verified in game against Shield Charge (Str 100), Rake (Dex 100), Fireball (Int 100),
/// Wing Blast (Str 50 / Int 50), Flash Grenade (Str 50 / Dex 50) and Freezing Mark
/// (Dex 50 / Int 50). A few gems use uneven splits (25/75, 33/34, 40/60).
/// </summary>
public partial class GemRecommender
{
    private const int GemRowStrOffset = 16;
    private const int GemRowDexOffset = 20;
    private const int GemRowIntOffset = 24;

    public const string GemAttributesFileName = "gem_attributes.csv";

    // Gems with a known in-game colour, used to check the offsets above after every export.
    private static readonly (string Name, AttrPct Expected)[] GemAttributeReferences =
    [
        ("Shield Charge",  new AttrPct(100, 0, 0)),
        ("Rake",           new AttrPct(0, 100, 0)),
        ("Fireball",       new AttrPct(0, 0, 100)),
        ("Wing Blast",     new AttrPct(50, 0, 50)),
        ("Flash Grenade",  new AttrPct(50, 50, 0)),
        ("Freezing Mark",  new AttrPct(0, 50, 50)),
    ];

    /// <summary>
    /// Writes Data\gem_attributes.csv (Name;Str;Dex;Int). The plugin runs from Plugins\Temp
    /// and a recompile replaces that folder from Plugins\Source, so the file is written to
    /// both. Returns a status line for the menu, prefixed "Error:" on failure.
    /// </summary>
    private string? ExportGemAttributes()
    {
        try
        {
            var gems = GameController?.Files?.SkillGems;
            gems?.ReloadIfEmpty();
            var rows = gems?.EntriesList;
            if (rows == null || rows.Count == 0)
                return "Error: the game's gem table is not loaded yet (enter a map first).";

            var mem  = GameController!.Memory;
            var sb   = new StringBuilder();
            var seen = new System.Collections.Generic.Dictionary<string, AttrPct>(
                StringComparer.OrdinalIgnoreCase);
            sb.AppendLine("Name;Str;Dex;Int");

            var written = 0;
            foreach (var row in rows)
            {
                var name = row?.ItemType?.BaseName;
                if (row == null || string.IsNullOrWhiteSpace(name)) continue;
                if (name.StartsWith("[DNT", StringComparison.OrdinalIgnoreCase)) continue; // unused

                var str = mem.Read<int>(row.Address + GemRowStrOffset);
                var dex = mem.Read<int>(row.Address + GemRowDexOffset);
                var inl = mem.Read<int>(row.Address + GemRowIntOffset);

                sb.Append(name.Replace(';', ',')).Append(';')
                  .Append(str).Append(';').Append(dex).Append(';').Append(inl).AppendLine();
                seen[name] = new AttrPct(str, dex, inl);
                written++;
            }

            // The offsets were found by comparing rows, not read from a column definition, so a
            // patch that reshuffles the table would quietly produce garbage. Gems whose colour is
            // known are checked first, and a mismatch stops the export before it overwrites good data.
            var mismatch = new System.Collections.Generic.List<string>();
            foreach (var (refName, expected) in GemAttributeReferences)
                if (seen.TryGetValue(refName, out var got) && got != expected)
                    mismatch.Add($"{refName} read {got.Str}/{got.Dex}/{got.Int}, expected "
                               + $"{expected.Str}/{expected.Dex}/{expected.Int}");
            if (mismatch.Count > 0)
                return "Error: the gem table layout has changed, nothing written - "
                     + string.Join("; ", mismatch);

            var text    = sb.ToString();
            var targets = new System.Collections.Generic.List<string>();

            var runPath = ResolvePath(Path.Combine("Data", GemAttributesFileName));
            targets.Add(runPath);

            var sourcePath = runPath.Replace(
                Path.Combine("Plugins", "Temp") + Path.DirectorySeparatorChar,
                Path.Combine("Plugins", "Source") + Path.DirectorySeparatorChar);
            if (!string.Equals(sourcePath, runPath, StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(Path.GetDirectoryName(sourcePath)))
                targets.Add(sourcePath);

            foreach (var t in targets)
                File.WriteAllText(t, text);

            LoadGemAttributes();

            return $"Wrote {written} gems to: {string.Join("  |  ", targets)}";
        }
        catch (Exception ex)
        {
            return "Error: " + ex.Message;
        }
    }
}

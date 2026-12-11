using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using ExileCore2.PoEMemory.Components;
using Color = System.Drawing.Color;

namespace GemRecommender;

public partial class GemRecommender
{
    // ── Skill Panel: missing gems drawn on the rows ───────────────────────────

    /// <summary>One live Skill Panel row, as read this frame.</summary>
    private sealed record PanelRow(
        ExileCore2.PoEMemory.Element Element,
        string?                      Name,       // null = empty row
        int                          Level,
        List<string>                 Supports);

    /// <summary>
    /// While the Skill Panel is open, labels its rows with what the current progression stage
    /// still lacks. "Missing" is the stage line's own test (current stage, not item-only, not
    /// satisfied), so the panel and the overlay never disagree:
    ///   equipped skill  -> its missing supports, and "Lv a -> b" when it is under maxGemLevel
    ///   empty row       -> a missing skill / spirit gem that should go there, with its supports
    ///   no row left     -> the rest are stacked under the last row
    /// Supports go to the copy of a duplicated skill that already holds the most of its build
    /// supports, the same pick the recommender makes.
    /// </summary>
    private void DrawSkillPanelMissingGems(PlayerState player)
    {
        if (!Settings.ShowMissingOnSkillPanel.Value) return;
        if (_build == null || player.CharacterLevel <= 0) return;

        try
        {
            var skillPanel = GameController?.IngameState?.IngameUi?.SkillPanel;
            if (skillPanel?.IsVisible != true) return;

            var rows = ReadPanelRows(skillPanel);
            if (rows.Count == 0) return;

            var level = player.CharacterLevel;
            var stage = EnsureStagePlan().Stages
                .FirstOrDefault(s => level >= s.LevelFrom && level <= s.LevelTo);
            if (stage == null) return;

            var entries = new List<StageEntry>();
            foreach (var sk in stage.Skills)
            {
                entries.Add(new StageEntry(sk.StageRank, sk.Priority, sk.Gem, sk.Tier,
                                           sk.Change, sk.ReplacesLabel, sk.ItemOnly));
                entries.AddRange(sk.Supports);
            }
            entries.AddRange(stage.Orphans);

            var missing = entries
                .Where(e => !e.ItemOnly && !IsGemSatisfied(player, e.Gem))
                .Select(e => e.Gem)
                .ToList();
            if (missing.Count == 0) return;

            var missingSupports = missing.Where(GemRules.IsSupport).ToList();
            var missingSkills   = missing.Where(g => !GemRules.IsSupport(g)).ToList();

            // Per-row label lines, keyed by the row's index in `rows`.
            var labels = new Dictionary<int, List<(string Text, Color Color)>>();
            void Add(int row, string text, Color color)
            {
                if (!labels.TryGetValue(row, out var list)) labels[row] = list = [];
                list.Add((text, color));
            }

            var supportColor = ToColor(ColSupport);
            var warnColor    = Settings.SkillPanelMissingColor.Value;
            var handled      = new HashSet<GemEntry>();

            // Skills already in a row: under-levelled ones get "Lv a -> b", not "missing".
            foreach (var gem in missingSkills)
            {
                var idx = rows.FindIndex(r => r.Name != null
                    && r.Name.Equals(gem.Id, StringComparison.OrdinalIgnoreCase));
                if (idx < 0) continue;

                handled.Add(gem);
                if (gem.MaxGemLevel is int max && rows[idx].Level < max)
                    Add(idx, $"Lv {rows[idx].Level} -> {max}", warnColor);
            }

            // Supports whose skill is in a row go on that row.
            foreach (var group in missingSupports
                         .Where(s => !string.IsNullOrWhiteSpace(s.TargetSkill))
                         .GroupBy(s => s.TargetSkill!, StringComparer.OrdinalIgnoreCase))
            {
                var idx = PickRowForSkill(rows, group.Key);
                if (idx < 0) continue;

                Add(idx, "+ " + string.Join(", ", group.Select(s => s.Label)), supportColor);
                foreach (var s in group) handled.Add(s);
            }

            // Skills not in any row: one per empty row, in build order, then stacked below.
            var emptyRows = Enumerable.Range(0, rows.Count).Where(i => rows[i].Name == null).ToList();
            var overflow  = new List<(string Text, Color Color)>();

            foreach (var gem in missingSkills.Where(g => !handled.Contains(g)))
            {
                var supports = missingSupports
                    .Where(s => !handled.Contains(s)
                             && (s.TargetSkill?.Equals(gem.Id, StringComparison.OrdinalIgnoreCase) ?? false))
                    .ToList();
                foreach (var s in supports) handled.Add(s);

                var text = "Missing: " + gem.Label
                    + (supports.Count > 0 ? "  + " + string.Join(", ", supports.Select(s => s.Label)) : "");
                var color = ToColor(TypeColor(gem.Type));

                if (emptyRows.Count > 0)
                {
                    Add(emptyRows[0], text, color);
                    emptyRows.RemoveAt(0);
                }
                else
                {
                    overflow.Add((text, color));
                }
            }

            // Supports with no target skill, or whose skill is not in the build's missing list.
            var loose = missingSupports.Where(s => !handled.Contains(s)).ToList();
            if (loose.Count > 0)
                overflow.Add(("Missing support: " + string.Join(", ", loose.Select(s =>
                    string.IsNullOrWhiteSpace(s.TargetSkill) ? s.Label : $"{s.Label} -> {s.TargetSkill}")),
                    supportColor));

            // ── Draw ──────────────────────────────────────────────────────────
            var thickness = Math.Max(1, Settings.BorderThickness.Value - 1);

            foreach (var (idx, lines) in labels)
            {
                var rect = rows[idx].Element.GetClientRect();
                if (rows[idx].Name == null)
                    Graphics.DrawFrame(rect, warnColor, thickness);
                DrawLabelLines(new Vector2(rect.Right + 6, rect.Center.Y), lines, centreVertically: true);
            }

            if (overflow.Count > 0)
            {
                var last = rows[^1].Element.GetClientRect();
                var header = emptyRows.Count == 0 && missingSkills.Any(g => !rows.Any(r =>
                        r.Name != null && r.Name.Equals(g.Id, StringComparison.OrdinalIgnoreCase)))
                    ? new List<(string, Color)> { ("No free row - remove a gem to add:", warnColor) }
                    : [];
                DrawLabelLines(new Vector2(last.Left, last.Bottom + 4),
                               [.. header, .. overflow], centreVertically: false);
            }
        }
        catch (Exception ex)
        {
            LogError($"[GemRecommender] DrawSkillPanelMissingGems: {ex.Message}");
        }
    }

    /// <summary>
    /// Visible rows of the panel: gem rows, item-granted rows (no gem element, name from the
    /// label) and empty rows (gem element without a valid entity — its label is stale, so it
    /// gets no name). Same three-way split as <see cref="ReadEquippedSkillGems"/>.
    /// </summary>
    private static List<PanelRow> ReadPanelRows(ExileCore2.PoEMemory.Elements.SkillPanel skillPanel)
    {
        var result = new List<PanelRow>();
        var rows   = skillPanel.Rows;
        if (rows == null) return result;

        var panelRect = skillPanel.GetClientRect();

        foreach (var row in rows)
        {
            if (row == null || !row.IsVisible) continue;

            var rect = row.GetClientRect();
            if (rect.Width <= 0 || rect.Height <= 0) continue;
            // Scrolled out of the panel's view.
            if (rect.Center.Y < panelRect.Top || rect.Center.Y > panelRect.Bottom) continue;

            var gemElement = row.GemElement;
            var entity     = gemElement?.Entity;

            if (gemElement != null && entity?.IsValid != true)
            {
                result.Add(new PanelRow(row, null, 0, []));
                continue;
            }

            var name  = entity?.GetComponent<Base>()?.Name;
            var level = entity?.GetComponent<SkillGem>()?.Level ?? 0;
            if (string.IsNullOrWhiteSpace(name))
            {
                var label = row.GetChildAtIndex(0);
                name = label?.GetChildAtIndex(5)?.Text?.Trim();
                if (string.IsNullOrWhiteSpace(name)) continue;
                _ = int.TryParse(label?.GetChildAtIndex(7)?.Text, out level);
            }

            var supports = row.SupportGemElements?
                .Select(s => s?.GemType?.BaseName)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n!)
                .ToList() ?? [];

            result.Add(new PanelRow(row, name, level, supports));
        }
        return result;
    }

    /// <summary>
    /// Row a missing support for <paramref name="skillName"/> belongs on: among the rows holding
    /// that skill, the one with the most of its build supports, then panel order. -1 if none.
    /// </summary>
    private int PickRowForSkill(List<PanelRow> rows, string skillName)
    {
        var buildSupports = _build?.Gems
            .Where(g => GemRules.IsSupport(g)
                     && (g.TargetSkill?.Equals(skillName, StringComparison.OrdinalIgnoreCase) ?? false))
            .Select(g => g.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];

        var best = -1;
        var bestScore = -1;
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i].Name?.Equals(skillName, StringComparison.OrdinalIgnoreCase) != true) continue;
            var score = rows[i].Supports.Count(buildSupports.Contains);
            if (score > bestScore) { best = i; bestScore = score; }
        }
        return best;
    }

    private void DrawLabelLines(Vector2 origin, List<(string Text, Color Color)> lines, bool centreVertically)
    {
        if (lines.Count == 0) return;

        var sizes  = lines.Select(l => Graphics.MeasureText(l.Text)).ToList();
        var height = sizes.Sum(s => s.Y) + 2 * (lines.Count - 1);
        var width  = sizes.Max(s => s.X);
        var y      = centreVertically ? origin.Y - height / 2f : origin.Y;

        Graphics.DrawBox(new Vector2(origin.X - 3, y - 2),
                         new Vector2(origin.X + width + 3, y + height + 2),
                         Color.FromArgb(200, 0, 0, 0));

        for (var i = 0; i < lines.Count; i++)
        {
            Graphics.DrawText(lines[i].Text, new Vector2(origin.X, y), lines[i].Color);
            y += sizes[i].Y + 2;
        }
    }

    private static Color ToColor(Vector4 v) => Color.FromArgb(
        (int)(v.W * 255), (int)(v.X * 255), (int)(v.Y * 255), (int)(v.Z * 255));
}

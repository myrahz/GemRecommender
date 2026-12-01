using System;
using System.Collections.Generic;
using ExileCore2.PoEMemory;
using ExileCore2.PoEMemory.Elements;
using ImGuiNET;

namespace GemRecommender;

/// <summary>
/// Highlights the current recommendation inside the gem-cutting windows and puts its name on
/// the clipboard so it can be pasted straight into the window's search box.
///
/// Two windows, two shapes:
///
///   Skill / spirit  <c>VisibleGemcuttingWindow</c> exposes its gems as typed
///                   <see cref="GemcuttingWindowGem"/> entries, so the wanted one is found by
///                   name and framed. A gem missing from the list is on another tab, so the
///                   "all gems" tab button is framed instead.
///
///   Support         <c>SupportGemcuttingWindow</c> is a <see cref="GemcuttingWindow"/> too, so
///                   its on-screen tiles come from <c>VisibleGems</c>. The skill column on the
///                   left is still reached by walking raw child indices read off the live
///                   element tree — see the constants below.
///
/// Tile names are read straight from game memory (see <see cref="ReadTileGemName"/>), because
/// the tiles expose no text and the typed <c>Gem</c> accessor is null on the current client.
///
/// Everything here is read-only: it draws frames and copies text, and never sends input to the
/// game. "Click this" is the instruction, not something the plugin does for you.
///
/// Drawn from <see cref="Render"/> alongside the inventory highlights, off the same cached
/// recommendation list the overlay is showing — which is why <see cref="Render"/>'s left-panel
/// gate has to make an exception for these windows.
/// </summary>
public partial class GemRecommender
{
    // ── Support window element paths ──────────────────────────────────────────
    // Raw child indices, read off the live tree. Nothing in the API names these, so a UI
    // reshuffle in a future patch is what will break this feature first — hence the wider
    // scan in SupportGemEntries rather than trusting SupportListGroupIndex alone.

    private static readonly int[] SupportSkillListPath  = [4, 0, 0, 1];
    private static readonly int[] SupportGemListPath    = [3, 1, 0, 2];
    private const  int            SupportListGroupIndex = 3;

    /// <summary>
    /// How deep under a gem tile <see cref="EntryIsNamed"/> looks for the name label. The
    /// label is a direct child in the skill column and has already been observed one level
    /// deeper elsewhere, so the depth is what absorbs that difference instead of a per-list
    /// index. Kept small: this runs per tile, per frame, over remote memory.
    /// </summary>
    private const int EntryLabelSearchDepth = 2;

    // ── Gem tile memory layout ────────────────────────────────────────────────
    // Read off the tile constructor (FUN_140dc2010 in the 0.5.x client) and confirmed against a
    // live tile. The tile draws its name through a separate label whose text is not the
    // element's own Text, so Text/TextNoTags are empty and GemcuttingWindowGem.Gem is null.
    // The name is reachable from the tile's gem data instead:
    //   tile + 0x508  -> gem data
    //   data + 0x0    -> gem record
    //   record + 0x20 -> UTF-16 display name   (record + 0x0 is the metadata path)
    // Plain offsets into game memory: a client patch that moves them makes the read return
    // null, which falls back to the label search rather than throwing.

    private const int TileGemDataOffset   = 0x508;
    private const int GemRecordNameOffset = 0x20;
    private const long MinPlausiblePointer = 0x10000;

    /// <summary>
    /// The display name of the gem a cutting-window tile stands for, or null when the layout
    /// above does not hold (patched client, torn read, tile not yet populated).
    /// </summary>
    private static string? ReadTileGemName(Element tile)
    {
        try
        {
            var mem = tile.M;

            var data = mem.Read<long>(tile.Address + TileGemDataOffset);
            if (data < MinPlausiblePointer) return null;

            var record = mem.Read<long>(data);
            if (record < MinPlausiblePointer) return null;

            var namePtr = mem.Read<long>(record + GemRecordNameOffset);
            if (namePtr < MinPlausiblePointer) return null;

            var name = mem.ReadStringU(namePtr, 128);
            return string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>How deep <see cref="GemTiles"/> looks for tiles when <c>VisibleGems</c> is empty.</summary>
    private const int TileScanDepth = 9;

    private const int TileChildCount = 5;

    /// <summary>
    /// The gem tiles currently on screen in <paramref name="window"/>.
    ///
    /// <c>VisibleGems</c> is the first choice. It is empty for the skill window on the current
    /// client, so the fallback scans the visible part of the tree for the tile's signature
    /// instead — five children, the first being the <c>GemBgFrame</c> art — rather than trusting
    /// an index path. Only visible elements are entered, which skips the hidden pool of tiles.
    /// </summary>
    private static List<Element> GemTiles(GemcuttingWindow window)
    {
        var result = new List<Element>();

        try
        {
            foreach (var gem in window.VisibleGems ?? [])
                if (gem != null) result.Add(gem);
        }
        catch
        {
            // fall through to the scan
        }

        if (result.Count > 0) return result;

        CollectTiles(window, TileScanDepth, result);
        return result;
    }

    private static void CollectTiles(Element element, int depth, List<Element> into)
    {
        try
        {
            var children = element.Children;
            if (children == null) return;

            if (children.Count == TileChildCount && IsTile(element))
            {
                into.Add(element);
                return;
            }

            if (depth <= 0) return;

            foreach (var child in children)
                if (child != null && child.IsVisible)
                    CollectTiles(child, depth - 1, into);
        }
        catch
        {
            // A torn read mid-frame just means one tile fewer this frame.
        }
    }

    private static bool IsTile(Element element)
    {
        var frame = element.Children?[0];
        var art   = frame?.TextureName;
        return art != null && art.Contains("GemBgFrame", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when <paramref name="tile"/> is the gem called <paramref name="name"/>.</summary>
    private static bool TileIsGem(Element tile, string name)
    {
        var read = ReadTileGemName(tile);
        return read != null && string.Equals(read, name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// How much taller than the shortest row the selected skill has to be before the
    /// difference counts as a selection rather than layout noise. Selecting a row visibly
    /// expands it, so the real gap is far larger than this.
    /// </summary>
    private const float SelectedRowHeightMargin = 1f;

    /// <summary>
    /// Last value this plugin put on the clipboard, so the copy happens once per gem instead
    /// of every frame. Cleared when the cutting windows close, so re-opening copies again
    /// even if something else has taken the clipboard in the meantime.
    /// </summary>
    private string? _clipboardGemName;

    // ── Entry point ───────────────────────────────────────────────────────────

    /// <summary>
    /// True while any gem-cutting window is on screen. Also gates the overlay itself in
    /// <see cref="Render"/>, so it asks all four accessors rather than trusting
    /// <c>VisibleGemcuttingWindow</c> alone — the overlay disappearing would take the
    /// navigation arrows with it.
    /// </summary>
    private bool IsGemcuttingWindowOpen()
    {
        var ui = GameController?.IngameState?.IngameUi;
        return ui?.VisibleGemcuttingWindow?.IsVisible == true
            || ui?.GemcuttingWindow?.IsVisible        == true
            || ui?.SupportGemcuttingWindow?.IsVisible == true
            || ui?.SpiritGemcuttingWindow?.IsVisible  == true;
    }

    private void DrawGemcuttingHighlights()
    {
        if (!Settings.HighlightGemcuttingWindow.Value) return;

        var ui = GameController?.IngameState?.IngameUi;
        if (ui == null) return;

        try
        {
            var support     = ui.SupportGemcuttingWindow;
            var supportOpen = support?.IsVisible == true;
            var skill       = OpenSkillGemcuttingWindow(supportOpen ? support : null);

            if (!supportOpen && skill == null)
            {
                _clipboardGemName = null;
                return;
            }

            if (_recommendations.Count == 0) return;
            var slot = _recommendations[_recommendationIndex];

            // A support recommendation means nothing in the skill window and vice versa, so
            // neither the highlight nor the clipboard fires until the matching window is up.
            if (GemRules.IsSupport(slot.BuildGem))
            {
                if (!supportOpen) return;
                DrawSupportGemcutting(support!, slot);
            }
            else
            {
                if (skill == null) return;
                DrawSkillGemcutting(skill, slot.BuildGem.Id);
            }

            CopyGemName(slot.BuildGem.Id);
        }
        catch (Exception ex)
        {
            LogError($"[GemRecommender] DrawGemcuttingHighlights: {ex.Message}");
        }
    }

    /// <summary>
    /// The cutting window currently showing skill or spirit gems, or null when none is.
    ///
    /// <c>VisibleGemcuttingWindow</c> means "whichever cutting window is up", the support one
    /// included, so a candidate only counts once it is known not to be
    /// <paramref name="support"/>. The two typed accessors behind it are the fallback for the
    /// case where that one reports nothing.
    /// </summary>
    private GemcuttingWindow? OpenSkillGemcuttingWindow(GemcuttingWindow? support)
    {
        var ui = GameController?.IngameState?.IngameUi;
        if (ui == null) return null;

        GemcuttingWindow?[] candidates =
            [ui.VisibleGemcuttingWindow, ui.GemcuttingWindow, ui.SpiritGemcuttingWindow];

        foreach (var candidate in candidates)
        {
            if (candidate?.IsVisible != true) continue;
            if (support != null && support.Address == candidate.Address) continue;
            return candidate;
        }

        return null;
    }

    // ── Skill / spirit window ─────────────────────────────────────────────────

    /// <summary>
    /// Frames <paramref name="gemName"/> among the visible gems, or — when it is not on the
    /// current tab — the "all gems" tab button that would bring it into view.
    /// </summary>
    private void DrawSkillGemcutting(GemcuttingWindow window, string gemName)
    {
        foreach (var gem in GemTiles(window))
        {
            if (!GemcuttingGemIs(gem, gemName)) continue;

            DrawHighlight(gem, Settings.ColorBorder.Value);
            return;
        }

        // Not on this tab. The last tab button is the unfiltered "all gems" one; pointing at
        // it is the difference between "you need another tab" and "the game does not offer
        // this gem". Already on it and still no match means there is nothing to click, so
        // nothing is drawn.
        var tabs = window.TabButtons;
        if (tabs == null || tabs.Count == 0) return;

        var all = tabs[tabs.Count - 1];
        if (all == null || all.IsSelected) return;

        DrawHighlight(all, Settings.GemcuttingStepColor.Value);
    }

    /// <summary>
    /// True when this tile is the gem called <paramref name="name"/>. The typed <c>Gem</c>
    /// accessor is authoritative; the label search behind it is the fallback for a tile whose
    /// dat row cannot be read.
    /// </summary>
    private static bool GemcuttingGemIs(Element gem, string name)
    {
        // Memory read first: the typed Gem accessor and the label both come back empty on the
        // current client. A readable name is authoritative either way.
        var read = ReadTileGemName(gem);
        if (read != null)
            return string.Equals(read, name, StringComparison.OrdinalIgnoreCase);

        try
        {
            var baseName = (gem as GemcuttingWindowGem)?.Gem?.ItemType?.BaseName;
            if (!string.IsNullOrWhiteSpace(baseName))
                return string.Equals(baseName, name, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            // fall through to the label search
        }

        return EntryIsNamed(gem, name);
    }

    // ── Support window ────────────────────────────────────────────────────────

    /// <summary>
    /// Two steps, and only one is ever shown: the support list on the right belongs to
    /// whichever skill is selected on the left, so while the wrong skill is selected the only
    /// useful thing to point at is the skill row to click. Once it matches, the support
    /// itself is framed.
    /// </summary>
    private void DrawSupportGemcutting(GemcuttingWindow window, RecommendationSlot slot)
    {
        var skillRows   = VisibleChildren(ChildOrNull(window, SupportSkillListPath));
        var selectedRow = TallestRow(skillRows);
        var target      = slot.BuildGem.TargetSkill;

        // Asked as "is the selected row this skill?" rather than "what skill is selected?" —
        // reading the name back out would need the label's exact index, which is the one thing
        // that keeps moving.
        // No visible skill rows means the skill column is not part of this view (or its path
        // moved), so there is nothing to select first. Skip straight to the support tile
        // rather than returning with nothing drawn.
        if (skillRows.Count > 0 && !string.IsNullOrWhiteSpace(target) && !EntryIsNamed(selectedRow, target))
        {
            foreach (var row in skillRows)
            {
                if (!EntryIsNamed(row, target)) continue;

                DrawHighlight(row, Settings.GemcuttingStepColor.Value);
                return;
            }
            return;
        }

        // VisibleGems is exactly the tiles on screen, in screen order. The raw container behind
        // it holds a recycled pool of a hundred hidden tiles per tier.
        foreach (var tile in GemTiles(window))
        {
            if (!TileIsGem(tile, slot.BuildGem.Id)) continue;

            DrawHighlight(tile, Settings.ColorBorder.Value);
            return;
        }

        // Fallback for a client whose tile layout no longer matches the offsets above.
        foreach (var entry in SupportGemEntries(window))
        {
            if (!EntryIsNamed(entry, slot.BuildGem.Id)) continue;

            DrawHighlight(entry, Settings.ColorBorder.Value);
            return;
        }
    }

    /// <summary>
    /// The support tiles offered for the currently selected skill.
    ///
    /// They sit in one group among several the container holds. <see cref="SupportListGroupIndex"/>
    /// is that group, but it is an index read off a live tree rather than anything the game
    /// names, so the remaining groups are appended behind it: if a patch renumbers them the
    /// highlight goes on costing a few extra element reads instead of silently disappearing.
    /// </summary>
    private static List<Element> SupportGemEntries(Element window)
    {
        var groups  = VisibleChildren(ChildOrNull(window, SupportGemListPath));
        var entries = new List<Element>();

        if (SupportListGroupIndex < groups.Count)
            entries.AddRange(VisibleChildren(groups[SupportListGroupIndex]));

        for (var i = 0; i < groups.Count; i++)
            if (i != SupportListGroupIndex)
                entries.AddRange(VisibleChildren(groups[i]));

        return entries;
    }

    /// <summary>
    /// The selected skill row, or null when none is selected. Selection is not exposed as a
    /// flag on these elements — the selected row is simply drawn taller than its siblings —
    /// so uniform heights mean nothing has been picked yet.
    /// </summary>
    private static Element? TallestRow(List<Element> rows)
    {
        Element? tallest = null;
        var      max     = float.MinValue;
        var      min     = float.MaxValue;

        foreach (var row in rows)
        {
            var height = row.Height;
            if (height < min) min = height;
            if (height > max) { max = height; tallest = row; }
        }

        return max - min > SelectedRowHeightMargin ? tallest : null;
    }

    // ── Clipboard ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Puts the gem name on the clipboard, once, and again only when the name changes.
    /// Copying every frame would make the clipboard useless for anything else while a cutting
    /// window is open.
    /// </summary>
    private void CopyGemName(string? name)
    {
        if (!Settings.CopyGemNameToClipboard.Value) return;
        if (string.IsNullOrWhiteSpace(name)) return;
        if (string.Equals(name, _clipboardGemName, StringComparison.Ordinal)) return;

        try
        {
            ImGui.SetClipboardText(name);
            _clipboardGemName = name;
        }
        catch (Exception ex)
        {
            LogError($"[GemRecommender] CopyGemName: {ex.Message}");
        }
    }

    // ── Element helpers ───────────────────────────────────────────────────────

    private void DrawHighlight(Element? element, System.Drawing.Color color)
    {
        if (element == null) return;

        var rect = element.GetClientRect();
        if (rect.Width <= 0 || rect.Height <= 0) return;

        Graphics.DrawFrame(rect, color, Settings.BorderThickness.Value);
    }

    /// <summary>
    /// Walks a hard-coded child path, returning null when the tree does not have that shape.
    ///
    /// Deliberately *not* <c>Element.GetChildFromIndices</c>: that one reports a missing child
    /// by logging "Element with index: N not found. Indices: ..." and returning null, so a
    /// try/catch around it catches nothing and the log fills up instead. Every path in this
    /// file is read off a live window and probed against elements that may not match it — a
    /// miss is the expected case here, not something to report.
    /// </summary>
    private static Element? ChildOrNull(Element? parent, int[] indices)
    {
        var current = parent;

        foreach (var index in indices)
        {
            if (current == null) return null;

            try
            {
                var children = current.Children;
                if (children == null || index < 0 || index >= children.Count) return null;
                current = children[index];
            }
            catch
            {
                return null;
            }
        }

        return current;
    }

    /// <summary>
    /// True when <paramref name="entry"/> is the tile for the gem called
    /// <paramref name="name"/>.
    ///
    /// Searches the tile's own subtree for the label rather than indexing straight to it: the
    /// label is <c>[1]</c> in the support window's skill column but sits deeper in other
    /// lists, and hard-coding one index is what made this find nothing at all. The comparison
    /// is against the *whole* label, so a tile that merely mentions the gem — "Supports Frost
    /// Bomb" — cannot match; only the tile actually named for it can.
    /// </summary>
    private static bool EntryIsNamed(Element? entry, string? name)
    {
        if (entry == null || string.IsNullOrWhiteSpace(name)) return false;
        return HasLabel(entry, name, EntryLabelSearchDepth);
    }

    private static bool HasLabel(Element element, string name, int depth)
    {
        try
        {
            // TextNoTags strips the game's inline markup; gem ids in a build profile never
            // carry it, so the stripped form is what compares cleanly against a coloured label.
            var text = element.TextNoTags ?? element.Text;
            if (text != null && string.Equals(text.Trim(), name, StringComparison.OrdinalIgnoreCase))
                return true;

            if (depth <= 0) return false;

            var children = element.Children;
            if (children == null) return false;

            foreach (var child in children)
                if (child != null && HasLabel(child, name, depth - 1))
                    return true;
        }
        catch
        {
            // A torn read mid-frame just means no match this frame.
        }

        return false;
    }

    private static List<Element> VisibleChildren(Element? parent)
    {
        var result = new List<Element>();
        if (parent == null) return result;

        try
        {
            var children = parent.Children;
            if (children == null) return result;

            foreach (var child in children)
                if (child != null && child.IsVisible)
                    result.Add(child);
        }
        catch
        {
            // A torn read mid-frame just means no highlight this frame.
        }

        return result;
    }
}

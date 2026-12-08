using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using ImGuiNET;

namespace GemRecommender;

public class GemRecommenderMenu(
    GemRecommenderSettings                          settings,
    Func<BuildDefinition?>                          getBuild,
    Func<List<GemDatabaseEntry>>                    getDatabase,
    Func<List<string>>                              getWarnings,
    Func<string, List<(string Name, string Path)>>  scanForDotBuildFiles,
    Func<string[], string?>                         importDotBuildFiles,
    Func<BuildDefinition, string?>                  saveBuildDefinition,
    Func<string, string?>                           renameBuild,
    Func<string?>                                   duplicateBuild,
    Func<int>                                       getCharacterLevel,
    Func<GemLevelResolver>                          getLevelResolver,
    Func<string?>                                   exportGemAttributes,
    Action                                          reloadFromDisk)
{
    private string? _attrExportStatus;
    // ── Progression timeline ──────────────────────────────────────────────────
    private readonly ProgressionTimelineView _timeline =
        new(settings, getBuild, getDatabase, getCharacterLevel, getLevelResolver);

    // ── Colours ───────────────────────────────────────────────────────────────
    private static readonly Vector4 ColGold    = new(1.00f, 0.75f, 0.20f, 1f);
    private static readonly Vector4 ColSkill   = new(0.35f, 0.65f, 1.00f, 1f);
    private static readonly Vector4 ColSupport = new(0.40f, 0.90f, 0.45f, 1f);
    private static readonly Vector4 ColSpirit  = new(0.80f, 0.45f, 1.00f, 1f);
    private static readonly Vector4 ColNone    = new(0.55f, 0.55f, 0.55f, 1f);
    private static readonly Vector4 ColWarn    = new(0.95f, 0.70f, 0.20f, 1f);
    private static readonly Vector4 ColErr     = new(0.95f, 0.30f, 0.30f, 1f);
    private static readonly Vector4 ColDelBtn  = new(0.55f, 0.10f, 0.10f, 1f);
    private static readonly Vector4 ColDelBtnH = new(0.80f, 0.20f, 0.20f, 1f);

    private static Vector4 TypeColor(string? type) => type?.ToLowerInvariant() switch
    {
        "skill"   => ColSkill,
        "support" => ColSupport,
        "spirit"  => ColSpirit,
        _         => ColNone
    };

    // ── Import state ──────────────────────────────────────────────────────────
    private bool   _scanFolderPathInit = false;
    private string _scanFolderPath     = "";
    private List<(string Name, string Path)> _scannedBuildFiles = [];
    private bool[] _selectedBuildMask  = [];
    private string? _importStatus;
    private bool    _importSuccess;

    // ── Build editor state ────────────────────────────────────────────────────
    private List<GemEntry>? _editorGems;
    private string  _editorBuildName     = "";
    private string  _editorLastBuildName = "\0"; // force first load
    private string? _editorSaveError;
    private string? _renameStatus;
    private bool    _renameSuccess;
    private string? _duplicateStatus;
    private bool    _duplicateSuccess;
    private string  _gemPickerSearch = ""; // shared; only one combo open at a time

    // ── Build editor filter ───────────────────────────────────────────────────
    private string _editorFilter       = "";
    private bool   _editorShowSkills   = true;
    private bool   _editorShowSupports = true;
    private bool   _editorShowSpirits  = true;

    // Tier ranges, one per gem type. Each type's Tier column is a different scale — a
    // support's tier 5 and a skill's tier 5 are unrelated numbers — so a single shared
    // range would be meaningless. Bounds are derived from the loaded CSVs.
    private int _skillTierMin,   _skillTierMax;
    private int _supportTierMin, _supportTierMax;
    private int _spiritTierMin,  _spiritTierMax;

    private (int Min, int Max) _skillBounds   = (1, 20);
    private (int Min, int Max) _supportBounds = (1, 5);
    private (int Min, int Max) _spiritBounds  = (1, 20);

    private bool _tierBoundsInit;
    private int  _tierBoundsDbCount = -1;

    /// <summary>Drops the editor's copy of the gem list so the next draw re-reads the loaded build.</summary>
    public void InvalidateEditor() => _editorGems = null;

    // ── Entry point ───────────────────────────────────────────────────────────

    public void DrawConfiguration()
    {
        var database = getDatabase();

        DrawImportBuild();
        ImGui.Spacing();

        DrawBuildEditor();
        ImGui.Spacing();

        _timeline.Draw();
        ImGui.Spacing();

        DrawGemAttributeExport();
        ImGui.Spacing();

        DrawDatabaseBrowser(database);
    }

    // ── .build folder scanner ─────────────────────────────────────────────────

    private void DrawImportBuild()
    {
        ImGui.TextColored(ColGold, "Import .build File(s)");
        ImGui.Separator();

        if (!_scanFolderPathInit)
        {
            _scanFolderPath    = settings.BuildsFolderPath.Value ?? "Builds";
            _scanFolderPathInit = true;
        }

        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - 74f);
        ImGui.InputText("##scanfolder", ref _scanFolderPath, 512);
        ImGui.SameLine();
        if (ImGui.Button("Scan##scanbtn"))
        {
            _scannedBuildFiles = scanForDotBuildFiles(_scanFolderPath);
            _selectedBuildMask = new bool[_scannedBuildFiles.Count];
            _importStatus      = _scannedBuildFiles.Count == 0 ? "No .build files found." : null;
            _importSuccess     = false;
        }

        if (_scannedBuildFiles.Count > 0)
        {
            ImGui.Spacing();

            var infer = settings.ImportInferLevelFromName.Value;
            if (ImGui.Checkbox("Read the level band from the file name##inferlvl", ref infer))
                settings.ImportInferLevelFromName.Value = infer;
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(
                    "Each file covers one level band, and only its name says which:\n" +
                    "  \"lvl 33-51 - ...\"   ->  Lv 33\n" +
                    "  \"ACT 3 - ...\"       ->  support tier 3 (Lv " +
                        getLevelResolver().SupportTierLevel(3) + ")\n" +
                    "  \"INTERLUDES - ...\"  ->  support tier 5 (Lv " +
                        getLevelResolver().SupportTierLevel(5) + ")\n" +
                    "  \"END GAME - ...\"    ->  Lv 90\n\n" +
                    "Gems taken from a file start no earlier than its band, so a gem that only\n" +
                    "appears in a late file is not recommended from level 1. A file whose name\n" +
                    "states no band is unaffected.\n\n" +
                    "\"END\" only counts before the \" - \", so a build TITLED \"... End Game\"\n" +
                    "is not mistaken for an endgame-only file.");

            ImGui.Spacing();
            for (var i = 0; i < _scannedBuildFiles.Count; i++)
            {
                var sel = _selectedBuildMask[i];
                if (ImGui.Checkbox(_scannedBuildFiles[i].Name + "##scan" + i, ref sel))
                    _selectedBuildMask[i] = sel;

                if (!infer) continue;
                var hint = BuildFileNames.LevelHint(_scannedBuildFiles[i].Name, getLevelResolver());
                if (hint == null) continue;

                ImGui.SameLine();
                ImGui.TextColored(ColGold, $"[Lv {hint.Value.Level}+]");
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(
                        $"Gems from this file start at character level {hint.Value.Level}\n" +
                        $"({hint.Value.Detail}).");
            }

            ImGui.Spacing();
            var selectedCount = _selectedBuildMask.Count(b => b);
            if (selectedCount == 0) ImGui.BeginDisabled();
            if (ImGui.Button(selectedCount > 0
                    ? $"Import Selected ({selectedCount})##importsel"
                    : "Import Selected##importsel"))
            {
                var paths      = _scannedBuildFiles
                    .Where((_, i) => _selectedBuildMask[i])
                    .Select(f => f.Path)
                    .ToArray();
                var error      = importDotBuildFiles(paths);
                _importSuccess = error == null;
                _importStatus  = error ?? $"Imported {paths.Length} file(s) successfully.";
                if (_importSuccess) _editorLastBuildName = "\0"; // force editor reload
            }
            if (selectedCount == 0) ImGui.EndDisabled();
        }

        if (_importStatus != null)
        {
            ImGui.SameLine();
            ImGui.TextColored(_importSuccess ? ColSupport : ColErr, _importStatus);
        }
    }


    // ── Build editor ──────────────────────────────────────────────────────────

    // Subtle per-type background tint used on each gem card.
    private static uint TypeBgColor(string? type)
    {
        var c = type?.ToLowerInvariant() switch
        {
            "skill"   => new Vector4(0.35f, 0.65f, 1.00f, 0.10f),
            "support" => new Vector4(0.40f, 0.90f, 0.45f, 0.10f),
            "spirit"  => new Vector4(0.80f, 0.45f, 1.00f, 0.10f),
            _         => new Vector4(0f,    0f,    0f,    0f),
        };
        return ImGui.ColorConvertFloat4ToU32(c);
    }

    private void DrawBuildEditor()
    {
        if (!ImGui.CollapsingHeader("Build Editor##buildeditor"))
            return;

        ImGui.Indent(10f);
        ImGui.Spacing();

        // Build validation warnings
        var warnings = getWarnings();
        foreach (var w in warnings)
            ImGui.TextColored(ColWarn, $"  [!] {w}");

        // Reload editor state whenever the active build switches
        var currentName = settings.SelectedBuild.Value ?? "";
        if (_editorGems == null || currentName != _editorLastBuildName)
            LoadEditorState(currentName);

        // ── Rename / Duplicate row ────────────────────────────────────────────
        if (ImGui.Button("Reload from disk##reloadbuild"))
        {
            reloadFromDisk();
            ImGui.Unindent(10f);
            return;   // the editor list was just dropped; redraw next frame
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Re-read the build files and gem CSVs. Unsaved editor changes are discarded.");

        ImGui.Text("File name:");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(180f);
        ImGui.InputText("##buildname", ref _editorBuildName, 128);
        ImGui.SameLine();
        if (ImGui.Button("Rename##renamebuild"))
        {
            var err        = renameBuild(_editorBuildName);
            _renameSuccess = err == null;
            _renameStatus  = err ?? "Renamed.";
            if (_renameSuccess) _editorLastBuildName = _editorBuildName;
        }
        ImGui.SameLine();
        if (ImGui.Button("Duplicate##dupbuild"))
        {
            var err           = duplicateBuild();
            _duplicateSuccess = err == null;
            _duplicateStatus  = err ?? "Duplicated.";
            if (_duplicateSuccess) _editorLastBuildName = "\0"; // reload into new copy
        }

        var statusLine = _renameStatus != null
            ? (_renameStatus, _renameSuccess)
            : _duplicateStatus != null
                ? (_duplicateStatus, _duplicateSuccess)
                : (null, false);
        if (statusLine.Item1 != null)
        {
            ImGui.SameLine();
            ImGui.TextColored(statusLine.Item2 ? ColSupport : ColErr, statusLine.Item1);
        }

        ImGui.Separator();
        ImGui.Spacing();

        // ── Filter bar ────────────────────────────────────────────────────────
        EnsureTierBounds();

        ImGui.SetNextItemWidth(160f);
        ImGui.InputText("##editfilter", ref _editorFilter, 128);
        ImGui.SameLine(); ImGui.TextDisabled("Filter");
        ImGui.SameLine(0, 16f);
        ImGui.Checkbox("Skills##fskill",    ref _editorShowSkills);
        ImGui.SameLine();
        ImGui.Checkbox("Supports##fsup",    ref _editorShowSupports);
        ImGui.SameLine();
        ImGui.Checkbox("Spirits##fspirit",  ref _editorShowSpirits);

        // Second row: one tier range per type, greyed out when that type is hidden.
        ImGui.TextDisabled("Tier");
        ImGui.SameLine(0f, 8f);
        DrawTierRange("Skill",   "sk", ref _skillTierMin,   ref _skillTierMax,
                      _skillBounds,   _editorShowSkills,   ColSkill);
        ImGui.SameLine(0f, 12f);
        DrawTierRange("Support", "su", ref _supportTierMin, ref _supportTierMax,
                      _supportBounds, _editorShowSupports, ColSupport);
        ImGui.SameLine(0f, 12f);
        DrawTierRange("Spirit",  "sp", ref _spiritTierMin,  ref _spiritTierMax,
                      _spiritBounds,  _editorShowSpirits,  ColSpirit);

        ImGui.SameLine(0f, 12f);
        if (ImGui.SmallButton("Reset##tierreset")) ResetTierFilter();

        ImGui.SameLine(0f, 12f);
        var allGems    = _editorGems ?? [];
        var shownCount = allGems.Count(EditorGemMatchesFilter);
        ImGui.TextDisabled(shownCount == allGems.Count
            ? $"{allGems.Count} gems"
            : $"{shownCount} of {allGems.Count} shown");

        ImGui.Spacing();

        // ── Gem list (auto-saves when anything changes) ───────────────────────
        var gems = _editorGems!;

        // Reordering has to work on VISIBLE neighbours. With a filter active the adjacent
        // entry in the full list is usually hidden, so moving by index±1 shuffles a gem
        // past something you cannot see and the visible order appears not to change —
        // which defeats the point of filtering in order to reorder.
        var visible = new List<int>();
        for (var i = 0; i < gems.Count; i++)
            if (EditorGemMatchesFilter(gems[i])) visible.Add(i);

        int toMoveUp = -1, toMoveDown = -1, toDelete = -1;
        var anyChanged = false;

        for (var v = 0; v < visible.Count; v++)
        {
            if (v > 0) ImGui.Separator();
            anyChanged |= DrawGemEntry(visible[v], v > 0, v < visible.Count - 1,
                                       ref toMoveUp, ref toMoveDown, ref toDelete);
        }

        // At most one structural mutation per frame — any index captured above is stale
        // the moment the list is reordered or an entry is removed.
        if (toDelete >= 0)
        {
            gems.RemoveAt(toDelete);
            anyChanged = true;
        }
        else if (toMoveUp >= 0)
        {
            var v = visible.IndexOf(toMoveUp);
            if (v > 0) { MoveGem(gems, toMoveUp, visible[v - 1]); anyChanged = true; }
        }
        else if (toMoveDown >= 0)
        {
            var v = visible.IndexOf(toMoveDown);
            if (v >= 0 && v < visible.Count - 1) { MoveGem(gems, toMoveDown, visible[v + 1]); anyChanged = true; }
        }

        ImGui.Spacing();
        if (ImGui.Button("+ Add Gem##addgem")) { gems.Add(new GemEntry { Id = "", Type = "skill" }); anyChanged = true; }

        // Auto-save on any change
        if (anyChanged)
        {
            var err = saveBuildDefinition(new BuildDefinition { Gems = [.. gems] });
            _editorSaveError = err; // null = success, shown only on error
        }

        if (_editorSaveError != null)
        {
            ImGui.Spacing();
            ImGui.TextColored(ColErr, $"Save error: {_editorSaveError}");
        }

        ImGui.Unindent(10f);
    }

    // ── Tier range filter ─────────────────────────────────────────────────────

    /// <summary>
    /// Derives each type's tier bounds from the loaded CSVs, so the sliders span exactly
    /// the tiers that exist (skill 1-13, support 1-5, spirit 4-14) rather than a guessed
    /// range. Recomputes when the database is reloaded.
    /// </summary>
    private void EnsureTierBounds()
    {
        var db = getDatabase();
        if (_tierBoundsInit && _tierBoundsDbCount == db.Count) return;
        _tierBoundsDbCount = db.Count;

        (int Min, int Max) BoundsFor(string type, (int, int) fallback)
        {
            var tiers = db.Where(d => d.Type.Equals(type, StringComparison.OrdinalIgnoreCase))
                          .Select(d => d.Level)
                          .Where(l => l > 0)
                          .ToList();
            return tiers.Count == 0 ? fallback : (tiers.Min(), tiers.Max());
        }

        _skillBounds   = BoundsFor("skill",   (1, 20));
        _supportBounds = BoundsFor("support", (1, 5));
        _spiritBounds  = BoundsFor("spirit",  (1, 20));

        if (!_tierBoundsInit)
        {
            _tierBoundsInit = true;
            ResetTierFilter();
            return;
        }

        // Bounds moved under us — keep the selection inside them.
        _skillTierMin   = Math.Clamp(_skillTierMin,   _skillBounds.Min,   _skillBounds.Max);
        _skillTierMax   = Math.Clamp(_skillTierMax,   _skillTierMin,      _skillBounds.Max);
        _supportTierMin = Math.Clamp(_supportTierMin, _supportBounds.Min, _supportBounds.Max);
        _supportTierMax = Math.Clamp(_supportTierMax, _supportTierMin,    _supportBounds.Max);
        _spiritTierMin  = Math.Clamp(_spiritTierMin,  _spiritBounds.Min,  _spiritBounds.Max);
        _spiritTierMax  = Math.Clamp(_spiritTierMax,  _spiritTierMin,     _spiritBounds.Max);
    }

    /// <summary>
    /// The gem's tier. A gem picked during this editing session has no RequiredGemLevel
    /// until the build is saved and reloaded, so fall back to the database rather than
    /// reading it as tier 1 and hiding it the instant it is picked.
    /// </summary>
    private int EditorTier(GemEntry gem)
    {
        if (gem.RequiredGemLevel is int t && t > 0) return t;

        var entry = getDatabase().FirstOrDefault(d =>
            d.GemName.Equals(gem.Id,   StringComparison.OrdinalIgnoreCase) &&
            d.Type.Equals(gem.Type, StringComparison.OrdinalIgnoreCase));

        return entry != null && entry.Level > 0 ? entry.Level : 1;
    }

    private void ResetTierFilter()
    {
        (_skillTierMin,   _skillTierMax)   = _skillBounds;
        (_supportTierMin, _supportTierMax) = _supportBounds;
        (_spiritTierMin,  _spiritTierMax)  = _spiritBounds;
    }

    private static void DrawTierRange(
        string label, string id, ref int min, ref int max,
        (int Min, int Max) bounds, bool enabled, Vector4 colour)
    {
        if (!enabled) ImGui.BeginDisabled();

        ImGui.TextColored(colour, label);
        ImGui.SameLine(0f, 4f);
        ImGui.SetNextItemWidth(104f);
        ImGui.DragIntRange2($"##tier_{id}", ref min, ref max, 0.08f,
                            bounds.Min, bounds.Max, "T%d", "T%d");

        if (!enabled) ImGui.EndDisabled();

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip($"{label} gems with tier {min}-{max}.\n" +
                             $"Available tiers: {bounds.Min}-{bounds.Max}.");
    }

    private bool EditorGemMatchesFilter(GemEntry gem)
    {
        var typeOk = gem.Type.ToLowerInvariant() switch
        {
            "skill"   => _editorShowSkills,
            "support" => _editorShowSupports,
            "spirit"  => _editorShowSpirits,
            _         => true
        };
        if (!typeOk) return false;

        // A freshly added row has no gem picked yet — never hide it, or "+ Add Gem"
        // would appear to do nothing while a tier filter is narrowed.
        if (string.IsNullOrWhiteSpace(gem.Id)) return true;

        var tier = EditorTier(gem);
        var tierOk = gem.Type.ToLowerInvariant() switch
        {
            "skill"   => tier >= _skillTierMin   && tier <= _skillTierMax,
            "support" => tier >= _supportTierMin && tier <= _supportTierMax,
            "spirit"  => tier >= _spiritTierMin  && tier <= _spiritTierMax,
            _         => true
        };
        if (!tierOk) return false;

        if (string.IsNullOrEmpty(_editorFilter)) return true;
        if (gem.Id.Contains(_editorFilter, StringComparison.OrdinalIgnoreCase)) return true;
        if (gem.DisplayName?.Contains(_editorFilter, StringComparison.OrdinalIgnoreCase) == true) return true;
        // Support gems: also match when their target skill name contains the search text
        if (gem.Type.Equals("support", StringComparison.OrdinalIgnoreCase)
            && gem.TargetSkill?.Contains(_editorFilter, StringComparison.OrdinalIgnoreCase) == true)
            return true;
        return false;
    }

    private void LoadEditorState(string buildName)
    {
        var build = getBuild();
        _editorGems = build?.Gems.Select(g => new GemEntry
        {
            Id                         = g.Id,
            Type                       = g.Type,
            RequiredGemLevel           = g.RequiredGemLevel,
            MaxGemLevel                = g.MaxGemLevel,
            MinCharLevel               = g.MinCharLevel,
            MaxCharLevel               = g.MaxCharLevel,
            TargetSkill                = g.TargetSkill,
            DisplayName                = g.DisplayName,
            PrioritizeOverEmptySockets = g.PrioritizeOverEmptySockets,
        }).ToList() ?? [];
        _editorBuildName     = buildName;
        _editorLastBuildName = buildName;
        _editorSaveError     = null;
        _renameStatus        = null;
        _duplicateStatus     = null;
    }

    // ── Single gem card ───────────────────────────────────────────────────────

    /// <summary>
    /// Moves the gem at <paramref name="from"/> into the slot at <paramref name="to"/>,
    /// shifting everything between rather than swapping the two.
    ///
    /// Swapping would exchange the two gems' priorities and drag any filtered-out gems
    /// between them across as well; moving repositions one gem and leaves every other
    /// gem's relative order intact. With no filter active the two are equivalent.
    /// </summary>
    private static void MoveGem(List<GemEntry> gems, int from, int to)
    {
        if (from == to) return;
        if (from < 0 || from >= gems.Count || to < 0 || to >= gems.Count) return;

        var gem = gems[from];
        gems.RemoveAt(from);
        gems.Insert(to, gem);
    }

    // Returns true if any property was changed this frame.
    // canMoveUp/canMoveDown are the gem's position among the VISIBLE rows, not the full list.
    private bool DrawGemEntry(int i, bool canMoveUp, bool canMoveDown,
                              ref int toMoveUp, ref int toMoveDown, ref int toDelete)
    {
        var gem     = _editorGems![i];
        var changed = false;

        // Split draw list into background (ch 0) and foreground (ch 1) so the
        // tinted rect can be painted behind all widgets without a second pass.
        var dl        = ImGui.GetWindowDrawList();
        var cardStart = ImGui.GetCursorScreenPos();
        var cardW     = ImGui.GetContentRegionAvail().X;
        dl.ChannelsSplit(2);
        dl.ChannelsSetCurrent(1); // widgets drawn on ch 1

        // ── Row 1: move / type / gem picker / level badge / delete ────────────

        if (!canMoveUp) ImGui.BeginDisabled();
        if (ImGui.ArrowButton("##up_" + i, ImGuiDir.Up))   toMoveUp = i;
        if (!canMoveUp) ImGui.EndDisabled();

        ImGui.SameLine();

        if (!canMoveDown) ImGui.BeginDisabled();
        if (ImGui.ArrowButton("##dn_" + i, ImGuiDir.Down)) toMoveDown = i;
        if (!canMoveDown) ImGui.EndDisabled();

        ImGui.SameLine();

        // Type combo
        var types   = new[] { "skill", "spirit", "support" };
        var typeIdx = Array.IndexOf(types, gem.Type?.ToLowerInvariant() ?? "skill");
        if (typeIdx < 0) typeIdx = 0;
        ImGui.SetNextItemWidth(82f);
        if (ImGui.Combo("##type_" + i, ref typeIdx, types, types.Length))
        {
            gem.Type = types[typeIdx];
            if (gem.Type != "support") gem.TargetSkill = null;
            changed = true;
        }

        ImGui.SameLine();

        // Gem picker — BeginCombo with inline search box
        var comboLabel = string.IsNullOrEmpty(gem.Id) ? "(select gem)" : gem.Label;
        ImGui.SetNextItemWidth(210f);
        if (ImGui.BeginCombo("##gempick_" + i, comboLabel))
        {
            if (ImGui.IsWindowAppearing())
            {
                _gemPickerSearch = "";
                ImGui.SetKeyboardFocusHere();
            }
            ImGui.SetNextItemWidth(-1f);
            ImGui.InputText("##psearch_" + i, ref _gemPickerSearch, 64);
            ImGui.Separator();
            if (ImGui.BeginChild("##pscroll_" + i, new Vector2(0f, 200f)))
            {
                foreach (var entry in getDatabase())
                {
                    // Show only gems whose type matches the current slot type.
                    if (!string.IsNullOrEmpty(gem.Type) &&
                        !entry.Type.Equals(gem.Type, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (!string.IsNullOrEmpty(_gemPickerSearch) &&
                        !entry.GemName.Contains(_gemPickerSearch, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var isCurrent = entry.GemName.Equals(gem.Id, StringComparison.OrdinalIgnoreCase);
                    if (ImGui.Selectable(entry.GemName + "##gpi_" + i + "_" + entry.GemName, isCurrent))
                    {
                        gem.Id   = entry.GemName;
                        if (!string.IsNullOrEmpty(entry.Type))
                            gem.Type = entry.Type.ToLowerInvariant();
                        changed = true;
                        ImGui.CloseCurrentPopup();
                    }
                    if (isCurrent) ImGui.SetItemDefaultFocus();
                }
            }
            ImGui.EndChild();
            ImGui.EndCombo();
        }

        ImGui.SameLine();

        // Gem level badge
        ImGui.TextColored(TypeColor(gem.Type), $"Lv.{gem.RequiredGemLevel ?? 1}");

        ImGui.SameLine();

        // Delete button
        ImGui.PushStyleColor(ImGuiCol.Button,        ColDelBtn);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, ColDelBtnH);
        if (ImGui.SmallButton(" × ##del_" + i)) toDelete = i;
        ImGui.PopStyleColor(2);

        // ── Row 2: target skill (support only) ────────────────────────────────

        if (gem.Type?.Equals("support", StringComparison.OrdinalIgnoreCase) == true)
        {
            var skillIds = _editorGems
                .Where(g => g != gem &&
                            (g.Type.Equals("skill",   StringComparison.OrdinalIgnoreCase) ||
                             g.Type.Equals("spirit",  StringComparison.OrdinalIgnoreCase)) &&
                            !string.IsNullOrEmpty(g.Id))
                .Select(g => g.Id)
                .ToArray();

            ImGui.Indent(50f);
            ImGui.Text("> Target:");
            ImGui.SameLine();

            if (skillIds.Length == 0)
            {
                ImGui.TextColored(ColErr, "(no skill/spirit gems in build yet)");
            }
            else
            {
                var targetIdx = Array.IndexOf(skillIds, gem.TargetSkill ?? "");
                if (targetIdx < 0) { targetIdx = 0; gem.TargetSkill = skillIds[0]; changed = true; }
                ImGui.SetNextItemWidth(210f);
                if (ImGui.Combo("##target_" + i, ref targetIdx, skillIds, skillIds.Length))
                {
                    gem.TargetSkill = skillIds[targetIdx];
                    changed = true;
                }
            }
            ImGui.Unindent(50f);
        }

        // ── Optional fields ───────────────────────────────────────────────────

        ImGui.Indent(50f);

        if (gem.RequiredGemLevel.HasValue)
        {
            var v = gem.RequiredGemLevel.Value;
            ImGui.Text("Req Gem Lv:"); ImGui.SameLine();
            ImGui.SetNextItemWidth(90f);
            if (ImGui.InputInt("##rgl_" + i, ref v, 0, 0)) { gem.RequiredGemLevel = Math.Clamp(v, 1, 21); changed = true; }
            ImGui.SameLine();
            if (ImGui.SmallButton("×##rgl_x_" + i)) { gem.RequiredGemLevel = null; changed = true; }
        }

        if (gem.MaxGemLevel.HasValue)
        {
            var v = gem.MaxGemLevel.Value;
            ImGui.Text("Max Gem Lv:"); ImGui.SameLine();
            ImGui.SetNextItemWidth(90f);
            if (ImGui.InputInt("##mgl_" + i, ref v, 0, 0)) { gem.MaxGemLevel = Math.Clamp(v, 1, 21); changed = true; }
            ImGui.SameLine();
            if (ImGui.SmallButton("×##mgl_x_" + i)) { gem.MaxGemLevel = null; changed = true; }
        }

        if (gem.MinCharLevel > 0)
        {
            var v = gem.MinCharLevel;
            ImGui.Text("Min Char Lv:"); ImGui.SameLine();
            ImGui.SetNextItemWidth(90f);
            if (ImGui.InputInt("##mcl_" + i, ref v, 0, 0)) { gem.MinCharLevel = Math.Clamp(v, 0, 100); changed = true; }
            ImGui.SameLine();
            if (ImGui.SmallButton("×##mcl_x_" + i)) { gem.MinCharLevel = 0; changed = true; }
        }

        if (gem.MaxCharLevel.HasValue)
        {
            var v = gem.MaxCharLevel.Value;
            ImGui.Text("Max Char Lv:"); ImGui.SameLine();
            ImGui.SetNextItemWidth(90f);
            if (ImGui.InputInt("##xcl_" + i, ref v, 0, 0)) { gem.MaxCharLevel = Math.Clamp(v, 1, 100); changed = true; }
            ImGui.SameLine();
            if (ImGui.SmallButton("×##xcl_x_" + i)) { gem.MaxCharLevel = null; changed = true; }
        }

        if (gem.DisplayName != null)
        {
            var v = gem.DisplayName;
            ImGui.Text("Display Name:"); ImGui.SameLine();
            ImGui.SetNextItemWidth(180f);
            if (ImGui.InputText("##dn_" + i, ref v, 128)) { gem.DisplayName = v; changed = true; }
            ImGui.SameLine();
            if (ImGui.SmallButton("×##dn_x_" + i)) { gem.DisplayName = null; changed = true; }
        }

        if (gem.PrioritizeOverEmptySockets)
        {
            var v = gem.PrioritizeOverEmptySockets;
            if (ImGui.Checkbox("Prioritize over empty sockets##poes_" + i, ref v))
            {
                gem.PrioritizeOverEmptySockets = v;
                changed = true;
            }
            ImGui.SameLine();
            if (ImGui.SmallButton("×##poes_x_" + i)) { gem.PrioritizeOverEmptySockets = false; changed = true; }
        }

        // Add Field combo
        var available = GetAvailableFields(gem);
        if (available.Count > 0)
        {
            ImGui.SetNextItemWidth(150f);
            if (ImGui.BeginCombo("##addf_" + i, "+ Add Field"))
            {
                foreach (var field in available)
                {
                    if (ImGui.Selectable(field + "##af_" + i + "_" + field))
                    {
                        SetDefaultForField(gem, field);
                        changed = true;
                    }
                }
                ImGui.EndCombo();
            }
        }

        ImGui.Unindent(50f);

        // Paint the type-tinted background behind all widgets drawn on ch 1.
        var cardEnd = ImGui.GetCursorScreenPos();
        dl.ChannelsSetCurrent(0);
        dl.AddRectFilled(
            cardStart - new Vector2(4f, 2f),
            new Vector2(cardStart.X + cardW + 4f, cardEnd.Y + 2f),
            TypeBgColor(gem.Type),
            4f);
        dl.ChannelsMerge();

        return changed;
    }

    private static List<string> GetAvailableFields(GemEntry gem)
    {
        var fields = new List<string>();
        if (!gem.RequiredGemLevel.HasValue)    fields.Add("RequiredGemLevel");
        if (!gem.MaxGemLevel.HasValue)         fields.Add("MaxGemLevel");
        if (gem.MinCharLevel == 0)             fields.Add("MinCharLevel");
        if (!gem.MaxCharLevel.HasValue)        fields.Add("MaxCharLevel");
        if (gem.DisplayName == null)           fields.Add("DisplayName");
        if (!gem.PrioritizeOverEmptySockets)   fields.Add("PrioritizeOverEmptySockets");
        return fields;
    }

    private static void SetDefaultForField(GemEntry gem, string field)
    {
        switch (field)
        {
            case "RequiredGemLevel":           gem.RequiredGemLevel          = 1;      break;
            case "MaxGemLevel":                gem.MaxGemLevel               = 20;     break;
            case "MinCharLevel":               gem.MinCharLevel              = 1;      break;
            case "MaxCharLevel":               gem.MaxCharLevel              = 60;     break;
            case "DisplayName":                gem.DisplayName               = gem.Id; break;
            case "PrioritizeOverEmptySockets": gem.PrioritizeOverEmptySockets = true;  break;
        }
    }

    // ── Database browser ──────────────────────────────────────────────────────

    private void DrawGemAttributeExport()
    {
        ImGui.TextColored(ColGold, "Gem attribute data");
        ImGui.Separator();
        if (ImGui.Button("Export gem attributes##attrexport"))
            _attrExportStatus = exportGemAttributes();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Reads the game's gem table and writes Data\\gem_attributes.csv\n" +
                             "(Str / Dex / Int requirement percentages for every gem), to both\n" +
                             "the running Temp folder and the Source folder.");
        if (_attrExportStatus != null)
            ImGui.TextColored(_attrExportStatus.StartsWith("Error") ? ColErr : ColSupport, _attrExportStatus);
    }

    private void DrawDatabaseBrowser(List<GemDatabaseEntry> database)
    {
        if (!ImGui.CollapsingHeader($"Gem Database ({database.Count} entries)##db"))
            return;

        ImGui.Indent(10f);
        ImGui.Spacing();

        foreach (var entry in database)
        {
            ImGui.TextColored(TypeColor(entry.Type), $"[{entry.Type[0]}]");
            ImGui.SameLine();
            ImGui.Text($"{entry.GemName}  (min Lv.{entry.Level})");
            if (entry.IsLineage)
            {
                ImGui.SameLine();
                ImGui.TextColored(new Vector4(0.8f, 0.6f, 1.0f, 1f), "[Lineage]");
            }
            if (entry.ItemOnly)
            {
                ImGui.SameLine();
                ImGui.TextColored(new Vector4(1.0f, 0.4f, 0.4f, 1f), "[ItemOnly]");
            }
            if (!string.IsNullOrEmpty(entry.Tags))
            {
                ImGui.SameLine();
                ImGui.TextDisabled($"  {entry.Tags}");
            }
        }

        if (database.Count == 0)
            ImGui.TextColored(ColNone, "No gems loaded - check the CSV paths in settings.");

        ImGui.Unindent(10f);
    }
}

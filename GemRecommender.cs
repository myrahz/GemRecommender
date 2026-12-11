using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using ExileCore2;
using ExileCore2.PoEMemory.Components;
using ImGuiNET;
using Newtonsoft.Json;

namespace GemRecommender;

public partial class GemRecommender : BaseSettingsPlugin<GemRecommenderSettings>
{
    // ── State ─────────────────────────────────────────────────────────────────

    private BuildDefinition?       _build;
    private List<GemDatabaseEntry> _database = [];
    private List<string>           _warnings = [];
    private string?                _loadError;
    private GemRecommenderMenu?    _menu;

    private List<(string DisplayName, string FullPath)> _buildFiles = [];
    private string? _lastSelectedBuild;

    private record RecommendationSlot(
        GemEntry          BuildGem,
        UncutGemInfo?     UncutToUse,           // null when equipping from inventory
        bool              IsUpgrade,
        int               CurrentEquippedLevel,
        string?           SupportToRemove,
        InventoryGemInfo? InventoryGem = null,   // non-null when equipping from inventory
        string?           BlockedReason = null,  // non-null when the gem cannot be slotted at all
        BlockKind?        Block         = null,  // why, when BlockedReason is set
        string?           HoldForGem    = null,  // upgrade only: a missing gem this same uncut gem is waiting on
        string?           HoldReason    = null,  // why that gem cannot be cut yet
        string?           MoveFromSkill = null); // support only: a retired copy socketed in this skill is taken out and reused

    /// <summary>
    /// Why a support gem could not be socketed. The reason string is for the user; this is
    /// for us, so ShouldReportBlock can tell a real problem from a sequencing artifact
    /// without matching on message text, and so the overlay can word a normal wait
    /// differently from a fault.
    /// </summary>
    private enum BlockKind
    {
        NoTargetSkill,      // build data problem — the entry names no skill to attach to
        TargetNotEquipped,  // target skill missing; harmless if that skill is still pending
        NoFreeSocket,       // needs the player to free a socket — always actionable
        NoFreeRow,          // skill/spirit gem needs an empty Skill Panel row and nothing can be removed
        Outranked,          // full, and every socketed support ranks higher; just wait for a socket
        Attributes,         // not enough Str / Dex / Int for this gem or support colour
    }

    // Per-gem attribute percentages from Data\gem_attributes.csv (see GemAttributeExport.cs).
    // Empty when the file has not been exported yet, which switches attribute checks off.
    private Dictionary<string, AttrPct> _gemAttributes = new(StringComparer.OrdinalIgnoreCase);

    // Resolves "what character level do I need for this gem?" through the tier tables in
    // GemRules (skill/spirit) and the settings (support), with an optional per-gem
    // MinLevel override from the CSVs.
    private readonly GemLevelResolver _levels = new();

    private List<RecommendationSlot> _recommendations = [];
    private int _recommendationIndex = 0;
    private PlayerState _cachedPlayer = new();
    private bool _hasCachedState = false;

    // Last successful read of the Skill Panel rows, kept so gem state survives the panel
    // being closed (switching zones, closing it to move around) instead of asking the user
    // to reopen it every frame just to re-confirm what it already told us.
    private List<EquippedSkillGemInfo> _cachedEquippedSkillGems = [];
    private List<UncutGemInfo> _lastUncutPool = [];
    private bool _hasEquippedGemCache = false;

    // Empty Skill Panel rows from the same read, cached alongside the gems for the same reason.
    // -1 until a read has succeeded.
    private int _lastEmptySkillRows   = -1;
    private int _cachedEmptySkillRows = -1;

    private static readonly Regex UncutGemRegex = new(
        @"^Uncut (Skill|Support|Spirit) Gem \(Level (\d+)\)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Tier tables, family naming and availability rules live in GemRules so the
    // progression planner and this recommender cannot drift apart. See GemRules.cs.

    // ── ImGui overlay flags ───────────────────────────────────────────────────
    // NoInputs is intentionally absent so navigation arrows and combo can be clicked.

    private const ImGuiWindowFlags OverlayFlags =
          ImGuiWindowFlags.NoTitleBar
        | ImGuiWindowFlags.NoResize
        | ImGuiWindowFlags.NoMove
        | ImGuiWindowFlags.NoScrollbar
        | ImGuiWindowFlags.NoScrollWithMouse
        | ImGuiWindowFlags.AlwaysAutoResize
        | ImGuiWindowFlags.NoCollapse
        | ImGuiWindowFlags.NoBringToFrontOnFocus
        | ImGuiWindowFlags.NoFocusOnAppearing;

    // ── Gem-type colours ──────────────────────────────────────────────────────

    private static readonly Vector4 ColGold    = new(1.00f, 0.75f, 0.20f, 1f);
    private static readonly Vector4 ColSkill   = new(0.35f, 0.65f, 1.00f, 1f);
    private static readonly Vector4 ColSupport = new(0.40f, 0.90f, 0.45f, 1f);
    private static readonly Vector4 ColSpirit  = new(0.80f, 0.45f, 1.00f, 1f);
    private static readonly Vector4 ColNone    = new(0.55f, 0.55f, 0.55f, 1f);
private static readonly Vector4 ColErr     = new(0.95f, 0.30f, 0.30f, 1f);

    private static Vector4 TypeColor(string? type) => type?.ToLowerInvariant() switch
    {
        "skill"   => ColSkill,
        "support" => ColSupport,
        "spirit"  => ColSpirit,
        _         => ColNone
    };

    // ── Lifecycle ─────────────────────────────────────────────────────────────

    public override bool Initialise()
    {
        LoadGemDatabase();
        LoadGemAttributes();   // without this the attribute check has no data until Reload/Export is pressed
        PushMasterLevels();
        LoadBuildsFolder();

        Settings.ReloadData.OnPressed += ReloadAll;

        _menu = new GemRecommenderMenu(
            Settings,
            () => _build,
            () => _database,
            () => _warnings,
            ScanForDotBuildFiles,
            ImportDotBuildFiles,
            SaveBuildDefinition,
            RenameBuild,
            DuplicateBuild,
            ReadCharacterLevel,
            () => _levels,
            ExportGemAttributes,
            ReloadAll);

        return true;
    }

    public override void DrawSettings()
    {
        SyncGemLevels();
        base.DrawSettings();
        _menu?.DrawConfiguration();
    }

    // ── Gem level data ────────────────────────────────────────────────────────

    /// <summary>
    /// Keeps <see cref="_levels"/> current with the support tier table from settings.
    /// Cheap enough to call every frame — the resolver only bumps its version on a real change.
    /// </summary>
    private void SyncGemLevels()
    {
        _levels.UpdateSupportTierLevels(
        [
            Settings.SupportTier1MinLevel.Value,
            Settings.SupportTier2MinLevel.Value,
            Settings.SupportTier3MinLevel.Value,
            Settings.SupportTier4MinLevel.Value,
            Settings.SupportTier5MinLevel.Value,
        ]);

        _levels.UpdateSocketRules(
            Settings.SocketsBaseMaxSupports.Value,
            Settings.SocketsLevelFor3.Value,
            Settings.SocketsLevelFor4.Value,
            Settings.SocketsLevelFor5.Value);
    }

    // ── Render ────────────────────────────────────────────────────────────────

    public override void Render()
    {
        if (!Settings.Enable) return;
        if (GameController == null) return;

        SyncGemLevels();

        // Independent of every panel/gating check below — it exists specifically to show
        // capture state while poking at those panels, so it must not disappear along with
        // the main overlay.
        if (Settings.DebugCaptureOverlay.Value)
            DrawDebugCaptureWindow();

        var ui = GameController.IngameState?.IngameUi;

        // A gem-cutting window is a panel in its own right, so the gate below would blank the
        // overlay exactly when the gem-cutting highlights are being used — and with the arrows
        // gone you would be stuck on whichever recommendation was selected when it opened.
        var gemcuttingOpen = Settings.HighlightGemcuttingWindow.Value && IsGemcuttingWindowOpen();

        // Hide the overlay whenever any left panel is open that isn't the Skills window
        if (!gemcuttingOpen && (
            (ui?.OpenLeftPanel?.IsVisible == true && ui?.SkillPanel?.IsVisible != true)
            || ui?.TreePanel?.IsVisible == true
            || ui?.WorldMap?.IsVisible == true
            || ui?.PurchaseWindowHideout?.IsVisible == true
            || ui?.RitualWindow?.IsVisible == true
        )) return;

                // Detect build selection change from the settings panel dropdown
        if (_lastSelectedBuild != Settings.SelectedBuild.Value)
        {
            _lastSelectedBuild = Settings.SelectedBuild.Value;
            LoadSelectedBuild();
        }

        // Only recalculate when the inventory or Skill Panel is open — and never while a
        // gem-cutting window is: the Skill Panel is closed there, so a rebuild would read zero
        // equipped gems and replace the very list the window was opened to act on. Freezing it
        // is also what keeps the highlight on one gem while you cut it.
        var inventoryVisible  = ui?.InventoryPanel[ExileCore2.Shared.Enums.InventoryIndex.PlayerInventory]?.IsVisible == true;
        var skillPanelVisible = ui?.SkillPanel?.IsVisible == true;

        if ((!gemcuttingOpen && (inventoryVisible || skillPanelVisible)) || !_hasCachedState)
        {
            _cachedPlayer    = BuildPlayerState();
            _recommendations = BuildRecommendations(_cachedPlayer);
            _hasCachedState  = true;
            _recommendationIndex = Math.Clamp(
                _recommendationIndex, 0, Math.Max(0, _recommendations.Count - 1));
        }

        var player = _cachedPlayer;

        var bg  = Settings.BackgroundColor.Value;
        var bgV = new Vector4(bg.R / 255f, bg.G / 255f, bg.B / 255f, bg.A / 255f);
        var pad = (float)Settings.BackgroundPadding.Value;

        ImGui.PushStyleColor(ImGuiCol.WindowBg, bgV);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(pad, pad));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 5f);
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(6f, 5f));

        ImGui.SetNextWindowPos(new Vector2(Settings.WindowX, Settings.WindowY), ImGuiCond.Always);

        // Compact mode leaves the width to AlwaysAutoResize, so the window shrinks to the single
        // line instead of holding the configured width as a mostly empty bar.
        if (!Settings.CompactMode.Value)
            ImGui.SetNextWindowSize(new Vector2(Settings.WindowWidth, 0), ImGuiCond.Always);

        ImGui.Begin("##GemRecommender", OverlayFlags);
        DrawOverlayContent(player);
        ImGui.End();

        ImGui.PopStyleVar(3);
        ImGui.PopStyleColor();

        // Until the Skill Panel has been read once, the recommendations assume nothing is
        // equipped, so don't point at anything in the bag or the gem-cutting windows.
        if (player.SkillPanelOpen)
        {
            DrawInventoryHighlights();
            DrawGemcuttingHighlights();
        }
        DrawSkillPanelRemovalHighlight();
        if (player.SkillPanelOpen)
            DrawSkillPanelMissingGems(player);
    }

    // ── Overlay content ───────────────────────────────────────────────────────

    private void DrawOverlayContent(PlayerState player)
    {
        var compact = Settings.CompactMode.Value;

        if (!compact)
        {
            ImGui.TextColored(ColGold, "  Gem Advisor");
            ToggleCompactIfClicked("Click to shrink to one line");
        }

        // ── Build selector ────────────────────────────────────────────────
        if (!compact && _buildFiles.Count > 0)
        {
            var buildNames = _buildFiles.Select(b => b.DisplayName).ToArray();
            var currentIdx = Math.Max(0,
                _buildFiles.FindIndex(b => b.DisplayName == Settings.SelectedBuild.Value));

            ImGui.SetNextItemWidth(-1f);
            if (ImGui.Combo("##buildsel", ref currentIdx, buildNames, buildNames.Length))
            {
                Settings.SelectedBuild.Value = buildNames[currentIdx];
                _lastSelectedBuild           = buildNames[currentIdx];
                LoadSelectedBuild();
                _recommendations     = [];
                _recommendationIndex = 0;
            }
        }

        if (!compact) ImGui.Separator();

        if (_loadError != null)
        {
            ImGui.TextColored(ColErr, "  [!] " + _loadError);
            return;
        }

        if (_build == null)
        {
            ImGui.TextColored(ColErr, "  No build loaded.");
            return;
        }

        if (!player.SkillPanelOpen)
        {
            ImGui.TextColored(ColNone, "  Open the Skill Panel once so gem state can be read.");
            return;
        }

        if (_recommendations.Count == 0)
        {
            ImGui.TextColored(ColNone, "  No recommendations.");

            if (compact)
            {
                // Nothing to cut is exactly when the stage board matters most: it is what
                // separates "this band is finished" from "the gems left need a level you do
                // not have". Compact mode has no progress line to hang (p) off, so it goes
                // here. This line is also the only chrome left, so it carries the way back —
                // otherwise a compact overlay with no recommendations is a dead end.
                ToggleCompactIfClicked("Click for the full view");
                ImGui.SameLine();
                DrawStageHint(player);
                return;
            }

            ImGui.TextWrapped("  Put uncut gems in inventory -- they must meet gem level and character level requirements.");
            ImGui.Separator();
            DrawProgress(player);
            return;
        }

        var slot = _recommendations[_recommendationIndex];

        // ── Navigation + gem name ─────────────────────────────────────────
        var hasPrev = _recommendationIndex > 0;
        var hasNext = _recommendationIndex < _recommendations.Count - 1;

        if (!hasPrev) ImGui.BeginDisabled();
        if (ImGui.ArrowButton("##prev", ImGuiDir.Left)) _recommendationIndex--;
        if (!hasPrev) ImGui.EndDisabled();

        ImGui.SameLine();
        ImGui.TextColored(ColNone, $"{_recommendationIndex + 1}/{_recommendations.Count}");
        // In compact mode the counter is the only chrome left, so it carries the way back.
        if (compact) ToggleCompactIfClicked("Click for the full view");
        ImGui.SameLine();

        if (!hasNext) ImGui.BeginDisabled();
        if (ImGui.ArrowButton("##next", ImGuiDir.Right)) _recommendationIndex++;
        if (!hasNext) ImGui.EndDisabled();

        if (compact)
        {
            DrawCompactLine(slot, player);
            return;
        }

        ImGui.SameLine();
        ImGui.TextColored(TypeColor(slot.BuildGem.Type), $"  {slot.BuildGem.Label}");

        DrawRecommendationDetail(slot);

        ImGui.Separator();
        DrawProgress(player);
    }

    /// <summary>
    /// The action / target / removal lines for one recommendation. Full mode draws this straight
    /// into the window; compact mode draws the very same call inside the (i) tooltip, which is
    /// what keeps the two wordings identical instead of merely similar.
    /// </summary>
    private void DrawRecommendationDetail(RecommendationSlot slot)
    {
        // ── Action line ───────────────────────────────────────────────────
        if (slot.BlockedReason != null)
        {
            // Being outranked is the plan working, not a fault: the sockets hold higher-priority
            // supports and this one is next in line. Say so plainly instead of raising an error.
            if (slot.Block == BlockKind.Outranked)
            {
                ImGui.TextColored(ColNone, "  Waiting for a socket");
                ImGui.TextWrapped($"  {slot.BlockedReason}");
            }
            else
            {
                ImGui.TextColored(ColErr, "  [!] Blocked");
                ImGui.TextWrapped($"  {slot.BlockedReason}");
            }
        }
        else if (slot.MoveFromSkill != null)
        {
            ImGui.TextColored(TypeColor(slot.BuildGem.Type),
                $"  Move from {slot.MoveFromSkill} (retired there)");
        }
        else if (slot.InventoryGem != null)
        {
            ImGui.TextColored(TypeColor(slot.BuildGem.Type),
                $"  Equip from inventory  Lv.{slot.InventoryGem.Level}");
        }
        else if (slot.UncutToUse != null)
        {
            // This uncut gem is also what a missing gem is waiting on. New gems outrank upgrades,
            // so holding it is listed first and the upgrade is offered as the alternative.
            if (slot.HoldForGem != null)
            {
                ImGui.TextColored(ColGold, $"  Hold this gem for {slot.HoldForGem}");
                ImGui.TextWrapped($"  {slot.HoldReason}");
            }

            var actionLabel = (slot.HoldForGem != null ? "or " : "")
                            + (slot.IsUpgrade ? "Upgrade:" : "Use:");
            ImGui.TextColored(TypeColor(slot.UncutToUse.Type),
                $"  {actionLabel} Uncut {CapFirst(slot.UncutToUse.Type)} Gem  Lv.{slot.UncutToUse.Level}");

            if (slot.IsUpgrade)
                ImGui.TextColored(ColNone, $"  (currently Lv.{slot.CurrentEquippedLevel})");
        }

        if (slot.BuildGem.Type.Equals("support", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(slot.BuildGem.TargetSkill))
        {
            ImGui.TextColored(ColNone, $"  -> {slot.BuildGem.TargetSkill}");
        }

        if (!string.IsNullOrWhiteSpace(slot.SupportToRemove))
        {
            ImGui.TextColored(ColErr, $"  Remove: {slot.SupportToRemove}");
        }
    }

    /// <summary>
    /// One-line rendering: marker, gem, target skill, level delta, a -1 when a support has to come
    /// out, an (i) carrying the full text, and a (p) carrying the stage board for your level.
    /// Continues the nav row, so it opens with SameLine.
    ///
    /// ASCII only — ImGui's default font atlas stops at U+00FF, so arrows and icon glyphs draw as
    /// blank boxes.
    /// </summary>
    private void DrawCompactLine(RecommendationSlot slot, PlayerState player)
    {
        var colour = TypeColor(slot.BuildGem.Type);

        // Brightness carries "is there something to do here", which is the question you are asking
        // while playing. Gem type keeps the colour only while the row is actionable; once it is
        // just news, the whole row goes grey so it reads as skippable at a glance.
        var actionable = slot.BlockedReason == null;

        void Seg(string text, Vector4 segColour)
        {
            ImGui.SameLine();
            if (actionable) ImGui.TextColored(segColour, text);
            else            ImGui.TextDisabled(text);
        }

        Seg($" {SlotVerb(slot)} ", ColNone);
        Seg(slot.BuildGem.Label, colour);

        if (GemRules.IsSupport(slot.BuildGem) && !string.IsNullOrWhiteSpace(slot.BuildGem.TargetSkill))
            Seg($"> {slot.BuildGem.TargetSkill}", ColNone);

        // For an upgrade the level delta is the whole point, so it stays on the line.
        if (slot.IsUpgrade)
        {
            var to = slot.InventoryGem?.Level ?? slot.UncutToUse?.Level;
            if (to != null)
                Seg($" Lv.{slot.CurrentEquippedLevel}>{to}", ColNone);
        }

        // Losing a socketed support is destructive, so it is never hidden behind the tooltip, and
        // it names the gem rather than just counting it. Amber, not red: this is a cost of the
        // action, and red made it look like something had gone wrong.
        if (slot.MoveFromSkill != null)
            Seg($" from {slot.MoveFromSkill}", ColGold);

        if (!string.IsNullOrWhiteSpace(slot.SupportToRemove))
            Seg($" -{slot.SupportToRemove}", ColGold);

        // The same uncut gem is wanted by a gem that is blocked for now; keep that visible.
        if (slot.HoldForGem != null)
            Seg($" | or hold: {slot.HoldForGem}", ColGold);

        ImGui.SameLine();
        ImGui.TextDisabled(" (i)");
        if (ImGui.IsItemHovered())
        {
            ImGui.BeginTooltip();
            // Without a wrap position the TextWrapped reasons stretch the tooltip off-screen.
            ImGui.PushTextWrapPos(ImGui.GetFontSize() * 25f);
            ImGui.TextColored(colour, slot.BuildGem.Label);
            DrawRecommendationDetail(slot);
            ImGui.PopTextWrapPos();
            ImGui.EndTooltip();
        }

        ImGui.SameLine();
        DrawStageHint(player);
    }

    /// <summary>
    /// Flips compact mode when the item just drawn is clicked. ImGui text is not a hit-target on
    /// its own, so this is the hover idiom used elsewhere in the plugin.
    /// </summary>
    private void ToggleCompactIfClicked(string hint)
    {
        if (!ImGui.IsItemHovered()) return;

        ImGui.SetTooltip(hint);
        if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            Settings.CompactMode.Value = !Settings.CompactMode.Value;
    }

    private void DrawProgress(PlayerState player)
    {
        if (_build == null) return;
        var total = _build.Gems.Count;
        var owned = _build.Gems.Count(g =>
            player.OwnedGems.Contains(g.Id, StringComparer.OrdinalIgnoreCase));
        ImGui.TextColored(ColNone, $"  {owned}/{total} build gems obtained");
        ImGui.SameLine();
        DrawStageHint(player);
        DrawAttributeStatus(player);
        DrawStageLine(player);
    }

    /// <summary>
    /// One dim line with the attributes the plugin actually read and whether the attribute
    /// check is running. When a recommendation ignores attributes, this says why: the setting
    /// is off, Data\gem_attributes.csv is missing, or the stats could not be read.
    /// </summary>
    private void DrawAttributeStatus(PlayerState player)
    {
        string state;
        if (!Settings.CheckAttributeRequirements.Value) state = "check OFF (setting)";
        else if (_gemAttributes.Count == 0)             state = "check OFF (no gem_attributes.csv - press Export)";
        else if (player.Strength + player.Dexterity + player.Intelligence <= 0)
                                                        state = "check OFF (attributes unreadable)";
        else                                            state = "check on";

        ImGui.TextDisabled(
            $"  Str {player.Strength}  Dex {player.Dexterity}  Int {player.Intelligence}  -  {state}");
    }

    /// <summary>
    /// Always-visible list of only the gems still missing for the character's current stage,
    /// capped at a few rows. Same missing test as the (p) tooltip (ItemOnly excluded,
    /// IsGemSatisfied decides). Draws nothing once the stage is complete.
    /// </summary>
    private void DrawStageLine(PlayerState player)
    {
        if (!Settings.ShowStageLine.Value || player.CharacterLevel <= 0) return;

        var plan  = EnsureStagePlan();
        var level = player.CharacterLevel;
        var stage = plan.Stages.FirstOrDefault(s => level >= s.LevelFrom && level <= s.LevelTo);
        if (stage == null) return;

        var rows = new List<StageEntry>();
        foreach (var sk in stage.Skills)
        {
            rows.Add(new StageEntry(sk.StageRank, sk.Priority, sk.Gem, sk.Tier,
                                    sk.Change, sk.ReplacesLabel, sk.ItemOnly));
            rows.AddRange(sk.Supports);
        }
        rows.AddRange(stage.Orphans);

        // A support can only be socketed into a skill that is already equipped, so one whose
        // target skill is not up yet is left out entirely; it appears once the skill is cut.
        // Supports with no target skill are unaffected.
        var missing = rows
            .Where(r => !r.ItemOnly && !IsGemSatisfied(player, r.Gem))
            .Where(r => !GemRules.IsSupport(r.Gem)
                     || string.IsNullOrWhiteSpace(r.Gem.TargetSkill)
                     || player.EquippedSkillGems.Any(e =>
                            e.Name.Equals(r.Gem.TargetSkill, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (missing.Count == 0) return;   // nothing to show when the step is complete

        // The stage band already guarantees the character level is high enough, so the only
        // thing that can still stop a missing gem is attributes. Each row says whether it is
        // blocked by them and why; supports also say which skill they go into.
        var socketState = BuildSocketState(player.EquippedSkillGems);

        var items = missing.Select(r =>
        {
            string? reason;
            if (GemRules.IsSupport(r.Gem))
            {
                reason = SupportColourBlock(r.Gem, null, socketState, player);
            }
            else
            {
                // Check against the uncut gems actually held (same pool the recommender uses),
                // so the level checked is the one that would be cut. With none held, fall back
                // to the tier's own level, the lowest the gem can be cut at.
                var minLevel   = Math.Max(1, r.Tier);
                var candidates = _lastUncutPool
                    .Where(u => u.Type.Equals(r.Gem.Type, StringComparison.OrdinalIgnoreCase)
                             && u.Level >= minLevel)
                    .ToList();
                reason = candidates.Count > 0
                    ? PickByAttributes(r.Gem, candidates, player).Reason
                    : AttributeShortfall(r.Gem, minLevel, player);
            }
            return (Row: r, Reason: reason);
        }).ToList();

        ImGui.TextColored(ColGold, $"  Missing ({stage.LevelLabel}):");

        const int maxRows = 10;
        var shown = 0;

        foreach (var (title, isSupport) in new[] { ("SKILLS", false), ("SUPPORTS", true) })
        {
            // Equippable gems first, attribute-locked ones after them.
            var group = items
                .Where(i => GemRules.IsSupport(i.Row.Gem) == isSupport)
                .OrderBy(i => i.Reason != null)
                .ToList();
            if (group.Count == 0 || shown >= maxRows) continue;

            ImGui.TextColored(ColNone, "  " + title);
            foreach (var (r, reason) in group)
            {
                if (shown >= maxRows) break;
                ImGui.TextColored(TypeColor(r.Gem.Type), $"    {r.Gem.Label}");
                if (isSupport && !string.IsNullOrWhiteSpace(r.Gem.TargetSkill))
                {
                    ImGui.SameLine();
                    ImGui.TextColored(ColNone, $" -> {r.Gem.TargetSkill}");
                }
                if (reason != null)
                {
                    ImGui.SameLine();
                    ImGui.TextColored(ColErr, " [!] " + reason);
                }
                shown++;
            }
        }

        var rest = missing.Count - shown;
        if (rest > 0) ImGui.TextDisabled($"    +{rest} more");
    }

    // ── Stage hint ────────────────────────────────────────────────────────────

    // Plan behind the (p) tooltip. Deliberately separate from the settings-panel timeline's
    // cache and always built uncoalesced: the tooltip answers "which band am I standing in
    // right now", and a merged band would list gems from levels the character has not
    // reached. Invalidated on the same signals the timeline uses — LoadSelectedBuild hands
    // out a fresh BuildDefinition on every save, so a reference check catches edits.
    private ProgressionPlan  _stagePlan = ProgressionPlan.Empty;
    private BuildDefinition? _stagePlanBuild;
    private int              _stagePlanLevelVersion = -1;
    private bool             _stagePlanValid;

    private ProgressionPlan EnsureStagePlan()
    {
        if (_stagePlanValid
            && ReferenceEquals(_build, _stagePlanBuild)
            && _levels.Version == _stagePlanLevelVersion)
            return _stagePlan;

        _stagePlan             = ProgressionPlanner.Build(_build, _database, _levels, 0);
        _stagePlanBuild        = _build;
        _stagePlanLevelVersion = _levels.Version;
        _stagePlanValid        = true;
        return _stagePlan;
    }

    /// <summary>
    /// The (p) marker: hover for the progression stage covering the character's current level
    /// and which of that stage's gems are not in place yet. Callers position it — this opens
    /// with the text, not a SameLine.
    ///
    /// The plan is built only once the marker is hovered. The overlay redraws every frame and
    /// nothing else on the live path needs a plan, so an unhovered (p) costs nothing.
    ///
    /// ASCII only, like the rest of the overlay — ImGui's default font atlas stops at U+00FF.
    /// </summary>
    private void DrawStageHint(PlayerState player)
    {
        ImGui.TextDisabled(" (p)");
        if (!ImGui.IsItemHovered()) return;

        ImGui.BeginTooltip();
        ImGui.PushTextWrapPos(ImGui.GetFontSize() * 28f);
        DrawStageHintBody(player);
        ImGui.PopTextWrapPos();
        ImGui.EndTooltip();
    }

    private void DrawStageHintBody(PlayerState player)
    {
        var level = player.CharacterLevel;
        if (level <= 0)
        {
            ImGui.TextColored(ColErr, "Character level unavailable.");
            return;
        }

        var plan  = EnsureStagePlan();
        var stage = plan.Stages.FirstOrDefault(s => level >= s.LevelFrom && level <= s.LevelTo);

        if (stage == null)
        {
            ImGui.TextColored(ColNone, "No progression stage covers this level.");
            return;
        }

        ImGui.TextColored(ColGold, stage.LevelLabel);
        ImGui.SameLine();
        ImGui.TextColored(ColNone,
            $"  stage {stage.Index + 1} of {plan.Stages.Count}  -  you are Lv {level}");

        ImGui.TextColored(ColNone,
            stage.MaxSupportTier > 0
                ? $"uncut <= T{stage.MaxSkillTier} skill / T{stage.MaxSupportTier} support  -  {stage.MaxSupports} sockets"
                : $"uncut <= T{stage.MaxSkillTier} skill, no support tier yet  -  {stage.MaxSupports} sockets");

        ImGui.Separator();

        // Same reading order as the Stages tab, so a "(n)" here is the same "(n)" there.
        var rows = new List<StageEntry>();
        foreach (var sk in stage.Skills)
        {
            rows.Add(new StageEntry(sk.StageRank, sk.Priority, sk.Gem, sk.Tier,
                                    sk.Change, sk.ReplacesLabel, sk.ItemOnly));
            rows.AddRange(sk.Supports);
        }
        rows.AddRange(stage.Orphans);

        // ItemOnly gems are dropped rather than listed as missing: they cannot be cut, and
        // ExileCore2 does not report an item-granted skill as equipped, so they would sit in
        // the list forever. IsGemSatisfied is the recommender's own test, so this cannot
        // disagree with what the overlay is offering.
        var tracked  = rows.Where(r => !r.ItemOnly).ToList();
        var missing  = tracked.Where(r => !IsGemSatisfied(player, r.Gem)).ToList();
        var fromItem = rows.Count - tracked.Count;

        if (missing.Count == 0)
        {
            ImGui.TextColored(ColSupport, $"All {tracked.Count} gems for this stage are in place.");
        }
        else
        {
            ImGui.TextColored(ColGold, $"Missing {missing.Count} of {tracked.Count}:");

            const int maxRows = 16;
            var shown = 0;

            foreach (var type in new[] { "skill", "spirit", "support" })
            {
                var group = missing
                    .Where(r => r.Gem.Type.Equals(type, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (group.Count == 0 || shown >= maxRows) continue;

                ImGui.TextColored(TypeColor(type), $"  {type.ToUpperInvariant()}");

                foreach (var r in group)
                {
                    if (shown >= maxRows) break;
                    shown++;                       // counts rows drawn, so "+N more" is exact
                    DrawStageHintRow(player, r);
                }
            }

            if (missing.Count > shown)
                ImGui.TextDisabled($"  +{missing.Count - shown} more");
        }

        if (fromItem > 0)
        {
            ImGui.Separator();
            ImGui.TextDisabled($"{fromItem} more granted by items - not tracked");
        }
    }

    private static void DrawStageHintRow(PlayerState player, StageEntry row)
    {
        ImGui.TextColored(ColNone, $"    ({row.StageRank})");
        ImGui.SameLine(0f, 5f);
        ImGui.TextColored(TypeColor(row.Gem.Type), row.Gem.Label);
        ImGui.SameLine();
        ImGui.TextColored(ColNone, $"  T{row.Tier}");

        if (!GemRules.IsSupport(row.Gem) || string.IsNullOrWhiteSpace(row.Gem.TargetSkill))
            return;

        // A support whose skill is not up yet cannot be socketed at all, which is a different
        // job from "go cut this" — say which skill is holding it back.
        var targetUp = player.EquippedSkillGems.Any(
            e => e.Name.Equals(row.Gem.TargetSkill, StringComparison.OrdinalIgnoreCase));

        ImGui.SameLine();
        if (targetUp) ImGui.TextColored(ColNone, $"  -> {row.Gem.TargetSkill}");
        else          ImGui.TextColored(ColErr,  $"  needs {row.Gem.TargetSkill}");
    }

    // ── Recommendation builder ────────────────────────────────────────────────

    private List<RecommendationSlot> BuildRecommendations(PlayerState player)
    {
        if (_build == null) return [];

        var charLevel = player.CharacterLevel;
        _recCharLevel = charLevel;

        // The support tier table forecasts when an uncut support of each tier turns up; it is
        // not a property of the item. A support sitting in the bag has already outrun the
        // forecast and can be spent now, so it stays in the pool whatever the character level.
        // Skill and spirit uncut gems keep their gate — those tiers carry a real level
        // requirement on the gem they create.
        var uncutPool = ScanInventoryUncutGems()
            .Where(u => IsSupportType(u.Type)
                     || charLevel >= _levels.RequiredLevelForUncut(u.Type, u.Level))
            .ToList();
        _lastUncutPool = uncutPool;   // read by the stage list so it checks the level you can really cut

        // Family suppression: for each family+targetSkill group, only the
        // highest-priority non-owned eligible gem may be recommended.
        var suppressedByFamily = BuildFamilySuppressedSet(player, charLevel, uncutPool);

        // Classify each build gem that still needs work
        var missing  = new List<(GemEntry Gem, EquippedSkillGemInfo? EquippedInfo)>();
        var upgrades = new List<(GemEntry Gem, EquippedSkillGemInfo  EquippedInfo)>();

        foreach (var buildGem in _build.Gems)
        {
            if (buildGem.ItemOnly) continue;  // obtained from items only; cannot be crafted
            if (IsGemSatisfied(player, buildGem)) continue;
            if (!RecommendationEngine.MeetsCharLevelCondition(buildGem, charLevel)) continue;
            if (!MeetsGemLevelRequirement(buildGem, charLevel, player, uncutPool)) continue;
            if (suppressedByFamily.Contains(buildGem.Id)) continue;

            var equippedInfo = player.EquippedSkillGems
                .FirstOrDefault(e => e.Name.Equals(buildGem.Id, StringComparison.OrdinalIgnoreCase));

            if (equippedInfo != null)
                upgrades.Add((buildGem, equippedInfo));
            else
                missing.Add((buildGem, null));
        }

        var slots         = new List<RecommendationSlot>();
        var remainingPool = uncutPool.ToList();

        // Uncut gems a missing gem is waiting on: its attributes are short, but the gem would
        // otherwise be cut. Getting a new gem outranks upgrading one, so an upgrade that would
        // spend a held gem must say so and offer holding it. A lower-priority missing gem that CAN
        // be cut now still takes the uncut gem in Pass 1, which removes it from the pool, so a
        // hold only survives when nothing else new could use it.
        var holds = new List<(GemEntry Gem, UncutGemInfo Uncut, string Reason)>();

        RecommendationSlot UpgradeSlot(GemEntry gem, UncutGemInfo uncut, int currentLevel)
        {
            var hold = holds.FirstOrDefault(h => ReferenceEquals(h.Uncut, uncut));
            return hold.Gem == null
                ? new RecommendationSlot(gem, uncut, true, currentLevel, null)
                : new RecommendationSlot(gem, uncut, true, currentLevel, null,
                                         HoldForGem: hold.Gem.Label, HoldReason: hold.Reason);
        }

        // Working copy of socket state. Allocations inside Pass 1 must see each other:
        // reading FreeSockets straight off the frame snapshot hands the same single free
        // socket to every support targeting that skill.
        var socketState = BuildSocketState(player.EquippedSkillGems);

        // Pass 1: allocate to missing gems
        // Inventory gems are checked first (no uncut cost); fall back to uncut pool.
        // Highest uncut level wins so higher-priority build gems get the best gems.
        //
        // Two sweeps. Filling an EMPTY socket is always better than evicting a support, so a
        // support that can only be placed by replacing another is deferred to the second sweep.
        // Without this, a higher-ranked replacement could spend the one uncut gem a lower-ranked
        // support needed for an empty socket, and that support would silently vanish.
        var deferredEvictions = new HashSet<GemEntry>(ReferenceEqualityComparer.Instance);

        // Skill and spirit gems each need an EMPTY Skill Panel row — a gem cannot be put in a row
        // that is already taken. When none is free, an equipped gem that is not part of the build
        // has to come out first. Item-granted skills (Rend, Firebolt) hold rows too but cannot be
        // removed, so they are never offered. Allocations here must see each other, the same as
        // sockets: two new gems must not be handed the one free row, or the one removable gem.
        var freeRows  = player.EmptySkillRows;   // -1 = unknown, which switches the check off
        // Removable: not item-granted, and either not in the build or retired (maxCharLevel passed).
        // Gems missing from the build entirely go first, retired ones after.
        var removable = player.EquippedSkillGems
            .Where(e => !e.IsItemGranted && IsSkillNoLongerNeeded(e.Name))
            .OrderBy(e => IsInBuild(e.Name) ? 1 : 0)
            .Select(e => e.Name)
            .ToList();

        bool TryReserveRow(out string? skillToRemove, out string? blockReason)
        {
            skillToRemove = null;
            blockReason   = null;

            if (freeRows < 0) return true;
            if (freeRows > 0) { freeRows--; return true; }

            if (removable.Count > 0)
            {
                skillToRemove = removable[0];
                removable.RemoveAt(0);
                return true;
            }

            blockReason = "no empty skill row and nothing removable "
                        + "(every equipped skill is still used by the build or comes from an item)";
            return false;
        }

        for (var sweep = 0; sweep < 2; sweep++)
        foreach (var (buildGem, _) in missing)
        {
            if (sweep == 1 && !deferredEvictions.Contains(buildGem)) continue;

            string? supportToRemove = null;

            if (buildGem.Type.Equals("support", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryGetSupportSlot(buildGem, socketState, out supportToRemove,
                                       out var blocked, out var blockKind))
                {
                    // Keep an actionable block in the list rather than dropping it. Silently
                    // removing a gem you ranked highly makes a lower-priority one look like it
                    // jumped the queue, with nothing on screen explaining why. Blocks that
                    // cannot be acted on are dropped instead — see ShouldReportBlock.
                    if (ShouldReportBlock(buildGem, blockKind, player, remainingPool))
                        slots.Add(new RecommendationSlot(buildGem, null, false, 0, null, null, blocked, blockKind));
                    continue;
                }

                if (sweep == 0 && supportToRemove != null)
                {
                    deferredEvictions.Add(buildGem);
                    continue;
                }
            }

            var isSupport = buildGem.Type.Equals("support", StringComparison.OrdinalIgnoreCase);

            // A retired copy of this very support (maxCharLevel passed) sitting on another skill is
            // reused rather than cut anew: take it out there, socket it here. Same gem, so the
            // colour budget is unchanged and no uncut gem is spent.
            if (isSupport && TryFindRetiredCopy(buildGem, socketState, out var moveFrom))
            {
                socketState[moveFrom].CurrentSupports.RemoveAll(x =>
                    x.Equals(buildGem.Id, StringComparison.OrdinalIgnoreCase));
                ReserveSocket(socketState, buildGem, supportToRemove);
                slots.Add(new RecommendationSlot(buildGem, null, false, 0, supportToRemove,
                                                 MoveFromSkill: moveFrom));
                continue;
            }

            // A support is limited by colour: one per 5 points of its attribute, across all skills.
            if (isSupport)
            {
                var colourBlock = SupportColourBlock(buildGem, supportToRemove, socketState, player);
                if (colourBlock != null)
                {
                    if (HasObtainableSource(buildGem, player, remainingPool))
                        AddAttributeBlock(slots, buildGem, false, 0, colourBlock);
                    continue;
                }
            }

            // Prefer equipping an existing inventory gem over creating from an uncut
            var invGem = player.InventoryGems
                .Where(g => g.Name.Equals(buildGem.Id, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(g => g.Level)
                .FirstOrDefault();

            if (invGem != null)
            {
                var invShort = isSupport ? null : AttributeShortfall(buildGem, invGem.Level, player);
                if (invShort != null)
                {
                    AddAttributeBlock(slots, buildGem, false, 0, invShort);
                    continue;
                }

                string? invSkillToRemove = null;
                if (!isSupport && !TryReserveRow(out invSkillToRemove, out var invRowBlock))
                {
                    if (ShouldReportBlock(buildGem, BlockKind.NoFreeRow, player, remainingPool))
                        slots.Add(new RecommendationSlot(buildGem, null, false, 0, null, null,
                                                         invRowBlock, BlockKind.NoFreeRow));
                    continue;
                }

                ReserveSocket(socketState, buildGem, supportToRemove);
                slots.Add(new RecommendationSlot(buildGem, null, false, 0,
                                                 isSupport ? supportToRemove : invSkillToRemove, invGem));
                continue;
            }

            // No inventory gem — try to create from an uncut gem.
            // Supports: use the lowest sufficient uncut gem (preserve high-tier gems for skill/spirit).
            // Skill/spirit: use the highest available (higher-priority gems earn the best uncut),
            // but only one whose level your attributes can carry.
            var candidates = remainingPool
                .Where(u => u.Type.Equals(buildGem.Type, StringComparison.OrdinalIgnoreCase))
                .Where(u => u.Level >= (buildGem.RequiredGemLevel ?? 1))
                .ToList();

            UncutGemInfo? uncut;
            if (isSupport)
            {
                uncut = candidates.OrderBy(u => u.Level).FirstOrDefault();
            }
            else
            {
                var (pick, why) = PickByAttributes(buildGem, candidates, player);
                if (pick == null)
                {
                    if (why != null)
                    {
                        AddAttributeBlock(slots, buildGem, false, 0, why);

                        // Each blocked gem claims the lowest-level uncut gem not already claimed by a
                        // higher-priority blocked gem, so two blocked gems and two uncut gems hold one
                        // each. With fewer uncut gems than blocked gems the extras claim nothing.
                        var heldGem = candidates
                            .Where(c => !holds.Any(h => ReferenceEquals(h.Uncut, c)))
                            .OrderBy(c => c.Level)
                            .FirstOrDefault();
                        if (heldGem != null)
                            holds.Add((buildGem, heldGem,
                                       AttributeShortfall(buildGem, heldGem.Level, player) ?? why));
                    }
                    continue;
                }
                uncut = pick;
            }

            if (uncut == null) continue;

            string? skillToRemove = null;
            if (!isSupport && !TryReserveRow(out skillToRemove, out var rowBlock))
            {
                // Blocked before the uncut gem is spent, so it stays in the pool for the next gem.
                if (ShouldReportBlock(buildGem, BlockKind.NoFreeRow, player, remainingPool))
                    slots.Add(new RecommendationSlot(buildGem, null, false, 0, null, null,
                                                     rowBlock, BlockKind.NoFreeRow));
                continue;
            }

            ReserveSocket(socketState, buildGem, supportToRemove);
            remainingPool.Remove(uncut);
            slots.Add(new RecommendationSlot(buildGem, uncut, false, 0,
                                             isSupport ? supportToRemove : skillToRemove));
        }

        // Pass 2: allocate remaining uncut gems to upgrades (use highest available,
        // but never past maxGemLevel — overshooting the cap defeats the point of setting it)
        foreach (var (buildGem, equippedInfo) in upgrades)
        {
            var cap = buildGem.MaxGemLevel ?? int.MaxValue;

            // Check for a better version of this gem already in inventory
            var invGem = player.InventoryGems
                .Where(g => g.Name.Equals(buildGem.Id, StringComparison.OrdinalIgnoreCase))
                .Where(g => g.Level > equippedInfo.Level && g.Level <= cap)
                .OrderByDescending(g => g.Level)
                .FirstOrDefault();

            if (invGem != null)
            {
                var invShort = AttributeShortfall(buildGem, invGem.Level, player);
                if (invShort != null)
                {
                    AddAttributeBlock(slots, buildGem, true, equippedInfo.Level, invShort);
                    continue;
                }

                slots.Add(new RecommendationSlot(buildGem, null, true, equippedInfo.Level, null, invGem));
                continue;
            }

            var upgradeCandidates = remainingPool
                .Where(u => u.Type.Equals(buildGem.Type, StringComparison.OrdinalIgnoreCase))
                .Where(u => u.Level > equippedInfo.Level && u.Level <= cap)
                .ToList();

            var (uncut, upgradeWhy) = PickByAttributes(buildGem, upgradeCandidates, player);
            if (uncut == null)
            {
                if (upgradeWhy != null)
                    AddAttributeBlock(slots, buildGem, true, equippedInfo.Level, upgradeWhy);
                continue;
            }

            remainingPool.Remove(uncut);
            slots.Add(UpgradeSlot(buildGem, uncut, equippedInfo.Level));
        }

        // Pass 3: offer upgrades for already-completed gems using leftover uncut gems.
        // maxGemLevel is a hard cap, not merely a "done" threshold: a gem that has reached
        // it is finished and gets no further offers, and no upgrade may push a gem past it.
        // Gems with no cap are unaffected and still soak up leftover uncut gems.
        foreach (var buildGem in _build.Gems)
        {
            if (buildGem.ItemOnly) continue;
            if (buildGem.Type.Equals("support", StringComparison.OrdinalIgnoreCase)) continue;
            if (!RecommendationEngine.HasGem(player, buildGem.Id)) continue; // not yet completed
            if (!RecommendationEngine.MeetsCharLevelCondition(buildGem, charLevel)) continue;
            if (slots.Any(s => s.BuildGem.Id.Equals(buildGem.Id, StringComparison.OrdinalIgnoreCase)))
                continue; // already has a slot from Pass 1 or 2

            var equippedInfo = player.EquippedSkillGems
                .FirstOrDefault(e => e.Name.Equals(buildGem.Id, StringComparison.OrdinalIgnoreCase));

            if (equippedInfo == null) continue;

            // Already at (or past) the requested level — this gem is finished.
            var cap = buildGem.MaxGemLevel ?? int.MaxValue;
            if (equippedInfo.Level >= cap) continue;

            // Check for a better inventory copy first
            var invGem = player.InventoryGems
                .Where(g => g.Name.Equals(buildGem.Id, StringComparison.OrdinalIgnoreCase))
                .Where(g => g.Level > equippedInfo.Level && g.Level <= cap)
                .OrderByDescending(g => g.Level)
                .FirstOrDefault();

            // Leftover upgrades are opportunistic, so one your attributes cannot carry is simply
            // not offered. Showing it as blocked would raise a fault for every finished gem
            // whenever a spare uncut gem is lying around.
            if (invGem != null)
            {
                if (AttributeShortfall(buildGem, invGem.Level, player) != null) continue;

                slots.Add(new RecommendationSlot(buildGem, null, true, equippedInfo.Level, null, invGem));
                continue;
            }

            var leftoverCandidates = remainingPool
                .Where(u => u.Type.Equals(buildGem.Type, StringComparison.OrdinalIgnoreCase))
                .Where(u => u.Level > equippedInfo.Level && u.Level <= cap)
                .ToList();

            var (uncut, _) = PickByAttributes(buildGem, leftoverCandidates, player);
            if (uncut == null) continue;

            remainingPool.Remove(uncut);
            slots.Add(UpgradeSlot(buildGem, uncut, equippedInfo.Level));
        }

        // Build order IS priority (README: "The order of entries inside the gems array
        // defines priority"). The only things allowed above it are actions that cost no
        // uncut gem — equipping a copy already in your bag competes for no resource, so
        // burying it behind 30 gems you cannot afford yet helps nobody.
        //
        // Three bands, in order: gems you do not have, gems you are improving, then things you
        // cannot act on at all. Build rank only breaks ties inside a band.
        //
        //   NEW GEM          Cat 0 = equip from inventory, socket already free
        //                    Cat 1 = equip from inventory, needs a socket cleared
        //                    Cat 2 = prioritizeOverEmptySockets — per-gem "pin above the rest"
        //                    Cat 3 = everything else, e.g. create from an uncut gem
        //
        //   UPGRADE          Cat 4..7 = the same four, for a gem already equipped
        //
        //   NOT ACTIONABLE   Cat 8 = blocked — a problem you may be able to fix
        //                    Cat 9 = waiting for a socket — correct and queued, nothing to do
        //
        // A missing gem is a capability you do not have yet; an upgrade is one you already have,
        // only smaller. So every new gem outranks every upgrade, and prioritizeOverEmptySockets
        // pins within a band rather than across it — it cannot lift an upgrade over a gem you
        // are still missing.
        //
        // Likewise a high-priority gem you can do nothing about is not the next thing to do, so
        // it must not sit above one you can: that is what put two "waiting for socket" notes
        // ahead of a free socket to fill. Among those, a fixable problem beats a passive wait.
        //
        // Note this deliberately does not promote "socket is free" over "needs a support
        // removed"; that reordering is what made a gem at index 16 outrank one at index 11.
        slots.Sort((a, b) =>
        {
            var catDiff = SlotCategory(a) - SlotCategory(b);
            if (catDiff != 0) return catDiff;
            return _build.Gems.IndexOf(a.BuildGem) - _build.Gems.IndexOf(b.BuildGem);
        });

        return slots;
    }

    /// <summary>
    /// Sort band for a recommendation — see the category table in BuildRecommendations.
    /// Lower sorts first; build order breaks ties within a band.
    /// </summary>
    private static int SlotCategory(RecommendationSlot s)
    {
        if (s.BlockedReason != null)
            return s.Block == BlockKind.Outranked ? 9 : 8;

        // Missing gems occupy 0..3, upgrades the same four one band down.
        var band = s.IsUpgrade ? 4 : 0;

        if (s.InventoryGem != null || s.MoveFromSkill != null)
            return band + (s.SupportToRemove == null ? 0 : 1);
        if (s.BuildGem.PrioritizeOverEmptySockets) return band + 2;
        return band + 3;
    }

    /// <summary>
    /// What to do about this slot, for compact mode. Names the item you reach for, so the verb is
    /// the first thing you act on: USE spends an uncut gem, EQUIP takes a created copy already in
    /// the bag, UPG levels up something equipped. WAIT and BLOCK are not actions.
    ///
    /// UPG deliberately wins over EQUIP for an upgrade sourced from inventory — there the level
    /// delta is the content, not where the gem came from.
    ///
    /// There is no SWAP: a removal is shown by naming the gem being dropped, which says more and
    /// keeps the verb about the source. Draws the same distinction as <see cref="SlotCategory"/>'s
    /// bands, so the two must be changed together.
    /// </summary>
    private static string SlotVerb(RecommendationSlot s)
    {
        if (s.BlockedReason != null)
            return s.Block == BlockKind.Outranked ? "WAIT " : "BLOCK";

        if (s.IsUpgrade)             return "UPG  ";
        if (s.InventoryGem != null)  return "EQUIP";
        if (s.MoveFromSkill != null) return "MOVE ";
        return "USE  ";
    }

    // Support gems with a targetSkill are only "satisfied" when that specific support is
    // actually slotted into the correct skill — not merely owned by name anywhere.
    private static bool IsGemSatisfied(PlayerState player, GemEntry buildGem)
    {
        if (buildGem.Type.Equals("support", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(buildGem.TargetSkill))
        {
            // The same skill can sit in several rows; the support counts on any copy of it.
            return player.EquippedSkillGems
                .Where(e => e.Name.Equals(buildGem.TargetSkill, StringComparison.OrdinalIgnoreCase))
                .Any(e => e.CurrentSupports
                    .Any(s => s.Equals(buildGem.Id, StringComparison.OrdinalIgnoreCase)));
        }
        return RecommendationEngine.HasGem(player, buildGem.Id);
    }

    // Returns IDs suppressed because a higher-tier family member is still achievable.
    // Families are auto-detected: gems sharing the same base name (with trailing Roman
    // numeral stripped) and the same targetSkill belong to the same family.
    private HashSet<string> BuildFamilySuppressedSet(PlayerState player, int charLevel, List<UncutGemInfo> uncutPool)
    {
        var suppressed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_build == null) return suppressed;

        var familyGroups = _build.Gems
            .GroupBy(g => (
                Base:   GemRules.GetFamilyBaseName(g.Id).ToLowerInvariant(),
                Target: g.TargetSkill?.ToLowerInvariant() ?? ""))
            .Where(g => g.Count() > 1); // single-member groups are not families

        foreach (var group in familyGroups)
        {
            // Sort by RequiredGemLevel descending so the highest tier is checked first
            var byTierDesc = group
                .OrderByDescending(g => g.RequiredGemLevel ?? 1)
                .ToList();

            // Walk from highest to lowest tier.
            // A gem wins if it is already satisfied (equipped at the correct target), OR if it
            // meets the char-level condition AND is currently achievable (present in inventory or
            // craftable from the available uncut pool).  A gem that is out of reach right now
            // (e.g. needs a tier-2 uncut gem but only tier-1 is available) must NOT win over a
            // lower-tier gem that can actually be crafted today.
            GemEntry? winner = null;
            foreach (var gem in byTierDesc)
            {
                if (IsGemSatisfied(player, gem))
                {
                    winner = gem;
                    break;
                }

                if (!RecommendationEngine.MeetsCharLevelCondition(gem, charLevel)) continue;
                if (!MeetsGemLevelRequirement(gem, charLevel, player, uncutPool)) continue;

                if (HasObtainableSource(gem, player, uncutPool))
                {
                    winner = gem;
                    break;
                }
            }

            if (winner == null) continue;

            // Suppress every non-satisfied sibling below the winner
            var winnerIdx = byTierDesc.IndexOf(winner);
            for (var i = winnerIdx + 1; i < byTierDesc.Count; i++)
            {
                if (!IsGemSatisfied(player, byTierDesc[i]))
                    suppressed.Add(byTierDesc[i].Id);
            }
        }

        return suppressed;
    }

    // ── Support socket helpers ────────────────────────────────────────────────

    /// <summary>
    /// Working copy of the Skill Panel, one entry per row. The same skill gem can be equipped in
    /// several rows (two Mace Strikes is legal), so the key is the name plus a counter for each
    /// repeat: "Mace Strike", "Mace Strike (2)". <see cref="EquippedSkillGemInfo.Name"/> keeps
    /// the plain name; look skills up by it through <see cref="TryResolveTargetSkill"/>.
    /// </summary>
    private static Dictionary<string, EquippedSkillGemInfo> BuildSocketState(
        IEnumerable<EquippedSkillGemInfo> equipped)
    {
        var state = new Dictionary<string, EquippedSkillGemInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in equipped)
        {
            var key = e.Name;
            for (var n = 2; state.ContainsKey(key); n++)
                key = $"{e.Name} ({n})";

            state[key] = new EquippedSkillGemInfo
            {
                Name            = e.Name,
                Level           = e.Level,
                MaxSockets      = e.MaxSockets,
                CurrentSupports = [.. e.CurrentSupports],
                IsItemGranted   = e.IsItemGranted,
            };
        }
        return state;
    }

    /// <summary>
    /// Picks which equipped copy of <paramref name="skillName"/> a support goes into. With one
    /// copy that is the only choice. With several, the copy the player is building wins: the one
    /// holding the most of this skill's build supports, then the most free sockets, then the
    /// highest level, then panel order. The pick is stable within a pass, because reserving a
    /// build support on the chosen copy only strengthens its lead.
    /// </summary>
    private bool TryResolveTargetSkill(
        Dictionary<string, EquippedSkillGemInfo> socketState,
        string skillName,
        out string key,
        out EquippedSkillGemInfo info)
    {
        key  = "";
        info = null!;

        var buildSupports = _build?.Gems
            .Where(g => GemRules.IsSupport(g)
                     && (g.TargetSkill?.Equals(skillName, StringComparison.OrdinalIgnoreCase) ?? false))
            .Select(g => g.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase)
            ?? [];

        var best = socketState
            .Where(kv => kv.Value.Name.Equals(skillName, StringComparison.OrdinalIgnoreCase))
            .Select((kv, order) => (kv, order))
            .OrderByDescending(x => x.kv.Value.CurrentSupports.Count(buildSupports.Contains))
            .ThenByDescending(x => x.kv.Value.FreeSockets)
            .ThenByDescending(x => x.kv.Value.Level)
            .ThenBy(x => x.order)
            .Select(x => x.kv)
            .FirstOrDefault();

        if (best.Value == null) return false;

        key  = best.Key;
        info = best.Value;
        return true;
    }

    /// <summary>
    /// Decides whether <paramref name="supportGem"/> can be socketed, reading and honouring
    /// <paramref name="socketState"/> — the running copy Pass 1 mutates as it allocates.
    /// On failure <paramref name="blockedReason"/> explains why, so the gem can be shown as
    /// blocked instead of silently vanishing from the list.
    /// </summary>
    private bool TryGetSupportSlot(
        GemEntry supportGem,
        Dictionary<string, EquippedSkillGemInfo> socketState,
        out string? supportToRemove,
        out string? blockedReason,
        out BlockKind blockKind)
    {
        supportToRemove = null;
        blockedReason   = null;
        blockKind       = default;

        if (string.IsNullOrWhiteSpace(supportGem.TargetSkill))
        {
            blockedReason = "no targetSkill set";
            blockKind     = BlockKind.NoTargetSkill;
            return false;
        }

        if (!TryResolveTargetSkill(socketState, supportGem.TargetSkill, out _, out var targetSkill))
        {
            blockedReason = $"'{supportGem.TargetSkill}' is not equipped";
            blockKind     = BlockKind.TargetNotEquipped;
            return false;
        }

        if (targetSkill.FreeSockets > 0) return true;

        // All sockets used — look for something removable, cheapest sacrifice first:
        // 1. A support not in the build plan at all
        supportToRemove = FindNonBuildSupportToRemove(targetSkill);
        if (supportToRemove != null) return true;

        // 2. A lower-priority family member being superseded by this gem
        supportToRemove = FindFamilyMemberToReplace(supportGem, targetSkill);
        if (supportToRemove != null) return true;

        // 3. Any lower-priority build support on this skill. Build order is priority, so a
        //    support that outranks one already socketed is entitled to take its place.
        supportToRemove = FindLowerPrioritySupportToReplace(supportGem, targetSkill);
        if (supportToRemove != null) return true;

        // Nothing may be evicted. If that is because every socketed support outranks this one,
        // the plan is simply ahead of the socket count — a wait, not a fault.
        if (IsOutrankedByAllSocketed(supportGem, targetSkill))
        {
            // ASCII only: ImGui's default font atlas stops at U+00FF, so an em-dash here draws
            // as a blank box in game.
            blockedReason = $"needs socket {targetSkill.CurrentSupports.Count + 1} on "
                          + $"'{targetSkill.Name}' - held by {string.Join(", ", targetSkill.CurrentSupports)}";
            blockKind     = BlockKind.Outranked;
            return false;
        }

        blockedReason = $"'{targetSkill.Name}' has no free socket and nothing removable";
        blockKind     = BlockKind.NoFreeSocket;
        return false;
    }

    /// <summary>
    /// Decides whether a block is worth putting on screen. A block only means something if the
    /// player can act on it now, so two cases are filtered out as noise:
    ///
    ///   * No gem to slot anyway. Pass 1 skips an unobtainable support silently when it is not
    ///     blocked, so warning about the socket for one that cannot even be created yet raises
    ///     a problem the player would never otherwise have heard about, and cannot fix.
    ///   * The target skill is itself still a pending build gem. That block resolves itself the
    ///     moment the skill is acquired, and the skill already has its own entry saying to get
    ///     it. (A target skill absent from the build entirely is still reported — that one is a
    ///     genuine build-data problem.)
    ///
    /// <see cref="BlockKind.Outranked"/> is not filtered here: it is a normal wait rather than a
    /// problem, and the gem stays listed so you can see it is queued. The overlay words it
    /// differently — see the draw code.
    /// </summary>
    private bool ShouldReportBlock(
        GemEntry supportGem,
        BlockKind kind,
        PlayerState player,
        IEnumerable<UncutGemInfo> availablePool)
    {
        if (!Settings.ShowBlockedGems.Value) return false;
        if (!HasObtainableSource(supportGem, player, availablePool)) return false;

        if (kind == BlockKind.TargetNotEquipped && IsInBuild(supportGem.TargetSkill))
            return false;

        return true;
    }

    /// <summary>
    /// True if the gem could be created right now — a copy already sits in inventory, or the
    /// available uncut pool holds one of the right type at a high enough level.
    /// </summary>
    private static bool HasObtainableSource(
        GemEntry gem,
        PlayerState player,
        IEnumerable<UncutGemInfo> availablePool)
    {
        var inInventory = player.InventoryGems
            .Any(inv => inv.Name.Equals(gem.Id, StringComparison.OrdinalIgnoreCase));

        var craftable = availablePool
            .Any(u => u.Type.Equals(gem.Type, StringComparison.OrdinalIgnoreCase)
                   && u.Level >= (gem.RequiredGemLevel ?? 1));

        return inInventory || craftable;
    }

    /// <summary>True if the build plan contains a gem with this id.</summary>
    private bool IsInBuild(string? gemId) =>
        !string.IsNullOrWhiteSpace(gemId) &&
        (_build?.Gems.Any(g => g.Id.Equals(gemId, StringComparison.OrdinalIgnoreCase)) ?? false);

    /// <summary>
    /// Books the socket this recommendation will occupy, so later gems in the same pass see
    /// it as taken. Without this every support aimed at one skill is handed the same slot.
    /// </summary>
    private void ReserveSocket(
        Dictionary<string, EquippedSkillGemInfo> socketState,
        GemEntry supportGem,
        string? supportToRemove)
    {
        if (!GemRules.IsSupport(supportGem) || string.IsNullOrWhiteSpace(supportGem.TargetSkill))
            return;
        if (!TryResolveTargetSkill(socketState, supportGem.TargetSkill, out _, out var info)) return;

        if (supportToRemove != null)
            info.CurrentSupports.RemoveAll(x =>
                x.Equals(supportToRemove, StringComparison.OrdinalIgnoreCase));

        info.CurrentSupports.Add(supportGem.Id);
    }

    // Character level of the recommendation pass in progress; lets the removal helpers tell a
    // retired support (maxCharLevel passed) from a live one without threading a parameter.
    private int _recCharLevel;

    /// <summary>
    /// True when <paramref name="supportId"/> is socketed in <paramref name="skillName"/> only by
    /// build entries whose maxCharLevel is already behind the character. Such a gem has served its
    /// purpose and is the cheapest thing to take out. An entry with no maxCharLevel never retires.
    /// </summary>
    private bool IsRetiredSupport(string supportId, string skillName)
    {
        if (_build == null) return false;

        var entries = _build.Gems
            .Where(g => GemRules.IsSupport(g)
                     && g.Id.Equals(supportId, StringComparison.OrdinalIgnoreCase)
                     && (g.TargetSkill?.Equals(skillName, StringComparison.OrdinalIgnoreCase) ?? false))
            .ToList();

        return entries.Count > 0
            && entries.All(g => g.MaxCharLevel != null && _recCharLevel > g.MaxCharLevel);
    }

    /// <summary>
    /// True when the equipped skill or spirit gem is not needed by the build any more: it is
    /// either absent from the build, or every build entry for it has a maxCharLevel the character
    /// has already passed. Entries that are not active yet (minCharLevel ahead) still count as
    /// needed, so a gem equipped early is never offered for removal.
    /// </summary>
    private bool IsSkillNoLongerNeeded(string skillName)
    {
        if (_build == null) return false;

        var entries = _build.Gems
            .Where(g => !GemRules.IsSupport(g)
                     && g.Id.Equals(skillName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        return entries.All(g => g.MaxCharLevel != null && _recCharLevel > g.MaxCharLevel);
    }

    /// <summary>
    /// Looks for a retired copy of <paramref name="wanted"/> socketed on some other skill, so it
    /// can be moved instead of a new gem being cut.
    /// </summary>
    private bool TryFindRetiredCopy(
        GemEntry wanted,
        Dictionary<string, EquippedSkillGemInfo> socketState,
        out string fromSkill)
    {
        fromSkill = "";
        foreach (var (key, info) in socketState)
        {
            if (info.Name.Equals(wanted.TargetSkill, StringComparison.OrdinalIgnoreCase)) continue;
            if (!info.CurrentSupports.Any(s => s.Equals(wanted.Id, StringComparison.OrdinalIgnoreCase)))
                continue;
            if (!IsRetiredSupport(wanted.Id, info.Name)) continue;

            fromSkill = key;
            return true;
        }
        return false;
    }

    private string? FindNonBuildSupportToRemove(EquippedSkillGemInfo skillInfo)
    {
        if (_build == null) return null;

        var buildSupports = _build.Gems
            .Where(g => g.Type.Equals("support", StringComparison.OrdinalIgnoreCase)
                     && (g.TargetSkill?.Equals(skillInfo.Name, StringComparison.OrdinalIgnoreCase) ?? false))
            .Select(g => g.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Retired supports go first, then anything the build never mentions for this skill.
        return skillInfo.CurrentSupports.FirstOrDefault(s => IsRetiredSupport(s, skillInfo.Name))
            ?? skillInfo.CurrentSupports.FirstOrDefault(s => !buildSupports.Contains(s));
    }

    // Finds a lower-tier family member currently socketed into skillInfo that should
    // be removed to make room for supportGem (which is a higher tier of the same family).
    private string? FindFamilyMemberToReplace(GemEntry supportGem, EquippedSkillGemInfo skillInfo)
    {
        if (_build == null) return null;

        var myBase = GemRules.GetFamilyBaseName(supportGem.Id);
        var myTier = supportGem.RequiredGemLevel ?? 1;

        var lowerTierIds = _build.Gems
            .Where(g => GemRules.GetFamilyBaseName(g.Id).Equals(myBase, StringComparison.OrdinalIgnoreCase)
                     && (g.TargetSkill?.Equals(skillInfo.Name, StringComparison.OrdinalIgnoreCase) ?? false)
                     && (g.RequiredGemLevel ?? 1) < myTier)
            .Select(g => g.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return skillInfo.CurrentSupports.FirstOrDefault(lowerTierIds.Contains);
    }

    /// <summary>
    /// Finds the socketed build support that <paramref name="supportGem"/> should displace: the
    /// lowest-priority one it outranks, or null if it outranks none of them.
    ///
    /// Build order is priority (README), so a support listed above one already in a socket is
    /// entitled to that socket. The *lowest* ranked occupant is chosen rather than the first
    /// match, so the gem you lose is always the one you cared about least.
    ///
    /// This cannot oscillate: only a strictly lower-ranked gem is ever removed, so the gem that
    /// was displaced can never turn round and displace the gem that took its socket.
    /// </summary>
    private string? FindLowerPrioritySupportToReplace(GemEntry supportGem, EquippedSkillGemInfo skillInfo)
    {
        if (_build == null) return null;

        var myRank = _build.Gems.IndexOf(supportGem);
        if (myRank < 0) return null;

        string? worst     = null;
        var     worstRank = myRank;

        foreach (var socketed in skillInfo.CurrentSupports)
        {
            var rank = SocketedBuildRank(socketed, skillInfo.Name);
            if (rank > worstRank)
            {
                worstRank = rank;
                worst     = socketed;
            }
        }

        return worst;
    }

    /// <summary>
    /// True when every socketed support is a build support for this skill that ranks above
    /// <paramref name="supportGem"/> — i.e. the sockets are correctly occupied and this gem is
    /// simply next in the queue. An occupant that cannot be resolved to a build entry does not
    /// count, since that is a state <see cref="FindNonBuildSupportToRemove"/> should have handled.
    /// </summary>
    private bool IsOutrankedByAllSocketed(GemEntry supportGem, EquippedSkillGemInfo skillInfo)
    {
        if (_build == null || skillInfo.CurrentSupports.Count == 0) return false;

        var myRank = _build.Gems.IndexOf(supportGem);
        if (myRank < 0) return false;

        foreach (var socketed in skillInfo.CurrentSupports)
        {
            var rank = SocketedBuildRank(socketed, skillInfo.Name);
            if (rank < 0 || rank > myRank) return false;
        }

        return true;
    }

    /// <summary>
    /// Build-order rank of a socketed support id, matched on id *and* target skill the same way
    /// <see cref="FindNonBuildSupportToRemove"/> matches. -1 when it is not a build support here.
    /// </summary>
    private int SocketedBuildRank(string socketedId, string skillName)
    {
        if (_build == null) return -1;

        var entry = _build.Gems.FirstOrDefault(g =>
            GemRules.IsSupport(g) &&
            g.Id.Equals(socketedId, StringComparison.OrdinalIgnoreCase) &&
            (g.TargetSkill?.Equals(skillName, StringComparison.OrdinalIgnoreCase) ?? false));

        return entry == null ? -1 : _build.Gems.IndexOf(entry);
    }

    // ── Inventory scan ────────────────────────────────────────────────────────

    private List<UncutGemInfo> ScanInventoryUncutGems()
    {
        if (Settings.DebugGemMode.Value)
        {
            return [new UncutGemInfo
            {
                Type  = Settings.DebugUncutGemType.Value ?? "skill",
                Level = Settings.DebugUncutGemLevel.Value,
            }];
        }
        return ScanInventoryUncutGemsFromGame();
    }

    private List<UncutGemInfo> ScanInventoryUncutGemsFromGame()
    {
        var result = new List<UncutGemInfo>();
        try
        {
            var panel = GameController?.IngameState?.IngameUi
                ?.InventoryPanel[ExileCore2.Shared.Enums.InventoryIndex.PlayerInventory];
            if (panel == null) return result;

            if (panel.IsVisible)
            {
                // UI is open — use VisibleInventoryItems (full entity access)
                foreach (var item in panel.VisibleInventoryItems ?? [])
                {
                    var baseType = item?.Entity?.GetComponent<Base>()?.Info?.BaseItemTypeDat?.BaseName;
                    if (baseType == null) continue;

                    var match = UncutGemRegex.Match(baseType);
                    if (!match.Success) continue;

                    result.Add(new UncutGemInfo
                    {
                        Type  = match.Groups[1].Value.ToLowerInvariant(),
                        Level = int.Parse(match.Groups[2].Value),
                    });
                }
            }
            else
            {
                // UI is closed — fall back to server inventory
                foreach (var item in panel.ServerInventory?.Items ?? [])
                {
                    var baseType = item?.GetComponent<Base>()?.Info?.BaseItemTypeDat?.BaseName;
                    if (baseType == null) continue;

                    var match = UncutGemRegex.Match(baseType);
                    if (!match.Success) continue;

                    result.Add(new UncutGemInfo
                    {
                        Type  = match.Groups[1].Value.ToLowerInvariant(),
                        Level = int.Parse(match.Groups[2].Value),
                    });
                }
            }
        }
        catch (Exception ex)
        {
            LogError($"[GemRecommender] ScanInventoryUncutGems: {ex.Message}");
        }
        return result;
    }

    // Scans inventory for already-created skill gems (path contains Metadata/Items/Gem).
    private List<InventoryGemInfo> ScanInventoryCreatedGems()
    {
        var result = new List<InventoryGemInfo>();
        try
        {
            var panel = GameController?.IngameState?.IngameUi
                ?.InventoryPanel[ExileCore2.Shared.Enums.InventoryIndex.PlayerInventory];
            if (panel == null) return result;

            if (panel.IsVisible)
            {
                // UI is open — use VisibleInventoryItems (full entity + component access)
                foreach (var item in panel.VisibleInventoryItems ?? [])
                {
                    var path = item?.Item?.Path;
                    if (path == null) continue;
                    if (!path.Contains("Metadata/Items/Gem", StringComparison.OrdinalIgnoreCase)) continue;

                    var baseType = item?.Entity?.GetComponent<Base>()?.Info?.BaseItemTypeDat?.BaseName;
                    if (baseType != null && UncutGemRegex.IsMatch(baseType)) continue;

                    var name    = item?.Entity?.GetComponent<Base>()?.Name ?? baseType;
                    var level   = item?.Entity?.GetComponent<SkillGem>()?.Level ?? 0;
                    var sockets = item?.Entity?.GetComponent<Sockets>()?.NumberOfSockets ?? 0;
                    if (string.IsNullOrWhiteSpace(name)) continue;

                    result.Add(new InventoryGemInfo { Name = name, Level = level, Sockets = sockets });
                }
            }
            else
            {
                // UI is closed — fall back to server inventory
                foreach (var item in panel.ServerInventory?.Items ?? [])
                {
                    var path = item?.Path;
                    if (path == null) continue;
                    if (!path.Contains("Metadata/Items/Gem", StringComparison.OrdinalIgnoreCase)) continue;

                    var baseType = item?.GetComponent<Base>()?.Info?.BaseItemTypeDat?.BaseName;
                    if (baseType == null) continue;
                    if (UncutGemRegex.IsMatch(baseType)) continue;

                    var name    = item?.GetComponent<Base>()?.Name ?? baseType;
                    var level   = item?.GetComponent<SkillGem>()?.Level ?? 0;
                    var sockets = item?.GetComponent<Sockets>()?.NumberOfSockets ?? 0;
                    if (string.IsNullOrWhiteSpace(name)) continue;

                    result.Add(new InventoryGemInfo { Name = name, Level = level, Sockets = sockets });
                }
            }
        }
        catch (Exception ex)
        {
            LogError($"[GemRecommender] ScanInventoryCreatedGems: {ex.Message}");
        }
        return result;
    }

    // ── Inventory highlight ───────────────────────────────────────────────────

    private void DrawInventoryHighlights()
    {
        var panel = GameController?.IngameState?.IngameUi
            ?.InventoryPanel[ExileCore2.Shared.Enums.InventoryIndex.PlayerInventory];
        if (panel?.IsVisible != true) return;

        if (_recommendations.Count == 0) return;

        var current = _recommendations[_recommendationIndex];

        // Nothing to highlight if neither an uncut gem nor an inventory gem is involved.
        if (current.UncutToUse == null && current.InventoryGem == null) return;

        try
        {
            var inventory = panel.VisibleInventoryItems;

            if (inventory == null) return;

            foreach (var item in inventory)
            {
                if (item == null) continue;

                var path = item.Item?.Path;
                if (path == null) continue;

                bool matches;

                if (current.UncutToUse != null)
                {
                    // Match uncut gems by type+level via the regex.
                    var baseType = item?.Entity?.GetComponent<Base>()?.Info?.BaseItemTypeDat?.BaseName;
                    if (baseType == null) continue;

                    var match = UncutGemRegex.Match(baseType);
                    if (!match.Success) continue;

                    var type  = match.Groups[1].Value.ToLowerInvariant();
                    var level = int.Parse(match.Groups[2].Value);
                    matches = type.Equals(current.UncutToUse.Type, StringComparison.OrdinalIgnoreCase)
                           && level == current.UncutToUse.Level;
                }
                else
                {
                    // Match created gems by name+level via entity components.
                    if (!path.Contains("Metadata/Items/Gem", StringComparison.OrdinalIgnoreCase)) continue;

                    var baseType = item?.Entity?.GetComponent<Base>()?.Info?.BaseItemTypeDat?.BaseName;
                    if (baseType != null && UncutGemRegex.IsMatch(baseType)) continue;

                    var name  = item?.Entity?.GetComponent<Base>()?.Name;
                    var level = item?.Entity?.GetComponent<SkillGem>()?.Level ?? 0;
                    matches = name != null
                           && name.Equals(current.InventoryGem!.Name, StringComparison.OrdinalIgnoreCase)
                           && level == current.InventoryGem.Level;
                }

                if (!matches) continue;

                var drawRect = item.GetClientRect();
                drawRect.Top    += 3;
                drawRect.Bottom -= 3;
                drawRect.Left   += 3;
                drawRect.Right  -= 3;
                Graphics.DrawFrame(drawRect, Settings.ColorBorder.Value, Settings.BorderThickness.Value);
                break; // one item highlighted per step
            }
        }
        catch (Exception ex)
        {
            LogError($"[GemRecommender] DrawInventoryHighlights: {ex.Message}");
        }
    }

    // ── Skill Panel removal highlight ─────────────────────────────────────────

    /// <summary>
    /// When the current recommendation is a skill or spirit gem that needs a row freed first,
    /// frames the Skill Panel row holding the gem to take out. Rows are matched by the gem
    /// entity's name, the same way ReadEquippedSkillGems reads them: empty rows (invalid entity)
    /// keep a stale name label and item-granted rows (no gem element) cannot be removed, so
    /// both are skipped.
    /// </summary>
    private void DrawSkillPanelRemovalHighlight()
    {
        if (_recommendations.Count == 0) return;

        var current = _recommendations[_recommendationIndex];
        if (GemRules.IsSupport(current.BuildGem)) return;

        var toRemove = current.SupportToRemove;
        if (string.IsNullOrWhiteSpace(toRemove)) return;

        try
        {
            var skillPanel = GameController?.IngameState?.IngameUi?.SkillPanel;
            if (skillPanel?.IsVisible != true) return;

            var rows = skillPanel.Rows;
            if (rows == null) return;

            foreach (var row in rows)
            {
                var entity = row?.GemElement?.Entity;
                if (entity?.IsValid != true) continue;

                var name = entity.GetComponent<Base>()?.Name;
                if (name == null || !name.Equals(toRemove, StringComparison.OrdinalIgnoreCase)) continue;

                var rect = row!.GetClientRect();
                if (rect.Width <= 0 || rect.Height <= 0) continue;

                Graphics.DrawFrame(rect, Settings.ColorBorder.Value, Settings.BorderThickness.Value);
                break; // one row per step, even if the gem is equipped twice
            }
        }
        catch (Exception ex)
        {
            LogError($"[GemRecommender] DrawSkillPanelRemovalHighlight: {ex.Message}");
        }
    }

    // ── Debug capture window ──────────────────────────────────────────────────

    /// <summary>
    /// Live, uncached view of exactly what the three capture scans read this frame — the
    /// same private methods the recommender itself relies on, called fresh every time this
    /// draws rather than through <see cref="_cachedPlayer"/>. That is the point: it must show
    /// the truth right now, including "nothing captured" states, not a throttled snapshot.
    /// Deliberately bypasses DebugGemMode/DebugPlayerLevelMode so it always reports the real
    /// game read even while those are faking data for the recommender itself.
    /// </summary>
    private void DrawDebugCaptureWindow()
    {
        var ui              = GameController?.IngameState?.IngameUi;
        var skillPanelOpen  = ui?.SkillPanel?.IsVisible == true;
        var inventoryPanel  = ui?.InventoryPanel[ExileCore2.Shared.Enums.InventoryIndex.PlayerInventory];
        var inventoryOpen   = inventoryPanel?.IsVisible == true;
        var invRawCount     = inventoryOpen
            ? inventoryPanel?.VisibleInventoryItems?.Count ?? 0
            : inventoryPanel?.ServerInventory?.Items?.Count ?? 0;

        int realCharLevel;
        try { realCharLevel = GameController?.Player?.GetComponent<Player>()?.Level ?? 0; }
        catch { realCharLevel = 0; }

        var equipped    = ReadEquippedSkillGems();
        var createdGems = ScanInventoryCreatedGems();
        var uncutGems   = ScanInventoryUncutGemsFromGame();

        var open = Settings.DebugCaptureOverlay.Value;
        ImGui.SetNextWindowSize(new Vector2(440, 0), ImGuiCond.FirstUseEver);
        if (ImGui.Begin("Gem Recommender - Debug Capture", ref open))
        {
            ImGui.TextColored(ColGold, "Panel state");
            ImGui.Text($"  Skill Panel:      {(skillPanelOpen ? "OPEN" : "closed")}");
            ImGui.Text($"  Inventory Panel:  {(inventoryOpen ? "OPEN" : "closed")}"
                + $"  ({(inventoryOpen ? "visible items" : "server inventory")}, {invRawCount} raw item(s))");
            ImGui.Text($"  Character Level:  {realCharLevel}");
            if (Settings.DebugPlayerLevelMode.Value)
                ImGui.TextColored(ColErr, $"  DebugPlayerLevelMode ON -> recommender uses {Settings.DebugPlayerLevel.Value} instead");
            if (Settings.DebugGemMode.Value)
                ImGui.TextColored(ColErr, "  DebugGemMode ON -> recommender uses a fake uncut gem, not the scan below");

            ImGui.Separator();
            ImGui.TextColored(ColGold, $"Equipped Skill Gems ({equipped?.Count ?? 0})");
            if (equipped == null)
            {
                ImGui.TextColored(ColNone, "  Skill Panel not open / rows unavailable - nothing captured.");
            }
            else if (equipped.Count == 0)
            {
                ImGui.TextColored(ColNone, "  none found");
            }
            else
            {
                foreach (var g in equipped)
                {
                    ImGui.TextColored(ColSkill, $"  {g.Name}");
                    ImGui.SameLine();
                    ImGui.TextColored(ColNone, $"  Lv.{g.Level}  Sockets: {g.CurrentSupports.Count}/{g.MaxSockets}");
                    if (g.CurrentSupports.Count > 0)
                        ImGui.TextColored(ColSupport, $"      -> {string.Join(", ", g.CurrentSupports)}");
                }
            }

            ImGui.Separator();
            ImGui.TextColored(ColGold, $"Inventory - Created Gems ({createdGems.Count})");
            if (createdGems.Count == 0)
                ImGui.TextColored(ColNone, "  none found");
            foreach (var g in createdGems)
                ImGui.TextColored(ColNone, $"  {g.Name}  Lv.{g.Level}  Sockets: {g.Sockets}");

            ImGui.Separator();
            ImGui.TextColored(ColGold, $"Inventory - Uncut Gems ({uncutGems.Count})");
            if (uncutGems.Count == 0)
                ImGui.TextColored(ColNone, "  none found");
            foreach (var g in uncutGems)
                ImGui.TextColored(TypeColor(g.Type), $"  Uncut {CapFirst(g.Type)} Gem  Lv.{g.Level}");
        }
        ImGui.End();

        Settings.DebugCaptureOverlay.Value = open;
    }

    // ── Data loading ──────────────────────────────────────────────────────────

    private void LoadGemDatabase()
    {
        _database = [];

        (string path, string type)[] files =
        [
            (ResolvePath(Settings.SkillGemsCsvPath.Value   ?? @"Data\skill_gems.csv"),   "Skill"),
            (ResolvePath(Settings.SpiritGemsCsvPath.Value  ?? @"Data\spirit_gems.csv"),  "Spirit"),
            (ResolvePath(Settings.SupportGemsCsvPath.Value ?? @"Data\support_gems.csv"), "Support"),
        ];

        foreach (var (path, type) in files)
        {
            var entries = GemDatabase.LoadFromCsv(path, type, out var error);
            if (error != null)
                LogError($"[GemRecommender] {type} CSV: {error}");
            else
                _database.AddRange(entries);
        }
    }

    private void LoadBuildsFolder()
    {
        _build      = null;
        _loadError  = null;
        _warnings   = [];
        _buildFiles = [];

        var folder = ResolvePath(Settings.BuildsFolderPath.Value ?? "Builds");

        if (!Directory.Exists(folder))
        {
            _loadError = $"Builds folder not found: {folder}";
            Settings.SelectedBuild.Values = [];
            return;
        }

        var jsonFiles = Directory.GetFiles(folder, "*.json")
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (jsonFiles.Length == 0)
        {
            _loadError = "No .json files found in Builds folder.";
            Settings.SelectedBuild.Values = [];
            return;
        }

        _buildFiles = [.. jsonFiles
            .Select(f => (DisplayName: Path.GetFileNameWithoutExtension(f), FullPath: f))];

        var names = _buildFiles.Select(b => b.DisplayName).ToList();
        Settings.SelectedBuild.Values = names;

        if (!names.Contains(Settings.SelectedBuild.Value))
            Settings.SelectedBuild.Value = names[0];

        _lastSelectedBuild = Settings.SelectedBuild.Value;
        LoadSelectedBuild();
    }

    private void LoadSelectedBuild()
    {
        _build     = null;
        _loadError = null;
        _warnings  = [];

        var selected = _buildFiles.FirstOrDefault(b =>
            b.DisplayName == Settings.SelectedBuild.Value);

        if (selected == default)
        {
            _loadError = "No build selected.";
            return;
        }

        var path = selected.FullPath;

        if (!File.Exists(path))
        {
            _loadError = $"Build file not found: {path}";
            return;
        }

        try
        {
            var json = File.ReadAllText(path);
            _build   = JsonConvert.DeserializeObject<BuildDefinition>(json);

            if (_build == null)
            {
                _loadError = "Build JSON is empty or invalid.";
                return;
            }

            // DB level is the acquisition floor; build level can demand higher, but not lower.
            // Also propagate the ItemOnly flag from the database (runtime-only, not in JSON).
            foreach (var gem in _build.Gems)
            {
                var dbEntry    = _database.FirstOrDefault(d =>
                    d.GemName.Equals(gem.Id,   StringComparison.OrdinalIgnoreCase) &&
                    d.Type.Equals(gem.Type, StringComparison.OrdinalIgnoreCase));
                var dbLevel    = dbEntry?.Level ?? -1;
                var buildLevel = gem.RequiredGemLevel ?? 1;
                gem.RequiredGemLevel = dbLevel > 0 ? Math.Max(buildLevel, dbLevel) : buildLevel;
                gem.ItemOnly         = dbEntry?.ItemOnly ?? false;
            }

            _warnings = GemDatabase.ValidateBuild(_build, _database);
        }
        catch (Exception ex)
        {
            _loadError = $"Build JSON parse error: {ex.Message}";
            _build = null;
        }
    }

    private void LoadGemAttributes()
    {
        var path = ResolvePath(Path.Combine("Data", GemAttributesFileName));
        if (!File.Exists(path))
        {
            _gemAttributes = new(StringComparer.OrdinalIgnoreCase);
            return;
        }

        _gemAttributes = GemAttributes.LoadFromCsv(path, out var error);
        if (error != null)
            LogError($"[GemRecommender] gem attributes: {error}");
    }

    private void ReloadAll()
    {
        LoadGemDatabase();
        LoadGemAttributes();
        PushMasterLevels();
        LoadBuildsFolder();
        _menu?.InvalidateEditor();   // otherwise Save would write the stale list back over the file
        _recommendations     = [];
        _recommendationIndex = 0;
    }

    // ── Level sources ─────────────────────────────────────────────────────────

    /// <summary>Pushes the CSV MinLevel column into the resolver as the master table.</summary>
    private void PushMasterLevels()
    {
        var master = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in _database)
            if (d.MinLevel > 0 && !string.IsNullOrWhiteSpace(d.GemName))
                master[d.GemName] = d.MinLevel;
        _levels.SetMasterLevels(master);
    }

    /// <summary>
    /// True when the character can put this gem to use now.
    ///
    /// The timeline and the recommender resolve levels through the same
    /// <see cref="GemLevelResolver"/>, but they answer different questions and diverge here
    /// on purpose. For a support the tier table is a forecast — "a T2 uncut support turns up
    /// around level 16" — which the timeline needs because it plans over levels it cannot
    /// observe. The recommender can see the bag: holding the gem disproves the forecast, so a
    /// support gated only by the tier table is admitted as soon as it is really obtainable.
    ///
    /// A hand-authored MinLevel from the CSV is a per-gem requirement rather than a forecast,
    /// so it is never lifted — hence the check on <see cref="GemLevelSource"/>.
    /// </summary>
    private bool MeetsGemLevelRequirement(
        GemEntry gem,
        int charLevel,
        PlayerState player,
        IEnumerable<UncutGemInfo> availablePool)
    {
        var required = _levels.Explain(gem.Id, gem.Type, gem.RequiredGemLevel ?? 1);

        if (required.Source == GemLevelSource.SupportTable
            && HasObtainableSource(gem, player, availablePool))
            return true;

        return charLevel >= required.Level;
    }

    private static bool IsSupportType(string? type)
        => type != null && type.Equals("support", StringComparison.OrdinalIgnoreCase);

    // ── .build import ─────────────────────────────────────────────────────────

    public List<(string Name, string Path)> ScanForDotBuildFiles(string folder)
    {
        try
        {
            var resolved = System.IO.Path.IsPathRooted(folder) ? folder : ResolvePath(folder);
            if (!Directory.Exists(resolved)) return [];
            return [.. Directory.GetFiles(resolved, "*.build")
                .Select(f => (System.IO.Path.GetFileNameWithoutExtension(f), f))
                .OrderBy(f => f.Item1)];
        }
        catch { return []; }
    }

    /// <summary>
    /// The character level a .build file's name implies for everything inside it, or 0 when
    /// it names no band. The file name wins; the build's own <c>name</c> field is a fallback
    /// for files renamed after export (and carries the untruncated title).
    /// </summary>
    private int DotBuildLevelFloor(string path, DotBuildFile file)
    {
        if (!Settings.ImportInferLevelFromName) return 0;

        var hint = BuildFileNames.LevelHint(System.IO.Path.GetFileNameWithoutExtension(path), _levels)
                ?? BuildFileNames.LevelHint(file.Name, _levels);
        return hint?.Level ?? 0;
    }

    // Merges one or more .build files and writes a single .json build.
    // Returns null on success, or an error string on failure.
    public string? ImportDotBuildFiles(string[] paths)
    {
        try
        {
            if (paths.Length == 0) return "No files selected.";

            SyncGemLevels(); // act -> level goes through the support tier table

            // Each file is one level band, and only its NAME says which — see BuildFileNames.
            // The floor travels with the file, so a gem appearing in several of them keeps the
            // earliest band it was seen in.
            var sources = new List<DotBuildMerge.Source>();
            foreach (var p in paths)
            {
                var db = JsonConvert.DeserializeObject<DotBuildFile>(File.ReadAllText(p));
                if (db != null) sources.Add(new DotBuildMerge.Source(db, DotBuildLevelFloor(p, db)));
            }
            if (sources.Count == 0) return "No valid .build files found.";

            var mergedSkills = DotBuildMerge.MergeSkills(sources);

            var gems = new List<GemEntry>();
            foreach (var skill in mergedSkills)
            {
                var skillName = MetadataToBaseName(skill.Id);
                if (string.IsNullOrWhiteSpace(skillName)) continue;

                // minCharLevel is deliberately NOT imported (neither level_interval nor the file-name
                // band): availability is gated by the gem tier tables, and the user wants imported
                // builds free of per-gem minimum levels.
                const int minChar = 0;
                int? maxChar = skill.LevelInterval.Count > 1 && skill.LevelInterval[1] < 100
                               ? skill.LevelInterval[1] : null;

                gems.Add(new GemEntry
                {
                    Id           = skillName,
                    Type         = GetGemTypeFromDb(skillName, "skill"),
                    MinCharLevel = minChar,
                    MaxCharLevel = maxChar,
                });

                foreach (var sup in skill.SupportSkills)
                {
                    var supName = MetadataToBaseName(sup.Id);
                    if (string.IsNullOrWhiteSpace(supName)) continue;

                    const int supMin = 0; // see minChar above
                    int? supMax = sup.LevelInterval.Count > 1 && sup.LevelInterval[1] < 100
                                  ? sup.LevelInterval[1] : null;

                    gems.Add(new GemEntry
                    {
                        Id           = supName,
                        Type         = "support",
                        TargetSkill  = skillName,
                        MinCharLevel = supMin,
                        MaxCharLevel = supMax,
                    });
                }
            }

            if (gems.Count == 0)
                return "No gems could be resolved - make sure the game files are loaded.";

            string buildName;
            if (paths.Length == 1)
            {
                var name = sources[0].Build.Name;
                buildName = string.IsNullOrWhiteSpace(name)
                    ? System.IO.Path.GetFileNameWithoutExtension(paths[0])
                    : SanitizeFilename(name);
            }
            else
            {
                buildName = SanitizeFilename("merged_" + string.Join("_",
                    paths.Take(3).Select(System.IO.Path.GetFileNameWithoutExtension)));
            }

            var folder     = ResolvePath(Settings.BuildsFolderPath.Value ?? "Builds");
            Directory.CreateDirectory(folder);
            var outputPath = System.IO.Path.Combine(folder, buildName + ".json");
            var counter    = 1;
            while (File.Exists(outputPath))
                outputPath = System.IO.Path.Combine(folder, $"{buildName}_{counter++}.json");

            var serSettings = new JsonSerializerSettings
            {
                Formatting        = Formatting.Indented,
                NullValueHandling = NullValueHandling.Ignore,
            };
            File.WriteAllText(outputPath, JsonConvert.SerializeObject(
                new BuildDefinition { Gems = gems }, serSettings));

            LoadBuildsFolder();
            var displayName          = System.IO.Path.GetFileNameWithoutExtension(outputPath);
            Settings.SelectedBuild.Value = displayName;
            _lastSelectedBuild           = displayName;
            LoadSelectedBuild();
            return null;
        }
        catch (Exception ex)
        {
            return $"Import error: {ex.Message}";
        }
    }

    // Returns the raw JSON of the currently selected build file, or null if none.
    public string? GetCurrentBuildJson()
    {
        var selected = _buildFiles.FirstOrDefault(b =>
            b.DisplayName == Settings.SelectedBuild.Value);
        if (selected == default || !File.Exists(selected.FullPath)) return null;
        try { return File.ReadAllText(selected.FullPath); }
        catch { return null; }
    }

    // Deserializes the edited JSON, saves it back to disk, and reloads.
    // Returns null on success, or an error string on failure.
    public string? SaveBuildDefinition(BuildDefinition build)
    {
        try
        {
            var selected = _buildFiles.FirstOrDefault(b =>
                b.DisplayName == Settings.SelectedBuild.Value);
            if (selected == default) return "No build file selected.";

            File.WriteAllText(selected.FullPath, JsonConvert.SerializeObject(build,
                new JsonSerializerSettings
                {
                    Formatting        = Formatting.Indented,
                    NullValueHandling = NullValueHandling.Ignore,
                }));
            LoadSelectedBuild();
            return null;
        }
        catch (Exception ex)
        {
            return $"Save error: {ex.Message}";
        }
    }

    public string? RenameBuild(string newName)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(newName)) return "Name cannot be empty.";

            var selected = _buildFiles.FirstOrDefault(b =>
                b.DisplayName == Settings.SelectedBuild.Value);
            if (selected == default) return "No build selected.";

            var sanitized = SanitizeFilename(newName.Trim());
            var folder    = Path.GetDirectoryName(selected.FullPath)!;
            var newPath   = Path.Combine(folder, sanitized + ".json");

            if (File.Exists(newPath) &&
                !newPath.Equals(selected.FullPath, StringComparison.OrdinalIgnoreCase))
                return $"A build named '{sanitized}' already exists.";

            File.Move(selected.FullPath, newPath);
            LoadBuildsFolder();
            Settings.SelectedBuild.Value = sanitized;
            _lastSelectedBuild           = sanitized;
            LoadSelectedBuild();
            return null;
        }
        catch (Exception ex)
        {
            return $"Rename error: {ex.Message}";
        }
    }

    public string? DuplicateBuild()
    {
        try
        {
            var selected = _buildFiles.FirstOrDefault(b =>
                b.DisplayName == Settings.SelectedBuild.Value);
            if (selected == default) return "No build selected.";

            var timestamp = DateTime.Now.ToString("_yyyy_MM_dd_HHmmss");
            var newName   = SanitizeFilename(selected.DisplayName + timestamp);
            var folder    = Path.GetDirectoryName(selected.FullPath)!;
            var newPath   = Path.Combine(folder, newName + ".json");

            File.Copy(selected.FullPath, newPath);
            LoadBuildsFolder();
            Settings.SelectedBuild.Value = newName;
            _lastSelectedBuild           = newName;
            LoadSelectedBuild();
            return null;
        }
        catch (Exception ex)
        {
            return $"Duplicate error: {ex.Message}";
        }
    }

    private string? MetadataToBaseName(string metadata)
    {
        try
        {
            var entry = GameController?.Files?.SkillGems?.EntriesList
                .FirstOrDefault(e => string.Equals(
                    e.ItemType?.Metadata, metadata, StringComparison.OrdinalIgnoreCase));
            return entry?.ItemType?.BaseName;
        }
        catch { return null; }
    }

    private string GetGemTypeFromDb(string gemName, string defaultType)
    {
        var db = _database.FirstOrDefault(d =>
            d.GemName.Equals(gemName, StringComparison.OrdinalIgnoreCase));
        return db?.Type?.ToLowerInvariant() ?? defaultType;
    }

    private static string SanitizeFilename(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return string.Concat(name.Select(c => invalid.Contains(c) ? '_' : c)).Trim();
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private PlayerState BuildPlayerState()
    {
        var skillGems = ReadEquippedSkillGems(); // null = Skill Panel not open right now

        if (skillGems != null)
        {
            _cachedEquippedSkillGems = skillGems;
            _cachedEmptySkillRows    = _lastEmptySkillRows;
            _hasEquippedGemCache     = true;
        }
        else if (_hasEquippedGemCache)
        {
            // Panel is closed this frame, but we've captured it before -- reuse that read
            // instead of treating "closed" as "unknown". It's replaced the moment the panel
            // is opened again, which is exactly when gems actually change.
            skillGems = _cachedEquippedSkillGems;
        }

        var inventoryGems = ScanInventoryCreatedGems();
        var attrs         = ReadAttributes();
        var owned         = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (skillGems != null)
        {
            // Equipped gems: count as owned when at/above maxGemLevel (or when no cap is set)
            foreach (var info in skillGems)
            {
                var entry = _build?.Gems.FirstOrDefault(g =>
                    g.Id.Equals(info.Name, StringComparison.OrdinalIgnoreCase));

                if (entry?.MaxGemLevel is int maxLvl && info.Level < maxLvl)
                {
                    // equipped but not yet at required level
                }
                else
                {
                    owned.Add(info.Name);
                }

                foreach (var sup in info.CurrentSupports)
                    owned.Add(sup);
            }
        }

        // Inventory gems: only count as owned when they exceed the maxGemLevel threshold.
        // Otherwise always recommend equipping them — a gem in the bag isn't helping the build.
        var usableInventoryGems = new List<InventoryGemInfo>();
        foreach (var invGem in inventoryGems)
        {
            var entry = _build?.Gems.FirstOrDefault(g =>
                g.Id.Equals(invGem.Name, StringComparison.OrdinalIgnoreCase));
            if (entry == null) continue; // not in build — ignore

            if (entry.MaxGemLevel is int maxLvl && invGem.Level >= maxLvl)
                owned.Add(invGem.Name);      // already satisfies the "done" threshold
            else
                usableInventoryGems.Add(invGem); // needs equipping
        }

        return new PlayerState
        {
            OwnedGems         = [.. owned],
            EquippedGems      = skillGems == null ? [] : [.. skillGems.Select(g => g.Name)],
            EquippedSkillGems = skillGems ?? [],
            InventoryGems     = usableInventoryGems,
            CharacterLevel    = ReadCharacterLevel(),
            Strength          = attrs.Str,
            Dexterity         = attrs.Dex,
            Intelligence      = attrs.Int,
            SkillPanelOpen    = skillGems != null,
            EmptySkillRows    = skillGems == null ? -1 : _cachedEmptySkillRows,
        };
    }

    /// <summary>Current Str / Dex / Int, or zeros when the stats cannot be read.</summary>
    private (int Str, int Dex, int Int) ReadAttributes()
    {
        try
        {
            var stats = GameController?.Player?.GetComponent<Stats>()?.StatDictionary;
            if (stats == null) return (0, 0, 0);

            stats.TryGetValue(ExileCore2.Shared.Enums.GameStat.Strength,     out var s);
            stats.TryGetValue(ExileCore2.Shared.Enums.GameStat.Dexterity,    out var d);
            stats.TryGetValue(ExileCore2.Shared.Enums.GameStat.Intelligence, out var n);
            return (s, d, n);
        }
        catch { return (0, 0, 0); }
    }

    // Returns null when the Skill Panel is not open / rows are unavailable.
    private List<EquippedSkillGemInfo>? ReadEquippedSkillGems()
    {
        var result    = new List<EquippedSkillGemInfo>();
        var emptyRows = 0;
        try
        {
            // Only a visible panel holds trustworthy rows. A closed panel can expose empty or
            // stale rows, which would otherwise overwrite the equipped-gem cache.
            var skillPanel = GameController?.IngameState?.IngameUi?.SkillPanel;
            if (skillPanel?.IsVisible != true) return null;

            var beforerows = skillPanel.GetChildFromIndices(2,0,1,1);
            if (beforerows == null || beforerows.ChildCount == 0) return null;
            var rows = skillPanel.Rows;
            if (rows == null) return null;


            foreach (var row in rows)
            {
                if (row == null) continue;

                // Preferred: the gem entity. Item-granted skills (Rend, Firebolt) have no GemElement,
                // or one without an entity, so fall back to the row's own labels, which sit at the
                // same indices on every row: child 0 -> child 5 is the name, child 7 the level.
                // Sockets then come from the support slots, empty ones included, which equals
                // NumberOfSockets on a normal row.
                var gemElement = row.GemElement;
                var entity     = gemElement?.Entity;

                // Three kinds of row, told apart by the gem element and NOT by the name label:
                //   gem element missing         -> item-granted skill (Rend, Firebolt)
                //   element present, entity bad -> EMPTY row. The label keeps the name of the gem
                //                                  that was last in it, so it cannot be trusted here.
                //   element present, entity ok  -> a real gem
                // Checked live: removing a gem leaves its row in place with the old name showing.
                if (gemElement != null && entity?.IsValid != true)
                {
                    emptyRows++;
                    continue;
                }

                var name    = entity?.GetComponent<Base>()?.Name;
                var level   = entity?.GetComponent<SkillGem>()?.Level ?? 0;
                var sockets = entity?.GetComponent<Sockets>()?.NumberOfSockets ?? 0;

                var itemGranted = gemElement == null;

                if (string.IsNullOrWhiteSpace(name))
                {
                    var label = row.GetChildAtIndex(0);
                    name = label?.GetChildAtIndex(5)?.Text?.Trim();
                    // No element and no label: not a pattern seen on a live panel, so it is
                    // skipped rather than counted as free. A wrong "free" hides the remove prompt.
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    _ = int.TryParse(label?.GetChildAtIndex(7)?.Text, out level);
                    sockets = row.SupportGemElements?.Count ?? 0;
                }

                var supports = new List<string>();
                var supportElements = row.SupportGemElements;
                if (supportElements != null)
                {
                    foreach (var sup in supportElements)
                    {
                        var supName = sup?.GemType?.BaseName;
                        if (!string.IsNullOrWhiteSpace(supName))
                            supports.Add(supName);
                    }
                }

                result.Add(new EquippedSkillGemInfo
                {
                    Name            = name,
                    Level           = level,
                    MaxSockets      = sockets,
                    CurrentSupports = supports,
                    IsItemGranted   = itemGranted,
                });
            }

            _lastEmptySkillRows = emptyRows;
        }
        catch (Exception ex)
        {
            LogError($"[GemRecommender] ReadEquippedSkillGems: {ex.Message}");
            return null; // never let a partial read replace the cache
        }
        return result;
    }

    private int ReadCharacterLevel()
    {
        if (Settings.DebugPlayerLevelMode.Value)
            return Settings.DebugPlayerLevel.Value;
        try   { return GameController?.Player?.GetComponent<Player>()?.Level ?? 0; }
        catch { return 0; }
    }

    private string ResolvePath(string path)
    {
        if (Path.IsPathRooted(path)) return path;
        return Path.Combine(DirectoryFullName, path);
    }

    private static string CapFirst(string s)
        => s.Length == 0 ? s : char.ToUpper(s[0]) + s[1..];
}

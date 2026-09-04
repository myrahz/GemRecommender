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
        BlockKind?        Block         = null); // why, when BlockedReason is set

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
        Outranked,          // full, and every socketed support ranks higher; just wait for a socket
    }

    // Resolves "what character level do I need for this gem?" through the tier tables in
    // GemRules (skill/spirit) and the settings (support), with an optional per-gem
    // MinLevel override from the CSVs.
    private readonly GemLevelResolver _levels = new();

    private List<RecommendationSlot> _recommendations = [];
    private int _recommendationIndex = 0;
    private PlayerState _cachedPlayer = new();
    private bool _hasCachedState = false;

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
            () => _levels);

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

        DrawInventoryHighlights();
        DrawGemcuttingHighlights();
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
            ImGui.TextColored(ColNone, "  Open the Skill Panel to update gem state.");
            return;
        }

        if (_recommendations.Count == 0)
        {
            ImGui.TextColored(ColNone, "  No recommendations.");
            if (compact) return;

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
            DrawCompactLine(slot);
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
        else if (slot.InventoryGem != null)
        {
            ImGui.TextColored(TypeColor(slot.BuildGem.Type),
                $"  Equip from inventory  Lv.{slot.InventoryGem.Level}");
        }
        else if (slot.UncutToUse != null)
        {
            var actionLabel = slot.IsUpgrade ? "Upgrade:" : "Use:";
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
    /// out, and an (i) carrying the full text. Continues the nav row, so it opens with SameLine.
    ///
    /// ASCII only — ImGui's default font atlas stops at U+00FF, so arrows and icon glyphs draw as
    /// blank boxes.
    /// </summary>
    private void DrawCompactLine(RecommendationSlot slot)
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
        if (!string.IsNullOrWhiteSpace(slot.SupportToRemove))
            Seg($" -{slot.SupportToRemove}", ColGold);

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
    }

    // ── Recommendation builder ────────────────────────────────────────────────

    private List<RecommendationSlot> BuildRecommendations(PlayerState player)
    {
        if (_build == null) return [];

        var charLevel = player.CharacterLevel;

        // The support tier table forecasts when an uncut support of each tier turns up; it is
        // not a property of the item. A support sitting in the bag has already outrun the
        // forecast and can be spent now, so it stays in the pool whatever the character level.
        // Skill and spirit uncut gems keep their gate — those tiers carry a real level
        // requirement on the gem they create.
        var uncutPool = ScanInventoryUncutGems()
            .Where(u => IsSupportType(u.Type)
                     || charLevel >= _levels.RequiredLevelForUncut(u.Type, u.Level))
            .ToList();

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

        // Working copy of socket state. Allocations inside Pass 1 must see each other:
        // reading FreeSockets straight off the frame snapshot hands the same single free
        // socket to every support targeting that skill.
        var socketState = player.EquippedSkillGems.ToDictionary(
            e => e.Name,
            e => new EquippedSkillGemInfo
            {
                Name            = e.Name,
                Level           = e.Level,
                MaxSockets      = e.MaxSockets,
                CurrentSupports = [.. e.CurrentSupports],
            },
            StringComparer.OrdinalIgnoreCase);

        // Pass 1: allocate to missing gems
        // Inventory gems are checked first (no uncut cost); fall back to uncut pool.
        // Highest uncut level wins so higher-priority build gems get the best gems.
        foreach (var (buildGem, _) in missing)
        {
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
            }

            // Prefer equipping an existing inventory gem over creating from an uncut
            var invGem = player.InventoryGems
                .Where(g => g.Name.Equals(buildGem.Id, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(g => g.Level)
                .FirstOrDefault();

            if (invGem != null)
            {
                ReserveSocket(socketState, buildGem, supportToRemove);
                slots.Add(new RecommendationSlot(buildGem, null, false, 0, supportToRemove, invGem));
                continue;
            }

            // No inventory gem — try to create from an uncut gem.
            // Supports: use the lowest sufficient uncut gem (preserve high-tier gems for skill/spirit).
            // Skill/spirit: use the highest available (higher-priority gems earn the best uncut).
            var isSupport = buildGem.Type.Equals("support", StringComparison.OrdinalIgnoreCase);
            var candidates = remainingPool
                .Where(u => u.Type.Equals(buildGem.Type, StringComparison.OrdinalIgnoreCase))
                .Where(u => u.Level >= (buildGem.RequiredGemLevel ?? 1));
            var uncut = isSupport
                ? candidates.OrderBy(u => u.Level).FirstOrDefault()
                : candidates.OrderByDescending(u => u.Level).FirstOrDefault();

            if (uncut == null) continue;

            ReserveSocket(socketState, buildGem, supportToRemove);
            remainingPool.Remove(uncut);
            slots.Add(new RecommendationSlot(buildGem, uncut, false, 0, supportToRemove));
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
                slots.Add(new RecommendationSlot(buildGem, null, true, equippedInfo.Level, null, invGem));
                continue;
            }

            var uncut = remainingPool
                .Where(u => u.Type.Equals(buildGem.Type, StringComparison.OrdinalIgnoreCase))
                .Where(u => u.Level > equippedInfo.Level && u.Level <= cap)
                .OrderByDescending(u => u.Level)
                .FirstOrDefault();

            if (uncut == null) continue;

            remainingPool.Remove(uncut);
            slots.Add(new RecommendationSlot(buildGem, uncut, true, equippedInfo.Level, null));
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

            if (invGem != null)
            {
                slots.Add(new RecommendationSlot(buildGem, null, true, equippedInfo.Level, null, invGem));
                continue;
            }

            var uncut = remainingPool
                .Where(u => u.Type.Equals(buildGem.Type, StringComparison.OrdinalIgnoreCase))
                .Where(u => u.Level > equippedInfo.Level && u.Level <= cap)
                .OrderByDescending(u => u.Level)
                .FirstOrDefault();

            if (uncut == null) continue;

            remainingPool.Remove(uncut);
            slots.Add(new RecommendationSlot(buildGem, uncut, true, equippedInfo.Level, null));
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

        if (s.InventoryGem != null) return band + (s.SupportToRemove == null ? 0 : 1);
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
        return "USE  ";
    }

    // Support gems with a targetSkill are only "satisfied" when that specific support is
    // actually slotted into the correct skill — not merely owned by name anywhere.
    private static bool IsGemSatisfied(PlayerState player, GemEntry buildGem)
    {
        if (buildGem.Type.Equals("support", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(buildGem.TargetSkill))
        {
            var target = player.EquippedSkillGems
                .FirstOrDefault(e => e.Name.Equals(buildGem.TargetSkill, StringComparison.OrdinalIgnoreCase));
            return target?.CurrentSupports
                .Any(s => s.Equals(buildGem.Id, StringComparison.OrdinalIgnoreCase)) ?? false;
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

        if (!socketState.TryGetValue(supportGem.TargetSkill, out var targetSkill))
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
    private static void ReserveSocket(
        Dictionary<string, EquippedSkillGemInfo> socketState,
        GemEntry supportGem,
        string? supportToRemove)
    {
        if (!GemRules.IsSupport(supportGem) || string.IsNullOrWhiteSpace(supportGem.TargetSkill))
            return;
        if (!socketState.TryGetValue(supportGem.TargetSkill, out var info)) return;

        if (supportToRemove != null)
            info.CurrentSupports.RemoveAll(x =>
                x.Equals(supportToRemove, StringComparison.OrdinalIgnoreCase));

        info.CurrentSupports.Add(supportGem.Id);
    }

    private string? FindNonBuildSupportToRemove(EquippedSkillGemInfo skillInfo)
    {
        if (_build == null) return null;

        var buildSupports = _build.Gems
            .Where(g => g.Type.Equals("support", StringComparison.OrdinalIgnoreCase)
                     && (g.TargetSkill?.Equals(skillInfo.Name, StringComparison.OrdinalIgnoreCase) ?? false))
            .Select(g => g.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return skillInfo.CurrentSupports
            .FirstOrDefault(s => !buildSupports.Contains(s));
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

    private void ReloadAll()
    {
        LoadGemDatabase();
        PushMasterLevels();
        LoadBuildsFolder();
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

                var minChar  = skill.LevelInterval.Count > 0 ? skill.LevelInterval[0] : 0;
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

                    var supMin  = sup.LevelInterval.Count > 0 ? sup.LevelInterval[0] : 0;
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
        var skillGems     = ReadEquippedSkillGems(); // null = Skill Panel not open
        var inventoryGems = ScanInventoryCreatedGems();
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
            SkillPanelOpen    = skillGems != null,
        };
    }

    // Returns null when the Skill Panel is not open / rows are unavailable.
    private List<EquippedSkillGemInfo>? ReadEquippedSkillGems()
    {
        var result = new List<EquippedSkillGemInfo>();
        try
        {
            
            var beforerows = GameController?.IngameState?.IngameUi?.SkillPanel?.GetChildFromIndices(2,0,1,1);
            if (beforerows?.ChildCount == 0) return null;
            var rows = GameController?.IngameState?.IngameUi?.SkillPanel?.Rows;
            if (rows == null) return null;


            foreach (var row in rows)
            {
                if (row?.GemElement == null) continue;


                var name    = row.GemElement.Entity?.GetComponent<Base>()?.Name;
                var level   = row.GemElement.Entity?.GetComponent<SkillGem>()?.Level ?? 0;
                var sockets = row.GemElement.Entity?.GetComponent<Sockets>()?.NumberOfSockets ?? 0;

                if (string.IsNullOrWhiteSpace(name)) continue;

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
                });
            }
        }
        catch (Exception ex)
        {
            LogError($"[GemRecommender] ReadEquippedSkillGems: {ex.Message}");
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

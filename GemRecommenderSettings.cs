using System.Collections.Generic;
using System.Drawing;
using ExileCore2.Shared.Interfaces;
using ExileCore2.Shared.Nodes;

namespace GemRecommender;

public class GemRecommenderSettings : ISettings
{
    // ── Master toggle ────────────────────────────────────────────────────────
    public ToggleNode Enable { get; set; } = new(true);

    // ── Overlay appearance ────────────────────────────────────────────────────
    public RangeNode<int> WindowX         { get; set; } = new(0,   0, 4000);
    public RangeNode<int> WindowY         { get; set; } = new(85,  0, 4000);
    public RangeNode<int> WindowWidth     { get; set; } = new(352, 120, 900);
    public RangeNode<int> BackgroundPadding { get; set; } = new(3,  0, 40);

    public ColorNode BackgroundColor  { get; set; } = new(Color.FromArgb(215, 12, 12, 12));
    public ColorNode DefaultTextColor { get; set; } = new(Color.FromArgb(220, 220, 220));

    // ── Recommendation display ────────────────────────────────────────────────
    // Show a "[!] Blocked" entry for a build gem that cannot currently be socketed —
    // its target skill is not equipped, or that skill has no free socket and nothing
    // worth removing. Off drops those entries from the list entirely.
    //
    // This only controls whether reportable blocks are displayed. Which blocks count as
    // reportable is decided by ShouldReportBlock in GemRecommender.cs, which already
    // suppresses blocks you could not act on yet.
    public ToggleNode ShowBlockedGems { get; set; } = new(true);

    // Block a recommendation when your Str / Dex / Int cannot support the gem: a skill or
    // spirit gem needs enough of its attribute for its level, and you may socket one support
    // of a colour per 5 points of that attribute. Needs Data\gem_attributes.csv (the in-game
    // "Export gem attributes" button writes it); without the file nothing is checked.
    public ToggleNode CheckAttributeRequirements { get; set; } = new(true);

    // Show "Stage N/M  Lv a-b  x/y in place" under the progress line: the band of the progression
    // plan the character is in, and how many of that band's gems they already have. Hovering
    // it opens the list of what is still missing.
    public ToggleNode ShowStageLine { get; set; } = new(true);

    // While the Skill Panel is open, label its rows with the current stage's missing gems:
    // missing supports next to the skill they go in, missing skill/spirit gems on empty rows
    // (framed in SkillPanelMissingColor), and anything without a row stacked under the panel.
    public ToggleNode ShowMissingOnSkillPanel { get; set; } = new(true);
    public ColorNode  SkillPanelMissingColor  { get; set; } = new(Color.Orange);

    // Collapse each recommendation to a single marker-coded line, dropping the title, build
    // selector and progress counter. Hovering the (i) shows exactly what full mode would have
    // rendered. Also toggled by clicking the overlay title, or the n/m counter when compact.
    public ToggleNode CompactMode { get; set; } = new(true);

    // ── Data file paths ───────────────────────────────────────────────────────
    public TextNode BuildsFolderPath   { get; set; } = new(@"Builds");
    public ListNode SelectedBuild      { get; set; } = new();
    public TextNode SkillGemsCsvPath   { get; set; } = new(@"Data\skill_gems.csv");
    public TextNode SpiritGemsCsvPath  { get; set; } = new(@"Data\spirit_gems.csv");
    public TextNode SupportGemsCsvPath { get; set; } = new(@"Data\support_gems.csv");

    // ── .build import ─────────────────────────────────────────────────────────
    // A levelling guide ships as several .build files, one per level band, and only the file
    // NAME says which band ("lvl 33-51 - ...", "ACT 3 - ...", "INTERLUDES - ..."). The JSON
    // inside carries level_interval [1,100] regardless, so without this a gem that appears
    // only in the level-52 swap file imports as minCharLevel 1.
    //
    // The inferred level is a FLOOR: it only ever raises minCharLevel above what the file's
    // own level_interval says, and a file whose name states no band is unaffected. Acts map
    // through the support tier table below (act N -> tier N), interludes through tier 5, and
    // "END"/"ENDGAME" through a flat 90 — the last one only when it appears BEFORE the " - "
    // that separates the band from the build's title, since "end" is an ordinary word in a
    // title ("[0.5] Djinn Sorceress End Game" is not an endgame-only file).
    //
    // Off = trust level_interval alone, the pre-existing behaviour.
    public ToggleNode ImportInferLevelFromName { get; set; } = new(true);

    // ── Action buttons ────────────────────────────────────────────────────────
    public ButtonNode ReloadData { get; set; } = new();

    // ── Debug ─────────────────────────────────────────────────────────────────
    // DebugGemMode: bypass inventory scan and use the manual uncut gem below.
    public ToggleNode DebugGemMode { get; set; } = new(false);

    public ListNode DebugUncutGemType { get; set; } = new ListNode
    {
        Values = ["skill", "support", "spirit"],
        Value  = "skill"
    };

    public RangeNode<int> DebugUncutGemLevel { get; set; } = new(1, 1, 21);

    // DebugPlayerLevelMode: bypass real character level and use the value below.
    public ToggleNode      DebugPlayerLevelMode  { get; set; } = new(false);
    public RangeNode<int>  DebugPlayerLevel      { get; set; } = new(1, 1, 100);

    // DebugCaptureOverlay: opens a live window showing exactly what the equipped-skill-gem,
    // inventory and uncut-gem scans read this frame — for verifying capture is working
    // correctly (or diagnosing why it isn't) without digging through logs.
    public ToggleNode DebugCaptureOverlay { get; set; } = new(false);

    // ── Inventory highlight ───────────────────────────────────────────────────
    public ColorNode      ColorBorder      { get; set; } = new(Color.DeepPink);
    public RangeNode<int> BorderThickness  { get; set; } = new(3, 1, 10);

    // ── Gem-cutting window highlight ──────────────────────────────────────────
    // Master switch for the whole gem-cutting feature, clipboard included. It also decides
    // whether the overlay is allowed to stay on screen over a cutting window, so turning it
    // off restores the plugin's original panel gating exactly.
    //
    // Frames the current recommendation inside the skill/spirit and support cutting windows.
    // ColorBorder above marks the gem to pick, so the same colour means the same thing in the
    // inventory and in the cutting window.
    public ToggleNode HighlightGemcuttingWindow { get; set; } = new(true);

    // The step you have to take BEFORE the gem can be picked: switching to the "all gems" tab
    // when the gem is filtered off the current one, or selecting the target skill in the
    // support window so its support list is the one on screen. Deliberately a different
    // colour from ColorBorder — one says "click this now", the other "click this first".
    public ColorNode GemcuttingStepColor { get; set; } = new(Color.Gold);

    // Copy the recommended gem's name to the clipboard while a cutting window is open, so it
    // can be pasted into the window's search box. Copies once per gem, not once per frame.
    public ToggleNode CopyGemNameToClipboard { get; set; } = new(true);

    // ── Support gem tier gating ───────────────────────────────────────────────
    // Minimum character level to use an Uncut Support Gem of each tier.
    //
    // Support tiers are a 1..5 scale of their own — NOT the 1..20 uncut skill gem scale —
    // so they cannot share the skill/spirit curve in GemRules. These five values are the
    // support equivalent.
    //
    // These are a FORECAST of when each tier becomes available, not a property of the gem, so
    // the two consumers read them differently:
    //
    //   Progression timeline — obeys them. It plans over levels it cannot observe, so the
    //                          forecast is the only information it has.
    //   Live advisor         — overrides them when the gem is actually in the bag. Holding an
    //                          uncut T2 support at level 6 disproves "T2 arrives at 16", and
    //                          the advisor recommends spending it now.
    //
    // So the timeline and the advisor can legitimately disagree about a support. That is the
    // intent, not a bug — see MeetsGemLevelRequirement in GemRecommender.cs.
    //
    // A per-gem exception goes in the CSV's optional MinLevel column, which outranks both and
    // is a real requirement rather than a forecast: the advisor never overrides it.
    public RangeNode<int> SupportTier1MinLevel { get; set; } = new(1,  1, 100);
    public RangeNode<int> SupportTier2MinLevel { get; set; } = new(16, 1, 100);
    public RangeNode<int> SupportTier3MinLevel { get; set; } = new(26, 1, 100);
    public RangeNode<int> SupportTier4MinLevel { get; set; } = new(46, 1, 100);
    public RangeNode<int> SupportTier5MinLevel { get; set; } = new(54, 1, 100);

    // ── Support socket capacity ───────────────────────────────────────────────
    // How many supports a skill can hold, as a function of character level. Used by the
    // progression timeline, which is computed offline and has no live socket data.
    //
    // The live recommender does NOT use these — it reads the real socket count off the
    // skill, so an actually-empty socket is always usable regardless of these numbers.
    public RangeNode<int> SocketsBaseMaxSupports { get; set; } = new(2,  0, 6);
    public RangeNode<int> SocketsLevelFor3       { get; set; } = new(33, 1, 100);
    public RangeNode<int> SocketsLevelFor4       { get; set; } = new(55, 1, 100);
    public RangeNode<int> SocketsLevelFor5       { get; set; } = new(80, 1, 100);

    // ── Progression timeline ──────────────────────────────────────────────────

    // Merge timeline stages closer together than this many levels. 0 = show every stage.
    public RangeNode<int> TimelineCoalesceLevels    { get; set; } = new(0, 0, 10);
}

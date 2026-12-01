using System.Collections.Generic;
using Newtonsoft.Json;

namespace GemRecommender;

// ── Build Definition ─────────────────────────────────────────────────────────

public class BuildDefinition
{
    [JsonProperty("gems")]
    public List<GemEntry> Gems { get; set; } = [];
}

public class GemEntry
{
    /// <summary>Unique identifier matching the gem's in-game base name.</summary>
    [JsonProperty("id")]
    public string Id { get; set; } = "";

    /// <summary>"skill" | "support" | "spirit"</summary>
    [JsonProperty("type")]
    public string Type { get; set; } = "";

    /// <summary>
    /// Minimum uncut gem level needed to create this gem.
    /// Null (field absent from JSON) = auto-detected from the gem database.
    /// </summary>
    [JsonProperty("requiredGemLevel")]
    public int? RequiredGemLevel { get; set; }

    /// <summary>
    /// Skill / spirit gems only. Once the equipped gem reaches this level the
    /// gem is considered complete and will no longer be recommended.
    /// Null = no cap (any equipped copy counts as obtained).
    /// </summary>
    [JsonProperty("maxGemLevel")]
    public int? MaxGemLevel { get; set; }

    /// <summary>Only recommend this gem when character level ≥ this value.</summary>
    [JsonProperty("minCharLevel")]
    public int MinCharLevel { get; set; } = 0;

    /// <summary>
    /// Stop recommending this gem once character level exceeds this value.
    /// Null = no upper limit.
    /// </summary>
    [JsonProperty("maxCharLevel")]
    public int? MaxCharLevel { get; set; }

    /// <summary>
    /// Support gems: the id of the skill this support attaches to.
    /// A support is only eligible when its target skill is already owned.
    /// </summary>
    [JsonProperty("targetSkill")]
    public string? TargetSkill { get; set; }

    /// <summary>Optional display name (falls back to id when absent).</summary>
    [JsonProperty("displayName")]
    public string? DisplayName { get; set; }

    /// <summary>
    /// When true this gem is sorted above free-socket fills in the recommendation
    /// list, overriding the default rule that empty sockets are filled first.
    /// </summary>
    [JsonProperty("prioritizeOverEmptySockets")]
    public bool PrioritizeOverEmptySockets { get; set; } = false;

    /// <summary>
    /// Set at runtime from the gem database — not persisted to JSON.
    /// When true, the gem can only be obtained from items (not from uncut gems)
    /// and is excluded from all craft/upgrade recommendations.
    /// </summary>
    public bool ItemOnly { get; set; } = false;

    public string Label => string.IsNullOrWhiteSpace(DisplayName) ? Id : DisplayName;
}

// ── Player State ─────────────────────────────────────────────────────────────

public class EquippedSkillGemInfo
{
    public string       Name            { get; set; } = "";
    public int          Level           { get; set; }
    public int          MaxSockets      { get; set; }
    public List<string> CurrentSupports { get; set; } = [];
    public int FreeSockets => MaxSockets - CurrentSupports.Count;

    /// <summary>
    /// True for a skill that comes from an item (Rend, Firebolt), recognised by its panel row
    /// having no gem entity. It holds a row but cannot be unequipped, so it is never offered
    /// for removal.
    /// </summary>
    public bool IsItemGranted { get; set; }
}

public class PlayerState
{
    public List<string>               OwnedGems         { get; set; } = [];
    public List<string>               EquippedGems      { get; set; } = [];
    public List<EquippedSkillGemInfo> EquippedSkillGems { get; set; } = [];
    public List<InventoryGemInfo>     InventoryGems     { get; set; } = [];
    public int                        CharacterLevel     { get; set; }

    /// <summary>
    /// Current attribute totals (gear included). All three zero means they could not be read,
    /// and attribute checks are skipped instead of blocking everything.
    /// </summary>
    public int                        Strength           { get; set; }
    public int                        Dexterity          { get; set; }
    public int                        Intelligence       { get; set; }

    public UncutGemInfo?              UncutGem           { get; set; }
    /// <summary>
    /// False only until the Skill Panel has been read successfully at least once. After that,
    /// gem state is cached across panel-closed frames, so this stays true even while the
    /// panel is currently closed.
    /// </summary>
    public bool                       SkillPanelOpen     { get; set; } = true;

    /// <summary>
    /// Skill Panel rows with no gem in them. A new skill or spirit gem can only go in one of
    /// these, so zero means a gem has to come out first. -1 means unknown (panel never read),
    /// which disables the check rather than guessing the player is full.
    /// </summary>
    public int                        EmptySkillRows     { get; set; } = -1;
}

public class UncutGemInfo
{
    public string Type  { get; set; } = "skill";
    public int    Level { get; set; } = 1;
}

// A created gem found in the player's inventory (not an uncut gem).
public class InventoryGemInfo
{
    public string Name    { get; set; } = "";
    public int    Level   { get; set; }
    public int    Sockets { get; set; }
}

// ── Gem Database Entry ────────────────────────────────────────────────────────

public class GemDatabaseEntry
{
    public string Type      { get; set; } = "";
    public string GemName   { get; set; } = "";
    public int    Level     { get; set; } = 1;
    public bool   IsLineage { get; set; } = false;
    public bool   ItemOnly  { get; set; } = false;
    public string Tags      { get; set; } = "";

    /// <summary>
    /// Hand-authored minimum character level from the CSV's optional MinLevel column.
    /// 0 = not specified. This is the master table and outranks every other level source
    /// (see <see cref="GemLevelResolver"/>), because nothing ExileCore2 exposes statically
    /// is the real requirement.
    /// </summary>
    public int    MinLevel  { get; set; } = 0;
}

// ── .build import models ──────────────────────────────────────────────────────

public class DotBuildFile
{
    [JsonProperty("name")]   public string            Name   { get; set; } = "";
    [JsonProperty("skills")] public List<DotBuildSkill> Skills { get; set; } = [];
}

public class DotBuildSkill
{
    [JsonProperty("id")]             public string              Id            { get; set; } = "";
    [JsonProperty("level_interval")] public List<int>           LevelInterval { get; set; } = [];
    [JsonProperty("support_skills")] public List<DotBuildSkill> SupportSkills { get; set; } = [];
}

// ── Recommendation Result ─────────────────────────────────────────────────────

public record GemRecommendation(
    string  RecommendationType,
    string? GemId,
    string  Reason
)
{
    public static GemRecommendation None(string reason) =>
        new("none", null, reason);
}

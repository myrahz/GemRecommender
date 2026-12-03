# GemRecommender

GemRecommender is a plugin for **Path of Exile 2** built for the **ExileCore2** overlay framework.

The plugin recommends which gem to craft, equip, or upgrade next based on:

- Your current build definition
- Equipped gems
- Inventory contents
- Available uncut gems
- Character level

It helps streamline progression by automatically prioritising gem upgrades and preserving valuable uncut gems for the highest-priority upgrades.

---

# Features

- Recommends the next optimal gem to:
  - Craft
  - Equip
  - Upgrade
- Reads builds from JSON files
- Supports:
  - Skill gems
  - Support gems
  - Spirit gems
- Smart uncut gem usage logic
- Character-level gated recommendations
- Gem family/tier progression support
- Inventory item highlighting
- Gem-cutting window highlighting, with the gem name copied to the clipboard
- In-game overlay navigation
- Live reload support for builds and CSV databases

---

# How It Works

Every frame, GemRecommender scans:

- Equipped skill/spirit gems
- Inventory gems
- Uncut gems
- Character level

It then processes the active build in **priority order** and produces recommendations in three passes.

---

## Pass 1 — Missing Gems

For gems not yet owned or equipped:

- Prefer equipping an existing inventory copy
- Otherwise recommend crafting from an uncut gem

Selection rules:

- Skill/spirit gems use the **highest available** uncut gem
- Support gems use the **lowest sufficient tier**
  to preserve higher-value uncut gems

---

## Pass 2 — Incomplete Upgrades

Detects equipped gems below the configured `maxGemLevel`.

Example:

- Build target = level 20
- Equipped gem = level 15
- Recommendation = upgrade

---

## Pass 3 — Optional Upgrades

Handles already-completed gems when leftover uncut gems exist.

This allows optional upgrades even after the main build is complete.

---

# Installation

## Requirements

- Path of Exile 2
- ExileCore2

## Setup

1. Clone or download this repository
2. Place the plugin folder inside your ExileCore2 plugins directory
3. Launch ExileCore2
4. Enable `GemRecommender`

---

# Build Configuration

Build files are stored in ExileCore2's per-plugin config folder:

```text
<ExileCore2>\config\GemRecommender\
```

On first run the example builds shipped with the plugin are copied here so you
have working starting points. Drop your own `.json` builds in the same folder.

You can override this location with the `BuildsFolderPath` setting (empty = the
config folder above; a relative path resolves against it; an absolute path is
used as-is).

Select the active build through:

- The in-game overlay
- Plugin settings

---

# Importing `.build` Files

Settings → **Import .build File(s)** scans a folder for Path of Building `.build` exports,
and merges the ones you tick into a single build profile.

## Level bands

A levelling guide is usually exported as several files, one per band:

```text
lvl 1-14 - 0.5.5 Fubgun Flameblast Oil G.build
lvl 15-32 - 0.5.5 Fubgun Flameblast Oil.build
lvl 33-51 - 0.5.5 Fubgun Flameblast Oil.build
lvl 52 Swap - 0.5.5 Fubgun Flameblast Oi.build
```

Only the **file name** says which band a file covers — every skill inside still carries
`level_interval [1,100]`. So a gem that appears only in the level-52 swap file would import
as `minCharLevel 1` and be recommended from the very first zone.

The importer therefore reads the band out of the name and uses it as a **floor** on
`minCharLevel` for the gems it takes from that file. Recognised forms:

| Name contains | Floor |
|---|---|
| `lvl 33-51`, `Lv. 52`, `level 65` | the first number |
| `1-14 - …` (a range at the very start) | the first number |
| `ACT 1` … `ACT 4`, `Act III` | support tier 1-4 → **1 / 16 / 33 / 46** |
| `INTERLUDES` | support tier 5 → **54** |
| `END`, `ENDGAME`, `END GAME` | **90** |

Act levels come from the [support tier settings](#settings), so retuning those retunes the
import too.

The first four patterns are looked for anywhere in the name. **`END` is looked for only in
the part before the `" - "`** — the band half of `"END GAME - [0.5.5] Some Build"` — because
"end" is also an ordinary word in a build's title. Without that restriction a set named
`[0.5] Djinn Sorceress End Game` would push every gem in every one of its files to level 90.
A name with no `" - "` in it is searched in full.

Rules:

- It only ever **raises** a floor. A gem's own `level_interval` start still wins when it is
  higher, and a file whose name states no band is imported exactly as before.
- A gem seen in several files keeps the **earliest** band it appeared in — a gem present from
  the `lvl 1-14` file onwards stays at 1.
- A support inherits the band of the file its skill was read from.

The scan list tags each file with the floor it detected (`[Lv 52+]`); hover it for the phrase
that produced it. Untick **Read the level band from the file name** to ignore names entirely.

---

# Example Build File

```json
{
  "gems": [
    {
      "id": "Lightning Arrow",
      "type": "skill",
      "requiredGemLevel": 1,
      "maxGemLevel": 20,
      "minCharLevel": 0,
      "maxCharLevel": null,
      "displayName": null,
      "family": null,
      "targetSkill": null,
      "prioritizeOverEmptySockets": false
    }
  ]
}
```

---

# Build File Fields

## id *(required)*

Exact in-game gem name.

Example:

```json
"id": "Lightning Arrow"
```

---

## type *(required)*

Supported values:

- `"skill"`
- `"support"`
- `"spirit"`

---

## requiredGemLevel *(optional)*

Minimum uncut gem level required.

If omitted:

- Auto-detected from CSV database

Rules:

- Database minimum always applies
- Higher build requirement overrides database value

---

## maxGemLevel *(optional)*

Only applies to skill/spirit gems.

Once reached:

- Gem is considered complete
- No further upgrade recommendations appear

If omitted:

- No cap

---

## minCharLevel *(optional)*

Minimum player level required before recommendations appear.

Default:

```json
0
```

---

## maxCharLevel *(optional)*

Stops recommendations after exceeding this level.

---

## targetSkill *(required for support gems)*

The skill this support attaches to.

The support only becomes eligible when:

- The target skill exists
- A socket is available
- Or a lower-priority support can be replaced

When every socket is full, the advisor removes one in this order:

1. A support that is not in the build at all
2. An earlier tier of the same family
3. The **lowest-priority** build support this gem outranks

If it outranks none of them, the sockets are already holding your best supports and the
gem simply has to wait. It stays in the list as `Waiting for a socket`, naming what
holds them — that is the plan working, not an error.

---

## displayName *(optional)*

Custom label shown in the overlay.

Falls back to `id` if omitted.

---

## family *(optional)*

Groups mutually-exclusive gem tiers.

Only the highest-priority eligible tier is recommended.

Useful for tiered support progression.

Example:

```json
"family": "Elemental Armament"
```

---

## prioritizeOverEmptySockets *(optional)*

Default:

```json
false
```

When enabled:

- Gem recommendations bypass empty-socket filling priority

The pin applies *within* a band (see Gem Ordering below), not across one. It will not lift
an upgrade above a gem you are still missing, or a blocked gem above one you can act on.

---

# Gem Ordering

The order of entries inside the `"gems"` array defines priority.

Higher-priority gems:

- Receive better uncut gems
- Are recommended first

Rules:

- Skill/spirit gems use highest available uncut gems
- Support gems preserve high-tier uncut gems whenever possible

## Recommendation order

Build order only decides ties *within* a band. The advisor lists what you can act on first:

1. **Gems you do not have yet** — equipping from inventory before creating from an uncut gem
2. **Upgrades** to gems already equipped, in the same sub-order
3. **Blocked** — a problem you may be able to fix, such as a `targetSkill` that is not in the build
4. **Waiting for a socket** — correct and queued, nothing to do

A missing gem is a capability you do not have yet; an upgrade is one you already have, only
smaller. So a low-priority new gem is shown ahead of a high-priority upgrade, and a
high-priority gem you cannot act on never sits above a low-priority one you can.

---

# CSV Gem Database

Gem validation and automatic tier detection are driven by CSV files:

```text
Data/skill_gems.csv
Data/spirit_gems.csv
Data/support_gems.csv
```

Required columns:

```text
Gem Name
Tier
```

Supported delimiters:

- Comma
- Semicolon

---

# Settings

| Setting | Description |
|---|---|
| `BuildsFolderPath` | Folder containing build JSON files (empty = config folder) |
| `SelectedBuild` | Active build |
| `ImportInferLevelFromName` | Read the level band out of a `.build` file's name on import |
| `SupportTier1-5MinLevel` | Character level each support tier unlocks at (also the act → level map used by the importer) |
| `ReloadData` | Reload CSVs and build files |
| `ColorBorder` | Highlight colour for the gem to pick, in the inventory and the cutting windows |
| `BorderThickness` | Highlight border thickness |
| `HighlightGemcuttingWindow` | Highlight the current recommendation inside the gem-cutting windows |
| `GemcuttingStepColor` | Highlight colour for a step you must take *first* — see below |
| `CopyGemNameToClipboard` | Copy the recommended gem's name while a cutting window is open |
| `DebugGemMode` | Simulate uncut gems |
| `DebugPlayerLevelMode` | Simulate player level |

---

# Gem-Cutting Windows

Open an uncut gem and the plugin frames the current recommendation for you, in
`ColorBorder` — the same colour it uses in your inventory, and always meaning **this is the
thing to click**.

`GemcuttingStepColor` means something different: **do this first**, then the real target
appears. There are two of those.

**Skill and spirit gems.** The recommended gem is framed in the grid. If it is not on the tab
you are looking at, the *all gems* tab button is framed instead. If you are already on that
tab and the gem still is not listed, nothing is drawn — the game is not offering it.

**Support gems.** The support list belongs to whichever skill is selected on the left, so
while the wrong skill is selected the plugin frames the skill row from the entry's
`targetSkill`. Select it and the support itself is framed in the list on the right.

The gem's name also goes on your clipboard, ready to paste into the window's search box. It is
copied once per gem rather than once per frame, so the clipboard stays usable; navigating to
another recommendation copies the new name.

The overlay stays on screen while a cutting window is open — otherwise the arrows would be
gone and you would be stuck on whichever recommendation was selected when you opened it. The
recommendation list is **frozen** while the window is up, because the Skill Panel is closed
there and a refresh would read your equipped gems as empty.

Nothing here clicks for you. The plugin draws and copies; every click is still yours.

---

# Overlay Features

- Current recommendation display
- Previous/next navigation
- Inventory highlighting
- Gem-cutting window highlighting
- Active build selection
- Real-time recommendation updates

---

# Planned Improvements

- Multi-build profiles
- Export/import tooling
- Better support socket visualisation
- Advanced filtering
- Build validation diagnostics

---

# Contributing

Contributions, bug reports, and feature suggestions are welcome.

Please open an issue or submit a pull request.

---

# License

MIT License
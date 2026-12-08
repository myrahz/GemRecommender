"""[1.0] Sorceress Chronomancer Leveling Campaign, from
https://mobalytics.gg/poe-2/builds/sorceress-league-starter-leveling-guide (Fubgun, saved page)

Scope: Act 1 -> Act 6 (all three Mobalytics variants). Mobalytics has no minLevel per variant, so
the arc comes from the guide text: Volcano is dropped and Ember Fusillade starts at 14 (Act 1
skills retire at 13), Frost Wall arrives at 31 (Ember Fusillade and Raging Spirits retire at 30).
Choices: Blasphemy + Elemental Weakness (guide's preferred setup); Freezing Mark stays level 7 so
the Dexterity requirement stays low. Planner gem levels are otherwise not applied.
Digest: python -I tools/maxroll/mobalytics_digest.py <saved.htm> <out_dir>
"""
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from buildlib import Build  # noqa: E402

b = Build("[1.0] Sorceress Chronomancer Leveling Campaign")

# ── Skills. Lesser Jeweller's priority: Frost Wall > Ice Nova > Snap > Frost Bomb.
# Gemcutter's priority: Freezing Mark > Frost Wall > Ice Nova > Frost Bomb (Freezing Mark is capped at 7).
# Ember Fusillade is the 14-30 boss skill but is in neither list, so it follows Frost Bomb.
b.skill("Frost Wall")                                 # from 31
b.skill("Freezing Mark", max_gem=7)                   # "save a lvl 7 gem, don't upgrade it"
b.skill("Ice Nova", min_char=14)                      # Act 2 on; tier 1 would otherwise show in Act 1
b.skill("Snap")
b.skill("Frost Bomb")
b.skill("Ember Fusillade", retire=30)                 # 14-30
b.skill("Orb of Storms")                              # lightning infusions, all game
b.skill("Volcano", retire=13)                         # Act 1 boss skill, dropped at 14
b.skill("Essence Drain", retire=13)                   # Act 1 clear combo, dropped in Act 2
b.skill("Contagion", retire=13)
b.skill("Elemental Weakness")                         # socketed in Blasphemy
b.spirit("Raging Spirits", retire=30)
b.spirit("Blasphemy", min_char=31)                    # tier gate 26, guide uses it from the 31 setup

# ── Supports, in the guide's per-variant "support gem priority" order, merged into one list.
# Act 1: Orb of Storms > Essence Drain > Contagion > Volcano > Ember Fusillade
# Act 2: Ice Nova > Snap > Ember Fusillade > Frost Bomb > Orb of Storms > Freezing Mark
# Act 3+: Ice Nova > Snap > Frost Wall > Frost Bomb > Orb of Storms > Freezing Mark > Blasphemy
# Supports are only offered once their skill is equipped, so later skills can sit on top.
b.supports("Ice Nova", "Ice Bite II", "Ice Bite I", "Freeze", "Rising Tempest")
b.supports("Snap", "Rising Tempest", "Magnified Area II", "Magnified Area I", "Considered Casting")
b.supports("Frost Wall", "Considered Casting", "Rising Tempest", "Spell Cascade", "Deliberation")
b.supports("Ember Fusillade", "Considered Casting", "Controlled Destruction", "Rising Tempest")
# Frost Bomb exists in Act 1 but gets no supports there; without the floor these would
# outrank Orb of Storms' supports before level 14.
for gem in ("Overabundance I", "Spell Echo", "Potent Exposure"):
    b._add(gem, "support", target="Frost Bomb", min_char=14 if gem != "Potent Exposure" else 31)
b.supports("Orb of Storms", "Unleash", "Overabundance I")
b.supports("Essence Drain", "Zenith I", "Swift Affliction I")
b.supports("Contagion", "Unleash", "Magnified Area I")
b.supports("Volcano", "Concentrated Area", "Controlled Destruction")
b.supports("Freezing Mark", "Prolonged Duration II", "Prolonged Duration I", "Eternal Mark", "Charged Mark")
b.supports("Blasphemy", "Ritualistic Curse", "Magnified Area II", "Magnified Area I")

b.write()

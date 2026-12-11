"""[1.0] Wyvern Martial Artist Campaign, from AlohaaTwitch's Mobalytics build
https://mobalytics.gg/poe-2/profile/alohaatft-t1d6tx/builds/26b2ef19-9c8e-4167-9021-20974619f8a7

Scope: variants a (1-6), b (6-14), c (14-31), d (31-45), e (45-68). This profile page loads its
build data client-side, so a saved page holds only the variant that was active when it was saved
and mobalytics_digest.py finds no preloaded state. Each variant page was saved separately and read
from the rendered DOM.

Arc: Act 1 cold skills (Glacial Cascade, Frozen Locus) retire at 5 when the nettle talisman
arrives at 6 (Rend, Wing Blast, Pounce). Frost Bomb lasts until 30, when Oil Barrage (tier 9 = 31)
takes over exposure. Wing Blast, Herald of Ash and their supports retire at 44. The 45-68 setup
adds Cross Slash, Voltaic Mark, Freezing Mark (socketed in Pounce), Herald of Ice and Wind Dancer.
Choices: Fork stays on Oil Barrage (planner), Pounce capped at gem level 3, Wing Blast levelled
normally. Prolonged Duration III doesn't exist in the data, so II/I are used. Shroud (dagger) is
never socketed and is skipped.
"""
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from buildlib import Build  # noqa: E402

b = Build("[1.0] Wyvern Martial Artist Campaign")

# ── Skills. "Prioritize oil barrage" from 31; "try to get frost bomb to level 6" in 14-31;
# Act 1 order: Glacial Cascade first, then Frost Bomb, then Frozen Locus.
# Rend (talisman) and Hollow Focus (ascendancy) are ItemOnly: listed only for their supports.
b.skill("Oil Barrage")                                # tier 9 = 31
b.skill("Glacial Cascade", retire=5)
b.skill("Frost Bomb", retire=30)                      # Oil Barrage applies exposure from 31
b.skill("Frozen Locus", retire=5)
b.skill("Devour")                                     # tier 5 = 14, power charges from 14
b.skill("Rend")                                       # ItemOnly, wyvern talisman attack
b.skill("Wing Blast", min_char=6, retire=44)          # tier 3; needs the talisman at 6
b.skill("Pounce", max_gem=3, min_char=6)              # tier 3; talisman at 6
b.skill("Ferocious Roar")                             # tier 7 = 22
b.skill("Cross Slash", min_char=45)                   # tier 7 = 22, guide adds it at 45
b.skill("Voltaic Mark", min_char=45)                  # tier 7 = 22, guide adds it at 45
b.skill("Freezing Mark", min_char=45)                 # socketed in Pounce from 45
b.skill("Hollow Focus")                               # ItemOnly, ascendancy
b.spirit("Herald of Ash", retire=44)                  # spirit tier 4 = 10
b.spirit("Herald of Thunder", min_char=31)            # spirit tier 4 = 10, guide adds it at 31
b.spirit("Herald of Ice", min_char=45)
b.spirit("Wind Dancer", min_char=45)

# ── Supports. Main skill (Oil Barrage) first, then the 6-14 support priority
# Rend > Pounce > Herald of Ash > Frost Bomb > Devour, then the rest in arrival order.
b.supports("Oil Barrage", "Salvo", "Ricochet II", "Ricochet I", "Nova Projectiles I", "Fork", "Burgeon II")
# Act 1 supports; they move to Rend at 6.
b.supports("Glacial Cascade", "Rage I", "Concentrated Area")
b.supports("Frozen Locus", "Magnified Area I")
b.supports("Rend", "Rage III", "Rage I", "Magnified Area II", "Magnified Area I",
           "Close Combat II", "Close Combat I", "Ice Bite II")
b.support("Concentrated Area", "Rend", retire=30)     # replaced by Close Combat at 31
b.supports("Pounce", "Cooldown Recovery II", "Cooldown Recovery I", "Mark for Death II",
           "Mark for Death", "Rapid Attacks III", "Blazing Critical")
b.support("Opening Move", "Pounce", retire=30)
b.supports("Herald of Ash", "Magnified Area I", "Swift Affliction I")
b.supports("Frost Bomb", "Potent Exposure")
b.supports("Devour", "Thrill of the Kill II", "Thrill of the Kill", "Rapid Attacks III",
           "Charge Profusion II", "Blazing Critical")
b.supports("Wing Blast", "Magnified Area I")
b.supports("Ferocious Roar", "Raging Cry")
b.supports("Herald of Thunder", "Magnified Area II", "Elemental Armament II", "Longshot II", "Elemental Focus")
b.supports("Herald of Ice", "Magnified Area II", "Elemental Armament II", "Elemental Focus", "Cold Penetration")
b.supports("Wind Dancer", "Blind II", "Cooldown Recovery II", "Precision I")
b.supports("Hollow Focus", "Magnified Area II", "Cooldown Recovery II", "Culling Strike II", "Impale")
b.supports("Cross Slash", "Magnified Area II", "Close Combat II", "Innervate", "Heft")
b.supports("Voltaic Mark", "Eternal Mark", "Mark for Death II", "Prolonged Duration II", "Prolonged Duration I")

b.write()

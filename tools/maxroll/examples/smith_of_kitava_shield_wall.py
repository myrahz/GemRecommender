"""[0.5.5] Smith of Kitava Shield Wall Campaign, from https://maxroll.gg/poe2/planner/i75hqm0h

Scope: Act 1 -> Interludes. Endgame variants (Berserk, lineage supports) left out.
Retirement levels come from the planner's variant minLevels: Shield Wall takes over at 22
(Act 1 skills retire at 21), Act 4 starts at 40 (Shockwave Totem retires at 39), Interludes
start at 50 (talisman skills and Herald of Ash retire at 49).
Choices: Shield Wall runs Magnified Area (clear setup) instead of Concentrated Area (boss
setup). Off-priority skills are capped at the planner's gem levels.
"""
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from buildlib import Build  # noqa: E402

SW, FC, IC = "Shield Wall", "Fortifying Cry", "Infernal Cry"
b = Build("[0.5.5] Smith of Kitava Shield Wall Campaign")

# ── Skills. Act 1 upgrades: Boneshatter, then Infernal Cry. From Act 3: Shield Wall >
# Fortifying Cry > Infernal Cry. SW/FC don't exist before 22/28 and Boneshatter retires
# at 21, so one list serves both phases.
b.skill(SW)
b.skill(FC)
# Act 1 level-3 uncuts: Infernal Cry, Pounce (new gems come first anyway), then one to take
# Frost Bomb to 3, and only extras go to Boneshatter, then Infernal Cry.
b.skill("Frost Bomb", max_gem=3, retire=21)          # boss exposure; "until you're done with Perfect Strike"
b.skill("Boneshatter", retire=21)
b.skill(IC)
b.skill("Rolling Slam", max_gem=1, retire=21)        # guide: keep it level 1 to prime, not kill
b.skill("Mace Strike", retire=21)                    # weapon skill; listed only as a support target
b.skill("Pounce", max_gem=3, retire=49)
b.skill("Perfect Strike", retire=21)
b.skill("Shockwave Totem", max_gem=3, retire=39)
b.skill("Shield Charge", max_gem=3, min_char=22)    # needs a shield; mace+shield arrive at 22 (user asked)
b.skill("Ferocious Roar", max_gem=9, retire=49)
b.skill("Sunder", max_gem=9)
b.skill("Leap Slam", max_gem=8)
b.skill("Freezing Mark", max_gem=7)                  # cut low in Act 3, used from Interludes
b.spirit("Herald of Ash", retire=49)
b.spirit("Scavenged Plating", min_char=50)          # tier gate is only 10; replaces Herald at Interludes

# ── Shield Wall (from 22). Higher tiers listed first; families pick the best available ──
b.supports(SW, "Magnified Area II", "Magnified Area I", "Heavy Swing",
           "Rapid Attacks II", "Rapid Attacks I", "Fire Attunement")

# ── Act 1 crafting order ──
b.support("Concentrated Area", "Mace Strike", retire=13)   # moves to Perfect Strike at 14
b.support("Impact Shockwave", "Boneshatter")
b.support("Fire Attunement", "Mace Strike")
b.support("Brink I", "Rolling Slam")
b.support("Magnified Area I", "Boneshatter")
b.support("Rapid Attacks I", "Rolling Slam")
b.support("Tireless", IC)
b.support("Window of Opportunity I", "Perfect Strike")
b.support("Concentrated Area", "Perfect Strike")

# ── Act 2 cutting order ──
b.support("Raging Cry", IC)
b.support("Mark for Death", "Pounce")
b.support("Mark of Siphoning", "Pounce")
b.support("Urgent Totems I", "Shockwave Totem")
b.support("Raging Cry", "Ferocious Roar")
b.support("Prolonged Duration I", "Shockwave Totem", retire=27)   # Act 2 setup only

# ── Fortifying Cry (Act 3 -> Interludes) ──
b.supports(FC, "Enraged Warcry II", "Enraged Warcry I", "Heavy Swing", "Raging Cry",
           "Concentrated Area")
b.support("Fire Attunement", FC, retire=39)                        # dropped in the Act 4 setup

# ── Spirit supports ──
b.supports("Herald of Ash", "Herbalism I", "Cannibalism I")
# Notes say Prolonged Duration III, but it is not in support_gems.csv; the planner sockets II.
b.supports("Scavenged Plating", "Cannibalism II", "Vitality II", "Prolonged Duration II")

# ── Extra supports (mobility, Sunder, marks, utility) ──
b.supports("Shield Charge", "Rapid Attacks III", "Rapid Attacks II", "Rapid Attacks I",
           "Rage III", "Cadence")
b.supports("Leap Slam", "Rapid Attacks III", "Rapid Attacks II", "Rapid Attacks I",
           "Cadence", "Rage III", "Lifetap", "Holy Descent")
b.supports("Sunder", "Rapid Attacks III", "Rapid Attacks II", "Rapid Attacks I",
           "Prolonged Duration II", "Rage III")
b.supports("Pounce", "Rapid Attacks II", "Rapid Attacks I")
b.supports("Freezing Mark", "Mark for Death", "Mark of Siphoning II", "Mark of Siphoning",
           "Prolonged Duration II")
b.support("Cooldown Recovery II", IC)

if __name__ == "__main__":
    b.write()

"""Tiny helper for writing GemRecommender build JSON from a script.

    import sys; sys.path.insert(0, r"<repo>/tools/maxroll")
    from buildlib import Build
    b = Build("[0.5.5] My Build Campaign")
    b.skill("Shield Wall")
    b.skill("Pounce", max_gem=3, retire=49)
    b.spirit("Herald of Ash", retire=49)
    b.support("Rapid Attacks I", "Shield Wall")
    b.write()

Array order is priority. Every id is checked against Data/*.csv (exact name and type),
every support's targetSkill must be a skill/spirit in the build, and duplicates are
rejected. minCharLevel and requiredGemLevel are never written. The file goes to both
Plugins/Source/GemRecommender/Builds and Plugins/Temp/GemRecommender/Builds.
"""
import csv
import json
import os

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(HERE))                       # .../Source/GemRecommender
PLUGINS = os.path.dirname(os.path.dirname(REPO))                    # .../Plugins
OUT_DIRS = [os.path.join(REPO, "Builds"), os.path.join(PLUGINS, "Temp", "GemRecommender", "Builds")]


def _csv_types():
    types = {}
    for fname, gtype in (("skill_gems.csv", "skill"), ("support_gems.csv", "support"),
                         ("spirit_gems.csv", "spirit")):
        with open(os.path.join(REPO, "Data", fname), encoding="utf-8") as f:
            for row in list(csv.reader(f))[1:]:
                if row:
                    types[row[0]] = gtype
    return types


class Build:
    def __init__(self, name):
        self.name = name
        self.gems = []
        self._types = _csv_types()

    def _add(self, gid, gtype, target=None, max_gem=None, retire=None, min_char=None):
        actual = self._types.get(gid)
        if actual is None:
            raise ValueError("not in Data/*.csv (check exact name / tier numeral): %r" % gid)
        if actual != gtype:
            raise ValueError("%r is a %s gem in the CSV, not %s" % (gid, actual, gtype))
        e = {"id": gid, "type": gtype}
        if target:
            e["targetSkill"] = target
        if min_char is not None:   # only when the user explicitly asks (see PROMPT.md)
            e["minCharLevel"] = min_char
        if retire is not None:
            e["maxCharLevel"] = retire
        if max_gem is not None:
            e["maxGemLevel"] = max_gem
        key = (gid, target)
        if any((g["id"], g.get("targetSkill")) == key for g in self.gems):
            raise ValueError("duplicate entry: %r -> %r" % key)
        self.gems.append(e)
        return self

    def skill(self, gid, max_gem=None, retire=None, min_char=None):
        return self._add(gid, "skill", max_gem=max_gem, retire=retire, min_char=min_char)

    def spirit(self, gid, max_gem=None, retire=None, min_char=None):
        return self._add(gid, "spirit", max_gem=max_gem, retire=retire, min_char=min_char)

    def support(self, gid, target, retire=None):
        return self._add(gid, "support", target=target, retire=retire)

    def supports(self, target, *gids, retire=None):
        for g in gids:
            self.support(g, target, retire=retire)
        return self

    def validate(self):
        hosts = {g["id"]: g for g in self.gems if g["type"] != "support"}
        for g in self.gems:
            if g["type"] != "support":
                continue
            host = hosts.get(g.get("targetSkill"))
            if host is None:
                raise ValueError("support %r targets %r, which is not a skill in the build"
                                 % (g["id"], g.get("targetSkill")))
            # A support should never outlive its skill; inherit the skill's retirement.
            if "maxCharLevel" in host and g.get("maxCharLevel", 999) > host["maxCharLevel"]:
                g["maxCharLevel"] = host["maxCharLevel"]

    def write(self):
        self.validate()
        body = json.dumps({"gems": self.gems}, indent=2, ensure_ascii=False) + "\n"
        paths = []
        for d in OUT_DIRS:
            os.makedirs(d, exist_ok=True)
            p = os.path.join(d, self.name + ".json")
            with open(p, "w", encoding="utf-8") as f:
                f.write(body)
            paths.append(p)
        n = {t: sum(g["type"] == t for g in self.gems) for t in ("skill", "spirit", "support")}
        print("wrote %d gems (%s) to:\n  %s" % (len(self.gems), n, "\n  ".join(paths)))
        return paths

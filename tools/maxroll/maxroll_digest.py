"""Turn a Maxroll PoE2 planner into a readable digest for writing a GemRecommender build.

Usage:
    python maxroll_digest.py <planner url or id> <out_dir>

Writes into <out_dir>:
    profile.json  raw API response (planners.maxroll.gg/profiles/poe2/<id>)
    data.json     the decoded inner "data" blob, pretty-printed
    digest.md     per variant: socket groups with resolved gem names, the planner's
                  gem priorities, and every guide note flattened to plain text

Gem metadata ids are resolved through gem_metadata_map.json (next to this script) and
checked against Data/*.csv. Unknown ids and names missing from the CSVs are listed at the
end of the digest under "PROBLEMS".
"""
import csv
import json
import os
import re
import sys
import urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(HERE))
API = "https://planners.maxroll.gg/profiles/poe2/{}"


def planner_id(arg):
    m = re.search(r"planner/([A-Za-z0-9]+)", arg)
    return m.group(1) if m else arg.strip("/")


def fetch(pid, out_dir):
    req = urllib.request.Request(API.format(pid), headers={"User-Agent": "Mozilla/5.0"})
    raw = urllib.request.urlopen(req, timeout=30).read()
    with open(os.path.join(out_dir, "profile.json"), "wb") as f:
        f.write(raw)
    profile = json.loads(raw)
    data = json.loads(profile["data"])
    with open(os.path.join(out_dir, "data.json"), "w", encoding="utf-8") as f:
        json.dump(data, f, indent=1, ensure_ascii=False)
    return profile, data


def load_csv_names():
    names = {}
    for fname, gtype in (("skill_gems.csv", "skill"), ("support_gems.csv", "support"),
                         ("spirit_gems.csv", "spirit")):
        with open(os.path.join(REPO, "Data", fname), encoding="utf-8") as f:
            rows = list(csv.reader(f))
        head = [h.strip().lower() for h in rows[0]]
        item_col = head.index("itemonly") if "itemonly" in head else None
        for r in rows[1:]:
            if not r:
                continue
            item_only = item_col is not None and len(r) > item_col and r[item_col].strip().upper() == "TRUE"
            names[r[0].lower()] = (r[0], gtype, item_only)
    return names


def flatten(node, out):
    t = node.get("type")
    if t in ("text", "embed"):
        out.append(node.get("text", ""))
    elif t == "linebreak":
        out.append("\n")
    for c in node.get("children") or []:
        flatten(c, out)
    if t in ("paragraph", "listitem", "heading"):
        out.append("\n")


def note_text(widget):
    out = []
    flatten(widget.get("root", {}), out)
    return re.sub(r"\n{3,}", "\n\n", "".join(out)).strip()


def main():
    if len(sys.argv) != 3:
        sys.exit(__doc__)
    out_dir = sys.argv[2]
    os.makedirs(out_dir, exist_ok=True)
    profile, data = fetch(planner_id(sys.argv[1]), out_dir)

    with open(os.path.join(HERE, "gem_metadata_map.json"), encoding="utf-8") as f:
        idmap = json.load(f)
    by_tail = {k.split("/")[-1]: v for k, v in idmap.items()}
    csv_names = load_csv_names()
    problems = []

    def gem(g):
        gid = g["id"]
        name = idmap.get(gid) or by_tail.get(gid.split("/")[-1])
        if not name:
            problems.append("unknown metadata id: " + gid)
            return "??" + gid.split("/")[-1]
        hit = csv_names.get(name.lower())
        if not hit:
            problems.append("not in Data/*.csv: %s (%s)" % (name, gid))
            return name + " [NOT IN CSV]"
        tag = {"skill": "", "support": "", "spirit": " [spirit]"}[hit[1]]
        if hit[2]:
            tag += " [ItemOnly]"
        return "%s%s L%s" % (hit[0], tag, g.get("level", "?"))

    L = []
    L.append("# %s" % profile.get("name"))
    L.append("Planner id %s, class %s, updated %s" % (profile.get("id"), profile.get("class"), profile.get("date")))
    for pr in data["profiles"]:
        meta = pr.get("buildMetadata") or {}
        L.append("\n\n## Variant: %s  (planner minLevel %s)" % (pr["name"], meta.get("minLevel", "-")))
        for st in (pr.get("skills") or {}).get("steps", []):
            smeta = st.get("buildMetadata") or {}
            L.append("\n### Step: %s%s" % (st["name"], "  (minLevel %s)" % smeta["minLevel"] if "minLevel" in smeta else ""))
            for k in st.get("skills", []):
                gems = [gem(g) for g in k.get("gems", []) if g]
                if not gems:
                    continue
                ws = "W%s " % k["weaponSet"] if k.get("weaponSet") else ""
                L.append("- %s**%s** <- %s" % (ws, gems[0], ", ".join(gems[1:]) or "(no supports)"))
        prio = pr.get("skillPriorities") or {}
        for kind in ("active", "spirit", "support"):
            for grp in prio.get(kind) or []:
                gems = [gem(g).rsplit(" L", 1)[0] for g in grp.get("gems", []) if g]
                if gems:
                    L.append("\nPlanner %s priority [%s]: %s" % (kind, grp.get("text", ""), ", ".join(gems)))
        for key, w in (pr.get("widgetNotes") or {}).items():
            if key in ("equipment", "passives", "atlas"):
                continue
            txt = note_text(w)
            if txt:
                L.append("\n#### Notes [%s]\n%s" % (key, txt))
    for key, w in (data.get("globalNotes") or {}).items():
        if key in ("summary", "intro", "changelog"):
            txt = note_text(w)
            if txt:
                L.append("\n\n## Global notes [%s]\n%s" % (key, txt))
    L.append("\n\n## PROBLEMS\n" + ("\n".join(sorted(set(problems))) or "none"))

    with open(os.path.join(out_dir, "digest.md"), "w", encoding="utf-8") as f:
        f.write("\n".join(L) + "\n")
    print("wrote", os.path.join(out_dir, "digest.md"), "| problems:", len(set(problems)))


if __name__ == "__main__":
    main()

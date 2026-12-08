"""Turn a saved Mobalytics PoE2 build page (.htm) into a digest for writing a GemRecommender build.

Mobalytics returns 403 to scripts, so save the page in a browser first (Ctrl+S, "Webpage, HTML only").
Usage:
    python -I mobalytics_digest.py <saved page.htm> <out_dir>

Reads window.__PRELOADED_STATE__ from the page and writes into <out_dir>:
    state.json  the decoded state
    digest.md   per variant: socket groups (skill L<level> <- supports), priority gems,
                guide text flattened to plain text, and a PROBLEMS section
"""
import csv, json, os, re, sys

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(HERE))


def slugify(n):
    return re.sub(r"[^a-z0-9]+", "-", n.lower().replace("'", "")).strip("-")


def load_csv():
    names = {}
    for fname, t in (("skill_gems.csv", "skill"), ("support_gems.csv", "support"), ("spirit_gems.csv", "spirit")):
        rows = list(csv.reader(open(os.path.join(REPO, "Data", fname), encoding="utf-8")))
        head = [h.strip().lower() for h in rows[0]]
        io = head.index("itemonly") if "itemonly" in head else None
        for r in rows[1:]:
            if r:
                names[slugify(r[0])] = (r[0], t, io is not None and len(r) > io and r[io].strip().upper() == "TRUE")
    return names


def flatten(n, out):
    t = n.get("type")
    if t == "text":
        out.append(n.get("text", ""))
    elif t == "static-data-widget":
        out.append(n.get("label", ""))
    elif t == "linebreak":
        out.append("\n")
    for c in n.get("children") or []:
        flatten(c, out)
    if t in ("paragraph", "listitem", "heading"):
        out.append("\n")


def main():
    if len(sys.argv) != 3:
        sys.exit(__doc__)
    s = open(sys.argv[1], encoding="utf-8", errors="replace").read()
    i = s.index("window.__PRELOADED_STATE__")
    state, _ = json.JSONDecoder().raw_decode(s[s.index("{", i):])
    os.makedirs(sys.argv[2], exist_ok=True)
    json.dump(state, open(os.path.join(sys.argv[2], "state.json"), "w", encoding="utf-8"), indent=1)
    doc = None
    for q in state["poe2State"]["apollo"]["graphqlV2"]["queries"]:
        try:
            doc = q["state"]["data"][0]["game"]["documents"]["userGeneratedDocumentBySlug"]["data"]
        except (KeyError, IndexError, TypeError):
            pass
    csvn, problems = load_csv(), []
    names = {}
    for v in doc["data"]["buildVariants"]["values"]:
        for g in v["skillGems"].get("priorityGems") or []:
            names[g["gemSlug"]] = g["name"]

    def nm(slug, label=None):
        hit = csvn.get(slug) or (label and csvn.get(slugify(label))) or csvn.get(names.get(slug, "") and slugify(names[slug]))
        if not hit:
            problems.append("not in Data/*.csv: %s (%s)" % (label or names.get(slug), slug))
            return "%s [NOT IN CSV]" % (label or names.get(slug) or slug)
        return hit[0] + {"skill": "", "support": "", "spirit": " [spirit]"}[hit[1]] + (" [ItemOnly]" if hit[2] else "")

    L = ["# %s" % doc["data"]["name"], "author/updated: %s" % doc.get("updatedAt")]
    for v in doc["data"]["buildVariants"]["values"]:
        sg = v["skillGems"]
        L.append("\n\n## Variant id %s  req %s" % (v["id"], sg.get("gemRequirements")))
        for g in sg["gems"]:
            a = g["activeSkill"]
            ws = "%s " % g["weaponSet"] if g.get("weaponSet") else ""
            L.append("- %s**%s** L%s <- %s" % (ws, nm(a["gemSlug"], a["name"]), a.get("level"),
                     ", ".join(nm(x["gemSlug"]) for x in g.get("subSkills") or []) or "(none)"))
        L.append("\nPriority gems: " + ", ".join("%s (on %s)" % (nm(g["gemSlug"]), g.get("parentActiveSkillGemSlug")) for g in sg.get("priorityGems") or []))
    doc_content = doc["content"]
    owner, titles = {}, {}
    for b in doc_content:
        if b["__typename"].endswith("ContentVariantsV1"):
            for cv in b["data"].get("childrenVariants") or []:
                titles[cv["id"]] = cv["title"]
                for c in cv.get("childrenIds") or []:
                    owner[c] = cv["title"]
    L.append("\n\nVariant titles: " + ", ".join("%s=%s" % kv for kv in titles.items()))

    def roots(x, found):
        if isinstance(x, dict):
            if isinstance(x.get("root"), dict):
                found.append(x["root"])
            else:
                for v in x.values():
                    roots(v, found)
        elif isinstance(x, list):
            for v in x:
                roots(v, found)

    L.append("\n\n## Guide text")
    for b in doc_content:
        found = []
        roots(b.get("data"), found)
        for r in found:
            out = []
            flatten(r, out)
            txt = re.sub(r"\n{3,}", "\n\n", "".join(out)).strip()
            if txt:
                L.append("\n### [%s | %s]\n%s" % (owner.get(b["id"], "-"), b["__typename"].split("Widget")[-1], txt))
    L.append("\n\n## PROBLEMS\n" + ("\n".join(sorted(set(problems))) or "none"))
    p = os.path.join(sys.argv[2], "digest.md")
    open(p, "w", encoding="utf-8").write("\n".join(L) + "\n")
    print("wrote", p, "| problems:", len(set(problems)))


main()

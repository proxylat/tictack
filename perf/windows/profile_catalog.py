#!/usr/bin/env python3
"""Catalog WPA tables and columns in one .wpaProfile.

WPA shows addable columns only inside the GUI column picker of an open trace;
there is no master list. This scans a profile file and writes CATALOG.md.

Default view lists only the columns you are NOT using (hidden by default)
per table — the discovery view. --all lists every column with its
visibility, like before.

Usage:
    python profile_catalog.py [PATH ...]        # file or dirs; prompts if several profiles found
    python profile_catalog.py --all [PATH ...]  # full view with visibility column
    python profile_catalog.py --diff A.wpaProfile B.wpaProfile
Stdlib only, no dependencies.
"""

import sys
import xml.etree.ElementTree as ET
import xml.parsers.expat
from datetime import datetime
from pathlib import Path


def _parse_xml_safe(path):
    """Parse namespaced XML via expat (rejects DTDs/external entities)."""
    parser = xml.parsers.expat.ParserCreate(namespace_separator=" ")
    stack = []
    root = None

    def fmt_tag(name):
        if " " in name:
            uri, local = name.split(" ", 1)
            return f"{{{uri}}}{local}"
        return name

    def start(name, attrs):
        nonlocal root
        el = ET.Element(fmt_tag(name), {fmt_tag(k): v for k, v in attrs.items()})
        if stack:
            stack[-1].append(el)
        else:
            root = el
        stack.append(el)

    def end(_name):
        stack.pop()

    def data(txt):
        if stack:
            cur = stack[-1]
            cur.text = (cur.text or "") + txt

    def forbid_dtd(*_args, **_kwargs):
        raise ValueError("DTD declarations are forbidden")

    parser.StartElementHandler = start
    parser.EndElementHandler = end
    parser.CharacterDataHandler = data
    parser.StartDoctypeDeclHandler = forbid_dtd
    with open(path, "rb") as f:
        parser.ParseFile(f)
    return root

NS = "http://tempuri.org/SerializableElement.xsd"
HERE = Path(__file__).resolve().parent

# Profiles store no table display names, only guids. Names below confirmed
# against the WPA GUI (7c60aeff verified by opening hardfaults.wpaProfile).
TABLE_NAMES = {
    "7c60aeff": "Hard faults",
    "12c5387c": "Disk usage",
    "0d63da12": "VT allocations",
    "c58f5fea": "CPU usage precise",
    "b855361e": "CPU usage sampled",
    "4237fcb5": "CPU usage attributed",
    "e2a7d340": "File IO",
    "7b47975b": "Handles",
    "bc4f0890": "Reference set",
    "260d346a": "Total commit",
}


def parse_profile(path):
    """(data, view_order). data: {schema_guid: {preset_name: {...}}};
    view_order: [(guid, preset_name)] in WPA view position."""
    root = _parse_xml_safe(path)
    out = {}
    for schema in root.iter(f"{{{NS}}}GraphSchema"):
        guid = schema.attrib.get("Guid", "?")
        presets = out.setdefault(guid, {})
        for section, origin in (("PersistedPresets", "stock"), ("ModifiedPresets", "modified")):
            sec = schema.find(f"{{{NS}}}{section}")
            if sec is None:
                continue
            for preset in sec.findall(f"{{{NS}}}Preset"):
                name = preset.attrib.get("Name", "?")
                cols_el = preset.find(f"{{{NS}}}Columns")
                cols = []
                if cols_el is not None:
                    seen = {}
                    for c in cols_el.findall(f"{{{NS}}}Column"):
                        nm = c.attrib.get("Name", "?")
                        if nm in seen:
                            seen[nm][3] += 1
                            continue
                        row = [nm, c.attrib.get("Guid", "?"),
                               c.attrib.get("IsVisible", "?") == "true", 1]
                        seen[nm] = row
                        cols.append(row)
                presets[name] = {"origin": origin, "columns": [tuple(r) for r in cols]}
    order = []
    graphs = root.find(f"{{{NS}}}Content/{{{NS}}}Views/{{{NS}}}View/{{{NS}}}Graphs")
    if graphs is not None:
        for g in graphs.findall(f"{{{NS}}}Graph"):
            p = g.find(f"{{{NS}}}Preset")
            if p is not None:
                order.append((g.attrib.get("Guid", "?"), p.attrib.get("Name", "?")))
    return out, order


def collect(paths):
    profiles = {}
    for p in paths:
        p = Path(p)
        if not p.exists():
            print(f"skip: not found: {p}", file=sys.stderr)
            continue
        files = sorted(p.glob("*.wpaProfile")) if p.is_dir() else [p]
        for f in files:
            if f.suffixes[-2:] == [".wpaProfile", ".bak"] or f.suffix == ".bak":
                continue
            try:
                profiles[f.name] = parse_profile(f)
            except ET.ParseError as exc:
                raise SystemExit(f"error: cannot parse {f}: {exc}")
    return profiles


def pick_one(profiles):
    if len(profiles) == 1:
        return next(iter(profiles.items()))
    names = sorted(profiles)
    print("Multiple profiles found:")
    for i, n in enumerate(names, 1):
        print(f"  {i}. {n}")
    try:
        choice = (input("Analyze which one? [1]: ").strip() or "1")
    except EOFError:
        raise SystemExit("error: cannot prompt (no stdin) — pass a profile path explicitly")
    if not choice.isdigit() or not 1 <= int(choice) <= len(names):
        raise SystemExit(f"error: pick 1-{len(names)}")
    name = names[int(choice) - 1]
    return name, profiles[name]


def write_catalog(name, data, order, dst, show_all):
    tables, rows = set(), 0
    lines = ["# WPA Profile Catalog", "",
             f"Generated {datetime.now():%Y-%m-%d %H:%M} from: {name}", ""]
    if show_all:
        lines += ["Every table, every column. `+` = visible by default,",
                  "`-` = present but hidden (Advanced column picker).",
                  "A table never added to this profile is invisible here",
                  "(profiles store no trace of unopened tables).", ""]
    else:
        lines += ["Only columns hidden by default — available but not shown.",
                  "Tables where everything is already visible are skipped.",
                  "Run with --all for the full view.", ""]
    sections = [(g, p) for g, p in order if g in data and p in data[g]]
    seen = set(sections)
    sections += [(g, p) for g in sorted(data) for p in sorted(data[g])
                 if (g, p) not in seen]
    for guid, pname in sections:
        cols = data[guid][pname]["columns"]
        if not show_all:
            cols = [c for c in cols if not c[2]]
            if not cols:
                continue
        tables.add(guid)
        tname = TABLE_NAMES.get(guid[:8])
        head = f"{tname} | {pname}" if tname else pname
        lines += [f"### {head} | Table `{guid}`", ""]
        if show_all:
            lines += ["| Column | Visible by default |", "|---|---|"]
            for cn, _, vis, n in cols:
                marker = "+" + (f" x{n}" if n > 1 else "") if vis else "-"
                lines.append(f"| {cn} | {marker} |")
                rows += 1
        else:
            lines += ["| Column |", "|---|"]
            for cn, _, _, _ in cols:
                lines.append(f"| {cn} |")
                rows += 1
        lines.append("")
    dst.write_text("\n".join(lines), encoding="utf-8")
    return len(tables), rows


def diff(a_name, a, b_name, b):
    guids = sorted(set(a) | set(b))
    for guid in guids:
        names = sorted(set(a.get(guid, {})) | set(b.get(guid, {})))
        for pname in names:
            pa, pb = a.get(guid, {}).get(pname), b.get(guid, {}).get(pname)
            if pa is None:
                print(f"[{guid[:8]}] {pname}: only in {b_name} (whole preset)")
                continue
            if pb is None:
                print(f"[{guid[:8]}] {pname}: only in {a_name} (whole preset)")
                continue
            ca = {c[0]: c for c in pa["columns"]}
            cb = {c[0]: c for c in pb["columns"]}
            for side, only, prof in (("A", sorted(set(ca) - set(cb)), a_name),
                                     ("B", sorted(set(cb) - set(ca)), b_name)):
                if only:
                    cols = ", ".join(
                        f"{n} ({'shown' if (ca if side == 'A' else cb)[n][2] else 'hidden'})"
                        for n in only)
                    print(f"[{guid[:8]}] {pname}: only in {prof}: {cols}")


def main(argv):
    if len(argv) == 4 and argv[1] == "--diff":
        a, b = Path(argv[2]), Path(argv[3])
        for p in (a, b):
            if not p.is_file():
                raise SystemExit(f"error: not found: {p}")
        diff(a.name, parse_profile(a)[0], b.name, parse_profile(b)[0])
        return
    args = argv[1:]
    show_all = args[:1] == ["--all"]
    args = args[1:] if show_all else args
    paths = args or [HERE, HERE.parent / "wpaProfiles"]
    profiles = collect(paths)
    if not profiles:
        raise SystemExit("error: no .wpaProfile files found")
    name, (data, order) = pick_one(profiles)
    dst = HERE / "CATALOG.md"
    nt, nc = write_catalog(name, data, order, dst, show_all)
    print(f"profile : {name}")
    print(f"tables  : {nt}")
    print(f"columns : {nc} ({'all' if show_all else 'hidden only'}, per table+preset)")
    print(f"wrote   : {dst}")


if __name__ == "__main__":
    main(sys.argv)

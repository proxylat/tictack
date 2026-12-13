#!/usr/bin/env python3
"""RAMMap (.RMP) / VMMap (.mmp) exports -> CSVs, one CSV per section.

RMP <base>_<table>.csv: processes, memory_by_list (8 locs), memory_by_use
(14 uses), page_use (14x8 matrix, long), phys_ranges, pool_blocks,
pool_by_tag, meta. MMP: <base>.csv (regions), <base>_meta.csv,
<base>_allocations.csv (only when present). VMMap native .csv export:
<base>_regions.csv (level 0/1 from indent), <base>_by_type.csv,
<base>_meta.csv.

Tolerant RMP reader: regex-based, works on hand-edited files that are not
well-formed XML (which ET.parse rejects).

Usage:
    mem_to_csv.py INPUT [...] [--outdir DIR] [--no-pause]

Drop files onto it. Stdlib only.
"""

import csv
import datetime
import os
import re
import struct
import sys
import xml.etree.ElementTree as ET
import xml.parsers.expat


def _parse_xml_safe(path):
    """Parse XML via expat (rejects DTDs/external entities)."""
    parser = xml.parsers.expat.ParserCreate()
    stack = []
    root = None

    def start(name, attrs):
        nonlocal root
        el = ET.Element(name, attrs)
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

# RAMMap/MMPFN list order (also the ListCounts slot order and the PFN
# nibble enum). Do NOT reorder: etwview's rmp_parser assumes GUI order
# here and mislabels current RAMMap files (Active<->Free etc.).
LOCS = ["Zeroed", "Free", "Standby", "Modified", "ModifiedNoWrite",
        "Bad", "Active", "Transition"]
USES = ["Process Private", "Mapped File", "Shareable", "Page Table",
        "Paged Pool", "Nonpaged Pool", "System PTE", "Session Private",
        "Metafile", "AWE", "Driver Locked", "Kernel Stack",
        "Unused", "Large Page"]


def hexblob(txt, tag):
    m = re.search(rf"<{tag}>([0-9a-fA-F\s]*)</{tag}>", txt)
    return bytes.fromhex(m.group(1)) if m and m.group(1).strip() else b""


def parse_rmp(src):
    with open(src, encoding="utf-8", errors="replace") as f:
        txt = f.read()
    m = re.search(r"<root\b([^>]*)>", txt)
    root_attrs = dict(re.findall(r"(\w+)=\"([^\"]*)\"", m.group(1))) \
        if m else {}

    pdb = hexblob(txt, "PfnDatabase")
    n_pfn = len(pdb) // 24

    procs = []
    for m in re.finditer(r"<Process\b([^>]*)>.*?<PFNs>([0-9a-fA-F\s]*)"
                         r"</PFNs>", txt, flags=re.DOTALL):
        attrs, hx = m.group(1), m.group(2)

        def get(n, a=attrs):
            return (re.search(rf'\b{n}="([^"]*)"', a) or [None, ""])[1]

        pb = bytes.fromhex(hx) if hx.strip() else b""
        pfns = set(struct.unpack(f"<{len(pb) // 4}I", pb)) if pb else set()
        e = {"name": get("Name"), "pid": get("ProcessId"),
             "session": get("SessionId"),
             "pages": len(pfns), "kb": len(pfns) * 4}
        for loc in LOCS:
            e[loc] = 0
        for pfn in pfns:
            if pfn * 24 < len(pdb):
                e[LOCS[(pdb[pfn * 24] >> 4) & 7]] += 1
        e["private_pages"] = e.pop("Active")
        procs.append(e)

    lc = struct.unpack("<8Q", hexblob(txt, "ListCounts")) \
        if len(hexblob(txt, "ListCounts")) == 64 else (0,) * 8
    mem_list = [{"list": L.lower(), "pages": lc[i], "kb": lc[i] * 4}
                for i, L in enumerate(LOCS)]

    uc = struct.unpack("<16Q", hexblob(txt, "UseCounts")) \
        if len(hexblob(txt, "UseCounts")) == 128 else (0,) * 16
    mem_use = [{"use": U, "pages": uc[i], "kb": uc[i] * 4}
               for i, U in enumerate(USES)]

    pu = struct.unpack("<128Q", hexblob(txt, "PageUseCounts")) \
        if len(hexblob(txt, "PageUseCounts")) == 1024 else (0,) * 128
    page_use = [{"use": USES[i], "list": LOCS[c], "pages": pu[i * 8 + c],
                 "kb": pu[i * 8 + c] * 4}
                for i in range(14) for c in range(8)]

    pr = hexblob(txt, "PhysRanges")
    u64s = struct.unpack(f"<{len(pr) // 8}Q", pr) if len(pr) >= 16 \
        else ()
    # pairs of (base_page, page_count); union covers the classic regions
    # (pages 1-159 = low 640K, 1MB+, 4GB+), sum ~= PFN entries.
    phys = [{"range": i // 2, "base_page": u64s[i], "pages": u64s[i + 1],
             "kb": u64s[i + 1] * 4,
             "start_hex": "0x%X" % (u64s[i] * 4096),
             "end_hex": "0x%X" % ((u64s[i] + u64s[i + 1]) * 4096 - 1)}
            for i in range(0, len(u64s) - 1, 2)]

    pool = hexblob(txt, "PoolInfo")
    blocks, pool_n, pool_w2 = [], 0, 0
    if len(pool) >= 8:
        pool_n, pool_w2 = struct.unpack("<2I", pool[:8])
        recs = pool[8:]
        for i in range(len(recs) // 24):
            # 24B records: kernel addr, size-ish, 4-char tag, unknown u32.
            addr, size, tag, extra = struct.unpack(
                "<Q Q 4s I", recs[i * 24:(i + 1) * 24])
            blocks.append({"address_hex": f"0x{addr:X}",
                           "size_bytes": size,
                           "tag": tag.decode("ascii", errors="replace"),
                           "extra_u32": extra})
    bytag = {}
    for b in blocks:
        t = bytag.setdefault(b["tag"], {"tag": b["tag"], "blocks": 0,
                                        "bytes": 0})
        t["blocks"] += 1
        t["bytes"] += b["size_bytes"]

    meta = [
        ("application", root_attrs.get("Application", "")),
        ("architecture", root_attrs.get("Architecture", "")),
        ("pfn_entries", n_pfn),
        ("list_total_pages", sum(lc)),
        ("use_total_pages", sum(uc[:14])),
        ("matrix_total_pages", sum(pu)),
        ("pool_records", len(blocks)),
        ("pool_header_count", pool_n),
        ("pool_header_w2", pool_w2),
        ("pool_tag_bytes", sum(t["bytes"] for t in bytag.values())),
        ("phys_range_count", len(phys)),
        ("phys_total_pages", sum(p["pages"] for p in phys)),
        ("process_count", len(procs)),
        ("file_entries", len(re.findall(r"<File\b", txt))),
    ]
    return {"procs": procs, "mem_list": mem_list, "mem_use": mem_use,
            "page_use": page_use, "phys": phys, "blocks": blocks,
            "bytag": sorted(bytag.values(), key=lambda t: -t["bytes"]),
            "meta": meta}


def write_csv(path, cols, rows):
    with open(path, "w", newline="", encoding="utf-8") as f:
        w = csv.DictWriter(f, fieldnames=cols)
        w.writeheader()
        w.writerows(rows)


def write_lists(path, header, rows):
    with open(path, "w", newline="", encoding="utf-8") as f:
        w = csv.writer(f)
        w.writerow(header)
        w.writerows(rows)


def rmp_to_csvs(src, base):
    d = parse_rmp(src)
    print(f"  {os.path.basename(src)}: {len(d['procs'])} procs, "
          f"{len(d['blocks'])} pool blocks, {len(d['phys'])} ranges")
    pcols = ["name", "pid", "session", "pages", "kb", "private_pages",
             "private_kb"] + [f"{x.lower()}_pages" for x in LOCS
                              if x != "Active"]
    prows = []
    for p in d["procs"]:
        r = {c: p[c] for c in
             ["name", "pid", "session", "pages", "kb", "private_pages"]}
        r["private_kb"] = p["private_pages"] * 4
        for x in LOCS:
            if x != "Active":
                r[f"{x.lower()}_pages"] = p[x]
        prows.append(r)
    write_csv(base + "_processes.csv", pcols, prows)
    write_csv(base + "_memory_by_list.csv", ["list", "pages", "kb"],
              d["mem_list"])
    write_csv(base + "_memory_by_use.csv", ["use", "pages", "kb"],
              d["mem_use"])
    write_csv(base + "_page_use.csv", ["use", "list", "pages", "kb"],
              d["page_use"])
    write_csv(base + "_phys_ranges.csv",
              ["range", "base_page", "pages", "kb", "start_hex", "end_hex"],
              d["phys"])
    write_csv(base + "_pool_blocks.csv",
              ["address_hex", "size_bytes", "tag", "extra_u32"], d["blocks"])
    write_csv(base + "_pool_by_tag.csv", ["tag", "blocks", "bytes"],
              d["bytag"])
    write_csv(base + "_meta.csv", ["key", "value"],
              [{"key": k, "value": v} for k, v in d["meta"]])
    print(f"  wrote {os.path.basename(base)}_*.csv (8 files)")


def mmp_to_csvs(src, base):
    root = _parse_xml_safe(src)
    regions = list(root.iter("Region"))
    if not regions:
        print(f"  skip {src}: no <Region> elements")
        return
    cols = list(regions[0].attrib)
    write_csv(base + ".csv", ["_source"] + cols,
              [dict([("_source", os.path.basename(src))] +
                    [(c, r.attrib.get(c, "")) for c in cols])
               for r in regions])
    snap = root.find(".//Snapshot")
    sa = snap.attrib if snap is not None else {}
    try:
        ts = int(sa.get("Timestamp", "0"))
        iso = datetime.datetime.fromtimestamp(
            (ts - 116444736000000000) // 10000000,
            tz=datetime.UTC).isoformat()
    except (ValueError, OSError, OverflowError):
        iso = ""
    allocs = list(root.iter("Allocation"))
    meta = [("application", root.attrib.get("Application", "")),
            ("version", root.attrib.get("Version", "")),
            ("process", root.attrib.get("Process", "")),
            ("pid", root.attrib.get("PID", "")),
            ("snapshot_timestamp", sa.get("Timestamp", "")),
            ("snapshot_utc", iso),
            ("pagetable_size", sa.get("PageTableSize", "")),
            ("region_count", len(regions)),
            ("allocation_count", len(allocs))]
    write_csv(base + "_meta.csv", ["key", "value"],
              [{"key": k, "value": v} for k, v in meta])
    if allocs:
        acols = sorted({k for a in allocs for k in a.attrib})
        write_csv(base + "_allocations.csv", acols,
                  [{c: a.attrib.get(c, "") for c in acols} for a in allocs])
    print(f"  {os.path.basename(src)}: {len(regions)} regions, "
          f"{len(allocs)} allocs -> {os.path.basename(base)}.csv + _meta")


def vcsv_num(v):
    s = v.replace(",", "")
    return int(s) if s.isdigit() else v


def is_vcsv(src):
    try:
        with open(src, encoding="utf-8-sig", newline="") as f:
            first = next(csv.reader(f), [])
        return bool(first) and first[0] == "Process:"
    except (OSError, UnicodeError):
        return False


def vcsv_to_csvs(src, base):
    with open(src, encoding="utf-8-sig", newline="") as f:
        rows = [r for r in csv.reader(f) if r and any(c.strip() for c in r)]
    meta = {r[0].rstrip(":").lower(): r[1] if len(r) > 1 else ""
            for r in rows[:2]}
    si = next(i for i, r in enumerate(rows) if r[0] == "Type")
    di = next(i for i, r in enumerate(rows) if r[0] == "Address")
    # source lines end with a stray comma -> drop the empty tail column
    shead = rows[si][:-1] if rows[si][-1] == "" else rows[si]
    dhead = rows[di][:-1] if rows[di][-1] == "" else rows[di]
    by_type = [[vcsv_num(v) for v in r[:len(shead)]]
               for r in rows[si + 1:di]]
    det = dhead.index("Details")
    regions = []
    for r in rows[di + 1:]:
        r = r[:len(dhead)]
        addr = r[0]
        regions.append([1 if addr[:1] == " " else 0] +
                       [vcsv_num(v) if j != det else v.strip()
                        for j, v in enumerate([addr.strip()] + r[1:])])
    # note: addr already stripped, so Details lands at same index det
    write_lists(base + "_by_type.csv", shead, by_type)
    write_lists(base + "_regions.csv", ["level"] + dhead, regions)
    write_csv(base + "_meta.csv", ["key", "value"],
              [{"key": "process", "value": meta.get("process", "")},
               {"key": "pid", "value": meta.get("pid", "")},
               {"key": "by_type_rows", "value": len(by_type)},
               {"key": "region_rows", "value": len(regions)},
               {"key": "child_rows",
                "value": sum(r[0] for r in regions)}])
    print(f"  {os.path.basename(src)}: {len(regions)} regions "
          f"({sum(r[0] for r in regions)} child), {len(by_type)} by-type")


def main(argv):
    args, outdir, pause, inputs = argv[1:], None, True, []
    i = 0
    while i < len(args):
        if args[i] == "--outdir":
            outdir, i = args[i + 1], i + 2
        elif args[i] == "--no-pause":
            pause, i = False, i + 1
        else:
            inputs.append(args[i])
            i += 1
    if not inputs:
        sys.exit("usage: mem_to_csv.py INPUT [...] [--outdir DIR] [--no-pause]")
    try:
        for src in inputs:
            low = re.sub(r"\.redacted$", "", src.lower())
            base = os.path.join(outdir or os.path.dirname(src) or ".",
                                os.path.basename(src))
            if low.endswith(".rmp"):
                rmp_to_csvs(src, base)
            elif low.endswith(".mmp"):
                mmp_to_csvs(src, base)
            elif low.endswith(".csv") or is_vcsv(src):
                if is_vcsv(src):
                    vcsv_to_csvs(src, base)
                else:
                    print(f"skip {src}: not a VMMap export")
            else:
                print(f"skip {src}: not .RMP / .mmp / VMMap-CSV")
    finally:
        if pause:
            input("Press Enter to close...")


if __name__ == "__main__":
    main(sys.argv)

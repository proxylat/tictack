#!/usr/bin/env python3
r"""Scrub raw RAMMap (.RMP), VMMap (.mmp / .csv), Procmon CSV, and WPA File IO CSV
exports into public-safe .redacted copies.

Strips user profile paths, hostnames, and non-target processes while preserving
TicTackSv.exe, Corpus.exe, and C:\Windows\ / \\?\Volume{...}\ system paths.
Stdlib only.
"""

import csv
import re
import sys

REDACTED = "[REDACTED]"
DEFAULT_KEEP = {"tictacksv.exe", "corpus.exe"}


def scrub_rmp(lines, keep):
    out, skipping, kept, dropped_files = [], False, 0, 0
    for line in lines:
        if "<File " in line:
            dropped_files += 1
            continue
        m = re.search(r"<Process\b", line)
        if m is not None and "</Process>" not in line:
            nm = re.search(r'\bName="([^"]*)"', line)
            name = (nm.group(1) if nm else "").split(" (")[0].lower()
            skipping = name not in keep
            if not skipping:
                line = re.sub(r'\bKey="[^"]*"', f'Key="{REDACTED}"', line)
                line = re.sub(r'\bProcessId="[^"]*"', f'ProcessId="{REDACTED}"', line)
                kept += 1
        elif m is not None:
            nm = re.search(r'\bName="([^"]*)"', line)
            name = (nm.group(1) if nm else "").split(" (")[0].lower()
            if name not in keep:
                continue
            line = re.sub(r'\bKey="[^"]*"', f'Key="{REDACTED}"', line)
            line = re.sub(r'\bProcessId="[^"]*"', f'ProcessId="{REDACTED}"', line)
            kept += 1
        elif "</Process>" in line and skipping:
            skipping = False
            continue
        if skipping:
            continue
        out.append(line)
    print(f"  kept {kept} processes {sorted(keep)}, dropped {dropped_files} <File> entries")
    return out


def scrub_mmp(txt):
    def proc(m):
        v = m.group(1).replace("&quot;", '"').strip('"')
        return f'Process="&quot;{REDACTED}\\' + v.rsplit("\\", 1)[-1] + '&quot;"'
    txt, _ = re.subn(r'\bProcess="((?:\\"|[^"])*)"', proc, txt, count=1)
    txt, _ = re.subn(
        r'Details="(?![Cc]:\\[Ww][Ii][Nn][Dd][Oo][Ww][Ss](\\|"))[A-Za-z]:\\[^"]*"',
        'Details=""', txt
    )
    return txt


def redact_path_value(v):
    if not v:
        return v
    low = v.lower()
    if low.startswith("c:\\windows") or low.startswith("\\\\?\\volume{"):
        return v
    if re.match(r"^(?:[A-Za-z]:\\|\\\\[^\\]+\\)", v):
        # Preserve only the filename for non-system paths
        leaf = v.rstrip("\\/").rsplit("\\", 1)[-1].rsplit("/", 1)[-1]
        return f"{REDACTED}\\{leaf}" if leaf else REDACTED
    return v


def scrub_vcsv(src, dst):
    with open(src, encoding="utf-8-sig", newline="") as f:
        rows = list(csv.reader(f))
    di = next((i for i, r in enumerate(rows) if r and r[0].strip() == "Address"), None)
    if di is None:
        sys.exit(f"error: no detail section in {src}")
    det = rows[di].index("Details")
    for r in rows[di + 1:]:
        if len(r) > det:
            r[det] = redact_path_value(r[det]) if re.match(r"[A-Za-z]:\\", r[det]) and not r[det].lower().startswith("c:\\windows") else r[det]
    with open(dst, "w", encoding="utf-8", newline="") as f:
        csv.writer(f).writerows(rows)


def scrub_procmon_or_wpa_csv(src, dst, keep):
    with open(src, encoding="utf-8-sig", newline="") as f:
        rows = list(csv.reader(f))
    if not rows:
        with open(dst, "w", encoding="utf-8", newline="") as f:
            pass
        return
    header = rows[0]
    proc_cols = [i for i, h in enumerate(header) if h.strip().lower() in ("process name", "process", "new process", "creating process")]
    path_cols = [i for i, h in enumerate(header) if any(k in h.strip().lower() for k in ("path", "file name", "detail"))]
    pid_cols = [i for i, h in enumerate(header) if h.strip().lower() in ("pid", "processid", "tid")]

    out = [header]
    for r in rows[1:]:
        if proc_cols:
            pname = " ".join(r[i] for i in proc_cols if i < len(r)).lower()
            if not any(k in pname for k in keep):
                continue
        new_r = list(r)
        for i in path_cols:
            if i < len(new_r):
                new_r[i] = redact_path_value(new_r[i])
        for i in pid_cols:
            if i < len(new_r) and new_r[i]:
                new_r[i] = REDACTED
        out.append(new_r)

    with open(dst, "w", encoding="utf-8", newline="") as f:
        csv.writer(f).writerows(out)
    print(f"  scrubbed CSV: kept {len(out)-1}/{len(rows)-1} rows")


def kind_of(src):
    low = src.lower()
    if low.endswith(".rmp"):
        return "rmp"
    if low.endswith(".mmp"):
        return "mmp"
    if low.endswith(".csv"):
        try:
            with open(src, encoding="utf-8-sig", newline="") as f:
                first = next(csv.reader(f), [])
            if first and first[0] == "Process:":
                return "vcsv"
            if first:
                return "tablecsv"
        except (OSError, UnicodeError):
            pass
    return None


def main(argv):
    args = argv[1:]
    if not args or "-h" in args or "--help" in args:
        sys.exit("usage: scrub.py INPUT [...] [--keep exe1[,exe2...]] [--out OUT] [--no-pause]")
    keep, out, pause, inputs, i = set(), None, True, [], 0
    while i < len(args):
        if args[i] == "--keep":
            keep = {k.strip().lower() for k in args[i + 1].split(",") if k.strip()}
            i += 2
        elif args[i] == "--out":
            out, i = args[i + 1], i + 2
        elif args[i] == "--no-pause":
            pause, i = False, i + 1
        else:
            inputs.append(args[i])
            i += 1
    if not inputs:
        sys.exit("error: no input files")
    if out is not None and len(inputs) > 1:
        sys.exit("error: --out needs exactly one input file")
    if not keep:
        keep = set(DEFAULT_KEEP)
    try:
        for src in inputs:
            kind = kind_of(src)
            if kind is None:
                print(f"skip {src}: unsupported format")
                continue
            dst = out or src + ".redacted"
            if kind == "rmp":
                with open(src, encoding="utf-8", errors="replace", newline="") as f:
                    lines = f.read().splitlines(keepends=True)
                with open(dst, "w", encoding="utf-8", newline="") as f:
                    f.writelines(scrub_rmp(lines, keep))
            elif kind == "mmp":
                with open(src, encoding="utf-8", errors="replace", newline="") as f:
                    txt = f.read()
                with open(dst, "w", encoding="utf-8", newline="") as f:
                    f.write(scrub_mmp(txt))
            elif kind == "vcsv":
                scrub_vcsv(src, dst)
            else:
                scrub_procmon_or_wpa_csv(src, dst, keep)
            print(f"  wrote {dst}")
    finally:
        if pause:
            input("Press Enter to close...")


if __name__ == "__main__":
    main(sys.argv)

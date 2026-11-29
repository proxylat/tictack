#!/usr/bin/env python3
"""Objective performance & quality summarizer for TicTack and Corpus.

Parses public CI and optional Lab artifacts in a run directory, prints
Nsight-style aligned ASCII summary tables, and writes SUMMARY.md +
perf-summary.json. Stdlib only.
"""

import argparse
import csv
import datetime
import json
import math
import os
import re
import statistics
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

METRIC_RE = re.compile(r"\[PERF_METRIC\]\s*(\{.*\})")


def load_json(path):
    try:
        with open(path, encoding="utf-8", errors="replace") as f:
            return json.load(f)
    except (OSError, json.JSONDecodeError):
        return None


def fmt_num(val, decimals=1, na="n/a"):
    if val is None:
        return na
    if isinstance(val, str):
        return val
    return f"{val:.{decimals}f}"


def fmt_int(val, na="n/a"):
    if val is None:
        return na
    return f"{int(round(val))}"


def fmt_signed_int(val, na="n/a"):
    if val is None:
        return na
    v = int(round(val))
    return f"+{v}" if v >= 0 else f"{v}"


def render_table(title, headers, rows, right_align=None):
    right_align = set(right_align or ())
    widths = [len(h) for h in headers]
    str_rows = []
    for r in rows:
        sr = [str(c) for c in r]
        for i, c in enumerate(sr):
            if i < len(widths):
                widths[i] = max(widths[i], len(c))
        str_rows.append(sr)

    def fmt_cell(i, val):
        return val.rjust(widths[i]) if i in right_align else val.ljust(widths[i])

    lines = [f" ** {title}:", ""]
    lines.append(" " + "  ".join(fmt_cell(i, h) for i, h in enumerate(headers)))
    lines.append(" " + "  ".join("-" * widths[i] for i in range(len(headers))))
    for sr in str_rows:
        lines.append(" " + "  ".join(fmt_cell(i, sr[i]) for i in range(len(headers))))
    lines.append("")
    return "\n".join(lines)


def render_gfm_table(title, headers, rows, right_align=None):
    right_align = set(right_align or ())
    lines = [f"### {title}", ""]
    lines.append("| " + " | ".join(str(h) for h in headers) + " |")
    sep = ["---:" if i in right_align else ":---" for i in range(len(headers))]
    lines.append("| " + " | ".join(sep) + " |")
    for r in rows:
        lines.append("| " + " | ".join(str(c).replace("|", "\\|") for c in r) + " |")
    lines.append("")
    return "\n".join(lines)


def parse_counters_json(path):
    """Extract System.Runtime, TicTack, and Corpus summary metrics from dotnet-counters JSON."""
    data = load_json(path)
    if not data:
        return {}
    events = data.get("Events") if isinstance(data, dict) else None
    if not events:
        return {}
    by_key = {}
    for ev in events:
        prov = ev.get("provider", "")
        name = ev.get("name", "")
        tags = ev.get("tags", "")
        val = ev.get("value")
        if val is None:
            continue
        try:
            fval = float(val)
        except (TypeError, ValueError):
            continue
        key = f"{name}|{tags}" if tags else name
        by_key.setdefault((prov, key), []).append(fval)

    out = {"providers": sorted({p for p, _ in by_key}), "counters": {}}
    for (prov, name), vals in by_key.items():
        if not vals:
            continue
        out["counters"][f"{prov}/{name}"] = {
            "first": vals[0],
            "last": vals[-1],
            "min": min(vals),
            "max": max(vals),
            "avg": sum(vals) / len(vals),
            "sum": sum(vals),
            "samples": len(vals),
        }
    return out


def parse_gcstats(path):
    """Parse dotnet-gcstats output for GC pause count, max pause ms, and AllocLarge triggers."""
    if not os.path.isfile(path):
        return None
    txt = Path(path).read_text(encoding="utf-8", errors="replace")
    blocks = txt.split("_______#")
    pauses = []
    alloc_large = 0
    gen_counts = [0, 0, 0]
    for b in blocks[1:]:
        m_gen = re.search(r"Generation:\s*([012])", b)
        if m_gen:
            gen_counts[int(m_gen.group(1))] += 1
        m_pause = re.search(r"Pause(?:Time|Duration)?(?:\(ms\))?:\s*([\d.]+)", b, re.IGNORECASE)
        if m_pause:
            pauses.append(float(m_pause.group(1)))
        if "AllocLarge" in b:
            alloc_large += 1
    return {
        "events": max(0, len(blocks) - 1),
        "gen0": gen_counts[0],
        "gen1": gen_counts[1],
        "gen2": gen_counts[2],
        "max_pause_ms": max(pauses) if pauses else 0.0,
        "total_pause_ms": sum(pauses),
        "alloc_large_triggers": alloc_large,
    }


def parse_gcdump_report(path):
    """Extract Total Size (bytes) from `dotnet-gcdump report` text."""
    if not os.path.isfile(path):
        return None
    txt = Path(path).read_text(encoding="utf-8", errors="replace")
    m = re.search(r"^\s*([\d,]+)\s+Total\b", txt, re.MULTILINE)
    if m:
        return int(m.group(1).replace(",", ""))
    total = 0
    found = False
    for line in txt.splitlines():
        m2 = re.match(r"^\s*([\d,]+)\s+([\d,]+)\s+\S+", line)
        if m2 and "Bytes" not in line and "Total" not in line:
            total += int(m2.group(1).replace(",", ""))
            found = True
    return total if found else None


def parse_pstacks(path):
    """Summarize merged stacks count and Monitor/Wait contention markers."""
    if not os.path.isfile(path):
        return None
    txt = Path(path).read_text(encoding="utf-8", errors="replace")
    threads = 0
    for m in re.finditer(r"^\s*~~\s*(\d+)\s+threads?", txt, re.MULTILINE | re.IGNORECASE):
        threads += int(m.group(1))
    if threads == 0:
        threads = len(re.findall(r"^\s*==+\s*\d+", txt, re.MULTILINE))
    contention = len(re.findall(r"Monitor\.Enter|WaitOne|WaitHandle", txt))
    return {"threads": threads, "contention_frames": contention}


def parse_os_threads(path):
    """Parse Linux `ps -L` or Windows `Get-Process.Threads` snapshot."""
    if not os.path.isfile(path):
        return None
    lines = [l.strip() for l in Path(path).read_text(encoding="utf-8", errors="replace").splitlines() if l.strip()]
    if len(lines) <= 1:
        return None
    states = {}
    for l in lines[1:]:
        parts = l.split()
        if len(parts) >= 2:
            st = parts[1]
            states[st] = states.get(st, 0) + 1
    top = ", ".join(f"{k}:{v}" for k, v in sorted(states.items(), key=lambda x: -x[1])[:3])
    return {"os_threads": max(0, len(lines) - 1), "top_states": top}


def parse_dotnet_stack(path):
    """Extract thread count and top managed frame from `dotnet-stack report`."""
    if not os.path.isfile(path):
        return None
    txt = Path(path).read_text(encoding="utf-8", errors="replace")
    headers = re.findall(r"^\s*Thread\s+\(0x[0-9a-fA-F]+\)|^\s*#\d+\s+", txt, re.MULTILINE)
    frames = []
    for line in txt.splitlines():
        s = line.strip()
        if ("TicTack." in s or "Corpus." in s) and not s.startswith("Thread"):
            frames.append(s.split("(")[0].strip())
    top_frame = frames[0] if frames else ""
    if len(top_frame) > 48:
        top_frame = "..." + top_frame[-45:]
    return {"stack_threads": len(headers), "top_frame": top_frame}


def parse_perf_metrics(run_dir):
    """Parse [PERF_METRIC] {...} lines across *-perf-tests.log files."""
    metrics = []
    for p in sorted(Path(run_dir).glob("*-perf-tests*.log")):
        for line in p.read_text(encoding="utf-8", errors="replace").splitlines():
            m = METRIC_RE.search(line)
            if m:
                try:
                    metrics.append(json.loads(m.group(1)))
                except json.JSONDecodeError:
                    pass
    return metrics


def parse_perf_stat_csv(path):
    """Parse `perf stat -x,` output for hardware cycles, instructions, cache-misses."""
    if not os.path.isfile(path):
        return {}
    out = {}
    for line in Path(path).read_text(encoding="utf-8", errors="replace").splitlines():
        if not line or line.startswith("#"):
            continue
        parts = line.split(",")
        if len(parts) >= 3:
            val_s, _, event = parts[0].strip(), parts[1].strip(), parts[2].strip()
            try:
                out[event] = float(val_s)
            except ValueError:
                pass
    return out


def _wpa_float(val):
    if not val:
        return 0.0
    try:
        return float(str(val).replace(",", "").strip())
    except ValueError:
        return 0.0


def _wpa_proc(raw):
    s = (raw or "").strip()
    if " (" in s:
        s = s.split(" (", 1)[0].strip()
    return s


def parse_wpa_csvs(wpa_dir):
    """Extract per-process metrics and top CPU hotspots from exported WPA CSVs."""
    import csv as _csv
    d = Path(wpa_dir)
    if not d.is_dir():
        return {}
    summary = {"tables": [], "processes": {}, "cpu_hotspots": []}
    procs = {}

    def get_p(name):
        p = _wpa_proc(name)
        if not p:
            return None
        return procs.setdefault(p, {
            "cpu_ms": 0.0, "wait_ms": 0.0,
            "file_ops": 0, "file_mb": 0.0,
            "disk_ops": 0, "disk_mb": 0.0,
            "hard_faults": 0, "handles": 0,
            "commit_mb": 0.0, "valloc_mb": 0.0, "refset_mb": 0.0,
        })

    hotspots = {}
    for f in sorted(list(d.glob("*.csv")) + list(d.glob("*.csv.redacted"))):
        name_l = f.name.lower()
        rows_n = 0
        try:
            with open(f, encoding="utf-8-sig", errors="replace", newline="") as fp:
                reader = _csv.DictReader(fp)
                for row in reader:
                    rows_n += 1
                    if "cpu_usage_(precise)" in name_l:
                        st = get_p(row.get("New Process"))
                        if st:
                            st["cpu_ms"] += _wpa_float(row.get("CPU Usage (in view) (ms)"))
                            # Waits column header may have encoding variance on µs
                            w_key = next((k for k in row if k and k.startswith("Waits (")), None)
                            if w_key:
                                st["wait_ms"] += _wpa_float(row.get(w_key)) / 1000.0
                    elif "cpu_usage_(sampled)" in name_l:
                        p = _wpa_proc(row.get("Process"))
                        stack = (row.get("Stack") or "").strip()
                        w_ms = _wpa_float(row.get("Weight (in view) (ms)"))
                        if p and stack and stack != "n/a" and w_ms > 0:
                            leaf = stack.rsplit("/", 1)[-1].strip()
                            if len(leaf) > 64:
                                leaf = leaf[:61] + "..."
                            hotspots[(p, leaf)] = hotspots.get((p, leaf), 0.0) + w_ms
                    elif "file_i_o" in name_l:
                        st = get_p(row.get("Process"))
                        if st:
                            st["file_ops"] += int(_wpa_float(row.get("Count")) or 1)
                            st["file_mb"] += _wpa_float(row.get("Size (B)")) / 1048576.0
                    elif "disk_usage" in name_l:
                        st = get_p(row.get("Process"))
                        if st:
                            st["disk_ops"] += int(_wpa_float(row.get("Count")) or 1)
                            st["disk_mb"] += _wpa_float(row.get("Size (B)")) / 1048576.0
                    elif "hard_faults" in name_l:
                        st = get_p(row.get("Process"))
                        if st:
                            st["hard_faults"] += int(_wpa_float(row.get("Count")) or 1)
                    elif "handles_outstanding" in name_l:
                        st = get_p(row.get("Creating Process"))
                        if st:
                            st["handles"] += int(_wpa_float(row.get("Count")) or 1)
                    elif "total_commit" in name_l:
                        st = get_p(row.get("Process"))
                        if st:
                            st["commit_mb"] += _wpa_float(row.get("Size (MB)"))
                    elif "virtual_allocations" in name_l:
                        st = get_p(row.get("Process"))
                        if st:
                            st["valloc_mb"] += _wpa_float(row.get("Committed Actual (B)")) / 1048576.0
                    elif "reference_set" in name_l:
                        st = get_p(row.get("Process"))
                        if st:
                            st["refset_mb"] += _wpa_float(row.get("Impact Size (Process View) (MB)"))
            summary["tables"].append({"file": f.name, "rows": rows_n})
        except OSError:
            pass

    for p, st in procs.items():
        summary["processes"][p] = {
            k: (round(v, 1) if isinstance(v, float) else v) for k, v in st.items()
        }
    summary["cpu_hotspots"] = [
        {"process": p, "frame": fr, "weight_ms": round(w, 1)}
        for (p, fr), w in sorted(hotspots.items(), key=lambda kv: kv[1], reverse=True)[:8]
    ]
    return summary


def parse_procmon_csv(run_dir):
    """Aggregate scrubbed Procmon CSV by (Process, Operation): calls, errors, avg us, total ms."""
    import csv as _csv
    cand = [
        Path(run_dir) / "procmon.csv.redacted",
        Path(run_dir) / "procmon_redacted.csv",
        Path(run_dir) / "bare" / "procmon.csv.redacted",
        Path(run_dir) / "bare" / "procmon_redacted.csv",
    ]
    src = next((p for p in cand if p.is_file()), None)
    if src is None:
        return []
    agg = {}
    try:
        with open(src, encoding="utf-8-sig", newline="") as fp:
            reader = _csv.DictReader(fp)
            for row in reader:
                proc = (row.get("Process Name") or "").strip()
                op = (row.get("Operation") or "").strip()
                if not proc or not op:
                    continue
                res = (row.get("Result") or "").strip().upper()
                dur_s = (row.get("Duration") or "").strip()
                try:
                    dur_ms = float(dur_s) * 1000.0 if dur_s else 0.0
                except ValueError:
                    dur_ms = 0.0
                key = (proc, op)
                st = agg.get(key)
                if st is None:
                    st = [0, 0, 0.0]
                    agg[key] = st
                st[0] += 1
                if res and res != "SUCCESS":
                    st[1] += 1
                st[2] += dur_ms
    except OSError:
        return []
    rows = []
    for (proc, op), (calls, errs, tot_ms) in sorted(agg.items(), key=lambda kv: kv[1][0], reverse=True)[:15]:
        avg_us = (tot_ms * 1000.0 / calls) if calls else 0.0
        rows.append({
            "process": proc,
            "operation": op,
            "calls": calls,
            "errors": errs,
            "avg_us": round(avg_us, 1),
            "total_ms": round(tot_ms, 2),
        })
    return rows


def compute_stats(samples_ms, fallback_ms):
    vals = [float(x) for x in samples_ms if x is not None] if samples_ms else [float(fallback_ms)]
    if not vals:
        vals = [0.0]
    total = sum(vals)
    avg = total / len(vals)
    med = statistics.median(vals)
    mn = min(vals)
    mx = max(vals)
    sd = statistics.stdev(vals) if len(vals) > 1 else 0.0
    return {
        "calls": len(vals),
        "total_ms": round(total, 2),
        "avg_ms": round(avg, 2),
        "med_ms": round(med, 2),
        "min_ms": round(mn, 2),
        "max_ms": round(mx, 2),
        "stddev_ms": round(sd, 2),
    }


def enrich_workload(w, run_dir):
    """Attach dotnet-counters, gcstats, gcdump delta, pstacks, and stats to a workload entry."""
    wid = w.get("id", w.get("name", "unknown"))
    samples = w.get("samples_ms") or ([w["elapsed_ms"]] if "elapsed_ms" in w else [])
    stats = compute_stats(samples, w.get("elapsed_ms", 0.0))
    w["stats"] = stats

    c_path = Path(run_dir) / f"{wid}-counters.json"
    counters = parse_counters_json(c_path) if c_path.is_file() else {}
    rt = counters.get("counters", {})

    gcstats = parse_gcstats(Path(run_dir) / f"{wid}-gcstats.txt")
    base_heap = parse_gcdump_report(Path(run_dir) / f"{wid}-gcdump-base.txt")
    after_heap = parse_gcdump_report(Path(run_dir) / f"{wid}-gcdump-after.txt")
    heap_delta_kb = None
    if base_heap is not None and after_heap is not None:
        heap_delta_kb = (after_heap - base_heap) / 1024.0

    pstacks = parse_pstacks(Path(run_dir) / f"{wid}-pstacks.txt")
    os_threads = parse_os_threads(Path(run_dir) / f"{wid}-threads.txt")
    stack_info = parse_dotnet_stack(Path(run_dir) / f"{wid}-stack.txt")

    def c_val(prov, name, field="last"):
        entry = rt.get(f"{prov}/{name}")
        return entry.get(field) if entry else None

    g0 = c_val("System.Runtime", "dotnet.gc.collections ({collection} / 1 sec)|gc.heap.generation=gen0", "sum")
    g1 = c_val("System.Runtime", "dotnet.gc.collections ({collection} / 1 sec)|gc.heap.generation=gen1", "sum")
    g2 = c_val("System.Runtime", "dotnet.gc.collections ({collection} / 1 sec)|gc.heap.generation=gen2", "sum")
    if g0 is None:
        g0 = c_val("System.Runtime", "gen-0-gc-count", "sum")
    if g1 is None:
        g1 = c_val("System.Runtime", "gen-1-gc-count", "sum")
    if g2 is None:
        g2 = c_val("System.Runtime", "gen-2-gc-count", "sum")
    if gcstats and gcstats["events"] > 0:
        g0 = gcstats["gen0"] if g0 is None else max(g0, gcstats["gen0"])
        g1 = gcstats["gen1"] if g1 is None else max(g1, gcstats["gen1"])
        g2 = gcstats["gen2"] if g2 is None else max(g2, gcstats["gen2"])

    gc_pause_pct = c_val("System.Runtime", "time-in-gc", "max")
    if gc_pause_pct is None:
        pause_s = c_val("System.Runtime", "dotnet.gc.pause.time (s / 1 sec)", "sum")
        if pause_s is not None and stats["total_ms"] > 0:
            gc_pause_pct = 100.0 * (pause_s * 1000.0) / stats["total_ms"]
    if gc_pause_pct is None and gcstats and stats["total_ms"] > 0:
        gc_pause_pct = 100.0 * gcstats["total_pause_ms"] / stats["total_ms"]

    tp_threads = c_val("System.Runtime", "dotnet.thread_pool.thread.count ({thread} / 1 sec)", "max")
    if tp_threads is None:
        tp_threads = c_val("System.Runtime", "threadpool-thread-count", "max")
    tp_queue = c_val("System.Runtime", "dotnet.thread_pool.queue.length ({work_item} / 1 sec)", "max")
    if tp_queue is None:
        tp_queue = c_val("System.Runtime", "threadpool-queue-length", "max")
    contentions = c_val("System.Runtime", "dotnet.monitor.lock_contentions ({contention} / 1 sec)", "sum")
    if contentions is None:
        contentions = c_val("System.Runtime", "monitor-lock-contention-count", "sum")

    w["telemetry"] = {
        "providers": counters.get("providers", []),
        "gc_gen0": int(g0) if g0 is not None else None,
        "gc_gen1": int(g1) if g1 is not None else None,
        "gc_gen2": int(g2) if g2 is not None else None,
        "gc_pause_pct": round(gc_pause_pct, 2) if gc_pause_pct is not None else None,
        "gcstats_events": gcstats["events"] if gcstats else None,
        "gcstats_alloc_large": gcstats["alloc_large_triggers"] if gcstats else None,
        "heap_delta_kb": round(heap_delta_kb, 1) if heap_delta_kb is not None else None,
        "pstacks_threads": pstacks["threads"] if pstacks else None,
        "pstacks_contention": pstacks["contention_frames"] if pstacks else None,
        "os_threads": os_threads["os_threads"] if os_threads else None,
        "thread_states": os_threads["top_states"] if os_threads else None,
        "tp_threads_max": int(tp_threads) if tp_threads is not None else None,
        "tp_queue_max": int(tp_queue) if tp_queue is not None else None,
        "lock_contentions": int(contentions) if contentions is not None else None,
        "top_managed_frame": stack_info["top_frame"] if stack_info else None,
        "counters": rt,
    }
    return w


def build_summary(run_dir):
    run_dir = Path(run_dir)
    bare_dir = run_dir / "bare" if (run_dir / "bare").is_dir() else run_dir
    meta = load_json(bare_dir / "meta.json") or load_json(run_dir / "meta.json") or {}
    workloads = load_json(bare_dir / "workloads.json") or load_json(run_dir / "workloads.json") or []
    quality = load_json(bare_dir / "quality.json") or load_json(run_dir / "quality.json") or {}
    perf_stat = parse_perf_stat_csv(run_dir / "perf-stat.csv") or parse_perf_stat_csv(bare_dir / "perf-stat.csv")
    unit_metrics = parse_perf_metrics(bare_dir)
    wpa = parse_wpa_csvs(bare_dir / "wpa_csv") or parse_wpa_csvs(run_dir / "wpa_csv")
    battle = load_json(bare_dir / "battle-test-w11-timings.json") or load_json(run_dir / "battle-test-w11-timings.json") or []

    enriched = [enrich_workload(w, bare_dir) for w in workloads]
    for bw in battle:
        enriched.append(enrich_workload(bw, bare_dir))

    tictack_rows = [w for w in enriched if w.get("target") == "TicTackSv" and w.get("phase") != "idle"]
    corpus_rows = [w for w in enriched if w.get("target") == "Corpus" and w.get("phase") != "idle"]

    tt_total = sum(w["stats"]["total_ms"] for w in tictack_rows) or 1.0
    cp_total = sum(w["stats"]["total_ms"] for w in corpus_rows) or 1.0

    footprint_table_rows = []
    for w in enriched:
        t = w["telemetry"]
        gc_str = (
            f"{t['gc_gen0']}/{t['gc_gen1']}/{t['gc_gen2']}"
            if t["gc_gen0"] is not None
            else "n/a"
        )
        cycles = w.get("cycles_delta")
        if cycles is None and w.get("id") == "lab-perf" and "cycles" in perf_stat:
            cycles = int(perf_stat["cycles"])
        footprint_table_rows.append([
            fmt_num(w.get("cpu_1c_pct"), 1),
            fmt_num(w.get("cpu_all_pct"), 1),
            fmt_int(cycles),
            fmt_num(w.get("private_mb"), 1),
            fmt_num(w.get("peak_ws_mb"), 1),
            fmt_num(w.get("io_rate_mbps"), 1),
            gc_str,
            fmt_num(t["gc_pause_pct"], 2),
            fmt_signed_int(t["heap_delta_kb"]),
            fmt_int(w.get("handles")),
            fmt_int(w.get("threads") or t["pstacks_threads"]),
            f"{w.get('target', '?')} ({w.get('name', '?')})",
        ])

    tictack_table_rows = []
    for w in sorted(tictack_rows, key=lambda x: -x["stats"]["total_ms"]):
        s = w["stats"]
        pct = 100.0 * s["total_ms"] / tt_total
        tictack_table_rows.append([
            fmt_num(pct, 1),
            fmt_num(s["total_ms"], 1),
            str(s["calls"]),
            fmt_num(s["avg_ms"], 1),
            fmt_num(s["med_ms"], 1),
            fmt_num(s["min_ms"], 1),
            fmt_num(s["max_ms"], 1),
            fmt_num(s["stddev_ms"], 1),
            fmt_num(w.get("mbps"), 1),
            f"{w['io_ampl']:.2f}x" if w.get("io_ampl") is not None else "n/a",
            w.get("name", "?"),
        ])

    corpus_table_rows = []
    for w in sorted(corpus_rows, key=lambda x: -x["stats"]["total_ms"]):
        s = w["stats"]
        pct = 100.0 * s["total_ms"] / cp_total
        corpus_table_rows.append([
            fmt_num(pct, 1),
            fmt_num(s["total_ms"], 1),
            str(s["calls"]),
            fmt_num(s["avg_ms"], 1),
            fmt_num(s["med_ms"], 1),
            fmt_num(s["min_ms"], 1),
            fmt_num(s["max_ms"], 1),
            fmt_num(s["stddev_ms"], 1),
            fmt_num(w.get("mbps"), 1),
            fmt_num(w.get("ratio_pct"), 1),
            w.get("name", "?"),
        ])

    unit_rows = [
        [m.get("suite", "?"), m.get("name", "?"), fmt_num(m.get("value"), 2), m.get("unit", "")]
        for m in unit_metrics
    ]

    q_rows = [
        ["Build warnings (TicTack+Corpus)", str(quality.get("build_warnings", "n/a")),
         "PASS" if quality.get("build_warnings") == 0 else "FAIL"],
        ["Unit + Soak tests failed", str(quality.get("tests_failed", "n/a")),
         "PASS" if quality.get("tests_failed") == 0 else "FAIL"],
        ["semgrep r/csharp (src+corpus)", str(quality.get("semgrep_findings", "n/a")),
         "TRACKED" if quality.get("semgrep_findings") is not None else "SKIP"],
        ["ast-grep scan (rules/)", str(quality.get("ast_grep_findings", "n/a")),
         "SKIP" if quality.get("ast_grep_findings") is None else ("PASS" if quality.get("ast_grep_findings") == 0 else "FAIL")],
        ["ripwire --quality-delta gating", str(quality.get("ripwire_gating", "n/a")),
         "PASS" if quality.get("ripwire_gating") in (0, "0", None) else "WARN"],
    ]

    header = (
        f"# TicTack & Corpus Performance Summary — {meta.get('timestamp', datetime.datetime.now(datetime.timezone.utc).isoformat())}\n\n"
        f"- os: `{meta.get('os', sys.platform)}` | mode: `{meta.get('mode', 'ci')}` | "
        f"git_sha: `{meta.get('git_sha', 'unknown')}` | cpus: `{meta.get('cpus', os.cpu_count())}` | "
        f"pmu: `{meta.get('pmu', 'off')}` | cache_dropped: `{meta.get('cache_dropped', False)}`\n"
    )
    tables = []
    if footprint_table_rows:
        tables.append((
            "Binary Footprint Summary (binary_footprint_sum)",
            ["CPU 1c (%)", "CPU All (%)", "Cycles Delta", "Private (MB)", "Peak WS (MB)", "IO (MB/s)",
             "GC 0/1/2", "GC Pause%", "Heap Delta (KB)", "Handles", "Threads", "Target / Phase"],
            footprint_table_rows,
            {0, 1, 2, 3, 4, 5, 7, 8, 9, 10},
        ))
    if tictack_table_rows:
        tables.append((
            "TicTack File Sync Summary (tictack_subsystem_sum)",
            ["Time (%)", "Total (ms)", "Calls", "Avg (ms)", "Med (ms)", "Min (ms)",
             "Max (ms)", "StdDev (ms)", "MB/s", "IO Ampl", "Name"],
            tictack_table_rows,
            {0, 1, 2, 3, 4, 5, 6, 7, 8, 9},
        ))
    if corpus_table_rows:
        tables.append((
            "Corpus VSS / NTFS / Export Summary (corpus_subsystem_sum)",
            ["Time (%)", "Total (ms)", "Calls", "Avg (ms)", "Med (ms)", "Min (ms)",
             "Max (ms)", "StdDev (ms)", "MiB/s", "Ratio%", "Name"],
            corpus_table_rows,
            {0, 1, 2, 3, 4, 5, 6, 7, 8, 9},
        ))
    threads_rows = []
    for w in enriched:
        t = w["telemetry"]
        tot = w.get("threads") or t.get("os_threads") or t.get("pstacks_threads")
        if tot is None and t.get("tp_threads_max") is None and not t.get("top_managed_frame"):
            continue
        threads_rows.append([
            fmt_int(tot),
            fmt_int(t.get("tp_threads_max")),
            fmt_int(t.get("tp_queue_max")),
            fmt_int(t.get("lock_contentions")),
            t.get("thread_states") or "n/a",
            t.get("top_managed_frame") or "n/a",
            f"{w.get('target', '?')} ({w.get('name', '?')})",
        ])
    if threads_rows:
        tables.append((
            "Threads Usage Summary (threads_usage_sum)",
            ["Total", "TP Threads", "TP Queue", "Contentions", "Top States/Waits", "Top Managed Frame", "Target / Phase"],
            threads_rows,
            {0, 1, 2, 3},
        ))
    if perf_stat:
        cyc = perf_stat.get("cycles")
        ins = perf_stat.get("instructions")
        ipc = (ins / cyc) if cyc and ins else None
        pmu_rows = [[
            fmt_int(cyc),
            fmt_int(ins),
            fmt_num(ipc, 2),
            fmt_int(perf_stat.get("cache-misses")),
            fmt_int(perf_stat.get("branch-misses")),
            fmt_int(perf_stat.get("context-switches")),
        ]]
        tables.append((
            "Hardware PMU Summary (linux_pmu_sum)",
            ["Cycles", "Instructions", "IPC", "Cache Misses", "Branch Misses", "Ctx Switches"],
            pmu_rows,
            {0, 1, 2, 3, 4, 5},
        ))
    if wpa.get("processes"):
        wpa_p_rows = []
        for pname, st in sorted(wpa["processes"].items()):
            wpa_p_rows.append([
                fmt_num(st["cpu_ms"], 1),
                fmt_num(st["wait_ms"], 1),
                fmt_int(st["file_ops"]),
                fmt_num(st["file_mb"], 1),
                fmt_int(st["disk_ops"]),
                fmt_num(st["disk_mb"], 1),
                fmt_int(st["hard_faults"]),
                fmt_int(st["handles"]),
                fmt_num(st["commit_mb"], 1),
                fmt_num(st["valloc_mb"], 1),
                fmt_num(st["refset_mb"], 1),
                pname,
            ])
        tables.append((
            "WPA Process Metrics Summary (wpa_process_sum)",
            ["CPU (ms)", "Wait (ms)", "File Ops", "File (MB)", "Disk Ops", "Disk (MB)", "HardFlt", "Handles", "Commit (MB)", "VAlloc (MB)", "RefSet (MB)", "Process"],
            wpa_p_rows,
            {0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10},
        ))
    if wpa.get("cpu_hotspots"):
        tables.append((
            "WPA Top CPU Sampled Hotspots (wpa_cpu_hotspots_sum)",
            ["Weight (ms)", "Process", "Leaf Frame"],
            [[fmt_num(h["weight_ms"], 1), h["process"], h["frame"]] for h in wpa["cpu_hotspots"]],
            {0},
        ))
    procmon_rows = parse_procmon_csv(run_dir)
    if procmon_rows:
        tables.append((
            "Procmon Syscall Summary (procmon_sum)",
            ["Calls", "Non-OK", "Avg (us)", "Total (ms)", "Process", "Operation"],
            [[str(r["calls"]), str(r["errors"]), fmt_num(r["avg_us"], 1), fmt_num(r["total_ms"], 2), r["process"], r["operation"]] for r in procmon_rows],
            {0, 1, 2, 3},
        ))
    if unit_rows:
        tables.append((
            "Unit Perf Invariants Summary (unit_perf_sum)",
            ["Suite", "Metric", "Value", "Unit"],
            unit_rows,
            {2},
        ))
    tables.append((
        "Code Quality & Static Gate Summary (code_quality_sum)",
        ["Check", "Result", "Status"],
        q_rows,
        {1},
    ))

    summary_md = "\n".join([header] + [render_gfm_table(*t) for t in tables])
    summary_ascii = "\n".join([header] + [render_table(*t) for t in tables])
    payload = {
        "schema": "tictack.perf.v1",
        "meta": meta,
        "quality": quality,
        "perf_stat": perf_stat,
        "wpa": wpa,
        "procmon": procmon_rows,
        "workloads": enriched,
        "unit_metrics": unit_metrics,
        "ascii_summary": summary_ascii,
    }
    return summary_md, payload


def main(argv):
    ap = argparse.ArgumentParser(description="Summarize TicTack & Corpus perf artifacts")
    ap.add_argument("run_dir", help="Artifact directory (e.g. perf-out/latest)")
    args = ap.parse_args(argv)
    run_dir = Path(args.run_dir)
    md, payload = build_summary(run_dir)
    (run_dir / "SUMMARY.md").write_text(md, encoding="utf-8")
    (run_dir / "perf-summary.json").write_text(json.dumps(payload, indent=2), encoding="utf-8")
    print(payload.get("ascii_summary", md))


if __name__ == "__main__":
    main(sys.argv[1:])

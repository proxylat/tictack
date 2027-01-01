#!/usr/bin/env python3
"""Commit-over-commit objective regression gate for TicTack & Corpus.

Compares current perf-summary.json against a baseline JSON, prints an
aligned ASCII perf_delta_sum table, and exits non-zero on regressions.
Replaces baseline automatically when faster with zero warnings on full local runs.
Stdlib only.
"""

import argparse
import json
import os
import sys
from pathlib import Path

from summarize import fmt_num, render_table


def extract_metrics(summary):
    """Flatten summary JSON into {(suite, metric): (value, kind)}."""
    out = {}
    q = summary.get("quality", {})
    for k in ("build_warnings", "tests_failed", "ast_grep_findings"):
        if k in q and q[k] is not None:
            out[("quality", k)] = (float(q[k]), "zero")
    for k in ("semgrep_findings",):
        if q.get(k) is not None:
            out[("quality", k)] = (float(q[k]), "no_increase")
    if q.get("ripwire_gating") is not None:
        out[("quality", "ripwire_gating")] = (float(q["ripwire_gating"]), "warn_no_increase")

    for w in summary.get("workloads", []):
        suite = f"{w.get('target', 'app')}:{w.get('name', '?')}"
        st = w.get("stats", {})
        if st.get("med_ms") is not None and st["med_ms"] > 0:
            out[(suite, "med_ms")] = (float(st["med_ms"]), "latency")
        if w.get("private_mb") is not None:
            out[(suite, "private_mb")] = (float(w["private_mb"]), "memory")
        if w.get("peak_ws_mb") is not None:
            out[(suite, "peak_ws_mb")] = (float(w["peak_ws_mb"]), "working_set")
        cpu_kind = "cpu_pct" if w.get("phase", "load") == "idle" else "cpu_pct_load"
        if w.get("cpu_1c_pct") is not None:
            out[(suite, "cpu_1c_pct")] = (float(w["cpu_1c_pct"]), cpu_kind)
        if w.get("cpu_all_pct") is not None:
            out[(suite, "cpu_all_pct")] = (float(w["cpu_all_pct"]), cpu_kind)
        if w.get("io_rate_mbps") is not None:
            out[(suite, "io_rate_mbps")] = (float(w["io_rate_mbps"]), "io_rate")
        if w.get("io_bytes") is not None and w["io_bytes"] > 0:
            out[(suite, "io_bytes")] = (float(w["io_bytes"]), "io_bytes")
        if w.get("hard_fault_bytes") is not None:
            out[(suite, "hard_fault_bytes")] = (float(w["hard_fault_bytes"]), "hard_fault")
        if w.get("cycles_delta") is not None:
            out[(suite, "cycles_delta")] = (float(w["cycles_delta"]), "cycles")
        if w.get("io_ampl") is not None:
            out[(suite, "io_ampl")] = (float(w["io_ampl"]), "ampl")
        tel = w.get("telemetry", {})
        if tel.get("heap_delta_kb") is not None:
            out[(suite, "heap_delta_kb")] = (float(tel["heap_delta_kb"]), "heap")
        if tel.get("pstacks_contention") is not None:
            out[(suite, "pstacks_contention")] = (float(tel["pstacks_contention"]), "zero")

    for m in summary.get("unit_metrics", []):
        suite = m.get("suite", "unit")
        name = m.get("name", "?")
        val = m.get("value")
        if val is not None:
            if "extra_alloc" in name:
                kind = "alloc_diff"
            elif "alloc" in name or "opens" in name:
                kind = "alloc"
            elif name.endswith("_ms"):
                kind = "unit_latency"
            else:
                kind = "unit_perf"
            out[(suite, name)] = (float(val), kind)

    return out


def classify(kind, base_v, cur_v, mode):
    if kind == "zero":
        return "REGR" if cur_v > 0 else "PASS"
    if kind == "no_increase":
        return "REGR" if cur_v > base_v else ("IMPROVED" if cur_v < base_v else "PASS")
    if kind == "warn_no_increase":
        return "WARN" if cur_v > base_v else ("IMPROVED" if cur_v < base_v else "PASS")
    if kind == "alloc_diff":
        limit = 16384.0 if mode == "lab" else 65536.0
        warn_limit = 8192.0 if mode == "lab" else 16384.0
        delta = cur_v - base_v
        if delta >= limit:
            return "REGR"
        if delta >= warn_limit:
            return "WARN"
        if delta <= -limit:
            return "IMPROVED"
        return "PASS"
    if base_v <= 0:
        if cur_v <= 0:
            return "PASS"
        delta = cur_v - base_v
        pct = float("inf")
    else:
        delta = cur_v - base_v
        pct = delta / base_v * 100.0
    if mode == "lab":
        limits = {
            "latency": 10.0, "memory": 10.0, "working_set": 10.0, "cycles": 15.0,
            "ampl": 5.0, "heap": 15.0, "alloc": 10.0, "unit_perf": 15.0,
            "unit_latency": 15.0, "cpu_pct": 15.0, "cpu_pct_load": 15.0, "io_rate": 20.0,
            "io_bytes": 10.0, "hard_fault": 25.0,
        }
        limit = limits[kind]
        if pct > limit:
            return "REGR"
        if pct < -limit:
            return "IMPROVED"
        if pct > limit * 0.6:
            return "WARN"
        return "PASS"

    # CI mode: deterministic alloc hard-fail + 3-tier noise-floored wall-clock/memory gates
    if kind == "alloc":
        if pct > 20.0:
            return "REGR"
        if pct < -20.0:
            return "IMPROVED"
        return "WARN" if pct > 12.0 else "PASS"
    if kind in ("latency", "unit_latency"):
        if pct > 100.0 and delta >= 1000.0:
            return "REGR"
        if pct > 40.0 and delta >= 250.0:
            return "WARN"
        if pct < -40.0 and delta <= -250.0:
            return "IMPROVED"
        return "PASS"
    if kind == "unit_perf":
        if pct > 100.0 and delta >= 100.0:
            return "REGR"
        if pct > 40.0 and delta >= 50.0:
            return "WARN"
        if pct < -40.0 and delta <= -50.0:
            return "IMPROVED"
        return "PASS"
    if kind in ("memory", "working_set"):
        if pct > 75.0 and delta >= 50.0:
            return "REGR"
        if pct > 25.0 and delta >= 25.0:
            return "WARN"
        if pct < -25.0 and delta <= -25.0:
            return "IMPROVED"
        return "PASS"
    if kind == "cpu_pct":
        if pct > 100.0 and delta >= 15.0:
            return "REGR"
        if pct > 30.0 and delta >= 5.0:
            return "WARN"
        if pct < -30.0 and delta <= -5.0:
            return "IMPROVED"
        return "PASS"
    if kind == "cpu_pct_load":
        if pct > 30.0 and delta >= 5.0:
            return "WARN"
        if pct < -30.0 and delta <= -5.0:
            return "IMPROVED"
        return "PASS"
    if kind == "io_rate":
        if pct > 25.0:
            return "WARN"
        return "IMPROVED" if pct < -25.0 else "PASS"
    if kind == "io_bytes":
        if pct > 20.0:
            return "REGR"
        if pct < -20.0:
            return "IMPROVED"
        return "WARN" if pct > 12.0 else "PASS"
    if kind == "hard_fault":
        if pct > 150.0 and delta >= 16_777_216.0:
            return "REGR"
        if pct > 50.0 and delta >= 4_194_304.0:
            return "WARN"
        if pct < -50.0 and delta <= -4_194_304.0:
            return "IMPROVED"
        return "PASS"
    if kind == "heap":
        if pct > 75.0 and delta >= 20480.0:
            return "REGR"
        if pct > 25.0 and delta >= 5120.0:
            return "WARN"
        if pct < -25.0 and delta <= -5120.0:
            return "IMPROVED"
        return "PASS"
    if kind == "cycles":
        if pct > 75.0:
            return "REGR"
        if pct > 35.0:
            return "WARN"
        return "IMPROVED" if pct < -35.0 else "PASS"
    if kind == "ampl":
        if pct > 40.0:
            return "REGR"
        if pct > 15.0:
            return "WARN"
        return "IMPROVED" if pct < -15.0 else "PASS"
    return "PASS"


def compare(current_path, baseline_path, mode):
    cur = json.loads(Path(current_path).read_text(encoding="utf-8"))
    base = json.loads(Path(baseline_path).read_text(encoding="utf-8"))

    cur_m = extract_metrics(cur)
    base_m = extract_metrics(base)

    rows = []
    regressions = []
    for key in sorted(cur_m):
        cur_v, kind = cur_m[key]
        suite, metric = key
        if key not in base_m:
            rows.append([suite, metric, "n/a", fmt_num(cur_v, 2), "n/a", "n/a", "NEW"])
            continue
        base_v, _ = base_m[key]
        delta = cur_v - base_v
        if base_v > 0:
            pct = (delta / base_v) * 100.0
            pct_str = f"{pct:+.1f}%"
        elif cur_v > 0:
            pct = float("inf")
            pct_str = "+inf%"
        else:
            pct = 0.0
            pct_str = "+0.0%"
        status = classify(kind, base_v, cur_v, mode)
        if status == "REGR":
            regressions.append((suite, metric, base_v, cur_v, pct))
        rows.append([
            suite,
            metric,
            fmt_num(base_v, 2),
            fmt_num(cur_v, 2),
            f"{delta:+.2f}",
            pct_str,
            status,
        ])

    table = render_table(
        f"Performance & Quality Delta ({mode.upper()} gate: perf_delta_sum)",
        ["Suite", "Metric", "Baseline", "Current", "Delta", "Delta (%)", "Status"],
        rows,
        right_align={2, 3, 4, 5},
    )
    return table, regressions


def can_auto_ratchet(cur_obj, base_obj):
    cur_rt = (cur_obj.get("meta") or {}).get("runtime")
    base_rt = (base_obj.get("meta") or {}).get("runtime", "jit")
    if cur_rt == "aot" and base_rt != "aot":
        return False, ""
    if len(cur_obj.get("unit_metrics", [])) < len(base_obj.get("unit_metrics", [])):
        return False, "fewer unit_metrics than baseline"
    base_suites = {suite for suite, _ in extract_metrics(base_obj)}
    cur_suites = {suite for suite, _ in extract_metrics(cur_obj)}
    missing_suites = sorted(base_suites - cur_suites)
    if missing_suites:
        return False, f"missing suites: {', '.join(missing_suites)}"
    return True, ""


def _write_baseline(current_path, baseline_path, label):
    Path(baseline_path).parent.mkdir(parents=True, exist_ok=True)
    Path(baseline_path).write_text(Path(current_path).read_text(encoding="utf-8"), encoding="utf-8")
    print(f"{label} {current_path} -> {baseline_path}")


def _maybe_auto_ratchet(args, table):
    if "\n" in table and " WARN" in table:
        return
    if " IMPROVED" not in table:
        return
    cur_obj = json.loads(Path(args.current).read_text(encoding="utf-8"))
    base_obj = json.loads(Path(args.baseline).read_text(encoding="utf-8"))
    ok, reason = can_auto_ratchet(cur_obj, base_obj)
    if not ok:
        if reason:
            print(f"WARN: Skipping auto-ratchet ({reason}).", file=sys.stderr)
        return
    _write_baseline(args.current, args.baseline, "Auto-ratcheted")


def main(argv):
    ap = argparse.ArgumentParser(description="Compare perf-summary.json against baseline")
    ap.add_argument("current", help="Path to current perf-summary.json")
    ap.add_argument("baseline", help="Path to baseline JSON")
    ap.add_argument("--mode", choices=["ci", "lab"], default="ci")
    ap.add_argument("--adopt", action="store_true", help="Copy current summary to baseline path and exit 0")
    args = ap.parse_args(argv)

    auto_ratchet = not (os.environ.get("CI") or os.environ.get("GITHUB_ACTIONS"))

    if args.adopt:
        _write_baseline(args.current, args.baseline, "Adopted")
        return

    if not Path(args.baseline).is_file():
        if auto_ratchet:
            _write_baseline(args.current, args.baseline, "Auto-seeded")
        else:
            print(f"No baseline at {args.baseline} — run with --adopt to seed it.")
        return

    table, regressions = compare(args.current, args.baseline, args.mode)
    print(table)
    if regressions:
        print(f"FAILED: {len(regressions)} regression(s) exceeded {args.mode} gate.", file=sys.stderr)
        for suite, metric, base_v, cur_v, pct in regressions:
            print(f"  REGR {suite} {metric}: {fmt_num(base_v, 2)} -> {fmt_num(cur_v, 2)} ({pct:+.1f}%)", file=sys.stderr)
        sys.exit(1)
    if auto_ratchet:
        _maybe_auto_ratchet(args, table)


if __name__ == "__main__":
    main(sys.argv[1:])

#!/usr/bin/env python3
"""Hermetic unit tests for perf/summarize.py, perf/delta.py, and perf/windows/scrub.py."""

import json
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "perf"))
sys.path.insert(0, str(ROOT / "perf" / "windows"))

import delta
import scrub
import summarize


class PerfPipelineTests(unittest.TestCase):
    def test_summarize_and_delta_pass_and_regression(self):
        with tempfile.TemporaryDirectory() as tmp:
            d = Path(tmp)
            (d / "meta.json").write_text(json.dumps({"os": "linux", "mode": "ci", "cpus": 8}))
            (d / "quality.json").write_text(json.dumps({
                "build_warnings": 0, "tests_failed": 0,
                "semgrep_findings": 0, "ast_grep_findings": 0, "ripwire_gating": 0,
            }))
            (d / "workloads.json").write_text(json.dumps([
                {"id": "tt-idle", "target": "TicTackSv", "name": "idle", "phase": "idle",
                 "elapsed_ms": 8000, "samples_ms": [8000], "cpu_1c_pct": 0.1, "cpu_all_pct": 0.0,
                 "private_mb": 28.0, "peak_ws_mb": 34.0, "handles": 90, "threads": 8},
                {"id": "tt-cold", "target": "TicTackSv", "name": "cold-initial-15000", "phase": "load",
                 "elapsed_ms": 1200, "samples_ms": [1200], "cpu_1c_pct": 85.0, "cpu_all_pct": 10.6,
                 "private_mb": 42.0, "peak_ws_mb": 48.0, "handles": 140, "threads": 16, "mbps": 52.0, "io_ampl": 2.0},
            ]))
            (d / "tt-cold-counters.json").write_text(json.dumps({
                "Events": [
                    {"provider": "System.Runtime", "name": "gen-0-gc-count", "value": 4},
                    {"provider": "System.Runtime", "name": "time-in-gc", "value": 0.4},
                    {"provider": "TicTack", "name": "files-copied", "value": 15000},
                ]
            }))
            (d / "tt-cold-gcdump-base.txt").write_text("   1,000,000   Total\n")
            (d / "tt-cold-gcdump-after.txt").write_text("   1,065,536   Total\n")
            (d / "tt-cold-pstacks.txt").write_text("~~ 16 threads\n    TicTack.Pipeline.Run\n")
            (d / "tt-cold-threads.txt").write_text("LWP STAT WCHAN COMM\n101 Sl futex_wait dotnet\n102 Rl - dotnet\n")
            (d / "tt-cold-stack.txt").write_text("Thread (0x101):\n  TicTack.Pipeline.Run()\n")
            (d / "perf-stat.csv").write_text("1234567890,,cycles,1000,100.00,,\n2345678901,,instructions,1000,100.00,1.90,insn per cycle\n")
            (d / "tictack-perf-tests.log").write_text(
                '[PERF_METRIC] {"suite":"tictack-unit-perf","name":"warm_resync_200_alloc_bytes","unit":"bytes","value":102400.0}\n'
            )

            md, payload = summarize.build_summary(d)
            self.assertIn("binary_footprint_sum", md)
            self.assertIn("tictack_subsystem_sum", md)
            self.assertIn("threads_usage_sum", md)
            self.assertIn("linux_pmu_sum", md)
            self.assertIn("code_quality_sum", md)
            self.assertEqual(payload["workloads"][1]["telemetry"]["heap_delta_kb"], 64.0)

            cur_p = d / "cur.json"
            base_p = d / "base.json"
            cur_p.write_text(json.dumps(payload))
            base_p.write_text(json.dumps(payload))

            _, regr_ok = delta.compare(cur_p, base_p, "ci")
            self.assertEqual(regr_ok, [])

            # Inject a 2x allocation regression -> must trip CI gate
            bad = json.loads(cur_p.read_text())
            bad["unit_metrics"][0]["value"] = 300000.0
            cur_p.write_text(json.dumps(bad))
            _, regr_bad = delta.compare(cur_p, base_p, "ci")
            self.assertEqual(len(regr_bad), 1)

    def test_unit_perf_ci_noise_floor(self):
        self.assertEqual(delta.classify("unit_perf", 8.80, 15.09, "ci"), "PASS")
        self.assertEqual(delta.classify("unit_perf", 8.80, 15.09, "lab"), "REGR")
        self.assertEqual(delta.classify("unit_perf", 100.0, 160.0, "ci"), "WARN")
        self.assertEqual(delta.classify("unit_perf", 100.0, 220.0, "ci"), "REGR")

    def test_unit_latency_ci_noise_floor(self):
        self.assertEqual(delta.classify("unit_latency", 311.21, 500.0, "ci"), "PASS")
        self.assertEqual(delta.classify("unit_latency", 311.21, 600.0, "ci"), "WARN")
        self.assertEqual(delta.classify("unit_latency", 311.21, 600.0, "lab"), "REGR")
        self.assertEqual(delta.classify("unit_latency", 311.21, 1400.0, "ci"), "REGR")

    def test_ripwire_warn_only(self):
        self.assertEqual(delta.classify("warn_no_increase", 0.0, 3.0, "ci"), "WARN")

    def test_null_io_bytes_omitted_from_metrics(self):
        metrics = delta.extract_metrics({
            "workloads": [{"target": "TicTackSv", "name": "idle", "phase": "idle",
                           "io_bytes": None, "io_rate_mbps": None}],
        })
        self.assertNotIn(("TicTackSv:idle", "io_bytes"), metrics)
        self.assertNotIn(("TicTackSv:idle", "io_rate_mbps"), metrics)

    def test_alloc_diff_uses_absolute_floor(self):
        self.assertEqual(delta.classify("alloc_diff", 0.0, 5080.0, "ci"), "PASS")
        self.assertEqual(delta.classify("alloc_diff", 0.0, 20000.0, "ci"), "WARN")
        self.assertEqual(delta.classify("alloc_diff", 0.0, 70000.0, "ci"), "REGR")
        self.assertEqual(delta.classify("alloc_diff", 0.0, 5080.0, "lab"), "PASS")
        self.assertEqual(delta.classify("alloc_diff", 0.0, 20000.0, "lab"), "REGR")

    def test_quality_none_ripwire_renders_skip(self):
        with tempfile.TemporaryDirectory() as tmp:
            d = Path(tmp)
            (d / "meta.json").write_text(json.dumps({"os": "linux", "mode": "lab", "cpus": 4}))
            (d / "quality.json").write_text(json.dumps({
                "build_warnings": 0, "tests_failed": 0,
                "semgrep_findings": None, "ast_grep_findings": None, "ripwire_gating": None,
            }))
            (d / "workloads.json").write_text("[]")
            md, _ = summarize.build_summary(d)
            self.assertIn("ripwire --quality-delta gating", md)
            self.assertIn("| None | SKIP |", md)
            self.assertNotIn("| None | PASS |", md)

    def test_new_metrics_ci_tiers(self):
        mb = 1024 * 1024
        cases = [
            ("cpu_pct", 10.0, 14.0, "ci", "PASS"),
            ("cpu_pct", 10.0, 16.0, "ci", "WARN"),
            ("cpu_pct", 10.0, 26.0, "ci", "REGR"),
            ("cpu_pct_load", 42.97, 97.16, "ci", "WARN"),
            ("cpu_pct_load", 42.97, 97.16, "lab", "REGR"),
            ("working_set", 100.0, 120.0, "ci", "PASS"),
            ("working_set", 100.0, 130.0, "ci", "WARN"),
            ("working_set", 100.0, 180.0, "ci", "REGR"),
            ("io_rate", 50.0, 80.0, "ci", "WARN"),
            ("io_bytes", 1000.0, 1150.0, "ci", "WARN"),
            ("io_bytes", 1000.0, 1250.0, "ci", "REGR"),
            ("hard_fault", 4 * mb, 7 * mb, "ci", "PASS"),
            ("hard_fault", 4 * mb, 9 * mb, "ci", "WARN"),
            ("hard_fault", 4 * mb, 21 * mb, "ci", "REGR"),
        ]
        for kind, base, cur, mode, want in cases:
            self.assertEqual(delta.classify(kind, base, cur, mode), want)

    def test_zero_baseline_applies_thresholds(self):
        mb = 1024 * 1024
        cases = [
            ("alloc", 0.0, "ci", "PASS"), ("alloc", 64.0, "ci", "REGR"), ("alloc", 64.0, "lab", "REGR"),
            ("hard_fault", 1 * mb, "ci", "PASS"), ("hard_fault", 5 * mb, "ci", "WARN"),
            ("hard_fault", 20 * mb, "ci", "REGR"), ("hard_fault", 1.0, "lab", "REGR"),
            ("cpu_pct", 2.0, "ci", "PASS"), ("cpu_pct", 6.0, "ci", "WARN"), ("cpu_pct", 16.0, "ci", "REGR"),
            ("latency", 100.0, "ci", "PASS"), ("latency", 300.0, "ci", "WARN"), ("latency", 1100.0, "ci", "REGR"),
            ("memory", 20.0, "ci", "PASS"), ("memory", 30.0, "ci", "WARN"), ("memory", 60.0, "ci", "REGR"),
            ("io_bytes", 1024.0, "ci", "REGR"),
        ]
        for kind, cur, mode, want in cases:
            self.assertEqual(delta.classify(kind, 0.0, cur, mode), want)

    def test_scrub_redacts_user_paths_and_unrelated_procs(self):
        with tempfile.TemporaryDirectory() as tmp:
            d = Path(tmp)
            src_csv = d / "procmon.csv"
            dst_csv = d / "procmon.csv.redacted"
            src_csv.write_text(
                "Process Name,PID,Path,Detail\n"
                "explorer.exe,4412,C:\\Users\\alice\\secret.txt,ok\n"
                "TicTackSv.exe,8812,C:\\Users\\alice\\Documents\\file.dat,ok\n"
                "Corpus.exe,9912,C:\\Windows\\System32\\ntoskrnl.exe,ok\n",
                encoding="utf-8",
            )
            scrub.scrub_procmon_or_wpa_csv(str(src_csv), str(dst_csv), scrub.DEFAULT_KEEP)
            out = dst_csv.read_text(encoding="utf-8")
            self.assertNotIn("explorer.exe", out)
            self.assertNotIn("alice", out)
            self.assertNotIn("8812", out)
            self.assertIn("TicTackSv.exe", out)
            self.assertIn("[REDACTED]\\file.dat", out)
            self.assertIn("C:\\Windows\\System32\\ntoskrnl.exe", out)

    def test_aot_vs_jit_baseline_skips_ratchet_silently(self):
        import io
        from contextlib import redirect_stderr, redirect_stdout
        from unittest.mock import patch

        with tempfile.TemporaryDirectory() as tmp:
            d = Path(tmp)
            base_obj = {
                "meta": {"runtime": "jit"},
                "unit_metrics": [{"suite": "u", "name": "a_alloc_bytes", "unit": "bytes", "value": 100.0}],
                "workloads": [{"id": "tt-cold", "target": "TicTackSv", "name": "cold", "phase": "load",
                               "stats": {"med_ms": 500.0}, "telemetry": {}}],
            }
            cur_obj = {
                "meta": {"runtime": "aot"},
                "unit_metrics": [],
                "workloads": [{"id": "tt-cold", "target": "TicTackSv", "name": "cold", "phase": "load",
                               "stats": {"med_ms": 100.0}, "telemetry": {}}],
            }
            ok, reason = delta.can_auto_ratchet(cur_obj, base_obj)
            self.assertFalse(ok)
            self.assertEqual(reason, "")

            base_p = d / "base.json"
            cur_p = d / "cur.json"
            base_orig = json.dumps(base_obj)
            base_p.write_text(base_orig, encoding="utf-8")
            cur_p.write_text(json.dumps(cur_obj), encoding="utf-8")
            err = io.StringIO()
            with patch.dict("os.environ", {"CI": "", "GITHUB_ACTIONS": ""}), redirect_stdout(io.StringIO()), redirect_stderr(err):
                delta.main([str(cur_p), str(base_p), "--mode", "ci"])
            self.assertEqual(err.getvalue(), "")
            self.assertEqual(base_p.read_text(encoding="utf-8"), base_orig)


if __name__ == "__main__":
    unittest.main()

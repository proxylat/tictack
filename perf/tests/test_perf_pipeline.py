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

    def test_new_metrics_ci_tiers(self):
        self.assertEqual(delta.classify("cpu_pct", 10.0, 14.0, "ci"), "PASS")
        self.assertEqual(delta.classify("cpu_pct", 10.0, 16.0, "ci"), "WARN")
        self.assertEqual(delta.classify("cpu_pct", 10.0, 26.0, "ci"), "REGR")
        self.assertEqual(delta.classify("cpu_pct_load", 42.97, 97.16, "ci"), "WARN")
        self.assertEqual(delta.classify("cpu_pct_load", 42.97, 97.16, "lab"), "REGR")
        self.assertEqual(delta.classify("working_set", 100.0, 120.0, "ci"), "PASS")
        self.assertEqual(delta.classify("working_set", 100.0, 130.0, "ci"), "WARN")
        self.assertEqual(delta.classify("working_set", 100.0, 180.0, "ci"), "REGR")
        self.assertEqual(delta.classify("io_rate", 50.0, 80.0, "ci"), "WARN")
        self.assertEqual(delta.classify("io_bytes", 1000.0, 1150.0, "ci"), "WARN")
        self.assertEqual(delta.classify("io_bytes", 1000.0, 1250.0, "ci"), "REGR")
        mb = 1024 * 1024
        self.assertEqual(delta.classify("hard_fault", 4 * mb, 7 * mb, "ci"), "PASS")
        self.assertEqual(delta.classify("hard_fault", 4 * mb, 9 * mb, "ci"), "WARN")
        self.assertEqual(delta.classify("hard_fault", 4 * mb, 21 * mb, "ci"), "REGR")

    def test_zero_baseline_applies_thresholds(self):
        mb = 1024 * 1024
        self.assertEqual(delta.classify("alloc", 0.0, 0.0, "ci"), "PASS")
        self.assertEqual(delta.classify("alloc", 0.0, 64.0, "ci"), "REGR")
        self.assertEqual(delta.classify("alloc", 0.0, 64.0, "lab"), "REGR")
        self.assertEqual(delta.classify("hard_fault", 0.0, 1 * mb, "ci"), "PASS")
        self.assertEqual(delta.classify("hard_fault", 0.0, 5 * mb, "ci"), "WARN")
        self.assertEqual(delta.classify("hard_fault", 0.0, 20 * mb, "ci"), "REGR")
        self.assertEqual(delta.classify("hard_fault", 0.0, 1.0, "lab"), "REGR")
        self.assertEqual(delta.classify("cpu_pct", 0.0, 2.0, "ci"), "PASS")
        self.assertEqual(delta.classify("cpu_pct", 0.0, 6.0, "ci"), "WARN")
        self.assertEqual(delta.classify("cpu_pct", 0.0, 16.0, "ci"), "REGR")
        self.assertEqual(delta.classify("latency", 0.0, 100.0, "ci"), "PASS")
        self.assertEqual(delta.classify("latency", 0.0, 300.0, "ci"), "WARN")
        self.assertEqual(delta.classify("latency", 0.0, 1100.0, "ci"), "REGR")
        self.assertEqual(delta.classify("memory", 0.0, 20.0, "ci"), "PASS")
        self.assertEqual(delta.classify("memory", 0.0, 30.0, "ci"), "WARN")
        self.assertEqual(delta.classify("memory", 0.0, 60.0, "ci"), "REGR")
        self.assertEqual(delta.classify("io_bytes", 0.0, 1024.0, "ci"), "REGR")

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


if __name__ == "__main__":
    unittest.main()

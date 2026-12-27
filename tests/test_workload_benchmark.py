import json
import math
import os
import re
import shutil
import statistics
import subprocess
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
BENCH_PS1 = ROOT / "scripts" / "validation" / "Run-WorkloadBenchmark.ps1"


def find_powershell() -> str:
    if os.name == "nt":
        ps = shutil.which("powershell.exe")
        if ps:
            return ps
    pwsh = shutil.which("pwsh")
    if pwsh:
        return pwsh
    raise RuntimeError("Neither powershell.exe nor pwsh was found on PATH.")


def run_benchmark(*args: str) -> subprocess.CompletedProcess[str]:
    shell = find_powershell()
    cmd = [shell, "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(BENCH_PS1), *args]
    return subprocess.run(cmd, capture_output=True, text=True, check=False)


class WorkloadBenchmarkTests(unittest.TestCase):
    def test_dry_run_generates_valid_schema_and_reports(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            out_dir = Path(tmp) / "bench"
            result = run_benchmark(
                "-DryRun",
                "-Trials",
                "5",
                "-WarmupTrials",
                "1",
                "-OptimizationName",
                "GameDVR",
                "-Seed",
                "142",
                "-OutputDir",
                str(out_dir),
            )
            self.assertEqual(result.returncode, 0, msg=f"stderr={result.stderr}\nstdout={result.stdout}")

            json_path = out_dir / "workload-benchmark.json"
            md_path = out_dir / "workload-benchmark.md"
            self.assertTrue(json_path.is_file())
            self.assertTrue(md_path.is_file())

            data = json.loads(json_path.read_text(encoding="utf-8"))
            self.assertEqual(data["schemaVersion"], 1)
            self.assertTrue(data["dryRun"])
            self.assertEqual(data["trials"], 5)
            self.assertEqual(data["warmupTrials"], 1)
            self.assertEqual(data["optimizationName"], "GameDVR")

            for key in ("capturedAtUtc", "outputDir", "host", "conditions", "comparisons"):
                self.assertIn(key, data)

            modes = [c["mode"] for c in data["conditions"]]
            self.assertEqual(modes, ["Baseline", "InactiveOptimizer", "SingleOptimization"])
            self.assertEqual(len(data["comparisons"]), 3)

            md_text = md_path.read_text(encoding="utf-8")
            self.assertIn("# WinGovernor Workload Benchmark Report", md_text)
            self.assertIn("## Condition Summary", md_text)
            self.assertIn("## Comparison Deltas", md_text)
            self.assertIn("## Telemetry Notes", md_text)

    def test_summary_statistics_match_python_reference(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            out_dir = Path(tmp) / "stats"
            result = run_benchmark("-DryRun", "-Trials", "6", "-Seed", "2026", "-OutputDir", str(out_dir))
            self.assertEqual(result.returncode, 0, msg=result.stderr)

            data = json.loads((out_dir / "workload-benchmark.json").read_text(encoding="utf-8"))
            for cond in data["conditions"]:
                for metric in ("responsivenessMs", "throughputMs", "memoryDeltaMb"):
                    values = [float(t[metric]) for t in cond["trials"]]
                    reported = cond["metrics"][metric]
                    self.assertEqual(reported["count"], len(values))
                    self.assertAlmostEqual(reported["min"], min(values), places=3)
                    self.assertAlmostEqual(reported["max"], max(values), places=3)
                    self.assertAlmostEqual(reported["median"], statistics.median(values), places=3)
                    self.assertAlmostEqual(reported["mean"], statistics.mean(values), places=3)
                    expected_stdev = statistics.stdev(values) if len(values) >= 2 else 0.0
                    self.assertAlmostEqual(reported["stdev"], expected_stdev, places=3)
                    self.assertAlmostEqual(reported["range"], max(values) - min(values), places=3)

    def test_comparison_deltas_and_inconclusive_logic(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            out_dir = Path(tmp) / "deltas"
            result = run_benchmark("-DryRun", "-Trials", "5", "-AlternateOrder", "-Seed", "142", "-OutputDir", str(out_dir))
            self.assertEqual(result.returncode, 0, msg=result.stderr)

            data = json.loads((out_dir / "workload-benchmark.json").read_text(encoding="utf-8"))
            by_mode = {c["mode"]: c for c in data["conditions"]}

            for cmp in data["comparisons"]:
                ref = by_mode[cmp["reference"]]
                tgt = by_mode[cmp["target"]]
                for delta in cmp["deltas"]:
                    metric = delta["metric"]
                    ref_med = float(ref["metrics"][metric]["median"])
                    tgt_med = float(tgt["metrics"][metric]["median"])
                    expected_delta = round(tgt_med - ref_med, 4)
                    self.assertAlmostEqual(delta["deltaMedian"], expected_delta, places=3)

                    expected_noise = max(
                        float(ref["metrics"][metric]["stdev"]),
                        float(tgt["metrics"][metric]["stdev"]),
                    )
                    self.assertAlmostEqual(delta["noiseFloorStdev"], expected_noise, places=3)

                    if math.fabs(expected_delta) <= expected_noise:
                        self.assertEqual(delta["assessment"], "inconclusive")
                    elif expected_delta < 0:
                        self.assertEqual(delta["assessment"], "lower")
                    else:
                        self.assertEqual(delta["assessment"], "higher")

    def test_single_mode_and_telemetry_status(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            out_dir = Path(tmp) / "single"
            result = run_benchmark(
                "-DryRun",
                "-Mode",
                "SingleOptimization",
                "-OptimizationName",
                "SysMainPause",
                "-Trials",
                "3",
                "-OutputDir",
                str(out_dir),
            )
            self.assertEqual(result.returncode, 0, msg=result.stderr)

            data = json.loads((out_dir / "workload-benchmark.json").read_text(encoding="utf-8"))
            self.assertEqual(len(data["conditions"]), 1)
            self.assertEqual(data["conditions"][0]["mode"], "SingleOptimization")
            self.assertEqual(len(data["conditions"][0]["trials"]), 3)
            self.assertEqual(data["optimizationName"], "SysMainPause")
            self.assertEqual(data["comparisons"], [])
            self.assertIn(data["conditions"][0]["telemetry"]["status"], ("synthetic", "unsupported", "available"))

    def test_zero_pii_and_path_redaction(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            out_dir = Path(tmp) / "pii-check"
            synthetic_path_label = r"C:\Users\SyntheticPerson\Documents\secret-note"
            result = run_benchmark(
                "-DryRun",
                "-Trials",
                "2",
                "-OptimizationName",
                synthetic_path_label,
                "-OutputDir",
                str(out_dir),
            )
            self.assertEqual(result.returncode, 0, msg=result.stderr)

            json_text = (out_dir / "workload-benchmark.json").read_text(encoding="utf-8")
            md_text = (out_dir / "workload-benchmark.md").read_text(encoding="utf-8")

            for blob in (json_text, md_text):
                self.assertNotIn("SyntheticPerson", blob)
                self.assertIsNone(re.search(r"[A-Za-z]:\\Users\\(?!<)[^\\/\s\"]+", blob))
                computer_name = os.environ.get("COMPUTERNAME", "")
                if len(computer_name) >= 4:
                    self.assertNotIn(computer_name.lower(), blob.lower())

            data = json.loads(json_text)
            self.assertIn("<USERPROFILE>", data["optimizationName"])

    def test_dry_run_is_deterministic_for_same_seed(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            out_a = Path(tmp) / "run-a"
            out_b = Path(tmp) / "run-b"
            res_a = run_benchmark("-DryRun", "-Trials", "4", "-Seed", "777", "-OutputDir", str(out_a))
            res_b = run_benchmark("-DryRun", "-Trials", "4", "-Seed", "777", "-OutputDir", str(out_b))
            self.assertEqual(res_a.returncode, 0, msg=res_a.stderr)
            self.assertEqual(res_b.returncode, 0, msg=res_b.stderr)

            data_a = json.loads((out_a / "workload-benchmark.json").read_text(encoding="utf-8"))
            data_b = json.loads((out_b / "workload-benchmark.json").read_text(encoding="utf-8"))
            self.assertEqual(data_a["conditions"], data_b["conditions"])
            self.assertEqual(data_a["comparisons"], data_b["comparisons"])


if __name__ == "__main__":
    unittest.main()

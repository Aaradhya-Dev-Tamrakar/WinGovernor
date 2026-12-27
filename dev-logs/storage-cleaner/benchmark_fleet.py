"""Benchmark deterministic local scanning against bounded Fleet-Orchestrator runs.

Uses disposable synthetic fixtures only. No real user data or personal paths are
embedded or printed in reports.
"""

from __future__ import annotations

import argparse
import ast
import json
import math
import os
import re
import statistics
import subprocess
import sys
import tempfile
import time
from pathlib import Path
from typing import Any

PREVIEW_SCRIPT = Path(__file__).resolve().with_name("preview.py")
TASK_ID_RE = re.compile(r"\b(task-[A-Za-z0-9_-]+|[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})\b")
REQUIRED_KEYS = ("dirs", "files", "excluded", "cache_bytes", "build_bytes", "env_bytes")


def build_synthetic_fixture(
    root: Path,
    buckets: int = 12,
    files_per_group: int = 35,
) -> dict[str, int]:
    """Create a deterministic synthetic directory tree and return expected counts.

    Layout per bucket (0..buckets-1):
    - cache/        (files_per_group regular files + 1 secret.txt excluded)
    - __pycache__/  (5 regular bytecode-like files)
    - .pytest_cache/(3 regular files)
    - build/        (files_per_group regular files + 1 .env excluded)
    - dist/         (8 regular files)
    - venv/         (12 regular files + 1 credentials.json excluded)
    - node_modules/ (10 regular files; traversed, not in TYPES)
    - src/          (10 regular files; not categorized)
    - secrets/      (excluded directory; 1 file inside not traversed)
    - keyboard/     (excluded directory due to 'key' heuristic over-match)
    """
    expected = {k: 0 for k in REQUIRED_KEYS}
    expected["dirs"] += 1  # root itself

    for b in range(buckets):
        bdir = root / f"project_{b:02d}"
        bdir.mkdir(parents=True, exist_ok=True)
        expected["dirs"] += 1

        # Categorized groups: (relative_dir, kind_key, file_count, excluded_names)
        groups: list[tuple[str, str | None, int, list[str]]] = [
            ("cache", "cache_bytes", files_per_group, ["secret.txt"]),
            ("__pycache__", "cache_bytes", 5, []),
            (".pytest_cache", "cache_bytes", 3, []),
            ("build", "build_bytes", files_per_group, [".env"]),
            ("dist", "build_bytes", 8, []),
            ("venv", "env_bytes", 12, ["credentials.json"]),
            ("node_modules", None, 10, []),
            ("src", None, 10, []),
        ]

        for rel, byte_key, count, excl_files in groups:
            gdir = bdir / rel
            gdir.mkdir(parents=True, exist_ok=True)
            expected["dirs"] += 1
            for i in range(count):
                payload_len = 64 + ((b * 17 + i * 13) % 512)
                fpath = gdir / f"item_{i:03d}.dat"
                fpath.write_bytes(b"x" * payload_len)
                expected["files"] += 1
                if byte_key is not None:
                    expected[byte_key] += payload_len
            for ename in excl_files:
                (gdir / ename).write_bytes(b"excluded_fixture")
                expected["excluded"] += 1

        # Excluded directories (not descended into by preview.py)
        for dname in ("secrets", "keyboard"):
            edir = bdir / dname
            edir.mkdir(parents=True, exist_ok=True)
            (edir / "ignored.txt").write_bytes(b"not_scanned")
            expected["excluded"] += 1

    return expected


def summarize_timings(samples: list[float]) -> dict[str, float]:
    """Return descriptive timing statistics in seconds."""
    if not samples:
        return {}
    return {
        "n": float(len(samples)),
        "min_s": round(min(samples), 6),
        "median_s": round(statistics.median(samples), 6),
        "mean_s": round(statistics.mean(samples), 6),
        "max_s": round(max(samples), 6),
        "stdev_s": round(statistics.stdev(samples), 6) if len(samples) > 1 else 0.0,
    }


def run_local_preview(
    fixture: Path,
    workers: int,
    trials: int,
    expected: dict[str, int],
) -> dict[str, Any]:
    """Execute preview.py repeatedly and validate exact count parity."""
    timings: list[float] = []
    outputs: list[dict[str, Any]] = []
    errors: list[str] = []

    cmd = [
        sys.executable,
        "-I",
        "-S",
        "-B",
        str(PREVIEW_SCRIPT),
        str(fixture),
        "--workers",
        str(workers),
    ]

    for _ in range(trials):
        t0 = time.perf_counter()
        proc = subprocess.run(
            cmd,
            capture_output=True,
            text=True,
            timeout=120,
            check=False,
        )
        elapsed = time.perf_counter() - t0
        timings.append(elapsed)
        if proc.returncode != 0:
            errors.append(f"exit={proc.returncode} stderr={proc.stderr.strip()[:200]}")
            continue
        parsed = ast.literal_eval(proc.stdout.strip())
        outputs.append(parsed)

    all_match = bool(outputs) and all(o == expected for o in outputs)
    return {
        "workers": workers,
        "trials": trials,
        "timings_s": [round(t, 6) for t in timings],
        "stats": summarize_timings(timings),
        "sample_output": outputs[0] if outputs else None,
        "all_match_expected": all_match,
        "errors": errors,
    }


NANO_AIU_PER_CREDIT = 1_000_000_000.0


def snapshot_fleet_ledger(state_dir: Path | None) -> dict[str, Any]:
    """Read aggregate Copilot ledger counters without storing personal identifiers.

    Fleet-Orchestrator stores per-session spend in nano-AIU
    (1 AIU / credit == 1,000,000,000 nano-AIU).
    """
    if state_dir is None:
        return {
            "available": False,
            "workers_seen": 0,
            "total_sessions_count": 0,
            "total_nano_aiu": 0,
            "total_provisional": 0,
        }
    ledger_dir = state_dir / "ledger"
    if not ledger_dir.is_dir():
        return {
            "available": False,
            "workers_seen": 0,
            "total_sessions_count": 0,
            "total_nano_aiu": 0,
            "total_provisional": 0,
        }

    workers_seen = 0
    total_sessions_count = 0
    total_nano_aiu = 0
    total_provisional = 0
    per_worker: dict[str, dict[str, int]] = {}

    for path in sorted(ledger_dir.glob("*.json")):
        try:
            data = json.loads(path.read_text(encoding="utf-8"))
        except (OSError, json.JSONDecodeError):
            continue
        workers_seen += 1
        sessions = data.get("sessions", {})
        if isinstance(sessions, dict):
            s_count = len(sessions)
            s_nano_aiu = sum(v for v in sessions.values() if isinstance(v, int))
        elif isinstance(sessions, list):
            s_count = len(sessions)
            s_nano_aiu = 0
        else:
            s_count = 0
            s_nano_aiu = 0
        provisional = data.get("provisional", [])
        p_count = len(provisional) if isinstance(provisional, list) else 0
        total_sessions_count += s_count
        total_nano_aiu += s_nano_aiu
        total_provisional += p_count
        label = path.stem  # e.g. copilot-w1 (no personal email)
        per_worker[label] = {
            "sessions_count": s_count,
            "nano_aiu": s_nano_aiu,
            "provisional": p_count,
        }

    return {
        "available": True,
        "workers_seen": workers_seen,
        "total_sessions_count": total_sessions_count,
        "total_nano_aiu": total_nano_aiu,
        "total_provisional": total_provisional,
        "per_worker": per_worker,
    }


def diff_fleet_ledger(before: dict[str, Any], after: dict[str, Any]) -> dict[str, Any]:
    """Compute delta spend metrics between two ledger snapshots."""
    if not before.get("available") or not after.get("available"):
        return {"available": False}
    delta_sessions_count = after["total_sessions_count"] - before["total_sessions_count"]
    delta_nano_aiu = after["total_nano_aiu"] - before["total_nano_aiu"]
    delta_provisional = after["total_provisional"] - before["total_provisional"]
    active_workers: list[str] = []
    b_map = before.get("per_worker", {})
    a_map = after.get("per_worker", {})
    for worker, a_vals in sorted(a_map.items()):
        b_vals = b_map.get(worker, {"sessions_count": 0, "nano_aiu": 0, "provisional": 0})
        if a_vals != b_vals:
            active_workers.append(worker)
    return {
        "available": True,
        "delta_sessions_count": delta_sessions_count,
        "delta_nano_aiu": delta_nano_aiu,
        "delta_aiu_credits": round(delta_nano_aiu / NANO_AIU_PER_CREDIT, 6),
        "delta_provisional": delta_provisional,
        "active_workers": active_workers,
    }


def parse_json_object(text: str) -> dict[str, Any] | None:
    """Extract the first JSON object containing any REQUIRED_KEYS from worker output."""
    if not text:
        return None
    for match in re.finditer(r"\{[^{}]*\}", text, re.DOTALL):
        try:
            obj = json.loads(match.group(0))
        except json.JSONDecodeError:
            continue
        if isinstance(obj, dict) and any(k in obj for k in REQUIRED_KEYS):
            return obj
    return None


def find_latest_checkpoint(
    state_dir: Path | None,
    min_mtime: float,
    stdout_text: str,
) -> dict[str, Any] | None:
    """Locate the checkpoint JSON produced by a Fleet run."""
    if state_dir is None:
        return None
    cp_dir = state_dir / "checkpoints"
    if not cp_dir.is_dir():
        return None

    id_match = TASK_ID_RE.search(stdout_text)
    if id_match:
        candidate = cp_dir / f"{id_match.group(1)}.json"
        if candidate.is_file():
            try:
                return json.loads(candidate.read_text(encoding="utf-8"))
            except (OSError, json.JSONDecodeError):
                pass

    recent = sorted(
        (p for p in cp_dir.glob("*.json") if p.stat().st_mtime >= min_mtime - 2.0),
        key=lambda p: p.stat().st_mtime,
        reverse=True,
    )
    if recent:
        try:
            return json.loads(recent[0].read_text(encoding="utf-8"))
        except (OSError, json.JSONDecodeError):
            return None
    return None


def build_fleet_spec(fixture_name: str) -> str:
    """Create a concise, path-safe read-only research specification."""
    return (
        f"Read-only benchmark task on the synthetic fixture repository '{fixture_name}'. "
        "Do NOT modify or delete any files. "
        "Count directories, regular files, excluded items, and logical byte totals using the exact "
        "rules of dev-logs/storage-cleaner/preview.py: exclude names matching "
        "secret|cred|vault|private|token|pass|key|cert|auth|wallet|config|login|secure|cookie|"
        "session|ssh|gpg|gnupg|keystore|kube|bitwarden|keepass|recovery|mnemonic|seed|encryp|"
        "sensitive|confidential|personal, leading '$', leading '.' unless in "
        "{.venv,.pytest_cache,.ruff_cache,.mypy_cache,.cache}, and skip "
        "{system volume information,appdata,programdata,users,windows,orchestrator-state,profiles,"
        "secrets,passwords}. Categorize bytes under cache/__pycache__/.pytest_cache/.ruff_cache/"
        ".mypy_cache/.cache/caches as cache_bytes, build/dist/target as build_bytes, and "
        "venv/.venv as env_bytes. Do NOT add bytes for node_modules or src. "
        "Return ONLY a single JSON object with keys: "
        '{"dirs": int, "files": int, "excluded": int, "cache_bytes": int, '
        '"build_bytes": int, "env_bytes": int}.'
    )


def run_fleet_trial(
    fleet_bat: Path,
    state_dir: Path | None,
    fixture: Path,
    expected: dict[str, int],
    timeout_s: int,
    auto_tier: str,
) -> dict[str, Any]:
    """Run one bounded live Fleet-Orchestrator research task and measure timing & spend."""
    before_ledger = snapshot_fleet_ledger(state_dir)
    spec_text = build_fleet_spec(fixture.name)

    with tempfile.TemporaryDirectory(prefix="wingov_fleet_io_") as io_dir:
        spec_file = Path(io_dir) / "spec.txt"
        out_file = Path(io_dir) / "result.txt"
        spec_file.write_text(spec_text, encoding="utf-8")

        cmd = [
            str(fleet_bat),
            "run-task",
            "--spec-file",
            str(spec_file),
            "--target-repo",
            str(fixture),
            "--kind",
            "research",
            "--auto-tier",
            auto_tier,
            "--no-antigravity",
            "--timeout",
            str(timeout_s),
            "--output-file",
            str(out_file),
        ]

        wall_start_epoch = time.time()
        t0 = time.perf_counter()
        timed_out = False
        exit_code: int | None = None
        stdout_text = ""
        stderr_text = ""

        try:
            proc = subprocess.run(
                cmd,
                capture_output=True,
                text=True,
                timeout=timeout_s + 30,
                check=False,
            )
            exit_code = proc.returncode
            stdout_text = proc.stdout or ""
            stderr_text = proc.stderr or ""
        except subprocess.TimeoutExpired as exc:
            timed_out = True
            stdout_text = (exc.stdout or "") if isinstance(exc.stdout, str) else ""
            stderr_text = (exc.stderr or "") if isinstance(exc.stderr, str) else ""

        wall_elapsed = time.perf_counter() - t0
        result_text = out_file.read_text(encoding="utf-8", errors="ignore") if out_file.is_file() else ""

    after_ledger = snapshot_fleet_ledger(state_dir)
    ledger_delta = diff_fleet_ledger(before_ledger, after_ledger)
    checkpoint = find_latest_checkpoint(state_dir, wall_start_epoch, stdout_text)

    task_id = checkpoint.get("task_id") if checkpoint else None
    if not task_id:
        m = TASK_ID_RE.search(stdout_text)
        task_id = m.group(1) if m else None

    cp_duration = checkpoint.get("actual_duration_s") if checkpoint else None
    if not result_text and checkpoint:
        result_text = str(checkpoint.get("result_text") or "")

    parsed = parse_json_object(result_text)
    exact_match = parsed == expected if parsed is not None else False
    field_matches = (
        {k: (parsed.get(k) == expected[k]) for k in REQUIRED_KEYS}
        if parsed is not None
        else {k: False for k in REQUIRED_KEYS}
    )

    overhead_s = (
        round(wall_elapsed - float(cp_duration), 3)
        if isinstance(cp_duration, (int, float))
        else None
    )

    # Redact any accidental absolute paths from stderr snippets
    stderr_summary = re.sub(r"[A-Za-z]:\\[^\s'\"]+", "<redacted-path>", stderr_text.strip())[:300]

    return {
        "task_id": task_id,
        "kind": "research",
        "auto_tier": auto_tier,
        "timeout_s": timeout_s,
        "timed_out": timed_out,
        "exit_code": exit_code,
        "wall_clock_s": round(wall_elapsed, 3),
        "checkpoint_duration_s": round(float(cp_duration), 3) if isinstance(cp_duration, (int, float)) else None,
        "orchestration_overhead_s": overhead_s,
        "checkpoint_verified": checkpoint.get("verified") if checkpoint else None,
        "parsed_output": parsed,
        "exact_match_expected": exact_match,
        "field_matches": field_matches,
        "ledger_delta": ledger_delta,
        "result_preview": re.sub(r"[A-Za-z]:\\[^\s'\"]+", "<redacted-path>", result_text.strip())[:400],
        "stderr_summary": stderr_summary,
    }


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--buckets", type=int, default=12, help="Number of synthetic project buckets")
    parser.add_argument("--files-per-group", type=int, default=35, help="Files per primary group per bucket")
    parser.add_argument("--trials", type=int, default=5, help="Local preview.py repeats per worker count")
    parser.add_argument("--run-fleet", action="store_true", help="Execute bounded live Fleet-Orchestrator trial(s)")
    parser.add_argument("--fleet-runs", type=int, choices=[1, 2], default=1, help="Bounded Fleet runs (max 2)")
    parser.add_argument("--timeout", type=int, default=180, help="Hard per-run Fleet timeout in seconds")
    parser.add_argument(
        "--auto-tier",
        choices=["efficiency", "balance", "intelligence"],
        default="balance",
    )
    parser.add_argument(
        "--fleet-bat",
        default=os.environ.get("FLEET_BAT", ""),
        help="Path to fleet.bat (or set FLEET_BAT env var)",
    )
    parser.add_argument(
        "--fleet-state-dir",
        default=os.environ.get("FLEET_STATE_DIR", ""),
        help="Path to Fleet orchestrator-state directory (or set FLEET_STATE_DIR env var)",
    )
    parser.add_argument("--json-out", default="", help="Optional path to write full JSON results")
    args = parser.parse_args()

    if os.name != "nt":
        sys.exit("Requires Windows file attributes for preview.py")

    with tempfile.TemporaryDirectory(prefix="wingov_bench_") as tmp_dir:
        fixture = Path(tmp_dir)
        t_build = time.perf_counter()
        expected = build_synthetic_fixture(fixture, buckets=args.buckets, files_per_group=args.files_per_group)
        fixture_build_s = round(time.perf_counter() - t_build, 4)

        w1 = run_local_preview(fixture, workers=1, trials=args.trials, expected=expected)
        w6 = run_local_preview(fixture, workers=6, trials=args.trials, expected=expected)

        w1_mean = w1["stats"].get("mean_s") or math.nan
        w6_mean = w6["stats"].get("mean_s") or math.nan
        speedup = round(w1_mean / w6_mean, 3) if w6_mean and not math.isnan(w1_mean) else None

        fleet_results: list[dict[str, Any]] = []
        if args.run_fleet:
            if not args.fleet_bat:
                sys.exit("error: --run-fleet requires --fleet-bat or FLEET_BAT env var")
            fleet_bat = Path(args.fleet_bat)
            if not fleet_bat.is_file():
                sys.exit("error: fleet.bat not found")
            state_dir = Path(args.fleet_state_dir) if args.fleet_state_dir else fleet_bat.parent / "orchestrator-state"
            if not state_dir.is_dir():
                state_dir = None
            for _ in range(args.fleet_runs):
                fleet_results.append(
                    run_fleet_trial(
                        fleet_bat=fleet_bat,
                        state_dir=state_dir,
                        fixture=fixture,
                        expected=expected,
                        timeout_s=args.timeout,
                        auto_tier=args.auto_tier,
                    )
                )

    report = {
        "fixture": {
            "buckets": args.buckets,
            "files_per_group": args.files_per_group,
            "fixture_build_s": fixture_build_s,
            "expected_counts": expected,
        },
        "local_deterministic": {
            "workers_1": w1,
            "workers_6": w6,
            "speedup_6_vs_1_mean": speedup,
        },
        "fleet_live": {
            "executed": bool(fleet_results),
            "runs": fleet_results,
        },
    }

    text = json.dumps(report, indent=2)
    if args.json_out:
        Path(args.json_out).write_text(text, encoding="utf-8")
    print(text)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

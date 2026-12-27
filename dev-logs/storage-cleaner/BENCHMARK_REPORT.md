# Deterministic Local Scanning vs. Live Fleet Orchestration Benchmark

Tracking issue: [#160](https://github.com/Aaradhya-Dev-Tamrakar/system-optimizer/issues/160).

Harness: [`benchmark_fleet.py`](benchmark_fleet.py). All measurements ran against disposable synthetic directory fixtures created under the OS temporary directory. No real user data, private paths, credentials, or cleanup mutations were used.

## Synthetic Fixture Specification

| Parameter | Value |
| --- | ---: |
| Project buckets (`project_00`..`project_11`) | 12 |
| Files per primary group (`cache`, `build`) | 35 |
| Expected `dirs` (including fixture root) | 109 |
| Expected `files` (regular, non-excluded) | 1,416 |
| Expected `excluded` (files + unentered dirs) | 60 |
| Expected `cache_bytes` (`cache`, `__pycache__`, `.pytest_cache`) | 155,638 |
| Expected `build_bytes` (`build`, `dist`) | 157,978 |
| Expected `env_bytes` (`venv`) | 32,976 |
| Fixture build time (local trial run 1 / run 2) | 1.6252 s / 0.9846 s |

Per bucket, the fixture also includes `node_modules/` (10 files, traversed without byte categorization), `src/` (10 files, uncategorized), `secrets/` (excluded dir), `keyboard/` (excluded dir exercising the `key` heuristic over-match), and sensitive filenames (`secret.txt`, `.env`, `credentials.json`).

## Timing Comparison (Repeated Local Trials vs. Bounded Live Fleet Run)

### Local Deterministic (`preview.py`, Run 1: standalone local pass, n = 5)

| Mode | Trials (s) | Min (s) | Median (s) | Mean (s) | Max (s) | Stdev (s) | Exact Match |
| --- | --- | ---: | ---: | ---: | ---: | ---: | --- |
| `--workers 1` | 1.0789, 0.6330, 0.6831, 0.7341, 0.8567 | 0.6330 | 0.7341 | 0.7972 | 1.0789 | 0.1781 | 5 / 5 |
| `--workers 6` | 0.9500, 0.9308, 0.9791, 0.9942, 0.9953 | 0.9308 | 0.9791 | 0.9699 | 0.9953 | 0.0285 | 5 / 5 |

Mean speedup (6 workers vs. 1 worker): **0.822x** (process-spawn overhead outweighs parallelism at 1,416 files).

### Combined Run (Local n = 5 + Bounded Live Fleet Run n = 1)

| Mode | Min (s) | Median (s) | Mean (s) | Max (s) | Stdev (s) | Slowdown vs. Local 1w Mean |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Local `preview.py --workers 1` | 0.6543 | 0.8003 | 0.8577 | 1.2766 | 0.2451 | 1.0x |
| Local `preview.py --workers 6` | 0.7850 | 1.0075 | 1.0984 | 1.6930 | 0.3692 | 1.28x |
| Fleet-Orchestrator (`--kind research --auto-tier balance --timeout 180`) | 75.077 | 75.077 | 75.077 | 75.077 | n/a (n = 1) | **87.5x** |

Breakdown of the live Fleet run (`task_2026-12-27_bf997b`, exit code 0, not timed out, checkpoint `verified: true`):

| Component | Duration (s) | Share of Wall-Clock |
| --- | ---: | ---: |
| Worker execution (`actual_duration_s` in checkpoint) | 69.100 | 92.0% |
| Orchestration / queue / dispatch / checkpoint overhead (`wall - checkpoint`) | 5.977 | 8.0% |
| **Total wall-clock** | **75.077** | **100.0%** |

Local `preview.py --workers 1` trials in the combined run: `0.7169, 0.8403, 1.2766, 0.8003, 0.6543` s.
Local `preview.py --workers 6` trials in the combined run: `0.7850, 1.1865, 0.8203, 1.6930, 1.0075` s.
Mean speedup (6 workers vs. 1 worker) in the combined run: **0.781x**.

## Correctness Comparison

| Field | Ground Truth | Local `--workers 1` | Local `--workers 6` | Fleet (`task_2026-12-27_bf997b`) |
| --- | ---: | ---: | ---: | ---: |
| `dirs` | 109 | 109 (match) | 109 (match) | **108 (off by -1)** |
| `files` | 1,416 | 1,416 (match) | 1,416 (match) | 1,416 (match) |
| `excluded` | 60 | 60 (match) | 60 (match) | **61 (off by +1)** |
| `cache_bytes` | 155,638 | 155,638 (match) | 155,638 (match) | 155,638 (match) |
| `build_bytes` | 157,978 | 157,978 (match) | 157,978 (match) | 157,978 (match) |
| `env_bytes` | 32,976 | 32,976 (match) | 32,976 (match) | 32,976 (match) |

The Fleet worker matched all regular file counts and all three byte-category totals, but misclassified one directory (`dirs: 108` vs `109`, `excluded: 61` vs `60`). Deterministic `preview.py` achieved exact 6/6 field parity in all 10/10 trials across both worker counts.

## Actual Orchestrator Spend vs. Local Proxies

Actual spend is recorded separately from local execution proxies:

### Actual Spend (from Fleet-Orchestrator Ledger Delta)

| Metric | Value | Source |
| --- | ---: | --- |
| Task ID | `task_2026-12-27_bf997b` | Checkpoint JSON |
| Active worker slot | `copilot-w5` (1 of 32 ready accounts) | Per-worker ledger delta |
| New ledger sessions | 1 | `ledger/copilot-w5.json` |
| Recorded spend (nano-AIU) | **578,792,000** | `ledger/copilot-w5.json` (`sessions` map) |
| Recorded spend (AIU credits, `nano_aiu / 1e9`) | **0.578792** | Derived using `credit_ledger.py` scale (`1e9`) |
| Provisional credit delta | 0 | `ledger/copilot-w5.json` (`provisional` list) |

### Local Proxies (Not Billable Spend)

| Metric | Value | Notes |
| --- | ---: | --- |
| Local `preview.py` AI credit spend | 0 | Pure local Win32/Python metadata traversal |
| Local `preview.py --workers 1` mean wall-clock | 0.8577 s | Includes Python startup (`-I -S -B`) |
| Local `preview.py --workers 6` mean wall-clock | 1.0984 s | Includes `ProcessPoolExecutor` spawn overhead |
| Fleet orchestration overhead | 5.977 s | Queue claim, routing, checkpoint write (local + IPC) |

## Caveats and Limitations

- **Single live Fleet sample (n = 1):** To stay strictly bounded on credit consumption and runtime (`--timeout 180`), only one live Copilot research run was executed. Latency and `AIU` consumption can vary with queue depth, model routing (`--auto-tier balance`), and prompt length.
- **Small fixture favors 1 worker locally:** On 1,416 files, `ProcessPoolExecutor(6)` spawn overhead makes 6 workers slightly slower (0.781x–0.822x) than 1 worker. On the historical ~400,000-file volume pass documented in [`README.md`](README.md), 6 partitioned processes averaged 2.48 s vs. 5.82 s for 1 process (~2.34x speedup).
- **Ledger unit semantics:** Fleet-Orchestrator's per-worker ledger stores integer `nano-AIU` values (1 AIU credit = `1,000,000,000` nano-AIU). A single simple directory-count task consumed 0.578792 AIU, whereas deterministic local scanning consumes 0 AIU.
- **No cleanup mutations:** Neither `preview.py` nor the Fleet research run deleted or modified files inside the fixture.

## Conclusion

For deterministic filesystem traversal and byte aggregation, local scanning is **~88x faster**, **exact across all 6 counted fields** (10/10 trials vs. 1 off-by-one dir/excluded mismatch), and incurs **0 AIU spend** (vs. **0.578792 AIU** for a single live Fleet worker call). Fleet orchestration should be reserved for ambiguous qualitative classification or cross-file reasoning — never for raw directory enumeration.

## Reproduce

```powershell
# Local deterministic only (zero spend)
python dev-logs/storage-cleaner/benchmark_fleet.py --trials 5

# With bounded live Fleet-Orchestrator trial (requires FLEET_BAT env var or --fleet-bat)
python dev-logs/storage-cleaner/benchmark_fleet.py --trials 5 --run-fleet --fleet-runs 1 --auto-tier balance --timeout 180 --fleet-bat <path-to-fleet.bat>
```

# Workload benchmark harness

This guide documents the repeatable local workload benchmark harness in [`scripts/validation/Run-WorkloadBenchmark.ps1`](../../scripts/validation/Run-WorkloadBenchmark.ps1) (tracked in issue `#142`). It implements the benchmark protocol defined in [`docs/testing/validation.md`](validation.md).

## Purpose

The harness compares three explicit operating conditions under the same workload and host configuration:

| Condition | Meaning |
| --- | --- |
| `Baseline` | Stock OS state with WinGovernor closed. |
| `InactiveOptimizer` | WinGovernor running with automatic optimizations disabled. |
| `SingleOptimization` | WinGovernor running with exactly one optimization enabled (named via `-OptimizationName`). |

Run one optimization at a time so any timing or memory shift can be attributed cleanly.

## Methodology

- **Warm-up and repeated trials:** Defaults to 1 unmeasured warm-up trial and 5 measured trials per condition (`-WarmupTrials`, `-Trials`).
- **Order alternation:** Pass `-AlternateOrder` to reverse condition order on even-numbered trials and reduce thermal or drift bias.
- **Metrics:** Records `responsivenessMs` (timer dispatch latency), `throughputMs` (CPU/memory workload duration), and `memoryDeltaMb` (working-set change across the workload).
- **Optional telemetry:** Probes WMI/CIM thermal zone, battery, and power supply classes when available. Unsupported sensors return `null` with `status: "unsupported"` and do not fail the run.
- **Variability statistics:** Computes `count`, `min`, `median`, `mean`, `max`, `stdev` (sample standard deviation), and `range` per condition and metric.
- **Comparison assessments:** For every pair present (`InactiveOptimizer vs Baseline`, `SingleOptimization vs Baseline`, `SingleOptimization vs InactiveOptimizer`), reports median delta, percent delta, and `assessment`:
  - `inconclusive` when `|deltaMedian| <= max(refStdev, targetStdev)`
  - `lower` when the target median is lower beyond the noise floor
  - `higher` when the target median is higher beyond the noise floor

## Usage

### Deterministic dry run (CI and local smoke test)

```powershell
powershell -ExecutionPolicy Bypass -File scripts\validation\Run-WorkloadBenchmark.ps1 -DryRun -OptimizationName GameDVR -Trials 5 -OutputDir .\bench-out
```

`-DryRun` uses seeded synthetic timings (`-Seed`, default `142`), skips live thermal/power queries, and requires no elevated privileges or system changes.

### Live local comparison

Run each condition with the same power source (prefer AC), closed background apps, and unchanged driver versions:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\validation\Run-WorkloadBenchmark.ps1 -OptimizationName GameDVR -Trials 5 -WarmupTrials 1 -AlternateOrder -OutputDir .\bench-live
```

### Single condition capture

```powershell
powershell -ExecutionPolicy Bypass -File scripts\validation\Run-WorkloadBenchmark.ps1 -Mode SingleOptimization -OptimizationName SysMainPause -Trials 5 -OutputDir .\bench-single
```

## Output artifacts

Each run writes two BOM-less UTF-8 files to `-OutputDir`:

- `workload-benchmark.json` — structured report (`schemaVersion: 1`) containing host summary, raw trials, summary statistics, comparison deltas, and telemetry status.
- `workload-benchmark.md` — human-readable summary table suitable for attaching to pull requests or release evidence reviews.

## Privacy and redaction

The script sanitizes paths, usernames, and hostnames before writing JSON or Markdown output:

- Known Windows/POSIX profile prefixes and `[A-Za-z]:\Users\<name>` / `/(Users|home)/<name>` segments are replaced with `<USERPROFILE>`, `<LOCALAPPDATA>`, `<APPDATA>`, `<PROGRAMFILES>`, or `<PROGRAMFILESX86>`.
- Hostnames and account usernames are replaced with `<HOST>` and `<USER>`.
- Review generated reports before attaching them to public issues or pull requests.

## Compatibility

`Run-WorkloadBenchmark.ps1` uses only built-in PowerShell cmdlets and targets both Windows PowerShell 5.1 and PowerShell 7+. No third-party modules are required.

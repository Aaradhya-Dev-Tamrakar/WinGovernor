using System.Text;
using WinGovernor.Services;

namespace WinGovernor.Tests;

public sealed class AutoProfileAndBenchmarkTests
{
    [Fact]
    public void Auto_profile_rules_default_to_disabled_when_setting_is_absent_or_unreadable()
    {
        var absent = new AutoProfileRuleService(_ => null);
        var unreadable = new AutoProfileRuleService(_ => throw new UnauthorizedAccessException());

        Assert.False(absent.Enabled);
        Assert.False(unreadable.Enabled);
    }

    [Fact]
    public void Disabled_or_manually_overridden_rules_keep_the_current_profile()
    {
        var disabled = new AutoProfileRuleService(_ => null);
        var enabled = new AutoProfileRuleService(_ => 1);

        Assert.Equal(
            BoostProfile.WorkMode,
            disabled.EvaluateTargetProfile(new[] { "Zoom" }, BoostProfile.WorkMode, isManuallyOverridden: false));
        Assert.Equal(
            BoostProfile.GameMode,
            enabled.EvaluateTargetProfile(new[] { "Zoom" }, BoostProfile.GameMode, isManuallyOverridden: true));
    }

    [Fact]
    public void Call_mode_takes_precedence_and_requires_two_consecutive_matches()
    {
        var service = new AutoProfileRuleService(_ => 1);
        service.GameModeProcessNames.Add("samplegame");

        Assert.Equal(
            BoostProfile.None,
            service.EvaluateTargetProfile(new[] { "samplegame", "zOoM" }, BoostProfile.None, false));
        Assert.Equal(
            BoostProfile.CallMode,
            service.EvaluateTargetProfile(new[] { "samplegame", "zOoM" }, BoostProfile.None, false));
    }

    [Fact]
    public void Default_game_allowlist_is_explicit_and_does_not_match_browsers_or_ides()
    {
        var service = new AutoProfileRuleService(_ => true);

        Assert.Equal(BoostProfile.None, service.EvaluateTargetProfile(new[] { "chrome", "devenv", "Code" }, BoostProfile.None, false));
        Assert.Equal(BoostProfile.None, service.EvaluateTargetProfile(new[] { "chrome", "devenv", "Code" }, BoostProfile.None, false));
        Assert.Equal(BoostProfile.None, service.EvaluateTargetProfile(new[] { "FortniteClient-Win64-Shipping" }, BoostProfile.None, false));
        Assert.Equal(BoostProfile.GameMode, service.EvaluateTargetProfile(new[] { "FortniteClient-Win64-Shipping" }, BoostProfile.None, false));
    }

    [Fact]
    public void Clearing_matching_processes_returns_to_none_after_hysteresis()
    {
        var service = new AutoProfileRuleService(_ => true);
        service.GameModeProcessNames.Add("samplegame");

        Assert.Equal(BoostProfile.None, service.EvaluateTargetProfile(new[] { "samplegame" }, BoostProfile.None, false));
        Assert.Equal(BoostProfile.GameMode, service.EvaluateTargetProfile(new[] { "samplegame" }, BoostProfile.None, false));
        Assert.Equal(BoostProfile.GameMode, service.EvaluateTargetProfile(Array.Empty<string>(), BoostProfile.GameMode, false));
        Assert.Equal(BoostProfile.None, service.EvaluateTargetProfile(Array.Empty<string>(), BoostProfile.GameMode, false));
    }

    [Fact]
    public void Enabled_setting_can_be_injected_and_updated()
    {
        object? storedValue = null;
        var service = new AutoProfileRuleService(_ => storedValue, (_, value) => storedValue = value);

        Assert.False(service.Enabled);
        service.Enabled = true;
        Assert.True(service.Enabled);
        Assert.Equal(1, storedValue);
    }

    [Fact]
    public void Tray_idle_windowless_processes_do_not_trigger_call_or_game_mode()
    {
        var service = new AutoProfileRuleService(_ => 1);
        var trayIdle = new[]
        {
            new AutoProfileProcessSample(101, "WhatsApp", HasVisibleWindow: false, IsForeground: false),
            new AutoProfileProcessSample(102, "Teams", HasVisibleWindow: false, IsForeground: false),
            new AutoProfileProcessSample(103, "cs2", HasVisibleWindow: false, IsForeground: false),
        };

        Assert.Equal(BoostProfile.None, service.EvaluateTargetProfile(trayIdle, BoostProfile.None, false));
        Assert.Equal(BoostProfile.None, service.EvaluateTargetProfile(trayIdle, BoostProfile.None, false));
        Assert.Equal(BoostProfile.None, service.EvaluateTargetProfile(trayIdle, BoostProfile.None, false));

        var activeCall = new[]
        {
            new AutoProfileProcessSample(101, "WhatsApp", HasVisibleWindow: true, IsForeground: false),
            new AutoProfileProcessSample(103, "cs2", HasVisibleWindow: false, IsForeground: false),
        };
        Assert.Equal(BoostProfile.None, service.EvaluateTargetProfile(activeCall, BoostProfile.None, false));
        Assert.Equal(BoostProfile.CallMode, service.EvaluateTargetProfile(activeCall, BoostProfile.None, false));

        var foregroundGame = new[]
        {
            new AutoProfileProcessSample(103, "cs2", HasVisibleWindow: false, IsForeground: true),
        };
        Assert.Equal(BoostProfile.CallMode, service.EvaluateTargetProfile(foregroundGame, BoostProfile.CallMode, false));
        Assert.Equal(BoostProfile.GameMode, service.EvaluateTargetProfile(foregroundGame, BoostProfile.CallMode, false));
    }

    [Fact]
    public async Task AutoProfileMonitor_skips_when_disabled_or_overridden_and_switches_when_enabled()
    {
        bool enabled = false;
        int sampleCalls = 0;
        BoostProfile active = BoostProfile.None;
        var applied = new List<BoostProfile>();
        var rules = new AutoProfileRuleService(_ => enabled ? 1 : 0);

        using var monitor = new AutoProfileMonitor(
            rules,
            () => active,
            profile =>
            {
                active = profile;
                applied.Add(profile);
                return Task.CompletedTask;
            },
            () =>
            {
                sampleCalls++;
                return new[]
                {
                    new AutoProfileProcessSample(200, "Zoom", HasVisibleWindow: true, IsForeground: false),
                };
            },
            TimeSpan.FromMinutes(10));

        Assert.False(await monitor.EvaluateOnceAsync());
        Assert.Equal(0, sampleCalls);

        enabled = true;
        Assert.False(await monitor.EvaluateOnceAsync()); // hysteresis match 1
        Assert.Equal(1, sampleCalls);
        Assert.True(await monitor.EvaluateOnceAsync()); // hysteresis match 2 -> activates CallMode
        Assert.Equal(BoostProfile.CallMode, active);
        Assert.Equal(new[] { BoostProfile.CallMode }, applied);

        rules.MarkManualOverride();
        Assert.False(await monitor.EvaluateOnceAsync());
        Assert.Equal(2, sampleCalls); // skipped sampling while overridden

        rules.ClearManualOverride();
        Assert.False(rules.IsManuallyOverridden);
        Assert.False(await monitor.EvaluateOnceAsync()); // match 1 (already CallMode -> stays CallMode)
        Assert.Equal(3, sampleCalls);

        monitor.Dispose();
        Assert.False(await monitor.EvaluateOnceAsync());
        Assert.Equal(3, sampleCalls);
    }

    [Fact]
    public void Benchmark_summary_parses_report_schema_and_metrics()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            string reportPath = Path.Combine(directory, "workload-benchmark.json");
            File.WriteAllText(reportPath, CreateReport(DateTimeOffset.Parse("2026-12-31T10:20:30Z")));

            WorkloadBenchmarkSummary summary = Assert.IsType<WorkloadBenchmarkSummary>(
                new WorkloadBenchmarkSummaryService().LoadSummary(reportPath));

            Assert.Equal(DateTimeOffset.Parse("2026-12-31T10:20:30Z"), summary.CapturedAtUtc);
            Assert.Equal("Windows 11 (10.0.22631)", summary.OsBuildLabel);
            Assert.Equal("GameDVR", summary.OptimizationName);
            Assert.Equal(2, summary.ScenarioCount);
            Assert.Equal(150.25, summary.Metrics[0].BaselineMedian);
            Assert.Equal(145.25, summary.Metrics[0].OptimizedMedian);
            Assert.Equal(-3.33, summary.Metrics[0].DeltaPercent);
            Assert.Contains("synthetic", Assert.Single(summary.Notes), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Benchmark_summary_rejects_missing_malformed_and_oversized_reports()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            var service = new WorkloadBenchmarkSummaryService();
            Assert.Null(service.LoadSummary(Path.Combine(directory, "missing.json")));

            string malformedPath = Path.Combine(directory, "malformed.json");
            File.WriteAllText(malformedPath, "{ definitely not json");
            Assert.Null(service.LoadSummary(malformedPath));

            string oversizedPath = Path.Combine(directory, "oversized.json");
            using (var stream = new FileStream(oversizedPath, FileMode.CreateNew, FileAccess.Write))
            {
                byte[] chunk = Encoding.UTF8.GetBytes(new string('x', 8192));
                long remaining = WorkloadBenchmarkSummaryService.MaximumReportBytes + 1;
                while (remaining > 0)
                {
                    int count = (int)Math.Min(chunk.Length, remaining);
                    stream.Write(chunk, 0, count);
                    remaining -= count;
                }
            }

            Assert.Null(service.LoadSummary(oversizedPath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Find_latest_summary_chooses_newest_report_timestamp()
    {
        string directory = CreateTemporaryDirectory();
        try
        {
            string olderDirectory = Directory.CreateDirectory(Path.Combine(directory, "older")).FullName;
            string newerDirectory = Directory.CreateDirectory(Path.Combine(directory, "newer")).FullName;
            File.WriteAllText(
                Path.Combine(olderDirectory, "workload-benchmark.json"),
                CreateReport(DateTimeOffset.Parse("2026-12-30T10:00:00Z")));
            File.WriteAllText(
                Path.Combine(newerDirectory, "workload-benchmark.json"),
                CreateReport(DateTimeOffset.Parse("2026-12-31T10:00:00Z")));

            WorkloadBenchmarkSummary summary = Assert.IsType<WorkloadBenchmarkSummary>(
                new WorkloadBenchmarkSummaryService().FindLatestSummary(directory));

            Assert.Equal(DateTimeOffset.Parse("2026-12-31T10:00:00Z"), summary.CapturedAtUtc);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string CreateTemporaryDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"WinGovernorTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static string CreateReport(DateTimeOffset capturedAt) => $$"""
        {
          "schemaVersion": 1,
          "dryRun": true,
          "capturedAtUtc": "{{capturedAt:O}}",
          "optimizationName": "GameDVR",
          "host": { "osCaption": "Windows 11", "osVersion": "10.0.22631" },
          "conditions": [
            {
              "mode": "Baseline",
              "metrics": {
                "responsivenessMs": { "median": 150.25 },
                "throughputMs": { "median": 320.5 },
                "memoryDeltaMb": { "median": 8.0 }
              },
              "telemetry": { "note": "ok" }
            },
            {
              "mode": "SingleOptimization",
              "metrics": {
                "responsivenessMs": { "median": 145.25 },
                "throughputMs": { "median": 300.5 },
                "memoryDeltaMb": { "median": 7.0 }
              },
              "telemetry": { "note": "ok" }
            }
          ],
          "comparisons": [
            {
              "reference": "Baseline",
              "target": "SingleOptimization",
              "deltas": [
                { "metric": "responsivenessMs", "referenceMedian": 150.25, "targetMedian": 145.25, "deltaMedianPct": -3.33, "assessment": "lower" },
                { "metric": "throughputMs", "referenceMedian": 320.5, "targetMedian": 300.5, "deltaMedianPct": -6.24, "assessment": "lower" },
                { "metric": "memoryDeltaMb", "referenceMedian": 8.0, "targetMedian": 7.0, "deltaMedianPct": -12.5, "assessment": "lower" }
              ]
            }
          ]
        }
        """;
}

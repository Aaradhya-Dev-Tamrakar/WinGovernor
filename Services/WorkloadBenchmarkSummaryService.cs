using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security;
using System.Text.Json;

namespace WinGovernor.Services
{
    public sealed record WorkloadBenchmarkMetricSummary(
        string MetricName,
        double? BaselineMedian,
        double? OptimizedMedian,
        double? DeltaPercent,
        string? Assessment);

    public sealed record WorkloadBenchmarkSummary(
        DateTimeOffset CapturedAtUtc,
        string? OsBuildLabel,
        string? OptimizationName,
        bool IsDryRun,
        int ScenarioCount,
        IReadOnlyList<WorkloadBenchmarkMetricSummary> Metrics,
        IReadOnlyList<string> Notes);

    public sealed class WorkloadBenchmarkSummaryService
    {
        public const long MaximumReportBytes = 2 * 1024 * 1024;
        private const string DefaultReportDirectory = "WinGovernor\\benchmark-runs";
        private static readonly string[] MetricNames = { "responsivenessMs", "throughputMs", "memoryDeltaMb" };

        public WorkloadBenchmarkSummary? LoadSummary(string reportPath)
        {
            if (string.IsNullOrWhiteSpace(reportPath))
            {
                return null;
            }

            try
            {
                var file = new FileInfo(reportPath);
                if (!file.Exists || file.Length > MaximumReportBytes)
                {
                    return null;
                }

                using JsonDocument document = JsonDocument.Parse(File.ReadAllText(reportPath));
                return TryCreateSummary(document.RootElement);
            }
            catch (Exception ex) when (ex is IOException
                                      or UnauthorizedAccessException
                                      or SecurityException
                                      or JsonException
                                      or InvalidOperationException
                                      or ArgumentException
                                      or NotSupportedException)
            {
                return null;
            }
        }

        public WorkloadBenchmarkSummary? FindLatestSummary(string? directory = null)
        {
            string root = directory ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                DefaultReportDirectory);
            try
            {
                if (!Directory.Exists(root))
                {
                    return null;
                }

                return Directory.EnumerateFiles(root, "workload-benchmark.json", SearchOption.AllDirectories)
                    .Select(path => LoadSummary(path))
                    .Where(summary => summary is not null)
                    .OrderByDescending(summary => summary!.CapturedAtUtc)
                    .FirstOrDefault();
            }
            catch (Exception ex) when (ex is IOException
                                      or UnauthorizedAccessException
                                      or SecurityException
                                      or ArgumentException
                                      or NotSupportedException)
            {
                return null;
            }
        }

        private static WorkloadBenchmarkSummary? TryCreateSummary(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("schemaVersion", out JsonElement schemaVersion)
                || !schemaVersion.TryGetInt32(out int version)
                || version != 1
                || !root.TryGetProperty("capturedAtUtc", out JsonElement capturedAtElement)
                || !DateTimeOffset.TryParse(capturedAtElement.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset capturedAt)
                || !root.TryGetProperty("conditions", out JsonElement conditions)
                || conditions.ValueKind != JsonValueKind.Array
                || conditions.GetArrayLength() == 0)
            {
                return null;
            }

            foreach (JsonElement condition in conditions.EnumerateArray())
            {
                if (!IsValidCondition(condition))
                {
                    return null;
                }
            }

            JsonElement baseline = FindCondition(conditions, "Baseline");
            JsonElement optimized = FindCondition(conditions, "SingleOptimization");
            string? optimizedMode = optimized.ValueKind == JsonValueKind.Object ? "SingleOptimization" : null;
            if (optimizedMode is null)
            {
                optimized = FindCondition(conditions, "InactiveOptimizer");
                optimizedMode = optimized.ValueKind == JsonValueKind.Object ? "InactiveOptimizer" : null;
            }

            JsonElement comparison = FindComparison(root, optimizedMode);
            var metrics = new List<WorkloadBenchmarkMetricSummary>(MetricNames.Length);
            foreach (string metricName in MetricNames)
            {
                double? baselineMedian = ReadMetricMedian(baseline, metricName);
                double? optimizedMedian = ReadMetricMedian(optimized, metricName);
                JsonElement delta = FindDelta(comparison, metricName);
                double? deltaPercent = ReadNullableNumber(delta, "deltaMedianPct");
                if (!deltaPercent.HasValue && baselineMedian.HasValue && optimizedMedian.HasValue && Math.Abs(baselineMedian.Value) > 1e-9)
                {
                    deltaPercent = Math.Round((optimizedMedian.Value - baselineMedian.Value) / baselineMedian.Value * 100.0, 2);
                }

                metrics.Add(new WorkloadBenchmarkMetricSummary(
                    metricName,
                    baselineMedian,
                    optimizedMedian,
                    deltaPercent,
                    ReadString(delta, "assessment")));
            }

            string? osBuildLabel = ReadString(ReadProperty(root, "host"), "osCaption");
            string? osVersion = ReadString(ReadProperty(root, "host"), "osVersion");
            if (!string.IsNullOrWhiteSpace(osVersion))
            {
                osBuildLabel = string.IsNullOrWhiteSpace(osBuildLabel)
                    ? osVersion
                    : $"{osBuildLabel} ({osVersion})";
            }

            var notes = new List<string>();
            bool isDryRun = ReadBoolean(root, "dryRun");
            if (isDryRun)
            {
                notes.Add("Dry-run report; workload measurements are synthetic.");
            }

            foreach (JsonElement condition in conditions.EnumerateArray())
            {
                JsonElement telemetry = ReadProperty(condition, "telemetry");
                string? telemetryNote = ReadString(telemetry, "note");
                string? mode = ReadString(condition, "mode");
                if (!string.IsNullOrWhiteSpace(telemetryNote) && !string.Equals(telemetryNote, "ok", StringComparison.OrdinalIgnoreCase))
                {
                    notes.Add($"{mode ?? "Scenario"} telemetry: {telemetryNote}");
                }
            }

            return new WorkloadBenchmarkSummary(
                capturedAt.ToUniversalTime(),
                osBuildLabel,
                ReadString(root, "optimizationName"),
                isDryRun,
                conditions.GetArrayLength(),
                new ReadOnlyCollection<WorkloadBenchmarkMetricSummary>(metrics),
                new ReadOnlyCollection<string>(notes));
        }

        private static JsonElement FindCondition(JsonElement conditions, string mode)
        {
            foreach (JsonElement condition in conditions.EnumerateArray())
            {
                if (string.Equals(ReadString(condition, "mode"), mode, StringComparison.OrdinalIgnoreCase))
                {
                    return condition;
                }
            }

            return default;
        }

        private static bool IsValidCondition(JsonElement condition)
        {
            JsonElement metrics = ReadProperty(condition, "metrics");
            if (condition.ValueKind != JsonValueKind.Object
                || string.IsNullOrWhiteSpace(ReadString(condition, "mode"))
                || metrics.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            foreach (string metricName in MetricNames)
            {
                if (!ReadNullableNumber(ReadProperty(metrics, metricName), "median").HasValue)
                {
                    return false;
                }
            }

            return true;
        }

        private static JsonElement FindComparison(JsonElement root, string? targetMode)
        {
            if (targetMode is null || !root.TryGetProperty("comparisons", out JsonElement comparisons) || comparisons.ValueKind != JsonValueKind.Array)
            {
                return default;
            }

            foreach (JsonElement comparison in comparisons.EnumerateArray())
            {
                if (string.Equals(ReadString(comparison, "reference"), "Baseline", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(ReadString(comparison, "target"), targetMode, StringComparison.OrdinalIgnoreCase))
                {
                    return comparison;
                }
            }

            return default;
        }

        private static JsonElement FindDelta(JsonElement comparison, string metricName)
        {
            if (comparison.ValueKind != JsonValueKind.Object
                || !comparison.TryGetProperty("deltas", out JsonElement deltas)
                || deltas.ValueKind != JsonValueKind.Array)
            {
                return default;
            }

            foreach (JsonElement delta in deltas.EnumerateArray())
            {
                if (string.Equals(ReadString(delta, "metric"), metricName, StringComparison.OrdinalIgnoreCase))
                {
                    return delta;
                }
            }

            return default;
        }

        private static double? ReadMetricMedian(JsonElement condition, string metricName)
        {
            return ReadNullableNumber(ReadProperty(ReadProperty(condition, "metrics"), metricName), "median");
        }

        private static JsonElement ReadProperty(JsonElement element, string name)
        {
            return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value)
                ? value
                : default;
        }

        private static string? ReadString(JsonElement element, string name)
        {
            JsonElement value = ReadProperty(element, name);
            return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }

        private static double? ReadNullableNumber(JsonElement element, string name)
        {
            JsonElement value = ReadProperty(element, name);
            if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number) && double.IsFinite(number))
            {
                return number;
            }

            return null;
        }

        private static bool ReadBoolean(JsonElement element, string name)
        {
            JsonElement value = ReadProperty(element, name);
            return value.ValueKind == JsonValueKind.True;
        }
    }
}

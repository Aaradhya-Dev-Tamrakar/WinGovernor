using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using WinGovernor.Core;
using WinGovernor.Models;
using WinGovernor.Native;
using WinGovernor.Services;

namespace WinGovernor.Cli;

/// <summary>
/// Unprivileged local read-only diagnostics fallback used when WinGovernor.exe is closed.
/// </summary>
public interface ILocalReadOnlyFallback
{
    MemoryStatusDto GetMemoryStatus();
    HangHistoryDto ListRecentHangs(int limit, CancellationToken cancellationToken = default);
    PowerPlanListDto ListPowerPlans();
    Task<CpuStatusDto> GetCpuStatusAsync(int topCount, CancellationToken cancellationToken = default);
    Task<SystemStatusDto> GetOfflineSystemStatusAsync(CancellationToken cancellationToken = default);
    BoostStatusDto GetOfflineBoostStatus();
}

/// <summary>
/// Reads local Windows memory, hang logs, power plans, and best-effort CPU usage without elevation.
/// </summary>
public sealed class LocalReadOnlyFallback : ILocalReadOnlyFallback
{
    internal const int MaxRecentLogEntries = 1000;
    private const int CpuSampleDelayMs = 150;

    internal static readonly string[] CanonicalBoostProfiles =
    [
        "None",
        "GameMode",
        "WorkMode",
        "StudyMode",
        "CallMode",
        "IdleMode"
    ];

    private readonly string _hangLogPath;
    private readonly int _cpuSampleDelayMs;

    public LocalReadOnlyFallback(string? hangLogPath = null, int cpuSampleDelayMs = CpuSampleDelayMs)
    {
        _hangLogPath = string.IsNullOrWhiteSpace(hangLogPath)
            ? HangLogLocation.FilePath
            : hangLogPath;
        _cpuSampleDelayMs = Math.Clamp(cpuSampleDelayMs, 10, 2000);
    }

    public MemoryStatusDto GetMemoryStatus()
    {
        DateTimeOffset sampledAt = DateTimeOffset.UtcNow;
        if (!OperatingSystem.IsWindows())
        {
            return new MemoryStatusDto(
                Status: "unavailable",
                SampledAtUtc: sampledAt,
                TotalPhysicalBytes: null,
                AvailableBytes: null,
                InUseBytes: null,
                StandbyBytes: null,
                FreeBytes: null,
                InUsePercent: null,
                StandbyPercent: null,
                FreePercent: null);
        }

        MemoryMetrics metrics = MemoryStatusReader.Read();
        bool physicalAvailable = metrics.TotalPhysicalBytes > 0;
        string status = physicalAvailable && metrics.StandbyBytes.HasValue
            ? "ok"
            : physicalAvailable || metrics.StandbyBytes.HasValue
                ? "partial"
                : "unavailable";

        return new MemoryStatusDto(
            Status: status,
            SampledAtUtc: sampledAt,
            TotalPhysicalBytes: physicalAvailable ? metrics.TotalPhysicalBytes : null,
            AvailableBytes: physicalAvailable ? metrics.AvailableBytes : null,
            InUseBytes: physicalAvailable ? metrics.InUseBytes : null,
            StandbyBytes: metrics.StandbyBytes,
            FreeBytes: metrics.FreeBytes,
            InUsePercent: physicalAvailable ? Math.Round(metrics.InUsePercent, 2) : null,
            StandbyPercent: metrics.StandbyPercent is double standbyPct ? Math.Round(standbyPct, 2) : null,
            FreePercent: metrics.FreePercent is double freePct ? Math.Round(freePct, 2) : null);
    }

    public HangHistoryDto ListRecentHangs(int limit, CancellationToken cancellationToken = default)
    {
        if (limit < IpcMethodRouter.MinHangLimit || limit > IpcMethodRouter.MaxHangLimit)
        {
            throw new ArgumentOutOfRangeException(
                nameof(limit),
                $"Limit must be between {IpcMethodRouter.MinHangLimit} and {IpcMethodRouter.MaxHangLimit}.");
        }

        try
        {
            using var stream = new FileStream(
                _hangLogPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);

            var recentEntries = new Queue<HangRecordDto?>(MaxRecentLogEntries);
            while (reader.ReadLine() is { } line)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                if (recentEntries.Count == MaxRecentLogEntries)
                {
                    recentEntries.Dequeue();
                }

                recentEntries.Enqueue(ParseHangEntry(line));
            }

            // End-of-episode updates are appended with the same (Pid, Timestamp); keep the latest entry.
            HangRecordDto[] records = recentEntries
                .Reverse()
                .OfType<HangRecordDto>()
                .DistinctBy(entry => (entry.Pid, entry.Timestamp))
                .OrderByDescending(entry => entry.Timestamp)
                .Take(limit)
                .ToArray();

            int skippedEntries = recentEntries.Count(entry => entry is null);
            string status = skippedEntries == 0 ? "ok" : "partial";
            return new HangHistoryDto(status, records, skippedEntries);
        }
        catch (FileNotFoundException)
        {
            return new HangHistoryDto("missing", [], 0);
        }
        catch (DirectoryNotFoundException)
        {
            return new HangHistoryDto("missing", [], 0);
        }
        catch (IOException)
        {
            return new HangHistoryDto("unavailable", [], 0);
        }
        catch (UnauthorizedAccessException)
        {
            return new HangHistoryDto("unavailable", [], 0);
        }
    }

    public PowerPlanListDto ListPowerPlans()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new PowerPlanListDto([]);
        }

        var service = new PowerPlanService();
        PowerPlanDto[] plans = service.GetPlans()
            .Select(p => new PowerPlanDto(p.Id, p.Name, p.IsActive))
            .ToArray();

        return new PowerPlanListDto(plans);
    }

    public async Task<CpuStatusDto> GetCpuStatusAsync(int topCount, CancellationToken cancellationToken = default)
    {
        if (topCount < 0 || topCount > IpcMethodRouter.MaxCpuTopCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(topCount),
                $"topCount must be between 0 and {IpcMethodRouter.MaxCpuTopCount}.");
        }

        if (!OperatingSystem.IsWindows())
        {
            return new CpuStatusDto(0.0, [], DateTimeOffset.UtcNow);
        }

        return await SampleWindowsCpuAsync(topCount, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SystemStatusDto> GetOfflineSystemStatusAsync(CancellationToken cancellationToken = default)
    {
        MemoryStatusDto memory = GetMemoryStatus();
        CpuStatusDto cpu = await GetCpuStatusAsync(0, cancellationToken).ConfigureAwait(false);
        PowerPlanListDto plans = ListPowerPlans();
        PowerPlanDto? activePlan = plans.Plans.FirstOrDefault(p => p.IsActive);

        return new SystemStatusDto(
            AppVersion: "offline",
            AppRunning: false,
            LocalIpcControlEnabled: false,
            Memory: memory,
            CpuPercent: cpu.OverallCpuPercent,
            ActiveBoostProfile: "None",
            ActivePowerPlan: activePlan,
            AutoCleanEnabled: false,
            AutoTameEnabled: false,
            AutoKillHungEnabled: false,
            ActiveHangCount: 0,
            SampledAtUtc: DateTimeOffset.UtcNow);
    }

    public BoostStatusDto GetOfflineBoostStatus() =>
        new("None", [.. CanonicalBoostProfiles]);

    // Project exclusively onto HangRecordDto fields; full executable paths and extra metadata stay local.
    private static HangRecordDto? ParseHangEntry(string line)
    {
        try
        {
            HangRecordDto? entry = JsonSerializer.Deserialize<HangRecordDto>(line, IpcJson.Options);
            return entry is { Pid: > 0 } && entry.Timestamp != default ? entry : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    private async Task<CpuStatusDto> SampleWindowsCpuAsync(int topCount, CancellationToken cancellationToken)
    {
        bool hasStartTimes = GetSystemTimes(out FILETIME idleStart, out FILETIME kernelStart, out FILETIME userStart);
        Dictionary<int, ProcessCpuSnapshot>? startProcs = topCount > 0 ? CaptureProcessSnapshots() : null;
        Stopwatch wallClock = Stopwatch.StartNew();

        await Task.Delay(_cpuSampleDelayMs, cancellationToken).ConfigureAwait(false);

        wallClock.Stop();
        bool hasEndTimes = GetSystemTimes(out FILETIME idleEnd, out FILETIME kernelEnd, out FILETIME userEnd);

        ulong totalSystemDelta = 0;
        double overallCpu = 0.0;
        if (hasStartTimes && hasEndTimes)
        {
            ulong idleDelta = SafeDelta(ToUInt64(idleEnd), ToUInt64(idleStart));
            ulong kernelDelta = SafeDelta(ToUInt64(kernelEnd), ToUInt64(kernelStart));
            ulong userDelta = SafeDelta(ToUInt64(userEnd), ToUInt64(userStart));
            totalSystemDelta = kernelDelta + userDelta;
            ulong busyDelta = totalSystemDelta > idleDelta ? totalSystemDelta - idleDelta : 0;
            if (totalSystemDelta > 0)
            {
                overallCpu = Math.Round(Math.Clamp((double)busyDelta / totalSystemDelta * 100.0, 0.0, 100.0), 2);
            }
        }

        CpuHogDto[] hogs = [];
        if (topCount > 0 && startProcs is not null)
        {
            double denominatorTicks = totalSystemDelta > 0
                ? totalSystemDelta
                : Math.Max(1.0, wallClock.Elapsed.Ticks * (double)Math.Max(1, Environment.ProcessorCount));

            Dictionary<int, ProcessCpuSnapshot> endProcs = CaptureProcessSnapshots();
            var candidates = new List<CpuHogDto>(endProcs.Count);

            foreach ((int pid, ProcessCpuSnapshot endSnap) in endProcs)
            {
                if (!startProcs.TryGetValue(pid, out ProcessCpuSnapshot startSnap))
                {
                    continue;
                }

                long procDeltaTicks = endSnap.TotalProcessorTicks - startSnap.TotalProcessorTicks;
                if (procDeltaTicks < 0)
                {
                    continue;
                }

                double cpuPct = Math.Round(
                    Math.Clamp((double)procDeltaTicks / denominatorTicks * 100.0, 0.0, 100.0),
                    2);

                // Intentionally omit full executable paths; IsForeground is false in offline best-effort mode.
                candidates.Add(new CpuHogDto(
                    Pid: pid,
                    Name: endSnap.Name,
                    CpuPercent: cpuPct,
                    IsForeground: false,
                    Priority: endSnap.Priority));
            }

            hogs = candidates
                .OrderByDescending(h => h.CpuPercent)
                .ThenBy(h => h.Pid)
                .Take(topCount)
                .ToArray();
        }

        return new CpuStatusDto(overallCpu, hogs, DateTimeOffset.UtcNow);
    }

    private static Dictionary<int, ProcessCpuSnapshot> CaptureProcessSnapshots()
    {
        var snapshots = new Dictionary<int, ProcessCpuSnapshot>();
        Process[] processes;
        try
        {
            processes = Process.GetProcesses();
        }
        catch
        {
            return snapshots;
        }

        foreach (Process proc in processes)
        {
            try
            {
                int pid = proc.Id;
                if (pid <= 0)
                {
                    continue;
                }

                long totalTicks = proc.TotalProcessorTime.Ticks;
                string name = proc.ProcessName;
                string priority = "Normal";
                try
                {
                    priority = proc.PriorityClass.ToString();
                }
                catch
                {
                    // Best-effort for processes where priority class cannot be queried unelevated.
                }

                snapshots[pid] = new ProcessCpuSnapshot(name, totalTicks, priority);
            }
            catch
            {
                // Skip inaccessible or exited processes cleanly.
            }
            finally
            {
                proc.Dispose();
            }
        }

        return snapshots;
    }

    private static ulong ToUInt64(FILETIME ft) => ((ulong)ft.dwHighDateTime << 32) | ft.dwLowDateTime;

    private static ulong SafeDelta(ulong end, ulong start) => end >= start ? end - start : 0;

    private readonly record struct ProcessCpuSnapshot(string Name, long TotalProcessorTicks, string Priority);

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);
}

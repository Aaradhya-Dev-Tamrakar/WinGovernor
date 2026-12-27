using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using WinGovernor.Models;
using WinGovernor.Native;
using WinGovernor.Services;
using Xunit;

namespace WinGovernor.Tests;

public sealed class HungProcessWatchdogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wg-hung-tests-" + Guid.NewGuid().ToString("N"));

    public HungProcessWatchdogTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void IsSameProcessAlive_fails_closed_when_recorded_start_time_is_null()
    {
        var record = new HungProcessRecord { PID = Environment.ProcessId, ProcessStartTime = null };
        Assert.False(HungProcessWatchdogService.IsSameProcessAlive(record, _ => DateTime.UtcNow));
    }

    [Fact]
    public void IsSameProcessAlive_fails_closed_when_current_start_time_is_null()
    {
        var record = new HungProcessRecord { PID = Environment.ProcessId, ProcessStartTime = new DateTime(2026, 1, 1) };
        Assert.False(HungProcessWatchdogService.IsSameProcessAlive(record, _ => null));
    }

    [Fact]
    public void IsSameProcessAlive_returns_false_on_start_time_mismatch()
    {
        var recorded = new DateTime(2026, 1, 1, 12, 0, 0);
        var reused = recorded.AddMinutes(5);
        var record = new HungProcessRecord { PID = Environment.ProcessId, ProcessStartTime = recorded };
        Assert.False(HungProcessWatchdogService.IsSameProcessAlive(record, _ => reused));
    }

    [Fact]
    public void IsSameProcessAlive_returns_true_when_start_times_match()
    {
        var recorded = new DateTime(2026, 1, 1, 12, 0, 0);
        var record = new HungProcessRecord { PID = Environment.ProcessId, ProcessStartTime = recorded };
        Assert.True(HungProcessWatchdogService.IsSameProcessAlive(record, _ => recorded));
    }

    [Fact]
    public void IsMatchingProcessStart_fails_closed_on_null_or_mismatch()
    {
        var t = new DateTime(2026, 1, 1, 12, 0, 0);
        Assert.False(HungProcessWatchdogService.IsMatchingProcessStart(null, t));
        Assert.False(HungProcessWatchdogService.IsMatchingProcessStart(t, null));
        Assert.False(HungProcessWatchdogService.IsMatchingProcessStart(null, null));
        Assert.False(HungProcessWatchdogService.IsMatchingProcessStart(t, t.AddSeconds(1)));
        Assert.True(HungProcessWatchdogService.IsMatchingProcessStart(t, t));
    }

    [Fact]
    public void TryGetStartTime_returns_start_time_for_current_process()
    {
        using var current = Process.GetCurrentProcess();
        var observed = HungProcessWatchdogService.TryGetStartTime(current.Id);
        Assert.NotNull(observed);
        Assert.Equal(current.StartTime, observed.Value);
    }

    [Fact]
    public void ReadTailLines_reads_exact_trailing_lines_across_chunk_boundaries()
    {
        string logPath = Path.Combine(_dir, "large.jsonl");
        // Write > 150 KB across multiple 64 KB backward chunks.
        var allLines = Enumerable.Range(0, 1500)
            .Select(i => $"{{\"idx\":{i},\"pad\":\"{new string('a', 100)}\"}}")
            .ToArray();
        File.WriteAllLines(logPath, allLines, Encoding.UTF8);
        Assert.True(new FileInfo(logPath).Length > 150_000);

        var tail = HungProcessWatchdogService.ReadTailLines(logPath, 25);
        Assert.Equal(25, tail.Count);
        Assert.Equal(allLines[^25..], tail);
    }

    [Fact]
    public void RotateLogIfNeeded_caps_oversized_log_and_preserves_newest_lines()
    {
        string logPath = Path.Combine(_dir, "hung_process_log.jsonl");
        var allLines = Enumerable.Range(0, 200)
            .Select(i => $"{{\"idx\":{i},\"msg\":\"{new string('x', 80)}\"}}")
            .ToArray();
        File.WriteAllLines(logPath, allLines, Encoding.UTF8);

        long beforeLength = new FileInfo(logPath).Length;
        Assert.True(beforeLength > 4096);

        bool rotated = HungProcessWatchdogService.RotateLogIfNeeded(logPath, maxBytes: 4096, maxLinesToKeep: 20);
        Assert.True(rotated);

        var kept = File.ReadAllLines(logPath, Encoding.UTF8);
        Assert.Equal(20, kept.Length);
        Assert.Equal(allLines[^20..], kept);
        Assert.True(new FileInfo(logPath).Length < 4096);

        // Second rotation check under the cap should be a no-op.
        Assert.False(HungProcessWatchdogService.RotateLogIfNeeded(logPath, maxBytes: 4096, maxLinesToKeep: 20));
    }

    [Fact]
    public void QueryImagePathWithRetry_resizes_buffer_on_insufficient_buffer_and_stops_on_other_errors()
    {
        var seenCapacities = new System.Collections.Generic.List<int>();
        string? resolved = NativeMethods.QueryImagePathWithRetry(cap =>
        {
            seenCapacities.Add(cap);
            if (cap < 4096) return (false, null, NativeMethods.ERROR_INSUFFICIENT_BUFFER);
            return (true, @"C:\Long\Path\app.exe", 0);
        }, initialCapacity: 1024, maxCapacity: 32768);

        Assert.Equal(@"C:\Long\Path\app.exe", resolved);
        Assert.Equal([1024, 2048, 4096], seenCapacities);

        int calls = 0;
        string? failed = NativeMethods.QueryImagePathWithRetry(_ =>
        {
            calls++;
            return (false, null, 5); // ERROR_ACCESS_DENIED
        }, initialCapacity: 1024, maxCapacity: 32768);
        Assert.Null(failed);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void SafePointerToProcessId_handles_valid_zero_negative_and_overflow_pointers()
    {
        Assert.Equal(0, NativeMethods.SafePointerToProcessId(IntPtr.Zero));
        Assert.Equal(1234, NativeMethods.SafePointerToProcessId(new IntPtr(1234)));
        Assert.Equal(-1, NativeMethods.SafePointerToProcessId(new IntPtr(-1)));
        if (IntPtr.Size == 8)
        {
            Assert.Equal(-1, NativeMethods.SafePointerToProcessId(new IntPtr((long)int.MaxValue + 1)));
        }
    }
}

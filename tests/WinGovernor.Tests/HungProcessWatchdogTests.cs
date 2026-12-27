using System;
using System.Diagnostics;
using WinGovernor.Models;
using WinGovernor.Services;
using Xunit;

namespace WinGovernor.Tests;

public sealed class HungProcessWatchdogTests
{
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
}

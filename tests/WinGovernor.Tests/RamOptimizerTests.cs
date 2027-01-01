using Microsoft.Win32;
using WinGovernor.Models;
using WinGovernor.Services;
using Action = WinGovernor.Services.RamOptimizerService.AutoCleanAction;

namespace WinGovernor.Tests;

public sealed class RamOptimizerTests
{
    [Fact]
    public void ReadAutoCleanEnabled_defaults_true_when_absent_corrupt_or_unreadable()
    {
        Assert.True(RamOptimizerService.ReadAutoCleanEnabled(() => null));
        Assert.True(RamOptimizerService.ReadAutoCleanEnabled(() => "invalid"));
        Assert.True(RamOptimizerService.ReadAutoCleanEnabled(() => throw new UnauthorizedAccessException("denied")));
        Assert.False(RamOptimizerService.ReadAutoCleanEnabled(() => 0));
        Assert.True(RamOptimizerService.ReadAutoCleanEnabled(() => 1));
    }

    [Fact]
    public void AutoCleanEnabled_defaults_true_for_absent_registry_key_and_persists_changes()
    {
        string subKey = $@"Software\WinGovernor.Tests\{Guid.NewGuid():N}";
        try
        {
            using var service = new RamOptimizerService(Registry.CurrentUser, subKey);
            Assert.True(service.AutoCleanEnabled);

            service.AutoCleanEnabled = false;
            using var reread = new RamOptimizerService(Registry.CurrentUser, subKey);
            Assert.False(reread.AutoCleanEnabled);

            reread.AutoCleanEnabled = true;
            using var rereadOn = new RamOptimizerService(Registry.CurrentUser, subKey);
            Assert.True(rereadOn.AutoCleanEnabled);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(subKey, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void ShouldSkipWorkingSetTrim_exempts_foreground_pid_when_enabled()
    {
        const int currentPid = 1000;
        const int foregroundPid = 2000;
        const int backgroundPid = 3000;

        Assert.True(RamOptimizerService.ShouldSkipWorkingSetTrim(foregroundPid, "game", currentPid, foregroundPid, excludeForeground: true));
        Assert.False(RamOptimizerService.ShouldSkipWorkingSetTrim(foregroundPid, "game", currentPid, foregroundPid, excludeForeground: false));
        Assert.False(RamOptimizerService.ShouldSkipWorkingSetTrim(backgroundPid, "notepad", currentPid, foregroundPid, excludeForeground: true));
        Assert.False(RamOptimizerService.ShouldSkipWorkingSetTrim(backgroundPid, "notepad", currentPid, 0, excludeForeground: true));
        Assert.True(RamOptimizerService.ShouldSkipWorkingSetTrim(currentPid, "WinGovernor", currentPid, foregroundPid, excludeForeground: false));
        Assert.True(RamOptimizerService.ShouldSkipWorkingSetTrim(4, "System", currentPid, foregroundPid, excludeForeground: false));
        Assert.True(RamOptimizerService.ShouldSkipWorkingSetTrim(backgroundPid, "dwm", currentPid, foregroundPid, excludeForeground: false));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(32)]
    public void In_use_boundary_takes_precedence_over_a_standby_trigger(int gib)
    {
        ulong total = (ulong)gib << 30;
        ulong inUse = FirstByteAtPercent(total, 85);
        ulong standby = FirstByteAtPercent(total, 12);
        Assert.Equal(Action.Full, Decide(total, total - inUse, standby));
        Assert.Equal(Action.StandbyOnly, Decide(total, total - inUse + 1, standby));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(32)]
    public void Standby_threshold_selects_standby_only(int gib)
    {
        ulong total = (ulong)gib << 30;
        ulong available = total / 2;
        ulong standby = FirstByteAtPercent(total, 20);
        Assert.Equal(Action.StandbyOnly, Decide(total, available, standby));
        Assert.Equal(Action.None, Decide(total, available, standby - 1));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(32)]
    public void Low_free_threshold_selects_standby_only(int gib)
    {
        ulong total = (ulong)gib << 30;
        ulong free = FirstByteAtPercent(total, 5);
        ulong standby = FirstByteAtPercent(total, 15);
        Assert.Equal(Action.StandbyOnly, Decide(total, standby + free - 1, standby));
        Assert.Equal(Action.None, Decide(total, standby + free, standby));
    }

    [Fact]
    public void Missing_standby_disables_only_standby_routes()
    {
        const ulong total = 16UL << 30;
        Assert.Equal(Action.None, Decide(total, total / 4, null));
        Assert.Equal(Action.Full, Decide(total, total / 16, null));
    }

    [Fact]
    public async Task Watchdog_timer_lock_guards_concurrent_tick_and_dispose()
    {
        for (int i = 0; i < 20; i++)
        {
            var svc = new RamOptimizerService
            {
                AutoCleanThresholdPercent = 100.0,
                AutoCleanStandbyPercent = 100.0,
                AutoCleanLowFreePercent = 0.0
            };
            Assert.True(svc.IsWatchdogTimerActive);

            var tickTask = Task.Run(() => svc.TriggerWatchdogTickForTest());
            var disposeTask = Task.Run(() => svc.Dispose());
            await Task.WhenAll(tickTask, disposeTask);

            Assert.False(svc.IsWatchdogTimerActive);
            svc.TriggerWatchdogTickForTest(); // post-dispose tick must remain a safe no-op
            Assert.False(svc.IsWatchdogTimerActive);
        }
    }

    private static Action Decide(ulong total, ulong available, ulong? standby) =>
        RamOptimizerService.GetAutoCleanAction(new MemoryMetrics
        {
            TotalPhysicalBytes = total,
            AvailableBytes = available,
            StandbyBytes = standby
        });

    private static ulong FirstByteAtPercent(ulong total, ulong percent) => (total * percent + 99) / 100;
}

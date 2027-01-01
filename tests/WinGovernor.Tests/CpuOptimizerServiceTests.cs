using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using WinGovernor.Services;

namespace WinGovernor.Tests;

public sealed class CpuOptimizerServiceTests
{
    [Fact]
    public void ReadAutoTameEnabled_defaults_false_when_absent_corrupt_or_unreadable()
    {
        Assert.False(CpuOptimizerService.ReadAutoTameEnabled(() => null));
        Assert.False(CpuOptimizerService.ReadAutoTameEnabled(() => "invalid"));
        Assert.False(CpuOptimizerService.ReadAutoTameEnabled(() => throw new UnauthorizedAccessException("denied")));
        Assert.False(CpuOptimizerService.ReadAutoTameEnabled(() => 0));
        Assert.True(CpuOptimizerService.ReadAutoTameEnabled(() => 1));
    }

    [Fact]
    public void AutoTameEnabled_defaults_false_for_absent_registry_key_and_persists_changes()
    {
        string subKey = $@"Software\WinGovernor.Tests\{Guid.NewGuid():N}";
        try
        {
            using var service = new CpuOptimizerService(Registry.CurrentUser, subKey);
            Assert.False(service.AutoTameEnabled);

            service.AutoTameEnabled = true;
            using var reread = new CpuOptimizerService(Registry.CurrentUser, subKey);
            Assert.True(reread.AutoTameEnabled);

            reread.AutoTameEnabled = false;
            using var rereadOff = new CpuOptimizerService(Registry.CurrentUser, subKey);
            Assert.False(rereadOff.AutoTameEnabled);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(subKey, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public async Task GetTopCpuHogs_non_positive_count_returns_empty()
    {
        using var service = new CpuOptimizerService();

        Assert.Empty(service.GetTopCpuHogs(0));
        Assert.Empty(service.GetTopCpuHogs(-3));
        Assert.Empty(await service.GetTopCpuHogsAsync(0));
        Assert.Empty(await service.GetTopCpuHogsAsync(-1));
    }

    [Fact]
    public async Task GetTopCpuHogsAsync_respects_cancellation()
    {
        using var service = new CpuOptimizerService();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.GetTopCpuHogsAsync(4, cts.Token));
    }

    [Fact]
    public async Task GetTopCpuHogsAsync_is_concurrent_safe_and_returns_bounded_results()
    {
        using var service = new CpuOptimizerService();

        // Prime baseline snapshot with zero-sleep delta sampler.
        var initial = await service.GetTopCpuHogsAsync(4);
        Assert.Empty(initial);

        await Task.Delay(30);

        Task<List<CpuHogItem>>[] calls = Enumerable.Range(0, 6)
            .Select(_ => service.GetTopCpuHogsAsync(4))
            .ToArray();

        List<CpuHogItem>[] results = await Task.WhenAll(calls);
        int currentPid = Environment.ProcessId;

        foreach (var list in results)
        {
            Assert.True(list.Count <= 4);
            Assert.All(list, item =>
            {
                Assert.True(item.Pid > 4);
                Assert.NotEqual(currentPid, item.Pid);
                Assert.InRange(item.CpuPercent, 0.0, 100.0);
            });
        }
    }
}

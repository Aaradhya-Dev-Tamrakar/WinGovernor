using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using WinGovernor.Controls;
using WinGovernor.Core;
using WinGovernor.Models;
using WinGovernor.Services;
using WinGovernor.Services.Ipc;
using WinGovernor.Views;

namespace WinGovernor.Tests;

[Collection("WPF")]
public sealed class IpcHostTests
{
    [Fact]
    public void LocalIpcControlEnabled_defaults_false_and_persists_under_ephemeral_test_key()
    {
        string testSubKey = $@"Software\WinGovernor.Tests.Ipc.{Guid.NewGuid():N}";
        try
        {
            Assert.Equal(@"SOFTWARE\WinGovernor", AppPreferences.MachineKeyPath);
            Assert.Equal("LocalIpcControlEnabled", AppPreferences.LocalIpcControlEnabledValueName);
            Assert.False(AppPreferences.GetLocalIpcControlEnabled(Registry.CurrentUser, testSubKey));

            Assert.True(AppPreferences.TrySetLocalIpcControlEnabled(Registry.CurrentUser, testSubKey, true));
            Assert.True(AppPreferences.GetLocalIpcControlEnabled(Registry.CurrentUser, testSubKey));

            Assert.True(AppPreferences.TrySetLocalIpcControlEnabled(Registry.CurrentUser, testSubKey, false));
            Assert.False(AppPreferences.GetLocalIpcControlEnabled(Registry.CurrentUser, testSubKey));

            AppPreferences.SetLocalIpcControlEnabled(Registry.CurrentUser, testSubKey, true);
            Assert.True(AppPreferences.GetLocalIpcControlEnabled(Registry.CurrentUser, testSubKey));
        }
        finally
        {
            try
            {
                Registry.CurrentUser.DeleteSubKeyTree(testSubKey, throwOnMissingSubKey: false);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public void SettingsView_exposes_ToggleLocalIpcControl_without_mutating_persisted_state()
    {
        bool initialControlState = AppPreferences.LocalIpcControlEnabled;

        using var ram = new RamOptimizerService();
        using var cpu = new CpuOptimizerService();
        using var hung = new HungProcessWatchdogService();
        var startup = new StartupManagerService();

        WpfTestHost.Run(() =>
        {
            var view = new SettingsView(ram, cpu, hung, startup);
            var toggle = Assert.IsType<ToggleSwitch>(view.FindName("ToggleLocalIpcControl"));
            Assert.Equal(initialControlState, toggle.IsChecked);
            Assert.Equal(initialControlState, AppPreferences.LocalIpcControlEnabled);
        });
    }

    [Fact]
    public async Task WinGovernorIpcHost_named_pipe_roundtrip_enforces_dynamic_control_gate()
    {
        string pipeName = $"WinGovernor.IpcHost.Test.{Guid.NewGuid():N}";
        bool controlEnabled = false;
        var fakeBackend = new FakeIpcBackend(() => controlEnabled);

        using var host = new WinGovernorIpcHost(fakeBackend, () => controlEnabled, pipeName);
        Assert.True(host.TryStart());
        Assert.True(host.IsStarted);

        var client = new NamedPipeIpcClient(pipeName, connectTimeoutMs: 2000, requestTimeoutMs: 5000);

        // Read-only methods succeed with control disabled.
        SystemStatusDto status = await client.SendTypedAsync<SystemStatusDto>(IpcMethods.SystemStatus);
        Assert.True(status.AppRunning);
        Assert.False(status.LocalIpcControlEnabled);

        MemoryStatusDto mem = await client.SendTypedAsync<MemoryStatusDto>(IpcMethods.MemoryStatus);
        Assert.Equal("ok", mem.Status);

        CpuStatusDto cpu = await client.SendTypedAsync<CpuStatusDto>(IpcMethods.CpuStatus, new { topCount = 3 });
        Assert.Single(cpu.TopHogs);

        HangHistoryDto hangs = await client.SendTypedAsync<HangHistoryDto>(IpcMethods.HangsList, new { limit = 5 });
        Assert.Equal("ok", hangs.Status);

        BoostStatusDto boost = await client.SendTypedAsync<BoostStatusDto>(IpcMethods.BoostStatus);
        Assert.Equal("None", boost.ActiveProfile);

        PowerPlanListDto plans = await client.SendTypedAsync<PowerPlanListDto>(IpcMethods.PowerList);
        Assert.Single(plans.Plans);

        TweakListDto tweaks = await client.SendTypedAsync<TweakListDto>(IpcMethods.TweaksList);
        Assert.Single(tweaks.Tweaks);

        // All 4 mutating methods return ControlDisabled when disabled.
        IpcResponse purgeDenied = await client.SendAsync(IpcMethods.RamPurge, new { mode = "standby" });
        Assert.False(purgeDenied.Ok);
        Assert.Equal(IpcErrorCodes.ControlDisabled, purgeDenied.Error?.Code);

        IpcResponse boostDenied = await client.SendAsync(IpcMethods.BoostSet, new { profile = "game" });
        Assert.False(boostDenied.Ok);
        Assert.Equal(IpcErrorCodes.ControlDisabled, boostDenied.Error?.Code);

        IpcResponse tameDenied = await client.SendAsync(IpcMethods.CpuTame, new { minCpuThreshold = 5.0 });
        Assert.False(tameDenied.Ok);
        Assert.Equal(IpcErrorCodes.ControlDisabled, tameDenied.Error?.Code);

        IpcResponse powerDenied = await client.SendAsync(IpcMethods.PowerSet, new { plan = "Balanced" });
        Assert.False(powerDenied.Ok);
        Assert.Equal(IpcErrorCodes.ControlDisabled, powerDenied.Error?.Code);

        Assert.Equal(0, fakeBackend.MutationCalls);

        // Flip control enabled dynamically (no host restart) and verify all 4 mutating methods succeed.
        controlEnabled = true;

        SystemStatusDto statusEnabled = await client.SendTypedAsync<SystemStatusDto>(IpcMethods.SystemStatus);
        Assert.True(statusEnabled.LocalIpcControlEnabled);

        RamPurgeResultDto purgeOk = await client.SendTypedAsync<RamPurgeResultDto>(IpcMethods.RamPurge, new { mode = "full" });
        Assert.True(purgeOk.Succeeded);
        Assert.Equal("full", purgeOk.Mode);

        BoostSetResultDto boostOk = await client.SendTypedAsync<BoostSetResultDto>(IpcMethods.BoostSet, new { profile = "work" });
        Assert.True(boostOk.Succeeded);
        Assert.Equal("WorkMode", boostOk.ActiveProfile);

        CpuTameResultDto tameOk = await client.SendTypedAsync<CpuTameResultDto>(IpcMethods.CpuTame, new { minCpuThreshold = 6.0 });
        Assert.Equal(2, tameOk.TamedCount);

        PowerSetResultDto powerOk = await client.SendTypedAsync<PowerSetResultDto>(IpcMethods.PowerSet, new { plan = "Balanced" });
        Assert.True(powerOk.Succeeded);
        Assert.Equal("Balanced", powerOk.ActivePlan?.Name);

        Assert.Equal(4, fakeBackend.MutationCalls);

        // Flip back to disabled and ensure fail-closed resumes immediately.
        controlEnabled = false;
        IpcResponse reBlocked = await client.SendAsync(IpcMethods.RamPurge, new { mode = "standby" });
        Assert.False(reBlocked.Ok);
        Assert.Equal(IpcErrorCodes.ControlDisabled, reBlocked.Error?.Code);

        host.Dispose();
        host.Dispose(); // Idempotent dispose.
        Assert.False(host.IsStarted);
    }

    [Fact]
    public void Backend_helpers_map_memory_status_and_resolve_power_plans_accurately()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;

        MemoryStatusDto okDto = WinGovernorIpcBackend.MapMemoryMetrics(
            new MemoryMetrics { TotalPhysicalBytes = 16UL * 1024 * 1024 * 1024, AvailableBytes = 8UL * 1024 * 1024 * 1024, StandbyBytes = 2UL * 1024 * 1024 * 1024 },
            now);
        Assert.Equal("ok", okDto.Status);
        Assert.Equal(50.0, okDto.InUsePercent);
        Assert.Equal(12.5, okDto.StandbyPercent);
        Assert.Equal(37.5, okDto.FreePercent);

        MemoryStatusDto partialDto = WinGovernorIpcBackend.MapMemoryMetrics(
            new MemoryMetrics { TotalPhysicalBytes = 16UL * 1024 * 1024 * 1024, AvailableBytes = 8UL * 1024 * 1024 * 1024, StandbyBytes = null },
            now);
        Assert.Equal("partial", partialDto.Status);
        Assert.Null(partialDto.StandbyBytes);

        MemoryStatusDto unavailableDto = WinGovernorIpcBackend.MapMemoryMetrics(
            new MemoryMetrics { TotalPhysicalBytes = 0, AvailableBytes = 0, StandbyBytes = null },
            now);
        Assert.Equal("unavailable", unavailableDto.Status);
        Assert.Null(unavailableDto.TotalPhysicalBytes);

        Guid balancedId = Guid.Parse("381b4222-f694-41f0-9685-ff5bb260df2e");
        Guid dupA = Guid.NewGuid();
        Guid dupB = Guid.NewGuid();
        List<PowerPlanInfo> plans =
        [
            new PowerPlanInfo(balancedId, "Balanced", true),
            new PowerPlanInfo(dupA, "Custom", false),
            new PowerPlanInfo(dupB, "Custom", false)
        ];

        Assert.Equal(balancedId, WinGovernorIpcBackend.ResolvePowerPlan(plans, balancedId.ToString()).Id);
        Assert.Equal(balancedId, WinGovernorIpcBackend.ResolvePowerPlan(plans, "balanced").Id);
        Assert.Throws<ArgumentException>(() => WinGovernorIpcBackend.ResolvePowerPlan(plans, "Missing Plan"));
        Assert.Throws<ArgumentException>(() => WinGovernorIpcBackend.ResolvePowerPlan(plans, "custom"));
    }

    [Fact]
    public async Task SetBoostProfileAsync_invokes_manual_boost_override_callback()
    {
        using var ram = new RamOptimizerService();
        using var cpu = new CpuOptimizerService();
        var turbo = new TurboBoostService(ram, cpu);
        using var hung = new HungProcessWatchdogService();
        int overrideCalls = 0;

        var backend = new WinGovernorIpcBackend(
            ram,
            cpu,
            turbo,
            new PowerPlanService(),
            hung,
            new SystemTweakService(),
            isControlEnabled: () => true,
            onMutationNotice: null,
            onManualBoostOverride: () => overrideCalls++);

        BoostSetResultDto result = await backend.SetBoostProfileAsync("None");

        Assert.True(result.Succeeded);
        Assert.Equal("None", result.ActiveProfile);
        Assert.Equal(1, overrideCalls);
    }

    private sealed class FakeIpcBackend : IWinGovernorBackend
    {
        private readonly Func<bool> _isControlEnabled;
        private string _activeBoost = "None";

        public int MutationCalls { get; private set; }

        public FakeIpcBackend(Func<bool> isControlEnabled)
        {
            _isControlEnabled = isControlEnabled;
        }

        private static MemoryStatusDto SampleMemory() => new(
            Status: "ok",
            SampledAtUtc: DateTimeOffset.UtcNow,
            TotalPhysicalBytes: 16UL * 1024 * 1024 * 1024,
            AvailableBytes: 8UL * 1024 * 1024 * 1024,
            InUseBytes: 8UL * 1024 * 1024 * 1024,
            StandbyBytes: 2UL * 1024 * 1024 * 1024,
            FreeBytes: 6UL * 1024 * 1024 * 1024,
            InUsePercent: 50.0,
            StandbyPercent: 12.5,
            FreePercent: 37.5);

        private static readonly PowerPlanDto BalancedPlan = new(
            Guid.Parse("381b4222-f694-41f0-9685-ff5bb260df2e"),
            "Balanced",
            true);

        public Task<SystemStatusDto> GetSystemStatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new SystemStatusDto(
                AppVersion: "2.7.0",
                AppRunning: true,
                LocalIpcControlEnabled: _isControlEnabled(),
                Memory: SampleMemory(),
                CpuPercent: 14.5,
                ActiveBoostProfile: _activeBoost,
                ActivePowerPlan: BalancedPlan,
                AutoCleanEnabled: true,
                AutoTameEnabled: false,
                AutoKillHungEnabled: false,
                ActiveHangCount: 0,
                SampledAtUtc: DateTimeOffset.UtcNow));

        public Task<MemoryStatusDto> GetMemoryStatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(SampleMemory());

        public Task<CpuStatusDto> GetCpuStatusAsync(int topCount, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CpuStatusDto(
                OverallCpuPercent: 14.5,
                TopHogs: [new CpuHogDto(1234, "sample-worker", 7.2, false, "Normal")],
                SampledAtUtc: DateTimeOffset.UtcNow));

        public Task<HangHistoryDto> ListRecentHangsAsync(int limit, CancellationToken cancellationToken = default) =>
            Task.FromResult(new HangHistoryDto("ok", [], 0));

        public Task<BoostStatusDto> GetBoostStatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new BoostStatusDto(_activeBoost, Enum.GetNames<BoostProfile>()));

        public Task<PowerPlanListDto> ListPowerPlansAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new PowerPlanListDto([BalancedPlan]));

        public Task<TweakListDto> ListTweaksAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new TweakListDto([new TweakStatusDto("GameDVR", "Disable Game DVR", "Desc", "Gaming", false, false)]));

        public Task<RamPurgeResultDto> PurgeRamAsync(string mode, CancellationToken cancellationToken = default)
        {
            MutationCalls++;
            MemoryStatusDto snapshot = SampleMemory();
            return Task.FromResult(new RamPurgeResultDto(mode, true, 128 * 1024 * 1024, snapshot, snapshot));
        }

        public Task<BoostSetResultDto> SetBoostProfileAsync(string profile, CancellationToken cancellationToken = default)
        {
            MutationCalls++;
            _activeBoost = profile;
            return Task.FromResult(new BoostSetResultDto(profile, _activeBoost, true));
        }

        public Task<CpuTameResultDto> TameCpuHogsAsync(double minCpuThreshold, CancellationToken cancellationToken = default)
        {
            MutationCalls++;
            return Task.FromResult(new CpuTameResultDto(2, 11.5, ["workerA (6%)", "workerB (5%)"], "2 background hogs tamed"));
        }

        public Task<PowerSetResultDto> SetPowerPlanAsync(string planSelector, CancellationToken cancellationToken = default)
        {
            MutationCalls++;
            return Task.FromResult(new PowerSetResultDto(BalancedPlan, true));
        }
    }
}

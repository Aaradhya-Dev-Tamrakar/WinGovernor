using WinGovernor.Core;

namespace WinGovernor.Cli.Tests;

internal sealed class FakeGovernorBackend : IWinGovernorBackend
{
    public static readonly Guid BalancedGuid = Guid.Parse("381b4222-f694-41f0-9685-ff5bb260df2e");
    public static readonly Guid HighPerfGuid = Guid.Parse("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");

    public string ActiveBoostProfile { get; set; } = "None";
    public Guid ActivePowerPlanId { get; set; } = BalancedGuid;
    public bool LocalIpcControlEnabled { get; set; }

    public int LastTopCount { get; private set; }
    public int LastHangLimit { get; private set; }
    public string? LastPurgeMode { get; private set; }
    public double LastCpuThreshold { get; private set; }
    public string? LastPowerSelector { get; private set; }

    public Task<SystemStatusDto> GetSystemStatusAsync(CancellationToken cancellationToken = default)
    {
        PowerPlanDto activePlan = GetPowerPlansArray().First(p => p.IsActive);
        return Task.FromResult(new SystemStatusDto(
            AppVersion: "2.7.0",
            AppRunning: true,
            LocalIpcControlEnabled: LocalIpcControlEnabled,
            Memory: CreateMemorySnapshot(),
            CpuPercent: 23.5,
            ActiveBoostProfile: ActiveBoostProfile,
            ActivePowerPlan: activePlan,
            AutoCleanEnabled: true,
            AutoTameEnabled: true,
            AutoKillHungEnabled: false,
            ActiveHangCount: 1,
            SampledAtUtc: DateTimeOffset.Parse("2026-06-01T12:00:00Z")));
    }

    public Task<MemoryStatusDto> GetMemoryStatusAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(CreateMemorySnapshot());

    public Task<CpuStatusDto> GetCpuStatusAsync(int topCount, CancellationToken cancellationToken = default)
    {
        LastTopCount = topCount;
        CpuHogDto[] hogs = Enumerable.Range(1, Math.Min(topCount, 3))
            .Select(i => new CpuHogDto(
                Pid: 1000 + i,
                Name: $"worker{i}",
                CpuPercent: 18.5 - i * 3.0,
                IsForeground: i == 1,
                Priority: "Normal"))
            .ToArray();

        return Task.FromResult(new CpuStatusDto(23.5, hogs, DateTimeOffset.Parse("2026-06-01T12:00:00Z")));
    }

    public Task<HangHistoryDto> ListRecentHangsAsync(int limit, CancellationToken cancellationToken = default)
    {
        LastHangLimit = limit;
        HangRecordDto[] records =
        [
            new HangRecordDto(
                Timestamp: DateTimeOffset.Parse("2026-06-01T11:55:00Z"),
                Pid: 4242,
                ProcessName: "sampleapp",
                HangDurationSeconds: 12.4,
                Recovered: true,
                RecoveredAt: DateTimeOffset.Parse("2026-06-01T11:55:12Z"),
                KilledByUser: false,
                Exited: false)
        ];

        return Task.FromResult(new HangHistoryDto("ok", records.Take(limit).ToArray(), 0));
    }

    public Task<BoostStatusDto> GetBoostStatusAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new BoostStatusDto(
            ActiveBoostProfile,
            ["None", "GameMode", "WorkMode", "StudyMode", "CallMode", "IdleMode"]));

    public Task<PowerPlanListDto> ListPowerPlansAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new PowerPlanListDto(GetPowerPlansArray()));

    public Task<TweakListDto> ListTweaksAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new TweakListDto(
        [
            new TweakStatusDto("game-dvr", "Disable Game DVR", "Disables background capture", "Gaming", true, true),
            new TweakStatusDto("fast-startup", "Disable Fast Startup", "Ensures clean kernel boots", "System", false, false)
        ]));

    public Task<RamPurgeResultDto> PurgeRamAsync(string mode, CancellationToken cancellationToken = default)
    {
        LastPurgeMode = mode;
        MemoryStatusDto before = CreateMemorySnapshot();
        var after = before with
        {
            StandbyBytes = 512UL * 1024 * 1024,
            FreeBytes = 5UL * 1024 * 1024 * 1024
        };
        long reclaimed = mode == "full" ? 2_147_483_648L : 1_073_741_824L;
        return Task.FromResult(new RamPurgeResultDto(mode, true, reclaimed, before, after));
    }

    public Task<BoostSetResultDto> SetBoostProfileAsync(string profile, CancellationToken cancellationToken = default)
    {
        ActiveBoostProfile = profile;
        return Task.FromResult(new BoostSetResultDto(profile, ActiveBoostProfile, true));
    }

    public Task<CpuTameResultDto> TameCpuHogsAsync(double minCpuThreshold, CancellationToken cancellationToken = default)
    {
        LastCpuThreshold = minCpuThreshold;
        return Task.FromResult(new CpuTameResultDto(
            TamedCount: 2,
            EstimatedCpuFreed: 19.2,
            TamedProcesses: ["indexer", "updater"],
            Summary: $"Tamed 2 processes above {minCpuThreshold:0.0}% CPU."));
    }

    public Task<PowerSetResultDto> SetPowerPlanAsync(string planSelector, CancellationToken cancellationToken = default)
    {
        LastPowerSelector = planSelector;
        PowerPlanDto? match = GetPowerPlansArray().FirstOrDefault(p =>
            p.Id.ToString().Equals(planSelector, StringComparison.OrdinalIgnoreCase) ||
            p.Name.Equals(planSelector, StringComparison.OrdinalIgnoreCase));

        if (match is null)
        {
            throw new ArgumentException($"Unknown power plan '{planSelector}'.");
        }

        ActivePowerPlanId = match.Id;
        PowerPlanDto active = match with { IsActive = true };
        return Task.FromResult(new PowerSetResultDto(active, true));
    }

    private PowerPlanDto[] GetPowerPlansArray() =>
    [
        new PowerPlanDto(BalancedGuid, "Balanced", ActivePowerPlanId == BalancedGuid),
        new PowerPlanDto(HighPerfGuid, "High performance", ActivePowerPlanId == HighPerfGuid)
    ];

    private static MemoryStatusDto CreateMemorySnapshot() =>
        new(
            Status: "ok",
            SampledAtUtc: DateTimeOffset.Parse("2026-06-01T12:00:00Z"),
            TotalPhysicalBytes: 16UL * 1024 * 1024 * 1024,
            AvailableBytes: 8UL * 1024 * 1024 * 1024,
            InUseBytes: 8UL * 1024 * 1024 * 1024,
            StandbyBytes: 4UL * 1024 * 1024 * 1024,
            FreeBytes: 4UL * 1024 * 1024 * 1024,
            InUsePercent: 50.0,
            StandbyPercent: 25.0,
            FreePercent: 25.0);
}

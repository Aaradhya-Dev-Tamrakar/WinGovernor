namespace WinGovernor.Core;

/// <summary>
/// Backend contract implemented by the WinGovernor IPC host and consumed by <see cref="IpcMethodRouter"/>.
/// </summary>
public interface IWinGovernorBackend
{
    Task<SystemStatusDto> GetSystemStatusAsync(CancellationToken cancellationToken = default);
    Task<MemoryStatusDto> GetMemoryStatusAsync(CancellationToken cancellationToken = default);
    Task<CpuStatusDto> GetCpuStatusAsync(int topCount, CancellationToken cancellationToken = default);
    Task<HangHistoryDto> ListRecentHangsAsync(int limit, CancellationToken cancellationToken = default);
    Task<BoostStatusDto> GetBoostStatusAsync(CancellationToken cancellationToken = default);
    Task<PowerPlanListDto> ListPowerPlansAsync(CancellationToken cancellationToken = default);
    Task<TweakListDto> ListTweaksAsync(CancellationToken cancellationToken = default);
    Task<RamPurgeResultDto> PurgeRamAsync(string mode, CancellationToken cancellationToken = default);
    Task<BoostSetResultDto> SetBoostProfileAsync(string profile, CancellationToken cancellationToken = default);
    Task<CpuTameResultDto> TameCpuHogsAsync(double minCpuThreshold, CancellationToken cancellationToken = default);
    Task<PowerSetResultDto> SetPowerPlanAsync(string planSelector, CancellationToken cancellationToken = default);
}

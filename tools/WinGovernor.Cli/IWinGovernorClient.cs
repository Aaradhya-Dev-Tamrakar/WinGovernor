using WinGovernor.Core;

namespace WinGovernor.Cli;

/// <summary>
/// Source indicator identifying whether a response came from live WinGovernor IPC or local read-only fallback.
/// </summary>
public static class ClientSources
{
    public const string Ipc = "ipc";
    public const string LocalFallback = "local-fallback";
}

/// <summary>
/// Typed response paired with its transport source (<see cref="ClientSources.Ipc"/> or <see cref="ClientSources.LocalFallback"/>).
/// </summary>
public sealed record ClientCallResult<T>(T Data, string Source);

/// <summary>
/// High-level WinGovernor client used by both the CLI and stdio MCP server.
/// </summary>
public interface IWinGovernorClient
{
    Task<ClientCallResult<SystemStatusDto>> GetSystemStatusAsync(CancellationToken cancellationToken = default);
    Task<ClientCallResult<MemoryStatusDto>> GetMemoryStatusAsync(CancellationToken cancellationToken = default);
    Task<ClientCallResult<CpuStatusDto>> GetCpuStatusAsync(int topCount = IpcMethodRouter.DefaultCpuTopCount, CancellationToken cancellationToken = default);
    Task<ClientCallResult<HangHistoryDto>> ListRecentHangsAsync(int limit = IpcMethodRouter.DefaultHangLimit, CancellationToken cancellationToken = default);
    Task<ClientCallResult<BoostStatusDto>> GetBoostStatusAsync(CancellationToken cancellationToken = default);
    Task<ClientCallResult<PowerPlanListDto>> ListPowerPlansAsync(CancellationToken cancellationToken = default);
    Task<ClientCallResult<TweakListDto>> ListTweaksAsync(CancellationToken cancellationToken = default);

    Task<ClientCallResult<RamPurgeResultDto>> PurgeRamAsync(string mode = "standby", CancellationToken cancellationToken = default);
    Task<ClientCallResult<BoostSetResultDto>> SetBoostProfileAsync(string profile, CancellationToken cancellationToken = default);
    Task<ClientCallResult<CpuTameResultDto>> TameCpuHogsAsync(double minCpuThreshold = IpcMethodRouter.DefaultCpuThreshold, CancellationToken cancellationToken = default);
    Task<ClientCallResult<PowerSetResultDto>> SetPowerPlanAsync(string plan, CancellationToken cancellationToken = default);
}

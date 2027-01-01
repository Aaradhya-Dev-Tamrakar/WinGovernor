using WinGovernor.Core;

namespace WinGovernor.Cli;

/// <summary>
/// Wraps <see cref="NamedPipeIpcClient"/> with selective unprivileged read-only fallback when WinGovernor.exe is closed.
/// Mutating operations and <c>tweaks.list</c> never fall back and return <see cref="IpcErrorCodes.NotRunning"/> cleanly.
/// </summary>
public sealed class WinGovernorClient : IWinGovernorClient
{
    private readonly NamedPipeIpcClient _ipcClient;
    private readonly ILocalReadOnlyFallback _fallback;

    public WinGovernorClient(NamedPipeIpcClient ipcClient, ILocalReadOnlyFallback? fallback = null)
    {
        _ipcClient = ipcClient ?? throw new ArgumentNullException(nameof(ipcClient));
        _fallback = fallback ?? new LocalReadOnlyFallback();
    }

    public Task<ClientCallResult<SystemStatusDto>> GetSystemStatusAsync(CancellationToken cancellationToken = default) =>
        SendWithReadOnlyFallbackAsync(
            IpcMethods.SystemStatus,
            parameters: null,
            ct => _fallback.GetOfflineSystemStatusAsync(ct),
            cancellationToken);

    public Task<ClientCallResult<MemoryStatusDto>> GetMemoryStatusAsync(CancellationToken cancellationToken = default) =>
        SendWithReadOnlyFallbackAsync(
            IpcMethods.MemoryStatus,
            parameters: null,
            _ => Task.FromResult(_fallback.GetMemoryStatus()),
            cancellationToken);

    public Task<ClientCallResult<CpuStatusDto>> GetCpuStatusAsync(
        int topCount = IpcMethodRouter.DefaultCpuTopCount,
        CancellationToken cancellationToken = default)
    {
        if (topCount < IpcMethodRouter.MinCpuTopCount || topCount > IpcMethodRouter.MaxCpuTopCount)
        {
            throw new IpcClientException(new IpcError(
                IpcErrorCodes.InvalidArgument,
                $"Parameter 'topCount' must be between {IpcMethodRouter.MinCpuTopCount} and {IpcMethodRouter.MaxCpuTopCount}."));
        }

        return SendWithReadOnlyFallbackAsync(
            IpcMethods.CpuStatus,
            new { topCount },
            ct => _fallback.GetCpuStatusAsync(topCount, ct),
            cancellationToken);
    }

    public Task<ClientCallResult<HangHistoryDto>> ListRecentHangsAsync(
        int limit = IpcMethodRouter.DefaultHangLimit,
        CancellationToken cancellationToken = default)
    {
        if (limit < IpcMethodRouter.MinHangLimit || limit > IpcMethodRouter.MaxHangLimit)
        {
            throw new IpcClientException(new IpcError(
                IpcErrorCodes.InvalidArgument,
                $"Parameter 'limit' must be between {IpcMethodRouter.MinHangLimit} and {IpcMethodRouter.MaxHangLimit}."));
        }

        return SendWithReadOnlyFallbackAsync(
            IpcMethods.HangsList,
            new { limit },
            ct => Task.FromResult(_fallback.ListRecentHangs(limit, ct)),
            cancellationToken);
    }

    public Task<ClientCallResult<BoostStatusDto>> GetBoostStatusAsync(CancellationToken cancellationToken = default) =>
        SendWithReadOnlyFallbackAsync(
            IpcMethods.BoostStatus,
            parameters: null,
            _ => Task.FromResult(_fallback.GetOfflineBoostStatus()),
            cancellationToken);

    public Task<ClientCallResult<PowerPlanListDto>> ListPowerPlansAsync(CancellationToken cancellationToken = default) =>
        SendWithReadOnlyFallbackAsync(
            IpcMethods.PowerList,
            parameters: null,
            _ => Task.FromResult(_fallback.ListPowerPlans()),
            cancellationToken);

    // tweaks.list reads elevated HKLM/system tweak state via WinGovernor; never fall back when app is closed.
    public Task<ClientCallResult<TweakListDto>> ListTweaksAsync(CancellationToken cancellationToken = default) =>
        SendIpcOnlyAsync<TweakListDto>(IpcMethods.TweaksList, parameters: null, cancellationToken);

    // Mutating runtime controls strictly require live WinGovernor IPC and never fall back.
    public Task<ClientCallResult<RamPurgeResultDto>> PurgeRamAsync(
        string mode = "standby",
        CancellationToken cancellationToken = default)
    {
        if (!IpcMethodRouter.NormalizeRamPurgeMode(mode, out string canonical))
        {
            throw new IpcClientException(new IpcError(
                IpcErrorCodes.InvalidArgument,
                "Parameter 'mode' must be 'standby' or 'full'."));
        }

        return SendIpcOnlyAsync<RamPurgeResultDto>(IpcMethods.RamPurge, new { mode = canonical }, cancellationToken);
    }

    public Task<ClientCallResult<BoostSetResultDto>> SetBoostProfileAsync(
        string profile,
        CancellationToken cancellationToken = default)
    {
        if (!IpcMethodRouter.NormalizeBoostProfile(profile, out string canonical))
        {
            throw new IpcClientException(new IpcError(
                IpcErrorCodes.InvalidArgument,
                "Parameter 'profile' must be one of: None, GameMode, WorkMode, StudyMode, CallMode, IdleMode."));
        }

        return SendIpcOnlyAsync<BoostSetResultDto>(IpcMethods.BoostSet, new { profile = canonical }, cancellationToken);
    }

    public Task<ClientCallResult<CpuTameResultDto>> TameCpuHogsAsync(
        double minCpuThreshold = IpcMethodRouter.DefaultCpuThreshold,
        CancellationToken cancellationToken = default)
    {
        if (!double.IsFinite(minCpuThreshold) ||
            minCpuThreshold < IpcMethodRouter.MinCpuThreshold ||
            minCpuThreshold > IpcMethodRouter.MaxCpuThreshold)
        {
            throw new IpcClientException(new IpcError(
                IpcErrorCodes.InvalidArgument,
                $"Parameter 'minCpuThreshold' must be between {IpcMethodRouter.MinCpuThreshold:0.0} and {IpcMethodRouter.MaxCpuThreshold:0.0}."));
        }

        return SendIpcOnlyAsync<CpuTameResultDto>(
            IpcMethods.CpuTame,
            new { minCpuThreshold },
            cancellationToken);
    }

    public Task<ClientCallResult<PowerSetResultDto>> SetPowerPlanAsync(
        string plan,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(plan))
        {
            throw new IpcClientException(new IpcError(
                IpcErrorCodes.InvalidArgument,
                "Parameter 'plan' must be a non-empty string."));
        }

        return SendIpcOnlyAsync<PowerSetResultDto>(
            IpcMethods.PowerSet,
            new { plan = plan.Trim() },
            cancellationToken);
    }

    private async Task<ClientCallResult<T>> SendWithReadOnlyFallbackAsync<T>(
        string method,
        object? parameters,
        Func<CancellationToken, Task<T>> fallbackFactory,
        CancellationToken cancellationToken)
    {
        try
        {
            T result = await _ipcClient.SendTypedAsync<T>(method, parameters, cancellationToken).ConfigureAwait(false);
            return new ClientCallResult<T>(result, ClientSources.Ipc);
        }
        catch (IpcClientException ex) when (string.Equals(ex.Error.Code, IpcErrorCodes.NotRunning, StringComparison.Ordinal))
        {
            T fallbackResult = await fallbackFactory(cancellationToken).ConfigureAwait(false);
            return new ClientCallResult<T>(fallbackResult, ClientSources.LocalFallback);
        }
    }

    private async Task<ClientCallResult<T>> SendIpcOnlyAsync<T>(
        string method,
        object? parameters,
        CancellationToken cancellationToken)
    {
        T result = await _ipcClient.SendTypedAsync<T>(method, parameters, cancellationToken).ConfigureAwait(false);
        return new ClientCallResult<T>(result, ClientSources.Ipc);
    }
}

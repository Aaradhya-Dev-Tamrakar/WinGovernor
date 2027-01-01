using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using WinGovernor.Core;

namespace WinGovernor.Cli;

/// <summary>
/// Stdio MCP server tool definitions exposing WinGovernor diagnostics and opt-in runtime controls.
/// </summary>
[McpServerToolType]
public sealed class WinGovernorMcpTools
{
    private readonly IWinGovernorClient _client;

    public WinGovernorMcpTools(IWinGovernorClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    [McpServerTool(Name = "get_system_status", ReadOnly = true, UseStructuredContent = true)]
    [Description("Get overall WinGovernor runtime status, memory/CPU metrics, boost profile, active power plan, and automation states.")]
    public Task<SystemStatusDto> GetSystemStatusAsync(CancellationToken cancellationToken = default) =>
        ExecuteAsync(() => _client.GetSystemStatusAsync(cancellationToken));

    [McpServerTool(Name = "get_memory_status", ReadOnly = true, UseStructuredContent = true)]
    [Description("Read current physical memory, standby cache, and free memory usage on this Windows machine.")]
    public Task<MemoryStatusDto> GetMemoryStatusAsync(CancellationToken cancellationToken = default) =>
        ExecuteAsync(() => _client.GetMemoryStatusAsync(cancellationToken));

    [McpServerTool(Name = "get_cpu_status", ReadOnly = true, UseStructuredContent = true)]
    [Description("Read overall CPU utilization and top CPU-consuming processes (executable paths are omitted for privacy).")]
    public Task<CpuStatusDto> GetCpuStatusAsync(
        [Description("Number of top CPU-consuming processes to return (1-50)."), Range(IpcMethodRouter.MinCpuTopCount, IpcMethodRouter.MaxCpuTopCount)]
        int topCount = IpcMethodRouter.DefaultCpuTopCount,
        CancellationToken cancellationToken = default)
    {
        if (topCount < IpcMethodRouter.MinCpuTopCount || topCount > IpcMethodRouter.MaxCpuTopCount)
        {
            throw new McpException($"topCount must be between {IpcMethodRouter.MinCpuTopCount} and {IpcMethodRouter.MaxCpuTopCount}.");
        }

        return ExecuteAsync(() => _client.GetCpuStatusAsync(topCount, cancellationToken));
    }

    [McpServerTool(Name = "list_recent_hangs", ReadOnly = true, UseStructuredContent = true)]
    [Description("Read recently logged WinGovernor application hangs for the current Windows user (executable paths are omitted).")]
    public Task<HangHistoryDto> ListRecentHangsAsync(
        [Description("Maximum number of hang episodes to return (1-100)."), Range(IpcMethodRouter.MinHangLimit, IpcMethodRouter.MaxHangLimit)]
        int limit = IpcMethodRouter.DefaultHangLimit,
        CancellationToken cancellationToken = default)
    {
        if (limit < IpcMethodRouter.MinHangLimit || limit > IpcMethodRouter.MaxHangLimit)
        {
            throw new McpException($"limit must be between {IpcMethodRouter.MinHangLimit} and {IpcMethodRouter.MaxHangLimit}.");
        }

        return ExecuteAsync(() => _client.ListRecentHangsAsync(limit, cancellationToken));
    }

    [McpServerTool(Name = "get_boost_status", ReadOnly = true, UseStructuredContent = true)]
    [Description("Get the currently active WinGovernor boost profile and list of available profiles.")]
    public Task<BoostStatusDto> GetBoostStatusAsync(CancellationToken cancellationToken = default) =>
        ExecuteAsync(() => _client.GetBoostStatusAsync(cancellationToken));

    [McpServerTool(Name = "list_power_plans", ReadOnly = true, UseStructuredContent = true)]
    [Description("List available Windows power plans and indicate which plan is currently active.")]
    public Task<PowerPlanListDto> ListPowerPlansAsync(CancellationToken cancellationToken = default) =>
        ExecuteAsync(() => _client.ListPowerPlansAsync(cancellationToken));

    [McpServerTool(Name = "list_tweaks", ReadOnly = true, UseStructuredContent = true)]
    [Description("List known WinGovernor system tweaks and their current applied/recovery status. Requires WinGovernor.exe to be running.")]
    public Task<TweakListDto> ListTweaksAsync(CancellationToken cancellationToken = default) =>
        ExecuteAsync(() => _client.ListTweaksAsync(cancellationToken));

    [McpServerTool(Name = "purge_ram", ReadOnly = false, UseStructuredContent = true)]
    [Description("Trigger an on-demand WinGovernor RAM purge ('standby' or 'full'). Requires WinGovernor.exe running with Local CLI & MCP runtime controls enabled.")]
    public Task<RamPurgeResultDto> PurgeRamAsync(
        [Description("Purge mode: 'standby' (standby list only) or 'full' (standby list + working sets).")]
        string mode = "standby",
        CancellationToken cancellationToken = default)
    {
        if (!IpcMethodRouter.NormalizeRamPurgeMode(mode, out string canonical))
        {
            throw new McpException("mode must be 'standby' or 'full'.");
        }

        return ExecuteAsync(() => _client.PurgeRamAsync(canonical, cancellationToken));
    }

    [McpServerTool(Name = "set_boost_profile", ReadOnly = false, UseStructuredContent = true)]
    [Description("Activate or stop a WinGovernor boost profile (None, GameMode/game, WorkMode/work, StudyMode/study, CallMode/call, IdleMode/idle). Requires Local CLI & MCP runtime controls enabled.")]
    public Task<BoostSetResultDto> SetBoostProfileAsync(
        [Description("Boost profile name or alias: None, GameMode (game), WorkMode (work), StudyMode (study), CallMode (call), or IdleMode (idle).")]
        string profile,
        CancellationToken cancellationToken = default)
    {
        if (!IpcMethodRouter.NormalizeBoostProfile(profile, out string canonical))
        {
            throw new McpException("profile must be one of: None, GameMode, WorkMode, StudyMode, CallMode, IdleMode (or aliases game, work, study, call, idle).");
        }

        return ExecuteAsync(() => _client.SetBoostProfileAsync(canonical, cancellationToken));
    }

    [McpServerTool(Name = "tame_cpu_hogs", ReadOnly = false, UseStructuredContent = true)]
    [Description("Throttle background processes exceeding the CPU usage threshold. Requires Local CLI & MCP runtime controls enabled.")]
    public Task<CpuTameResultDto> TameCpuHogsAsync(
        [Description("Minimum CPU percentage threshold (1.0-95.0) to tame."), Range(IpcMethodRouter.MinCpuThreshold, IpcMethodRouter.MaxCpuThreshold)]
        double minCpuThreshold = IpcMethodRouter.DefaultCpuThreshold,
        CancellationToken cancellationToken = default)
    {
        if (!double.IsFinite(minCpuThreshold) ||
            minCpuThreshold < IpcMethodRouter.MinCpuThreshold ||
            minCpuThreshold > IpcMethodRouter.MaxCpuThreshold)
        {
            throw new McpException(
                $"minCpuThreshold must be a finite number between {IpcMethodRouter.MinCpuThreshold:0.0} and {IpcMethodRouter.MaxCpuThreshold:0.0}.");
        }

        return ExecuteAsync(() => _client.TameCpuHogsAsync(minCpuThreshold, cancellationToken));
    }

    [McpServerTool(Name = "set_power_plan", ReadOnly = false, UseStructuredContent = true)]
    [Description("Switch the active Windows power plan by GUID or display name. Requires Local CLI & MCP runtime controls enabled.")]
    public Task<PowerSetResultDto> SetPowerPlanAsync(
        [Description("Target Windows power plan GUID or display name (e.g., 'Balanced' or a GUID).")]
        string plan,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(plan))
        {
            throw new McpException("plan must be a non-empty power plan GUID or name.");
        }

        return ExecuteAsync(() => _client.SetPowerPlanAsync(plan.Trim(), cancellationToken));
    }

    private static async Task<T> ExecuteAsync<T>(Func<Task<ClientCallResult<T>>> action)
    {
        try
        {
            ClientCallResult<T> result = await action().ConfigureAwait(false);
            return result.Data;
        }
        catch (IpcClientException ex)
        {
            throw TranslateIpcError(ex.Error);
        }
    }

    internal static McpException TranslateIpcError(IpcError error)
    {
        return error.Code switch
        {
            IpcErrorCodes.ControlDisabled => new McpException(
                "Local IPC runtime controls are disabled. Open WinGovernor Settings and enable 'Local CLI & MCP runtime controls' to allow mutating actions."),
            IpcErrorCodes.NotRunning => new McpException(
                "WinGovernor is not running or its local IPC endpoint is unavailable. Start WinGovernor.exe and retry."),
            IpcErrorCodes.ElevationRequired => new McpException(
                "Administrator elevation is required to perform this operation."),
            IpcErrorCodes.InvalidArgument => new McpException(error.Message),
            _ => new McpException($"WinGovernor IPC error ({error.Code}): {error.Message}")
        };
    }
}

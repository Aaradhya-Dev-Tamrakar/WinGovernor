using System.Globalization;
using System.Reflection;
using System.Text.Json;
using WinGovernor.Core;

namespace WinGovernor.Cli;

/// <summary>
/// Canonical exit codes returned by WinGovernor.Cli.
/// </summary>
public static class CliExitCodes
{
    public const int Success = 0;
    public const int RuntimeError = 1;
    public const int UsageError = 2;
    public const int ControlDisabledOrElevation = 3;
    public const int NotRunning = 4;
}

/// <summary>
/// Parses CLI arguments, executes commands via <see cref="IWinGovernorClient"/>, and formats human or JSON output.
/// </summary>
public sealed class CliCommandHandler
{
    public const string ServerName = "wingovernor";
    public const string ServerVersion = "1.0.0";

    private readonly Func<string?, IWinGovernorClient> _clientFactory;
    private readonly TextWriter _stdout;
    private readonly TextWriter _stderr;
    private readonly Func<string?, CancellationToken, Task<int>> _mcpRunner;

    public CliCommandHandler(
        Func<string?, IWinGovernorClient> clientFactory,
        TextWriter stdout,
        TextWriter stderr,
        Func<string?, CancellationToken, Task<int>> mcpRunner)
    {
        _clientFactory = clientFactory ?? throw new ArgumentNullException(nameof(clientFactory));
        _stdout = stdout ?? throw new ArgumentNullException(nameof(stdout));
        _stderr = stderr ?? throw new ArgumentNullException(nameof(stderr));
        _mcpRunner = mcpRunner ?? throw new ArgumentNullException(nameof(mcpRunner));
    }

    public async Task<int> ExecuteAsync(string[] args, CancellationToken cancellationToken = default)
    {
        if (!TryParseGlobalFlags(args, out ParsedArgs parsed, out string? parseError))
        {
            WriteError(IpcErrorCodes.InvalidArgument, parseError!, jsonMode: parsed.Json);
            return CliExitCodes.UsageError;
        }

        if (parsed.ShowHelp)
        {
            WriteUsage(_stdout);
            return CliExitCodes.Success;
        }

        if (parsed.ShowVersion)
        {
            string version = typeof(CliCommandHandler).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? ServerVersion;
            int plusIndex = version.IndexOf('+');
            if (plusIndex > 0)
            {
                version = version[..plusIndex];
            }

            if (parsed.Json)
            {
                _stdout.WriteLine(JsonSerializer.Serialize(new { name = "WinGovernor.Cli", version }, IpcJson.Options));
            }
            else
            {
                _stdout.WriteLine($"WinGovernor.Cli {version}");
            }

            return CliExitCodes.Success;
        }

        if (parsed.Tokens.Count == 0)
        {
            WriteUsage(_stderr);
            return CliExitCodes.UsageError;
        }

        string command = parsed.Tokens[0].ToLowerInvariant();
        if (command == "mcp")
        {
            if (parsed.Tokens.Count > 1 || parsed.Json)
            {
                WriteError(
                    IpcErrorCodes.InvalidArgument,
                    "Command 'mcp' only accepts optional '--pipe <name>'.",
                    jsonMode: false);
                return CliExitCodes.UsageError;
            }

            return await _mcpRunner(parsed.PipeName, cancellationToken).ConfigureAwait(false);
        }

        Func<IWinGovernorClient> getClient = () => _clientFactory(parsed.PipeName);

        try
        {
            return command switch
            {
                "status" => await HandleStatusAsync(getClient, parsed, cancellationToken).ConfigureAwait(false),
                "memory" => await HandleMemoryAsync(getClient, parsed, cancellationToken).ConfigureAwait(false),
                "cpu" => await HandleCpuAsync(getClient, parsed, cancellationToken).ConfigureAwait(false),
                "hangs" => await HandleHangsAsync(getClient, parsed, cancellationToken).ConfigureAwait(false),
                "boost" => await HandleBoostAsync(getClient, parsed, cancellationToken).ConfigureAwait(false),
                "power" => await HandlePowerAsync(getClient, parsed, cancellationToken).ConfigureAwait(false),
                "tweaks" => await HandleTweaksAsync(getClient, parsed, cancellationToken).ConfigureAwait(false),
                "ram" => await HandleRamAsync(getClient, parsed, cancellationToken).ConfigureAwait(false),
                _ => FailUsage($"Unknown command '{parsed.Tokens[0]}'. Run 'WinGovernor.Cli --help' for usage.", parsed.Json)
            };
        }
        catch (IpcClientException ex)
        {
            WriteError(ex.Error.Code, ex.Error.Message, parsed.Json);
            return MapIpcErrorToExitCode(ex.Error.Code);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            WriteError(IpcErrorCodes.Timeout, "Operation cancelled.", parsed.Json);
            return CliExitCodes.RuntimeError;
        }
        catch (Exception ex)
        {
            WriteError(IpcErrorCodes.InternalError, $"Unexpected error ({ex.GetType().Name}).", parsed.Json);
            return CliExitCodes.RuntimeError;
        }
    }

    internal static int MapIpcErrorToExitCode(string? errorCode) => errorCode switch
    {
        IpcErrorCodes.InvalidArgument => CliExitCodes.UsageError,
        IpcErrorCodes.ControlDisabled or IpcErrorCodes.ElevationRequired => CliExitCodes.ControlDisabledOrElevation,
        IpcErrorCodes.NotRunning => CliExitCodes.NotRunning,
        _ => CliExitCodes.RuntimeError
    };

    private async Task<int> HandleStatusAsync(Func<IWinGovernorClient> getClient, ParsedArgs parsed, CancellationToken ct)
    {
        if (parsed.Tokens.Count != 1)
        {
            return FailUsage("Usage: WinGovernor.Cli status [--json]", parsed.Json);
        }

        ClientCallResult<SystemStatusDto> res = await getClient().GetSystemStatusAsync(ct).ConfigureAwait(false);
        if (parsed.Json)
        {
            WriteJson(res.Data);
        }
        else
        {
            SystemStatusDto s = res.Data;
            _stdout.WriteLine($"WinGovernor Status ({FormatSource(res.Source)})");
            _stdout.WriteLine($"  App Running:          {(s.AppRunning ? $"Yes (v{s.AppVersion})" : "No (offline fallback)")}");
            _stdout.WriteLine($"  Local IPC Controls:   {(s.LocalIpcControlEnabled ? "Enabled" : "Disabled")}");
            _stdout.WriteLine($"  CPU Utilization:      {s.CpuPercent:0.0}%");
            _stdout.WriteLine($"  Memory:               {FormatMemorySummary(s.Memory)}");
            _stdout.WriteLine($"  Active Boost Profile: {s.ActiveBoostProfile}");
            _stdout.WriteLine($"  Active Power Plan:    {(s.ActivePowerPlan is not null ? $"{s.ActivePowerPlan.Name} ({s.ActivePowerPlan.Id})" : "Unavailable")}");
            _stdout.WriteLine($"  Automation:           AutoClean={OnOff(s.AutoCleanEnabled)}, AutoTame={OnOff(s.AutoTameEnabled)}, AutoKillHung={OnOff(s.AutoKillHungEnabled)}");
            _stdout.WriteLine($"  Active Hangs:         {s.ActiveHangCount}");
        }

        return CliExitCodes.Success;
    }

    private async Task<int> HandleMemoryAsync(Func<IWinGovernorClient> getClient, ParsedArgs parsed, CancellationToken ct)
    {
        if (parsed.Tokens.Count != 1)
        {
            return FailUsage("Usage: WinGovernor.Cli memory [--json]", parsed.Json);
        }

        ClientCallResult<MemoryStatusDto> res = await getClient().GetMemoryStatusAsync(ct).ConfigureAwait(false);
        if (parsed.Json)
        {
            WriteJson(res.Data);
        }
        else
        {
            MemoryStatusDto m = res.Data;
            _stdout.WriteLine($"Memory Status ({FormatSource(res.Source)}) [{m.Status}]");
            _stdout.WriteLine($"  Total Physical: {FormatBytes(m.TotalPhysicalBytes)}");
            _stdout.WriteLine($"  In Use:         {FormatBytes(m.InUseBytes)} ({FormatPct(m.InUsePercent)})");
            _stdout.WriteLine($"  Standby Cache:  {FormatBytes(m.StandbyBytes)} ({FormatPct(m.StandbyPercent)})");
            _stdout.WriteLine($"  Free:           {FormatBytes(m.FreeBytes)} ({FormatPct(m.FreePercent)})");
            _stdout.WriteLine($"  Available:      {FormatBytes(m.AvailableBytes)}");
        }

        return CliExitCodes.Success;
    }

    private async Task<int> HandleCpuAsync(Func<IWinGovernorClient> getClient, ParsedArgs parsed, CancellationToken ct)
    {
        if (parsed.Tokens.Count >= 2 && string.Equals(parsed.Tokens[1], "tame", StringComparison.OrdinalIgnoreCase))
        {
            return await HandleCpuTameAsync(getClient, parsed, ct).ConfigureAwait(false);
        }

        int topCount = IpcMethodRouter.DefaultCpuTopCount;
        int i = 1;
        while (i < parsed.Tokens.Count)
        {
            string token = parsed.Tokens[i];
            if (TryReadOptionValue(parsed.Tokens, ref i, "--top", out string? rawValue, out string? optError))
            {
                if (optError is not null)
                {
                    return FailUsage(optError, parsed.Json);
                }

                if (!int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out topCount) ||
                    topCount < IpcMethodRouter.MinCpuTopCount ||
                    topCount > IpcMethodRouter.MaxCpuTopCount)
                {
                    return FailUsage(
                        $"Option '--top' must be an integer between {IpcMethodRouter.MinCpuTopCount} and {IpcMethodRouter.MaxCpuTopCount}.",
                        parsed.Json);
                }
            }
            else
            {
                return FailUsage($"Unexpected argument '{token}'. Usage: WinGovernor.Cli cpu [--top 1-50] [--json] | cpu tame [--threshold 1-95] [--json]", parsed.Json);
            }
        }

        ClientCallResult<CpuStatusDto> res = await getClient().GetCpuStatusAsync(topCount, ct).ConfigureAwait(false);
        if (parsed.Json)
        {
            WriteJson(res.Data);
        }
        else
        {
            CpuStatusDto c = res.Data;
            _stdout.WriteLine($"CPU Status ({FormatSource(res.Source)}): {c.OverallCpuPercent:0.0}% overall");
            if (c.TopHogs.Length == 0)
            {
                _stdout.WriteLine("  No process samples available.");
            }
            else
            {
                foreach (CpuHogDto hog in c.TopHogs)
                {
                    string fg = hog.IsForeground ? " [foreground]" : string.Empty;
                    _stdout.WriteLine($"  PID {hog.Pid,-6} {hog.Name,-24} {hog.CpuPercent,5:0.0}%  {hog.Priority}{fg}");
                }
            }
        }

        return CliExitCodes.Success;
    }

    private async Task<int> HandleCpuTameAsync(Func<IWinGovernorClient> getClient, ParsedArgs parsed, CancellationToken ct)
    {
        double threshold = IpcMethodRouter.DefaultCpuThreshold;
        int i = 2;
        while (i < parsed.Tokens.Count)
        {
            string token = parsed.Tokens[i];
            if (TryReadOptionValue(parsed.Tokens, ref i, "--threshold", out string? rawValue, out string? optError))
            {
                if (optError is not null)
                {
                    return FailUsage(optError, parsed.Json);
                }

                if (!double.TryParse(rawValue, NumberStyles.Float, CultureInfo.InvariantCulture, out threshold) ||
                    !double.IsFinite(threshold) ||
                    threshold < IpcMethodRouter.MinCpuThreshold ||
                    threshold > IpcMethodRouter.MaxCpuThreshold)
                {
                    return FailUsage(
                        $"Option '--threshold' must be a number between {IpcMethodRouter.MinCpuThreshold:0.0} and {IpcMethodRouter.MaxCpuThreshold:0.0}.",
                        parsed.Json);
                }
            }
            else
            {
                return FailUsage($"Unexpected argument '{token}'. Usage: WinGovernor.Cli cpu tame [--threshold 1-95] [--json]", parsed.Json);
            }
        }

        ClientCallResult<CpuTameResultDto> res = await getClient().TameCpuHogsAsync(threshold, ct).ConfigureAwait(false);
        if (parsed.Json)
        {
            WriteJson(res.Data);
        }
        else
        {
            CpuTameResultDto r = res.Data;
            _stdout.WriteLine($"CPU Tame: {r.Summary}");
            _stdout.WriteLine($"  Tamed Count:        {r.TamedCount}");
            _stdout.WriteLine($"  Estimated CPU Free: {r.EstimatedCpuFreed:0.0}%");
            if (r.TamedProcesses.Length > 0)
            {
                _stdout.WriteLine($"  Processes:          {string.Join(", ", r.TamedProcesses)}");
            }
        }

        return CliExitCodes.Success;
    }

    private async Task<int> HandleHangsAsync(Func<IWinGovernorClient> getClient, ParsedArgs parsed, CancellationToken ct)
    {
        int limit = IpcMethodRouter.DefaultHangLimit;
        int i = 1;
        while (i < parsed.Tokens.Count)
        {
            string token = parsed.Tokens[i];
            if (TryReadOptionValue(parsed.Tokens, ref i, "--limit", out string? rawValue, out string? optError))
            {
                if (optError is not null)
                {
                    return FailUsage(optError, parsed.Json);
                }

                if (!int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out limit) ||
                    limit < IpcMethodRouter.MinHangLimit ||
                    limit > IpcMethodRouter.MaxHangLimit)
                {
                    return FailUsage(
                        $"Option '--limit' must be an integer between {IpcMethodRouter.MinHangLimit} and {IpcMethodRouter.MaxHangLimit}.",
                        parsed.Json);
                }
            }
            else
            {
                return FailUsage($"Unexpected argument '{token}'. Usage: WinGovernor.Cli hangs [--limit 1-100] [--json]", parsed.Json);
            }
        }

        ClientCallResult<HangHistoryDto> res = await getClient().ListRecentHangsAsync(limit, ct).ConfigureAwait(false);
        if (parsed.Json)
        {
            WriteJson(res.Data);
        }
        else
        {
            HangHistoryDto h = res.Data;
            _stdout.WriteLine($"Recent Hangs ({FormatSource(res.Source)}) [{h.Status}] ({h.Records.Length} shown, {h.SkippedEntries} skipped)");
            if (h.Records.Length == 0)
            {
                _stdout.WriteLine("  No recent hang records.");
            }
            else
            {
                foreach (HangRecordDto rec in h.Records)
                {
                    string outcome = rec.KilledByUser ? "killed" : rec.Recovered ? "recovered" : rec.Exited ? "exited" : "active";
                    _stdout.WriteLine($"  {rec.Timestamp:u}  PID {rec.Pid,-6} {rec.ProcessName ?? "(unknown)",-22} {rec.HangDurationSeconds,5:0.0}s  {outcome}");
                }
            }
        }

        return CliExitCodes.Success;
    }

    private async Task<int> HandleBoostAsync(Func<IWinGovernorClient> getClient, ParsedArgs parsed, CancellationToken ct)
    {
        if (parsed.Tokens.Count < 2)
        {
            return FailUsage("Usage: WinGovernor.Cli boost <status|start <profile>|stop> [--json]", parsed.Json);
        }

        string sub = parsed.Tokens[1].ToLowerInvariant();
        switch (sub)
        {
            case "status":
                if (parsed.Tokens.Count != 2)
                {
                    return FailUsage("Usage: WinGovernor.Cli boost status [--json]", parsed.Json);
                }

                ClientCallResult<BoostStatusDto> statusRes = await getClient().GetBoostStatusAsync(ct).ConfigureAwait(false);
                if (parsed.Json)
                {
                    WriteJson(statusRes.Data);
                }
                else
                {
                    _stdout.WriteLine($"Boost Status ({FormatSource(statusRes.Source)})");
                    _stdout.WriteLine($"  Active Profile:    {statusRes.Data.ActiveProfile}");
                    _stdout.WriteLine($"  Available Profiles: {string.Join(", ", statusRes.Data.AvailableProfiles)}");
                }

                return CliExitCodes.Success;

            case "start":
                if (parsed.Tokens.Count != 3)
                {
                    return FailUsage("Usage: WinGovernor.Cli boost start <game|work|study|call|idle|GameMode|WorkMode|StudyMode|CallMode|IdleMode> [--json]", parsed.Json);
                }

                if (!IpcMethodRouter.NormalizeBoostProfile(parsed.Tokens[2], out string canonical) ||
                    string.Equals(canonical, "None", StringComparison.Ordinal))
                {
                    return FailUsage(
                        $"Invalid boost profile '{parsed.Tokens[2]}'. Use one of: game, work, study, call, idle (or GameMode..IdleMode). Use 'boost stop' to stop boosting.",
                        parsed.Json);
                }

                ClientCallResult<BoostSetResultDto> startRes = await getClient().SetBoostProfileAsync(canonical, ct).ConfigureAwait(false);
                if (parsed.Json)
                {
                    WriteJson(startRes.Data);
                }
                else
                {
                    _stdout.WriteLine($"Boost Start: requested={startRes.Data.RequestedProfile}, active={startRes.Data.ActiveProfile}, succeeded={startRes.Data.Succeeded}");
                }

                return CliExitCodes.Success;

            case "stop":
                if (parsed.Tokens.Count != 2)
                {
                    return FailUsage("Usage: WinGovernor.Cli boost stop [--json]", parsed.Json);
                }

                ClientCallResult<BoostSetResultDto> stopRes = await getClient().SetBoostProfileAsync("None", ct).ConfigureAwait(false);
                if (parsed.Json)
                {
                    WriteJson(stopRes.Data);
                }
                else
                {
                    _stdout.WriteLine($"Boost Stop: active={stopRes.Data.ActiveProfile}, succeeded={stopRes.Data.Succeeded}");
                }

                return CliExitCodes.Success;

            default:
                return FailUsage($"Unknown boost subcommand '{parsed.Tokens[1]}'. Usage: WinGovernor.Cli boost <status|start <profile>|stop> [--json]", parsed.Json);
        }
    }

    private async Task<int> HandlePowerAsync(Func<IWinGovernorClient> getClient, ParsedArgs parsed, CancellationToken ct)
    {
        if (parsed.Tokens.Count < 2)
        {
            return FailUsage("Usage: WinGovernor.Cli power <list|set <guid|name>> [--json]", parsed.Json);
        }

        string sub = parsed.Tokens[1].ToLowerInvariant();
        switch (sub)
        {
            case "list":
                if (parsed.Tokens.Count != 2)
                {
                    return FailUsage("Usage: WinGovernor.Cli power list [--json]", parsed.Json);
                }

                ClientCallResult<PowerPlanListDto> listRes = await getClient().ListPowerPlansAsync(ct).ConfigureAwait(false);
                if (parsed.Json)
                {
                    WriteJson(listRes.Data);
                }
                else
                {
                    _stdout.WriteLine($"Power Plans ({FormatSource(listRes.Source)})");
                    if (listRes.Data.Plans.Length == 0)
                    {
                        _stdout.WriteLine("  No power plans found.");
                    }
                    else
                    {
                        foreach (PowerPlanDto plan in listRes.Data.Plans)
                        {
                            string marker = plan.IsActive ? "*" : " ";
                            _stdout.WriteLine($"  {marker} {plan.Name,-28} {plan.Id}");
                        }
                    }
                }

                return CliExitCodes.Success;

            case "set":
                if (parsed.Tokens.Count != 3 || string.IsNullOrWhiteSpace(parsed.Tokens[2]))
                {
                    return FailUsage("Usage: WinGovernor.Cli power set <guid|name> [--json]", parsed.Json);
                }

                ClientCallResult<PowerSetResultDto> setRes = await getClient().SetPowerPlanAsync(parsed.Tokens[2], ct).ConfigureAwait(false);
                if (parsed.Json)
                {
                    WriteJson(setRes.Data);
                }
                else
                {
                    string active = setRes.Data.ActivePlan is not null
                        ? $"{setRes.Data.ActivePlan.Name} ({setRes.Data.ActivePlan.Id})"
                        : "none";
                    _stdout.WriteLine($"Power Set: active={active}, succeeded={setRes.Data.Succeeded}");
                }

                return CliExitCodes.Success;

            default:
                return FailUsage($"Unknown power subcommand '{parsed.Tokens[1]}'. Usage: WinGovernor.Cli power <list|set <guid|name>> [--json]", parsed.Json);
        }
    }

    private async Task<int> HandleTweaksAsync(Func<IWinGovernorClient> getClient, ParsedArgs parsed, CancellationToken ct)
    {
        if (parsed.Tokens.Count > 2 ||
            (parsed.Tokens.Count == 2 && !string.Equals(parsed.Tokens[1], "list", StringComparison.OrdinalIgnoreCase)))
        {
            return FailUsage("Usage: WinGovernor.Cli tweaks [list] [--json]", parsed.Json);
        }

        ClientCallResult<TweakListDto> res = await getClient().ListTweaksAsync(ct).ConfigureAwait(false);
        if (parsed.Json)
        {
            WriteJson(res.Data);
        }
        else
        {
            _stdout.WriteLine($"System Tweaks ({FormatSource(res.Source)}) ({res.Data.Tweaks.Length} total)");
            foreach (TweakStatusDto tweak in res.Data.Tweaks)
            {
                string state = tweak.IsApplied ? "applied" : "default";
                string backup = tweak.HasOriginals ? "backup=yes" : "backup=no";
                _stdout.WriteLine($"  [{state,-7}] {tweak.Id,-24} {tweak.Title} ({tweak.Category}, {backup})");
            }
        }

        return CliExitCodes.Success;
    }

    private async Task<int> HandleRamAsync(Func<IWinGovernorClient> getClient, ParsedArgs parsed, CancellationToken ct)
    {
        if (parsed.Tokens.Count < 2 || !string.Equals(parsed.Tokens[1], "purge", StringComparison.OrdinalIgnoreCase))
        {
            return FailUsage("Usage: WinGovernor.Cli ram purge [--mode standby|full] [--json]", parsed.Json);
        }

        string mode = "standby";
        int i = 2;
        while (i < parsed.Tokens.Count)
        {
            string token = parsed.Tokens[i];
            if (TryReadOptionValue(parsed.Tokens, ref i, "--mode", out string? rawValue, out string? optError))
            {
                if (optError is not null)
                {
                    return FailUsage(optError, parsed.Json);
                }

                if (!IpcMethodRouter.NormalizeRamPurgeMode(rawValue, out mode))
                {
                    return FailUsage("Option '--mode' must be 'standby' or 'full'.", parsed.Json);
                }
            }
            else
            {
                return FailUsage($"Unexpected argument '{token}'. Usage: WinGovernor.Cli ram purge [--mode standby|full] [--json]", parsed.Json);
            }
        }

        ClientCallResult<RamPurgeResultDto> res = await getClient().PurgeRamAsync(mode, ct).ConfigureAwait(false);
        if (parsed.Json)
        {
            WriteJson(res.Data);
        }
        else
        {
            RamPurgeResultDto r = res.Data;
            _stdout.WriteLine($"RAM Purge ({r.Mode}): succeeded={r.Succeeded}, reclaimed={FormatSignedBytes(r.ReclaimedBytes)}");
            _stdout.WriteLine($"  Before: {FormatMemorySummary(r.Before)}");
            _stdout.WriteLine($"  After:  {FormatMemorySummary(r.After)}");
        }

        return CliExitCodes.Success;
    }

    private int FailUsage(string message, bool jsonMode)
    {
        WriteError(IpcErrorCodes.InvalidArgument, message, jsonMode);
        return CliExitCodes.UsageError;
    }

    private void WriteJson<T>(T value)
    {
        _stdout.WriteLine(JsonSerializer.Serialize(value, IpcJson.Options));
    }

    private void WriteError(string code, string message, bool jsonMode)
    {
        if (jsonMode)
        {
            var payload = new
            {
                ok = false,
                error = new IpcError(code, message)
            };
            _stderr.WriteLine(JsonSerializer.Serialize(payload, IpcJson.Options));
        }
        else
        {
            _stderr.WriteLine($"Error [{code}]: {message}");
        }
    }

    internal static void WriteUsage(TextWriter writer)
    {
        writer.WriteLine("WinGovernor.Cli - Unified WinGovernor CLI & stdio MCP server");
        writer.WriteLine();
        writer.WriteLine("Usage: WinGovernor.Cli <command> [options]");
        writer.WriteLine();
        writer.WriteLine("Global options:");
        writer.WriteLine("  --json                 Emit deterministic camelCase JSON to stdout");
        writer.WriteLine("  --pipe <name>          Override the WinGovernor named pipe name");
        writer.WriteLine("  -h, --help             Show this help message");
        writer.WriteLine("  --version              Show CLI version");
        writer.WriteLine();
        writer.WriteLine("Commands:");
        writer.WriteLine("  status                 Show overall WinGovernor runtime & hardware status");
        writer.WriteLine("  memory                 Show physical, standby, and free memory breakdown");
        writer.WriteLine("  cpu [--top 1-50]       Show overall CPU utilization and top consumers");
        writer.WriteLine("  cpu tame [--threshold 1-95]");
        writer.WriteLine("                         Tame background CPU hogs (requires runtime controls)");
        writer.WriteLine("  hangs [--limit 1-100]  List recent logged process hang episodes");
        writer.WriteLine("  boost status           Show active and available boost profiles");
        writer.WriteLine("  boost start <profile>  Start boost profile (game|work|study|call|idle)");
        writer.WriteLine("  boost stop             Stop the active boost profile");
        writer.WriteLine("  power list             List Windows power plans");
        writer.WriteLine("  power set <guid|name>  Switch active Windows power plan");
        writer.WriteLine("  tweaks [list]          List WinGovernor system tweaks (requires app running)");
        writer.WriteLine("  ram purge [--mode standby|full]");
        writer.WriteLine("                         Purge standby or full RAM (requires runtime controls)");
        writer.WriteLine("  mcp [--pipe <name>]    Run stdio MCP server ('wingovernor')");
        writer.WriteLine();
        writer.WriteLine("Exit codes:");
        writer.WriteLine("  0  Success");
        writer.WriteLine("  1  Runtime or IPC error");
        writer.WriteLine("  2  Usage or invalid argument error");
        writer.WriteLine("  3  Local IPC runtime controls disabled or elevation required");
        writer.WriteLine("  4  WinGovernor is not running");
    }

    private static bool TryParseGlobalFlags(string[] args, out ParsedArgs parsed, out string? error)
    {
        bool json = false;
        bool showHelp = false;
        bool showVersion = false;
        string? pipeName = null;
        var tokens = new List<string>(args.Length);

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--json", StringComparison.OrdinalIgnoreCase))
            {
                json = true;
            }
            else if (string.Equals(arg, "--help", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(arg, "-h", StringComparison.OrdinalIgnoreCase))
            {
                showHelp = true;
            }
            else if (string.Equals(arg, "--version", StringComparison.OrdinalIgnoreCase))
            {
                showVersion = true;
            }
            else if (string.Equals(arg, "--pipe", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    parsed = new ParsedArgs(json, showHelp, showVersion, pipeName, tokens);
                    error = "Option '--pipe' requires a non-empty pipe name.";
                    return false;
                }

                pipeName = args[++i].Trim();
            }
            else if (arg.StartsWith("--pipe=", StringComparison.OrdinalIgnoreCase))
            {
                string value = arg["--pipe=".Length..].Trim();
                if (string.IsNullOrWhiteSpace(value))
                {
                    parsed = new ParsedArgs(json, showHelp, showVersion, pipeName, tokens);
                    error = "Option '--pipe' requires a non-empty pipe name.";
                    return false;
                }

                pipeName = value;
            }
            else
            {
                tokens.Add(arg);
            }
        }

        parsed = new ParsedArgs(json, showHelp, showVersion, pipeName, tokens);
        error = null;
        return true;
    }

    private static bool TryReadOptionValue(
        List<string> tokens,
        ref int index,
        string optionName,
        out string? value,
        out string? error)
    {
        string token = tokens[index];
        if (string.Equals(token, optionName, StringComparison.OrdinalIgnoreCase))
        {
            if (index + 1 >= tokens.Count)
            {
                value = null;
                error = $"Option '{optionName}' requires a value.";
                return true;
            }

            value = tokens[index + 1];
            index += 2;
            error = null;
            return true;
        }

        string prefix = optionName + "=";
        if (token.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            value = token[prefix.Length..];
            index += 1;
            error = string.IsNullOrWhiteSpace(value) ? $"Option '{optionName}' requires a value." : null;
            return true;
        }

        value = null;
        error = null;
        return false;
    }

    private static string FormatSource(string source) =>
        string.Equals(source, ClientSources.LocalFallback, StringComparison.Ordinal)
            ? "local-fallback"
            : "ipc";

    private static string OnOff(bool enabled) => enabled ? "On" : "Off";

    private static string FormatMemorySummary(MemoryStatusDto m) =>
        m.TotalPhysicalBytes is ulong total && m.InUseBytes is ulong inUse
            ? $"{FormatBytes(inUse)} / {FormatBytes(total)} in use ({FormatPct(m.InUsePercent)}), standby {FormatBytes(m.StandbyBytes)}"
            : $"status={m.Status}";

    private static string FormatBytes(ulong? bytes)
    {
        if (bytes is not ulong value)
        {
            return "n/a";
        }

        double gib = value / (1024.0 * 1024.0 * 1024.0);
        if (gib >= 1.0)
        {
            return $"{gib:0.00} GiB";
        }

        double mib = value / (1024.0 * 1024.0);
        return $"{mib:0.0} MiB";
    }

    private static string FormatSignedBytes(long bytes)
    {
        string sign = bytes < 0 ? "-" : string.Empty;
        ulong magnitude = bytes == long.MinValue ? (ulong)long.MaxValue + 1 : (ulong)Math.Abs(bytes);
        return sign + FormatBytes(magnitude);
    }

    private static string FormatPct(double? pct) =>
        pct is double v ? $"{v:0.0}%" : "n/a";

    private sealed record ParsedArgs(
        bool Json,
        bool ShowHelp,
        bool ShowVersion,
        string? PipeName,
        List<string> Tokens);
}

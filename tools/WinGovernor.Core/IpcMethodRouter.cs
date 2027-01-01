using System.Text.Json;
using System.Text.RegularExpressions;

namespace WinGovernor.Core;

/// <summary>
/// Validates, authorizes (fail-closed), and dispatches IPC requests to an <see cref="IWinGovernorBackend"/>.
/// </summary>
public sealed partial class IpcMethodRouter
{
    public const int MinHangLimit = 1;
    public const int MaxHangLimit = 100;
    public const int DefaultHangLimit = 10;

    public const int MinCpuTopCount = 1;
    public const int MaxCpuTopCount = 50;
    public const int DefaultCpuTopCount = 5;

    public const double MinCpuThreshold = 1.0;
    public const double MaxCpuThreshold = 95.0;
    public const double DefaultCpuThreshold = 4.0;

    private readonly IWinGovernorBackend _backend;
    private readonly Func<bool> _isControlEnabled;

    public IpcMethodRouter(IWinGovernorBackend backend, Func<bool> isControlEnabled)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _isControlEnabled = isControlEnabled ?? throw new ArgumentNullException(nameof(isControlEnabled));
    }

    /// <summary>
    /// Normalizes a boost profile name or short alias to its canonical WinGovernor profile name.
    /// </summary>
    public static bool NormalizeBoostProfile(string? raw, out string canonical)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            canonical = string.Empty;
            return false;
        }

        switch (raw.Trim().ToLowerInvariant())
        {
            case "none":
                canonical = "None";
                return true;
            case "gamemode":
            case "game":
                canonical = "GameMode";
                return true;
            case "workmode":
            case "work":
                canonical = "WorkMode";
                return true;
            case "studymode":
            case "study":
                canonical = "StudyMode";
                return true;
            case "callmode":
            case "call":
                canonical = "CallMode";
                return true;
            case "idlemode":
            case "idle":
                canonical = "IdleMode";
                return true;
            default:
                canonical = string.Empty;
                return false;
        }
    }

    /// <summary>
    /// Normalizes a RAM purge mode to its canonical lowercase token ("standby" or "full").
    /// </summary>
    public static bool NormalizeRamPurgeMode(string? raw, out string canonical)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            canonical = string.Empty;
            return false;
        }

        switch (raw.Trim().ToLowerInvariant())
        {
            case "standby":
                canonical = "standby";
                return true;
            case "full":
                canonical = "full";
                return true;
            default:
                canonical = string.Empty;
                return false;
        }
    }

    public async Task<IpcResponse> HandleAsync(IpcRequest? request, CancellationToken cancellationToken = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Method))
        {
            return CreateError(
                IpcErrorCodes.InvalidRequest,
                "IPC request must include a non-empty method.",
                request?.RequestId);
        }

        if (request.ProtocolVersion != IpcProtocol.ProtocolVersion)
        {
            return CreateError(
                IpcErrorCodes.UnsupportedProtocolVersion,
                $"Unsupported IPC protocol version {request.ProtocolVersion}; expected {IpcProtocol.ProtocolVersion}.",
                request.RequestId);
        }

        if (!IpcMethods.IsKnownMethod(request.Method))
        {
            return CreateError(
                IpcErrorCodes.UnknownMethod,
                $"Unknown IPC method '{request.Method}'.",
                request.RequestId);
        }

        if (IpcMethods.IsMutatingMethod(request.Method) && !EvaluateControlEnabledFailClosed())
        {
            return CreateError(
                IpcErrorCodes.ControlDisabled,
                "Local IPC runtime control is disabled. Enable runtime controls in WinGovernor Settings to allow mutating actions.",
                request.RequestId);
        }

        if (request.Params is JsonElement rawParams &&
            rawParams.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined and not JsonValueKind.Object)
        {
            return CreateError(
                IpcErrorCodes.InvalidArgument,
                "IPC request params must be a JSON object or null.",
                request.RequestId);
        }

        try
        {
            object result = request.Method switch
            {
                IpcMethods.SystemStatus => await _backend.GetSystemStatusAsync(cancellationToken).ConfigureAwait(false),
                IpcMethods.MemoryStatus => await _backend.GetMemoryStatusAsync(cancellationToken).ConfigureAwait(false),
                IpcMethods.CpuStatus => await DispatchCpuStatusAsync(request.Params, cancellationToken).ConfigureAwait(false),
                IpcMethods.HangsList => await DispatchHangsListAsync(request.Params, cancellationToken).ConfigureAwait(false),
                IpcMethods.BoostStatus => await _backend.GetBoostStatusAsync(cancellationToken).ConfigureAwait(false),
                IpcMethods.PowerList => await _backend.ListPowerPlansAsync(cancellationToken).ConfigureAwait(false),
                IpcMethods.TweaksList => await _backend.ListTweaksAsync(cancellationToken).ConfigureAwait(false),
                IpcMethods.RamPurge => await DispatchRamPurgeAsync(request.Params, cancellationToken).ConfigureAwait(false),
                IpcMethods.BoostSet => await DispatchBoostSetAsync(request.Params, cancellationToken).ConfigureAwait(false),
                IpcMethods.CpuTame => await DispatchCpuTameAsync(request.Params, cancellationToken).ConfigureAwait(false),
                IpcMethods.PowerSet => await DispatchPowerSetAsync(request.Params, cancellationToken).ConfigureAwait(false),
                _ => throw new InvalidOperationException("Unexpected method dispatch state.")
            };

            JsonElement payload = JsonSerializer.SerializeToElement(result, IpcJson.Options);
            return new IpcResponse(
                IpcProtocol.ProtocolVersion,
                Ok: true,
                Result: payload,
                Error: null,
                RequestId: request.RequestId);
        }
        catch (ArgumentException ex)
        {
            return CreateError(
                IpcErrorCodes.InvalidArgument,
                SanitizeArgumentMessage(ex.Message),
                request.RequestId);
        }
        catch (UnauthorizedAccessException)
        {
            return CreateError(
                IpcErrorCodes.ElevationRequired,
                "Administrator elevation is required to perform this operation.",
                request.RequestId);
        }
        catch (TimeoutException)
        {
            return CreateError(
                IpcErrorCodes.Timeout,
                "The requested operation timed out.",
                request.RequestId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return CreateError(
                IpcErrorCodes.Timeout,
                "The requested operation timed out.",
                request.RequestId);
        }
        catch (Exception ex)
        {
            return CreateError(
                IpcErrorCodes.InternalError,
                $"Internal error ({ex.GetType().Name}).",
                request.RequestId);
        }
    }

    private bool EvaluateControlEnabledFailClosed()
    {
        try
        {
            return _isControlEnabled();
        }
        catch
        {
            return false;
        }
    }

    private async Task<CpuStatusDto> DispatchCpuStatusAsync(JsonElement? parameters, CancellationToken cancellationToken)
    {
        int topCount = DefaultCpuTopCount;
        if (TryGetProperty(parameters, "topCount", out JsonElement prop) && prop.ValueKind != JsonValueKind.Null)
        {
            if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt32(out topCount))
            {
                throw new ArgumentException($"Parameter 'topCount' must be an integer between {MinCpuTopCount} and {MaxCpuTopCount}.");
            }
        }

        if (topCount < MinCpuTopCount || topCount > MaxCpuTopCount)
        {
            throw new ArgumentException($"Parameter 'topCount' must be between {MinCpuTopCount} and {MaxCpuTopCount}.");
        }

        return await _backend.GetCpuStatusAsync(topCount, cancellationToken).ConfigureAwait(false);
    }

    private async Task<HangHistoryDto> DispatchHangsListAsync(JsonElement? parameters, CancellationToken cancellationToken)
    {
        int limit = DefaultHangLimit;
        if (TryGetProperty(parameters, "limit", out JsonElement prop) && prop.ValueKind != JsonValueKind.Null)
        {
            if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt32(out limit))
            {
                throw new ArgumentException($"Parameter 'limit' must be an integer between {MinHangLimit} and {MaxHangLimit}.");
            }
        }

        if (limit < MinHangLimit || limit > MaxHangLimit)
        {
            throw new ArgumentException($"Parameter 'limit' must be between {MinHangLimit} and {MaxHangLimit}.");
        }

        return await _backend.ListRecentHangsAsync(limit, cancellationToken).ConfigureAwait(false);
    }

    private async Task<RamPurgeResultDto> DispatchRamPurgeAsync(JsonElement? parameters, CancellationToken cancellationToken)
    {
        string mode = "standby";
        if (TryGetProperty(parameters, "mode", out JsonElement prop) && prop.ValueKind != JsonValueKind.Null)
        {
            if (prop.ValueKind != JsonValueKind.String || !NormalizeRamPurgeMode(prop.GetString(), out mode))
            {
                throw new ArgumentException("Parameter 'mode' must be 'standby' or 'full'.");
            }
        }

        return await _backend.PurgeRamAsync(mode, cancellationToken).ConfigureAwait(false);
    }

    private async Task<BoostSetResultDto> DispatchBoostSetAsync(JsonElement? parameters, CancellationToken cancellationToken)
    {
        if (!TryGetProperty(parameters, "profile", out JsonElement prop) || prop.ValueKind != JsonValueKind.String)
        {
            throw new ArgumentException(
                "Parameter 'profile' is required and must be one of: None, GameMode, WorkMode, StudyMode, CallMode, IdleMode.");
        }

        if (!NormalizeBoostProfile(prop.GetString(), out string canonical))
        {
            throw new ArgumentException(
                "Parameter 'profile' must be one of: None, GameMode, WorkMode, StudyMode, CallMode, IdleMode.");
        }

        return await _backend.SetBoostProfileAsync(canonical, cancellationToken).ConfigureAwait(false);
    }

    private async Task<CpuTameResultDto> DispatchCpuTameAsync(JsonElement? parameters, CancellationToken cancellationToken)
    {
        double threshold = DefaultCpuThreshold;
        if (TryGetProperty(parameters, "minCpuThreshold", out JsonElement prop) && prop.ValueKind != JsonValueKind.Null)
        {
            if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetDouble(out threshold) || !double.IsFinite(threshold))
            {
                throw new ArgumentException(
                    $"Parameter 'minCpuThreshold' must be a finite number between {MinCpuThreshold:0.0} and {MaxCpuThreshold:0.0}.");
            }
        }

        if (!double.IsFinite(threshold) || threshold < MinCpuThreshold || threshold > MaxCpuThreshold)
        {
            throw new ArgumentException(
                $"Parameter 'minCpuThreshold' must be between {MinCpuThreshold:0.0} and {MaxCpuThreshold:0.0}.");
        }

        return await _backend.TameCpuHogsAsync(threshold, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PowerSetResultDto> DispatchPowerSetAsync(JsonElement? parameters, CancellationToken cancellationToken)
    {
        bool found = TryGetProperty(parameters, "plan", out JsonElement prop)
            || TryGetProperty(parameters, "planSelector", out prop);

        if (!found || prop.ValueKind != JsonValueKind.String)
        {
            throw new ArgumentException("Parameter 'plan' is required and must be a non-empty string.");
        }

        string? rawPlan = prop.GetString();
        if (string.IsNullOrWhiteSpace(rawPlan))
        {
            throw new ArgumentException("Parameter 'plan' must be a non-empty string.");
        }

        return await _backend.SetPowerPlanAsync(rawPlan.Trim(), cancellationToken).ConfigureAwait(false);
    }

    private static bool TryGetProperty(JsonElement? parameters, string propertyName, out JsonElement value)
    {
        if (parameters is JsonElement element && element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in element.EnumerateObject())
            {
                if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static string SanitizeArgumentMessage(string? message)
    {
        const string fallback = "Invalid argument supplied.";
        if (string.IsNullOrWhiteSpace(message))
        {
            return fallback;
        }

        // Strip trailing standard ArgumentException "(Parameter '...')" line if present.
        string firstLine = message.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(firstLine))
        {
            return fallback;
        }

        // Never leak local file paths or stack frame fragments.
        if (PathOrStackPattern().IsMatch(firstLine))
        {
            return fallback;
        }

        return firstLine.Length <= 240 ? firstLine : firstLine[..240];
    }

    private static IpcResponse CreateError(string code, string message, string? requestId) =>
        new(
            IpcProtocol.ProtocolVersion,
            Ok: false,
            Result: null,
            Error: new IpcError(code, message),
            RequestId: requestId);

    [GeneratedRegex(@"(?:[A-Za-z]:\\|\\\\|/(?:Users|home|var|etc|tmp|opt)/|\bat\s+[A-Za-z_][\w.]*\()", RegexOptions.CultureInvariant)]
    private static partial Regex PathOrStackPattern();
}

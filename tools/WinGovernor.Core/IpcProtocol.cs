using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinGovernor.Core;

/// <summary>
/// Shared constants and helpers for the WinGovernor local named-pipe IPC protocol.
/// </summary>
public static class IpcProtocol
{
    public const int ProtocolVersion = 1;
    public const int MaxMessageBytes = 1024 * 1024;
    public const int DefaultConnectTimeoutMs = 2000;
    public const int DefaultRequestTimeoutMs = 15000;

    /// <summary>
    /// Returns the per-user default named-pipe identifier for WinGovernor IPC.
    /// </summary>
    public static string GetDefaultPipeName(string? userSid = null)
    {
        string? rawIdentity = userSid;
        if (string.IsNullOrWhiteSpace(rawIdentity))
        {
            if (OperatingSystem.IsWindows())
            {
                rawIdentity = WindowsIdentity.GetCurrent().User?.Value;
            }

            if (string.IsNullOrWhiteSpace(rawIdentity))
            {
                rawIdentity = Environment.UserName;
            }
        }

        string sanitized = SanitizeIdentitySegment(rawIdentity);
        return $"WinGovernor.Ipc.v1.{sanitized}";
    }

    private static string SanitizeIdentitySegment(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "default";
        }

        var builder = new StringBuilder(raw.Length);
        foreach (char c in raw.Trim())
        {
            if (char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_')
            {
                builder.Append(c);
            }
            else
            {
                builder.Append('_');
            }
        }

        return builder.Length > 0 ? builder.ToString() : "default";
    }
}

/// <summary>
/// Canonical IPC method names supported by WinGovernor.
/// </summary>
public static class IpcMethods
{
    // Read-only methods
    public const string SystemStatus = "system.status";
    public const string MemoryStatus = "memory.status";
    public const string CpuStatus = "cpu.status";
    public const string HangsList = "hangs.list";
    public const string BoostStatus = "boost.status";
    public const string PowerList = "power.list";
    public const string TweaksList = "tweaks.list";

    // Mutating methods (require opt-in local IPC control)
    public const string RamPurge = "ram.purge";
    public const string BoostSet = "boost.set";
    public const string CpuTame = "cpu.tame";
    public const string PowerSet = "power.set";

    public static bool IsKnownMethod(string? method) => method switch
    {
        SystemStatus or
        MemoryStatus or
        CpuStatus or
        HangsList or
        BoostStatus or
        PowerList or
        TweaksList or
        RamPurge or
        BoostSet or
        CpuTame or
        PowerSet => true,
        _ => false
    };

    public static bool IsMutatingMethod(string? method) => method switch
    {
        RamPurge or
        BoostSet or
        CpuTame or
        PowerSet => true,
        _ => false
    };
}

/// <summary>
/// Machine-readable IPC error codes returned in <see cref="IpcError.Code"/>.
/// </summary>
public static class IpcErrorCodes
{
    public const string InvalidRequest = "InvalidRequest";
    public const string UnknownMethod = "UnknownMethod";
    public const string UnsupportedProtocolVersion = "UnsupportedProtocolVersion";
    public const string ControlDisabled = "ControlDisabled";
    public const string ElevationRequired = "ElevationRequired";
    public const string InvalidArgument = "InvalidArgument";
    public const string NotRunning = "NotRunning";
    public const string Timeout = "Timeout";
    public const string InternalError = "InternalError";
}

/// <summary>
/// Shared JSON serialization settings for WinGovernor IPC frames and CLI/MCP payloads.
/// </summary>
public static class IpcJson
{
    public static readonly JsonSerializerOptions Options = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}

public sealed record IpcRequest(
    int ProtocolVersion,
    string Method,
    JsonElement? Params = null,
    string? RequestId = null);

public sealed record IpcResponse(
    int ProtocolVersion,
    bool Ok,
    JsonElement? Result = null,
    IpcError? Error = null,
    string? RequestId = null);

public sealed record IpcError(string Code, string Message);

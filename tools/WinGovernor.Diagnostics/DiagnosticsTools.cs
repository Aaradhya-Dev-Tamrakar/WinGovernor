using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using ModelContextProtocol.Server;

namespace WinGovernor.Diagnostics;

[McpServerToolType]
internal sealed class DiagnosticsTools
{
    [McpServerTool(Name = "get_memory_status", ReadOnly = true, UseStructuredContent = true)]
    [Description("Read current physical memory and standby cache usage on this Windows machine.")]
    public static MemoryStatus GetMemoryStatus() => DiagnosticsReader.GetMemoryStatus();

    [McpServerTool(Name = "list_recent_hangs", ReadOnly = true, UseStructuredContent = true)]
    [Description("Read recently logged WinGovernor application hangs for the current Windows user.")]
    public static HangHistory ListRecentHangs(
        [Description("Maximum number of hang episodes to return."), Range(1, DiagnosticsReader.MaxHangLimit)]
        int limit = DiagnosticsReader.DefaultHangLimit,
        CancellationToken cancellationToken = default)
    {
        if (!DiagnosticsReader.IsValidHangLimit(limit))
            throw new ModelContextProtocol.McpException($"Limit must be between 1 and {DiagnosticsReader.MaxHangLimit}.");

        return DiagnosticsReader.ListRecentHangs(limit, cancellationToken);
    }

    [McpServerTool(Name = "get_startup_orchestration_status", ReadOnly = true, UseStructuredContent = true)]
    [Description("Read the current startup orchestration snapshot status without modifying it.")]
    public static StartupOrchestrationStatus GetStartupOrchestrationStatus() =>
        DiagnosticsReader.GetStartupOrchestrationStatus();

    [McpServerTool(Name = "list_quarantine_journals", ReadOnly = true, UseStructuredContent = true)]
    [Description("Read recent storage quarantine journal summaries without modifying them.")]
    public static QuarantineJournalList ListQuarantineJournals(
        [Description("Maximum number of quarantine journals to return."), Range(1, DiagnosticsReader.MaxJournalLimit)]
        int limit = DiagnosticsReader.DefaultJournalLimit,
        CancellationToken cancellationToken = default)
    {
        if (!DiagnosticsReader.IsValidJournalLimit(limit))
            throw new ModelContextProtocol.McpException($"Limit must be between 1 and {DiagnosticsReader.MaxJournalLimit}.");

        return DiagnosticsReader.ListQuarantineJournals(limit, cancellationToken: cancellationToken);
    }
}

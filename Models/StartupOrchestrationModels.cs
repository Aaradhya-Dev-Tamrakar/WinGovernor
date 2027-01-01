using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace WinGovernor.Models
{
    public enum StartupEntrySource
    {
        WindowsService,
        RegistryRunCurrentUser,
        RegistryRunLocalMachine,
        StartupFolderCurrentUser,
        StartupFolderCommon,
        ScheduledTask,
        PackagedStartupTask,
    }

    public enum StartupEligibility
    {
        Eligible,
        Protected,
    }

    public enum StartupProtectionReason
    {
        None,
        WindowsComponent,
        Driver,
        SecuritySoftware,
        TriggerStartedService,
        SelfManaged,
    }

    public enum StartupDecision
    {
        Undecided,
        StartAutomatically,
        OnDemand,
        LeaveUnderWindowsControl,
    }

    public enum ServiceStartupType
    {
        Unknown,
        Automatic,
        AutomaticDelayed,
        Manual,
        Disabled,
        Boot,
        System,
    }

    public enum StartupApplyStatus
    {
        Pending,
        InProgress,
        Applied,
        PartiallyApplied,
    }

    public enum StartupConflictKind
    {
        NewEntry,
        ModifiedCommand,
        ModifiedStartState,
        RemovedEntry,
    }

    public enum DependencyStepOutcome
    {
        Started,
        ReusedRunning,
        Missing,
        TimedOut,
        Failed,
        Skipped,
    }

    public enum OnDemandLaunchFailureKind
    {
        None,
        PausedDueToConflict,
        CyclicDependency,
        InvalidDependencyGraph,
        MissingDependency,
        DependencyTimeout,
        DependencyStartFailed,
        AppLaunchFailed,
    }

    /// <summary>
    /// Raw read-only item produced by an individual startup source provider before policy classification.
    /// </summary>
    public sealed record RawStartupEntry
    {
        public required string EntryId { get; init; }
        public required string DisplayName { get; init; }
        public required StartupEntrySource Source { get; init; }
        public required string Location { get; init; }
        public string Command { get; init; } = string.Empty;
        public string? Publisher { get; init; }
        public string? ServiceName { get; init; }
        public ServiceStartupType ServiceStartType { get; init; } = ServiceStartupType.Unknown;
        public bool IsDelayedAutoStart { get; init; }
        public bool IsTriggerStarted { get; init; }
        public bool IsDriver { get; init; }
        public bool IsSecuritySoftware { get; init; }
        public bool IsEnabled { get; init; } = true;
        public string? RegistryValueKind { get; init; }
    }

    /// <summary>
    /// Classified read-only inventory entry with explicit eligibility and protection metadata.
    /// </summary>
    public sealed record StartupEntry
    {
        public required string EntryId { get; init; }
        public required string DisplayName { get; init; }
        public required StartupEntrySource Source { get; init; }
        public required string Location { get; init; }
        public string Command { get; init; } = string.Empty;
        public string? Publisher { get; init; }
        public string? ServiceName { get; init; }
        public ServiceStartupType ServiceStartType { get; init; } = ServiceStartupType.Unknown;
        public bool IsDelayedAutoStart { get; init; }
        public bool IsTriggerStarted { get; init; }
        public bool IsDriver { get; init; }
        public bool IsEnabled { get; init; } = true;
        public string? RegistryValueKind { get; init; }
        public required StartupEligibility Eligibility { get; init; }
        public StartupProtectionReason ProtectionReason { get; init; } = StartupProtectionReason.None;
        public StartupDecision? ForcedDecision { get; init; }

        [JsonIgnore]
        public bool IsEligible => Eligibility == StartupEligibility.Eligible;
    }

    public sealed record StartupInventorySnapshot(
        DateTimeOffset CapturedAtUtc,
        IReadOnlyList<StartupEntry> Entries);

    /// <summary>
    /// User-reviewed profile decisions keyed by <see cref="StartupEntry.EntryId"/>.
    /// </summary>
    public sealed record StartupProfilePlan(
        string ProfileId,
        string Name,
        IReadOnlyDictionary<string, StartupDecision> Decisions);

    public sealed record StartupReviewValidationResult(
        bool IsValid,
        IReadOnlyList<string> UndecidedEntryIds,
        IReadOnlyList<string> ProtectedOverrideEntryIds,
        IReadOnlyList<string> Errors);

    /// <summary>
    /// Original pre-WinGovernor state of a startup entry captured prior to any mutation.
    /// </summary>
    public sealed record StartupOriginalState
    {
        public required string EntryId { get; init; }
        public required StartupEntrySource Source { get; init; }
        public required string Location { get; init; }
        public string? ServiceName { get; init; }
        public bool OriginalEnabled { get; init; }
        public string OriginalCommand { get; init; } = string.Empty;
        public ServiceStartupType OriginalServiceStartType { get; init; } = ServiceStartupType.Unknown;
        public bool OriginalDelayedAutoStart { get; init; }
        public string? OriginalRegistryValueKind { get; init; }
        public DateTimeOffset CapturedAtUtc { get; init; }
    }

    /// <summary>
    /// Expected post-apply state for a managed or reviewed entry used for drift/conflict detection.
    /// </summary>
    public sealed record StartupAppliedEntryState
    {
        public required string EntryId { get; init; }
        public required StartupEntrySource Source { get; init; }
        public required string Location { get; init; }
        public string? ServiceName { get; init; }
        public required StartupDecision Decision { get; init; }
        public bool ExpectedEnabled { get; init; }
        public string ExpectedCommand { get; init; } = string.Empty;
        public ServiceStartupType ExpectedServiceStartType { get; init; } = ServiceStartupType.Unknown;
        public bool ExpectedDelayedAutoStart { get; init; }
    }

    public sealed record StartupOrchestrationSnapshot
    {
        public required string SnapshotId { get; init; }
        public required string ProfileId { get; init; }
        public DateTimeOffset CreatedAtUtc { get; init; }
        public DateTimeOffset UpdatedAtUtc { get; init; }
        public StartupApplyStatus ApplyStatus { get; init; } = StartupApplyStatus.Pending;
        public IReadOnlyList<StartupOriginalState> Originals { get; init; } = [];
        public IReadOnlyList<StartupAppliedEntryState> AppliedEntries { get; init; } = [];
        public IReadOnlyList<string> PausedEntryIds { get; init; } = [];
    }

    public sealed record StartupConflict(
        string EntryId,
        StartupConflictKind Kind,
        string Description,
        string? PreviousState,
        string? CurrentState);

    public sealed record StartupConflictReport(
        DateTimeOffset DetectedAtUtc,
        IReadOnlyList<StartupConflict> Conflicts,
        IReadOnlyList<string> PausedEntryIds)
    {
        [JsonIgnore]
        public bool HasConflicts => Conflicts.Count > 0;
    }

    public sealed record StartupProfileApplyResult(
        bool Succeeded,
        StartupOrchestrationSnapshot? Snapshot,
        StartupReviewValidationResult Validation,
        IReadOnlyList<string> AppliedEntryIds,
        string? FailedEntryId,
        string? ErrorMessage);

    public sealed record StartupRecoveryEntryResult(
        string EntryId,
        bool Restored,
        string? ErrorMessage);

    public sealed record StartupRecoveryResult(
        bool Succeeded,
        bool BootServiceWasRunning,
        IReadOnlyList<string> RestoredEntryIds,
        IReadOnlyList<StartupRecoveryEntryResult> FailedEntries,
        int RetainedRecordCount);

    public sealed record ServiceDependencySpec(
        string ServiceName,
        IReadOnlyList<string>? DependsOn = null,
        TimeSpan? Timeout = null);

    public sealed record OnDemandLaunchProfile(
        string ProfileId,
        string AppName,
        string ExecutablePath,
        string Arguments = "",
        string? WorkingDirectory = null,
        IReadOnlyList<ServiceDependencySpec>? Dependencies = null,
        IReadOnlyList<string>? ManagedEntryIds = null);

    public sealed record DependencyStepResult(
        string ServiceName,
        DependencyStepOutcome Outcome,
        TimeSpan Elapsed,
        string? ErrorMessage = null);

    public sealed record OnDemandLaunchResult(
        bool Succeeded,
        string ProfileId,
        OnDemandLaunchFailureKind FailureKind,
        string? FailingStep,
        string? ErrorMessage,
        bool AppLaunched,
        int? ProcessId,
        bool Coalesced,
        IReadOnlyList<DependencyStepResult> Steps,
        IReadOnlyList<StartupConflict> BlockingConflicts);
}

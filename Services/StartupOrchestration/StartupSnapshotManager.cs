using System;
using System.Collections.Generic;
using System.Linq;
using WinGovernor.Models;

namespace WinGovernor.Services.StartupOrchestration
{
    /// <summary>
    /// Manages pre-apply original snapshots, drift/conflict detection, managed launch pausing,
    /// and independent original-startup recovery that works even when the boot service is stopped.
    /// </summary>
    public sealed class StartupSnapshotManager
    {
        private readonly IStartupSnapshotStore _store;
        private readonly IStartupStateMutator _mutator;
        private readonly StartupReviewGate _reviewGate;
        private readonly IBootServiceProbe? _bootServiceProbe;
        private readonly Func<DateTimeOffset> _clock;
        private readonly object _sync = new();

        public StartupSnapshotManager(
            IStartupSnapshotStore store,
            IStartupStateMutator mutator,
            StartupReviewGate? reviewGate = null,
            IBootServiceProbe? bootServiceProbe = null,
            Func<DateTimeOffset>? clock = null)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _mutator = mutator ?? throw new ArgumentNullException(nameof(mutator));
            _reviewGate = reviewGate ?? new StartupReviewGate();
            _bootServiceProbe = bootServiceProbe;
            _clock = clock ?? (() => DateTimeOffset.UtcNow);
        }

        public StartupOrchestrationSnapshot? GetCurrentSnapshot()
        {
            lock (_sync)
            {
                return _store.Load();
            }
        }

        public IReadOnlyList<string> GetPausedManagedEntryIds()
        {
            lock (_sync)
            {
                return _store.Load()?.PausedEntryIds ?? [];
            }
        }

        /// <summary>
        /// Validates the mandatory review gate, persists original startup states before the first write,
        /// and applies each reviewed decision. If an apply is interrupted mid-way, captured originals
        /// remain persisted so <see cref="RestoreOriginalStartup"/> can roll back safely.
        /// </summary>
        public StartupProfileApplyResult ApplyProfile(
            StartupInventorySnapshot inventory,
            StartupProfilePlan plan)
        {
            ArgumentNullException.ThrowIfNull(inventory);
            ArgumentNullException.ThrowIfNull(plan);

            var validation = _reviewGate.Validate(inventory, plan);
            if (!validation.IsValid)
            {
                return new StartupProfileApplyResult(
                    Succeeded: false,
                    Snapshot: null,
                    Validation: validation,
                    AppliedEntryIds: [],
                    FailedEntryId: null,
                    ErrorMessage: string.Join(" ", validation.Errors));
            }

            lock (_sync)
            {
                var now = _clock();
                var existing = _store.Load();
                var originalsById = new Dictionary<string, StartupOriginalState>(StringComparer.OrdinalIgnoreCase);

                if (existing != null)
                {
                    foreach (var orig in existing.Originals)
                        originalsById[orig.EntryId] = orig;
                }

                var decisions = new Dictionary<string, StartupDecision>(StringComparer.OrdinalIgnoreCase);
                foreach (var kvp in plan.Decisions)
                    decisions[kvp.Key] = kvp.Value;

                // Capture true original state (original-wins) before any write occurs.
                foreach (var entry in inventory.Entries)
                {
                    if (!entry.IsEligible) continue;
                    var decision = decisions[entry.EntryId];
                    if (decision == StartupDecision.LeaveUnderWindowsControl) continue;

                    if (!originalsById.ContainsKey(entry.EntryId))
                        originalsById[entry.EntryId] = CaptureOriginal(entry, now);
                }

                string snapshotId = existing?.SnapshotId ?? Guid.NewGuid().ToString("N");
                var createdAt = existing?.CreatedAtUtc ?? now;

                var inProgressSnapshot = new StartupOrchestrationSnapshot
                {
                    SnapshotId = snapshotId,
                    ProfileId = plan.ProfileId,
                    CreatedAtUtc = createdAt,
                    UpdatedAtUtc = now,
                    ApplyStatus = StartupApplyStatus.InProgress,
                    Originals = originalsById.Values.OrderBy(o => o.EntryId, StringComparer.OrdinalIgnoreCase).ToList(),
                    AppliedEntries = existing?.AppliedEntries ?? [],
                    PausedEntryIds = existing?.PausedEntryIds ?? [],
                };

                // Persist before first mutation so an interrupted apply or crash is recoverable.
                _store.Save(inProgressSnapshot);

                var appliedIds = new List<string>();
                var appliedStates = new List<StartupAppliedEntryState>();

                foreach (var entry in inventory.Entries)
                {
                    var decision = entry.IsEligible
                        ? decisions[entry.EntryId]
                        : StartupDecision.LeaveUnderWindowsControl;

                    if (entry.IsEligible && decision != StartupDecision.LeaveUnderWindowsControl)
                    {
                        try
                        {
                            _mutator.ApplyDecision(entry, decision);
                            appliedIds.Add(entry.EntryId);
                        }
                        catch (Exception ex)
                        {
                            var partialSnapshot = inProgressSnapshot with
                            {
                                UpdatedAtUtc = _clock(),
                                ApplyStatus = StartupApplyStatus.PartiallyApplied,
                                AppliedEntries = appliedStates,
                            };
                            _store.Save(partialSnapshot);

                            return new StartupProfileApplyResult(
                                Succeeded: false,
                                Snapshot: partialSnapshot,
                                Validation: validation,
                                AppliedEntryIds: appliedIds,
                                FailedEntryId: entry.EntryId,
                                ErrorMessage: $"Failed applying decision '{decision}' to '{entry.EntryId}': {ex.Message}");
                        }
                    }

                    appliedStates.Add(BuildExpectedState(entry, decision));
                }

                var completedSnapshot = inProgressSnapshot with
                {
                    UpdatedAtUtc = _clock(),
                    ApplyStatus = StartupApplyStatus.Applied,
                    AppliedEntries = appliedStates,
                    PausedEntryIds = [],
                };
                _store.Save(completedSnapshot);

                return new StartupProfileApplyResult(
                    Succeeded: true,
                    Snapshot: completedSnapshot,
                    Validation: validation,
                    AppliedEntryIds: appliedIds,
                    FailedEntryId: null,
                    ErrorMessage: null);
            }
        }

        /// <summary>
        /// Compares a fresh read-only inventory against the last applied snapshot to detect
        /// new, modified, or removed entries, and pauses affected managed launches until resolved.
        /// Expected absent OnDemand Run entries (and Manual services when the inventory is not
        /// snapshot-aware) are not falsely flagged as RemovedEntry.
        /// </summary>
        public StartupConflictReport DetectConflicts(StartupInventorySnapshot currentInventory) =>
            DetectConflicts(currentInventory, servicesIncludeTrackedManual: false);

        /// <summary>
        /// Compares a fresh read-only inventory against the last applied snapshot to detect
        /// new, modified, or removed entries, and pauses affected managed launches until resolved.
        /// </summary>
        public StartupConflictReport DetectConflicts(
            StartupInventorySnapshot currentInventory,
            bool servicesIncludeTrackedManual)
        {
            ArgumentNullException.ThrowIfNull(currentInventory);

            lock (_sync)
            {
                var now = _clock();
                var snapshot = _store.Load();
                if (snapshot == null || snapshot.AppliedEntries.Count == 0)
                    return new StartupConflictReport(now, [], []);

                var appliedById = snapshot.AppliedEntries.ToDictionary(e => e.EntryId, StringComparer.OrdinalIgnoreCase);
                var currentById = currentInventory.Entries.ToDictionary(e => e.EntryId, StringComparer.OrdinalIgnoreCase);

                var conflicts = new List<StartupConflict>();
                var pausedIds = new HashSet<string>(snapshot.PausedEntryIds, StringComparer.OrdinalIgnoreCase);
                bool hasNewEntry = false;

                foreach (var current in currentInventory.Entries)
                {
                    if (!appliedById.TryGetValue(current.EntryId, out var applied))
                    {
                        hasNewEntry = true;
                        conflicts.Add(new StartupConflict(
                            current.EntryId,
                            StartupConflictKind.NewEntry,
                            $"New startup entry '{current.DisplayName}' detected at '{current.Location}'.",
                            PreviousState: null,
                            CurrentState: DescribeEntry(current)));
                        continue;
                    }

                    if (!string.Equals(applied.ExpectedCommand, current.Command, StringComparison.OrdinalIgnoreCase))
                    {
                        conflicts.Add(new StartupConflict(
                            current.EntryId,
                            StartupConflictKind.ModifiedCommand,
                            $"Startup command for '{current.DisplayName}' changed externally.",
                            PreviousState: applied.ExpectedCommand,
                            CurrentState: current.Command));

                        if (applied.Decision == StartupDecision.OnDemand)
                            pausedIds.Add(applied.EntryId);
                    }

                    if (HasStartStateDrift(applied, current))
                    {
                        conflicts.Add(new StartupConflict(
                            current.EntryId,
                            StartupConflictKind.ModifiedStartState,
                            $"Startup state for '{current.DisplayName}' drifted from applied profile.",
                            PreviousState: DescribeExpectedState(applied),
                            CurrentState: DescribeEntry(current)));

                        if (applied.Decision == StartupDecision.OnDemand)
                            pausedIds.Add(applied.EntryId);
                    }
                }

                foreach (var applied in snapshot.AppliedEntries)
                {
                    if (!currentById.ContainsKey(applied.EntryId) &&
                        applied.Decision == StartupDecision.OnDemand &&
                        !IsExpectedAbsenceOnApply(applied, servicesIncludeTrackedManual))
                    {
                        conflicts.Add(new StartupConflict(
                            applied.EntryId,
                            StartupConflictKind.RemovedEntry,
                            $"Managed startup entry '{applied.EntryId}' was removed externally.",
                            PreviousState: DescribeExpectedState(applied),
                            CurrentState: null));
                        pausedIds.Add(applied.EntryId);
                    }
                }

                if (hasNewEntry)
                {
                    foreach (var managed in snapshot.AppliedEntries.Where(e => e.Decision == StartupDecision.OnDemand))
                        pausedIds.Add(managed.EntryId);
                }

                var pausedList = pausedIds.OrderBy(id => id, StringComparer.OrdinalIgnoreCase).ToList();
                if (conflicts.Count > 0 || !pausedList.SequenceEqual(snapshot.PausedEntryIds, StringComparer.OrdinalIgnoreCase))
                {
                    _store.Save(snapshot with
                    {
                        UpdatedAtUtc = now,
                        PausedEntryIds = pausedList,
                    });
                }

                return new StartupConflictReport(now, conflicts, pausedList);
            }
        }

        private static bool IsExpectedAbsenceOnApply(StartupAppliedEntryState applied, bool servicesIncludeTrackedManual)
        {
            if (applied.Decision != StartupDecision.OnDemand)
                return false;

            if (applied.Source is StartupEntrySource.RegistryRunCurrentUser or StartupEntrySource.RegistryRunLocalMachine)
                return !applied.ExpectedEnabled;

            if (!servicesIncludeTrackedManual &&
                applied.Source == StartupEntrySource.WindowsService &&
                applied.ExpectedServiceStartType == ServiceStartupType.Manual)
            {
                return true;
            }

            return false;
        }

        /// <summary>
        /// Clears paused conflict state for the specified managed entries (or all paused entries if null)
        /// after the user has reviewed or resolved the drift.
        /// </summary>
        public void ResolveConflicts(IEnumerable<string>? resolvedEntryIds = null)
        {
            lock (_sync)
            {
                var snapshot = _store.Load();
                if (snapshot == null || snapshot.PausedEntryIds.Count == 0)
                    return;

                List<string> remaining;
                if (resolvedEntryIds == null)
                {
                    remaining = [];
                }
                else
                {
                    var toClear = new HashSet<string>(resolvedEntryIds, StringComparer.OrdinalIgnoreCase);
                    remaining = snapshot.PausedEntryIds.Where(id => !toClear.Contains(id)).ToList();
                }

                _store.Save(snapshot with
                {
                    UpdatedAtUtc = _clock(),
                    PausedEntryIds = remaining,
                });
            }
        }

        /// <summary>
        /// Independently restores all recorded original startup states (including delayed auto-start),
        /// functioning even when the WinGovernor boot service is stopped.
        /// On partial failure, retains only the failed recovery records so a subsequent call can retry.
        /// </summary>
        public StartupRecoveryResult RestoreOriginalStartup()
        {
            lock (_sync)
            {
                bool bootServiceRunning = _bootServiceProbe?.IsBootServiceRunning() ?? false;
                var snapshot = _store.Load();
                if (snapshot == null || snapshot.Originals.Count == 0)
                {
                    return new StartupRecoveryResult(
                        Succeeded: true,
                        BootServiceWasRunning: bootServiceRunning,
                        RestoredEntryIds: [],
                        FailedEntries: [],
                        RetainedRecordCount: 0);
                }

                var restoredIds = new List<string>();
                var failedEntries = new List<StartupRecoveryEntryResult>();
                var remainingOriginals = new List<StartupOriginalState>();

                foreach (var original in snapshot.Originals)
                {
                    try
                    {
                        _mutator.RestoreOriginal(original);
                        restoredIds.Add(original.EntryId);
                    }
                    catch (Exception ex)
                    {
                        failedEntries.Add(new StartupRecoveryEntryResult(original.EntryId, Restored: false, ex.Message));
                        remainingOriginals.Add(original);
                    }
                }

                if (remainingOriginals.Count == 0)
                {
                    _store.Clear();
                }
                else
                {
                    var remainingIds = new HashSet<string>(remainingOriginals.Select(o => o.EntryId), StringComparer.OrdinalIgnoreCase);
                    _store.Save(snapshot with
                    {
                        UpdatedAtUtc = _clock(),
                        Originals = remainingOriginals,
                        AppliedEntries = snapshot.AppliedEntries.Where(a => remainingIds.Contains(a.EntryId)).ToList(),
                        PausedEntryIds = snapshot.PausedEntryIds.Where(id => remainingIds.Contains(id)).ToList(),
                    });
                }

                return new StartupRecoveryResult(
                    Succeeded: failedEntries.Count == 0,
                    BootServiceWasRunning: bootServiceRunning,
                    RestoredEntryIds: restoredIds,
                    FailedEntries: failedEntries,
                    RetainedRecordCount: remainingOriginals.Count);
            }
        }

        private static StartupOriginalState CaptureOriginal(StartupEntry entry, DateTimeOffset capturedAtUtc) => new()
        {
            EntryId = entry.EntryId,
            Source = entry.Source,
            Location = entry.Location,
            ServiceName = entry.ServiceName,
            OriginalEnabled = entry.IsEnabled,
            OriginalCommand = entry.Command,
            OriginalServiceStartType = entry.ServiceStartType,
            OriginalDelayedAutoStart = entry.IsDelayedAutoStart || entry.ServiceStartType == ServiceStartupType.AutomaticDelayed,
            OriginalRegistryValueKind = entry.RegistryValueKind,
            CapturedAtUtc = capturedAtUtc,
        };

        private static StartupAppliedEntryState BuildExpectedState(StartupEntry entry, StartupDecision decision)
        {
            bool expectedEnabled = entry.IsEnabled;
            ServiceStartupType expectedStartType = entry.ServiceStartType;
            bool expectedDelayed = entry.IsDelayedAutoStart || entry.ServiceStartType == ServiceStartupType.AutomaticDelayed;

            if (decision == StartupDecision.OnDemand)
            {
                if (entry.Source == StartupEntrySource.WindowsService)
                {
                    expectedStartType = ServiceStartupType.Manual;
                    expectedDelayed = false;
                    expectedEnabled = true;
                }
                else
                {
                    expectedEnabled = false;
                }
            }
            else if (decision == StartupDecision.StartAutomatically)
            {
                if (entry.Source == StartupEntrySource.WindowsService)
                {
                    if (expectedStartType is not (ServiceStartupType.Automatic or ServiceStartupType.AutomaticDelayed))
                        expectedStartType = ServiceStartupType.Automatic;
                    expectedEnabled = true;
                }
                else
                {
                    expectedEnabled = true;
                }
            }

            return new StartupAppliedEntryState
            {
                EntryId = entry.EntryId,
                Source = entry.Source,
                Location = entry.Location,
                ServiceName = entry.ServiceName,
                Decision = decision,
                ExpectedEnabled = expectedEnabled,
                ExpectedCommand = entry.Command,
                ExpectedServiceStartType = expectedStartType,
                ExpectedDelayedAutoStart = expectedDelayed,
            };
        }

        private static bool HasStartStateDrift(StartupAppliedEntryState applied, StartupEntry current)
        {
            if (applied.Source == StartupEntrySource.WindowsService)
            {
                bool currentDelayed = current.IsDelayedAutoStart || current.ServiceStartType == ServiceStartupType.AutomaticDelayed;
                return applied.ExpectedServiceStartType != current.ServiceStartType ||
                       applied.ExpectedDelayedAutoStart != currentDelayed ||
                       applied.ExpectedEnabled != current.IsEnabled;
            }

            return applied.ExpectedEnabled != current.IsEnabled;
        }

        private static string DescribeEntry(StartupEntry entry) =>
            entry.Source == StartupEntrySource.WindowsService
                ? $"{entry.ServiceStartType} (Delayed={entry.IsDelayedAutoStart}, Enabled={entry.IsEnabled})"
                : $"Enabled={entry.IsEnabled}";

        private static string DescribeExpectedState(StartupAppliedEntryState state) =>
            state.Source == StartupEntrySource.WindowsService
                ? $"{state.ExpectedServiceStartType} (Delayed={state.ExpectedDelayedAutoStart}, Enabled={state.ExpectedEnabled})"
                : $"Enabled={state.ExpectedEnabled}";
    }
}

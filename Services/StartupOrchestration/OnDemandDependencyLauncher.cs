using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WinGovernor.Models;

namespace WinGovernor.Services.StartupOrchestration
{
    /// <summary>
    /// On-demand dependency launcher that resolves prerequisite services in topological order,
    /// reuses already-running services, serializes/deduplicates concurrent launch requests,
    /// enforces conflict pauses, and withholds app launch if any prerequisite is missing or times out.
    /// </summary>
    public sealed class OnDemandDependencyLauncher
    {
        private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

        private readonly IServiceControlAdapter _serviceControl;
        private readonly IProcessLauncher _processLauncher;
        private readonly IStartupSnapshotStore? _snapshotStore;
        private readonly TimeSpan _defaultDependencyTimeout;

        private readonly ConcurrentDictionary<string, Lazy<Task<OnDemandLaunchResult>>> _inFlightByProfile =
            new(StringComparer.OrdinalIgnoreCase);

        private readonly ConcurrentDictionary<string, SemaphoreSlim> _serviceLocks =
            new(StringComparer.OrdinalIgnoreCase);

        public OnDemandDependencyLauncher(
            IServiceControlAdapter serviceControl,
            IProcessLauncher processLauncher,
            IStartupSnapshotStore? snapshotStore = null,
            TimeSpan? defaultDependencyTimeout = null)
        {
            _serviceControl = serviceControl ?? throw new ArgumentNullException(nameof(serviceControl));
            _processLauncher = processLauncher ?? throw new ArgumentNullException(nameof(processLauncher));
            _snapshotStore = snapshotStore;
            _defaultDependencyTimeout = defaultDependencyTimeout ?? DefaultTimeout;

            if (_defaultDependencyTimeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(defaultDependencyTimeout), "Default dependency timeout must be positive.");
        }

        public async Task<OnDemandLaunchResult> LaunchAsync(
            OnDemandLaunchProfile profile,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(profile);
            if (string.IsNullOrWhiteSpace(profile.ProfileId))
                throw new ArgumentException("ProfileId is required.", nameof(profile));

            // Check conflict pause before scheduling or coalescing.
            var blockingConflicts = CheckPausedConflicts(profile);
            if (blockingConflicts.Count > 0)
            {
                return new OnDemandLaunchResult(
                    Succeeded: false,
                    ProfileId: profile.ProfileId,
                    FailureKind: OnDemandLaunchFailureKind.PausedDueToConflict,
                    FailingStep: blockingConflicts[0].EntryId,
                    ErrorMessage: $"Managed launch '{profile.ProfileId}' is paused due to unresolved startup conflicts.",
                    AppLaunched: false,
                    ProcessId: null,
                    Coalesced: false,
                    Steps: [],
                    BlockingConflicts: blockingConflicts);
            }

            // Single-flight dedupe/serialization per ProfileId.
            Lazy<Task<OnDemandLaunchResult>>? created = null;
            created = new Lazy<Task<OnDemandLaunchResult>>(() => ExecuteSingleFlightAsync(profile, created!, cancellationToken));

            var active = _inFlightByProfile.GetOrAdd(profile.ProfileId, created);
            bool isCoalesced = !ReferenceEquals(active, created);

            var result = await active.Value.ConfigureAwait(false);
            return isCoalesced ? result with { Coalesced = true } : result;
        }

        /// <summary>
        /// Deterministically resolves service dependencies in topological order using Kahn's algorithm.
        /// </summary>
        public static bool TryResolveTopologicalOrder(
            IReadOnlyList<ServiceDependencySpec>? dependencies,
            out List<ServiceDependencySpec> ordered,
            out OnDemandLaunchFailureKind failureKind,
            out string? failingStep,
            out string? errorMessage)
        {
            ordered = [];
            failureKind = OnDemandLaunchFailureKind.None;
            failingStep = null;
            errorMessage = null;

            if (dependencies == null || dependencies.Count == 0)
                return true;

            var byName = new Dictionary<string, ServiceDependencySpec>(StringComparer.OrdinalIgnoreCase);
            var indexByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < dependencies.Count; i++)
            {
                var spec = dependencies[i];
                if (string.IsNullOrWhiteSpace(spec.ServiceName))
                {
                    failureKind = OnDemandLaunchFailureKind.InvalidDependencyGraph;
                    failingStep = $"index:{i}";
                    errorMessage = "Dependency specification contains an empty service name.";
                    return false;
                }

                if (!byName.TryAdd(spec.ServiceName, spec))
                {
                    failureKind = OnDemandLaunchFailureKind.InvalidDependencyGraph;
                    failingStep = spec.ServiceName;
                    errorMessage = $"Duplicate dependency specification for service '{spec.ServiceName}'.";
                    return false;
                }

                indexByName[spec.ServiceName] = i;
            }

            var inDegree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var dependents = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            foreach (var name in byName.Keys)
            {
                inDegree[name] = 0;
                dependents[name] = [];
            }

            foreach (var spec in dependencies)
            {
                if (spec.DependsOn == null) continue;
                var uniquePrereqs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var prereq in spec.DependsOn)
                {
                    if (!byName.ContainsKey(prereq))
                    {
                        failureKind = OnDemandLaunchFailureKind.InvalidDependencyGraph;
                        failingStep = prereq;
                        errorMessage = $"Service '{spec.ServiceName}' depends on undeclared prerequisite '{prereq}'.";
                        return false;
                    }

                    if (uniquePrereqs.Add(prereq))
                    {
                        dependents[prereq].Add(spec.ServiceName);
                        inDegree[spec.ServiceName]++;
                    }
                }
            }

            // Deterministic priority queue ordered by declaration index.
            var ready = new PriorityQueue<string, int>();
            foreach (var kvp in inDegree)
            {
                if (kvp.Value == 0)
                    ready.Enqueue(kvp.Key, indexByName[kvp.Key]);
            }

            while (ready.Count > 0)
            {
                var current = ready.Dequeue();
                ordered.Add(byName[current]);

                foreach (var next in dependents[current])
                {
                    inDegree[next]--;
                    if (inDegree[next] == 0)
                        ready.Enqueue(next, indexByName[next]);
                }
            }

            if (ordered.Count != dependencies.Count)
            {
                var cyclic = dependencies.First(d => inDegree[d.ServiceName] > 0).ServiceName;
                failureKind = OnDemandLaunchFailureKind.CyclicDependency;
                failingStep = cyclic;
                errorMessage = $"Cyclic dependency detected involving service '{cyclic}'.";
                ordered.Clear();
                return false;
            }

            return true;
        }

        private async Task<OnDemandLaunchResult> ExecuteSingleFlightAsync(
            OnDemandLaunchProfile profile,
            Lazy<Task<OnDemandLaunchResult>> entry,
            CancellationToken cancellationToken)
        {
            try
            {
                return await ExecuteLaunchCoreAsync(profile, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _inFlightByProfile.TryRemove(new KeyValuePair<string, Lazy<Task<OnDemandLaunchResult>>>(profile.ProfileId, entry));
            }
        }

        private async Task<OnDemandLaunchResult> ExecuteLaunchCoreAsync(
            OnDemandLaunchProfile profile,
            CancellationToken cancellationToken)
        {
            if (!TryResolveTopologicalOrder(
                    profile.Dependencies,
                    out var orderedDeps,
                    out var graphFailure,
                    out var graphFailingStep,
                    out var graphError))
            {
                return new OnDemandLaunchResult(
                    Succeeded: false,
                    ProfileId: profile.ProfileId,
                    FailureKind: graphFailure,
                    FailingStep: graphFailingStep,
                    ErrorMessage: graphError,
                    AppLaunched: false,
                    ProcessId: null,
                    Coalesced: false,
                    Steps: [],
                    BlockingConflicts: []);
            }

            var steps = new List<DependencyStepResult>(orderedDeps.Count);

            foreach (var dep in orderedDeps)
            {
                var stepLock = _serviceLocks.GetOrAdd(dep.ServiceName, static _ => new SemaphoreSlim(1, 1));
                await stepLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var sw = Stopwatch.StartNew();
                    var state = await _serviceControl.GetStateAsync(dep.ServiceName, cancellationToken).ConfigureAwait(false);

                    if (state == ServiceRuntimeState.Missing)
                    {
                        sw.Stop();
                        string msg = $"Prerequisite service '{dep.ServiceName}' is missing.";
                        steps.Add(new DependencyStepResult(dep.ServiceName, DependencyStepOutcome.Missing, sw.Elapsed, msg));
                        return WithholdLaunch(profile.ProfileId, OnDemandLaunchFailureKind.MissingDependency, dep.ServiceName, msg, steps);
                    }

                    if (state == ServiceRuntimeState.Running)
                    {
                        sw.Stop();
                        steps.Add(new DependencyStepResult(dep.ServiceName, DependencyStepOutcome.ReusedRunning, sw.Elapsed));
                        continue;
                    }

                    if (state == ServiceRuntimeState.Disabled)
                    {
                        sw.Stop();
                        string msg = $"Prerequisite service '{dep.ServiceName}' is disabled and cannot be started on demand.";
                        steps.Add(new DependencyStepResult(dep.ServiceName, DependencyStepOutcome.Failed, sw.Elapsed, msg));
                        return WithholdLaunch(profile.ProfileId, OnDemandLaunchFailureKind.DependencyStartFailed, dep.ServiceName, msg, steps);
                    }

                    TimeSpan timeout = dep.Timeout is { } t && t > TimeSpan.Zero ? t : _defaultDependencyTimeout;
                    var startResult = await _serviceControl.StartAndWaitRunningAsync(dep.ServiceName, timeout, cancellationToken).ConfigureAwait(false);
                    sw.Stop();

                    if (startResult.ReachedRunning)
                    {
                        steps.Add(new DependencyStepResult(dep.ServiceName, DependencyStepOutcome.Started, sw.Elapsed));
                        continue;
                    }

                    if (startResult.TimedOut)
                    {
                        string msg = startResult.ErrorMessage ?? $"Prerequisite service '{dep.ServiceName}' timed out waiting to reach Running.";
                        steps.Add(new DependencyStepResult(dep.ServiceName, DependencyStepOutcome.TimedOut, sw.Elapsed, msg));
                        return WithholdLaunch(profile.ProfileId, OnDemandLaunchFailureKind.DependencyTimeout, dep.ServiceName, msg, steps);
                    }

                    string failMsg = startResult.ErrorMessage ?? $"Prerequisite service '{dep.ServiceName}' failed to start.";
                    steps.Add(new DependencyStepResult(dep.ServiceName, DependencyStepOutcome.Failed, sw.Elapsed, failMsg));
                    return WithholdLaunch(profile.ProfileId, OnDemandLaunchFailureKind.DependencyStartFailed, dep.ServiceName, failMsg, steps);
                }
                finally
                {
                    stepLock.Release();
                }
            }

            var launchResult = await _processLauncher.LaunchAsync(
                profile.ExecutablePath,
                profile.Arguments,
                profile.WorkingDirectory,
                cancellationToken).ConfigureAwait(false);

            if (!launchResult.Started)
            {
                return new OnDemandLaunchResult(
                    Succeeded: false,
                    ProfileId: profile.ProfileId,
                    FailureKind: OnDemandLaunchFailureKind.AppLaunchFailed,
                    FailingStep: profile.AppName,
                    ErrorMessage: launchResult.ErrorMessage ?? $"Failed to launch '{profile.AppName}'.",
                    AppLaunched: false,
                    ProcessId: null,
                    Coalesced: false,
                    Steps: steps,
                    BlockingConflicts: []);
            }

            return new OnDemandLaunchResult(
                Succeeded: true,
                ProfileId: profile.ProfileId,
                FailureKind: OnDemandLaunchFailureKind.None,
                FailingStep: null,
                ErrorMessage: null,
                AppLaunched: true,
                ProcessId: launchResult.ProcessId,
                Coalesced: false,
                Steps: steps,
                BlockingConflicts: []);
        }

        private List<StartupConflict> CheckPausedConflicts(OnDemandLaunchProfile profile)
        {
            if (_snapshotStore == null)
                return [];

            var snapshot = _snapshotStore.Load();
            if (snapshot == null || snapshot.PausedEntryIds.Count == 0)
                return [];

            var paused = new HashSet<string>(snapshot.PausedEntryIds, StringComparer.OrdinalIgnoreCase);
            var matched = new List<StartupConflict>();

            if (profile.ManagedEntryIds != null && profile.ManagedEntryIds.Count > 0)
            {
                foreach (var id in profile.ManagedEntryIds)
                {
                    if (paused.Contains(id))
                    {
                        matched.Add(new StartupConflict(
                            id,
                            StartupConflictKind.ModifiedStartState,
                            $"Managed entry '{id}' is paused pending conflict resolution.",
                            PreviousState: null,
                            CurrentState: "Paused"));
                    }
                }
            }

            return matched;
        }

        private static OnDemandLaunchResult WithholdLaunch(
            string profileId,
            OnDemandLaunchFailureKind failureKind,
            string failingStep,
            string errorMessage,
            IReadOnlyList<DependencyStepResult> steps) =>
            new(
                Succeeded: false,
                ProfileId: profileId,
                FailureKind: failureKind,
                FailingStep: failingStep,
                ErrorMessage: errorMessage,
                AppLaunched: false,
                ProcessId: null,
                Coalesced: false,
                Steps: steps,
                BlockingConflicts: []);
    }
}

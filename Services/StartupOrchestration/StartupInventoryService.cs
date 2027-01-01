using System;
using System.Collections.Generic;
using System.Linq;
using WinGovernor.Models;

namespace WinGovernor.Services.StartupOrchestration
{
    /// <summary>
    /// Strictly read-only startup inventory aggregator across Windows automatic services,
    /// HKCU/HKLM Run keys, Startup folders, and Scheduled Tasks.
    /// </summary>
    public sealed class StartupInventoryService
    {
        private readonly IWindowsServiceInventoryProvider _serviceProvider;
        private readonly IRegistryRunInventoryProvider _registryRunProvider;
        private readonly IStartupFolderInventoryProvider _startupFolderProvider;
        private readonly IScheduledTaskInventoryProvider _scheduledTaskProvider;
        private readonly StartupProtectionPolicy _protectionPolicy;
        private readonly Func<DateTimeOffset> _clock;

        public StartupInventoryService(
            IWindowsServiceInventoryProvider serviceProvider,
            IRegistryRunInventoryProvider registryRunProvider,
            IStartupFolderInventoryProvider startupFolderProvider,
            IScheduledTaskInventoryProvider scheduledTaskProvider,
            StartupProtectionPolicy? protectionPolicy = null,
            Func<DateTimeOffset>? clock = null)
        {
            _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
            _registryRunProvider = registryRunProvider ?? throw new ArgumentNullException(nameof(registryRunProvider));
            _startupFolderProvider = startupFolderProvider ?? throw new ArgumentNullException(nameof(startupFolderProvider));
            _scheduledTaskProvider = scheduledTaskProvider ?? throw new ArgumentNullException(nameof(scheduledTaskProvider));
            _protectionPolicy = protectionPolicy ?? new StartupProtectionPolicy();
            _clock = clock ?? (() => DateTimeOffset.UtcNow);
        }

        public static StartupInventoryService CreateDefault() => new(
            new WindowsServiceInventoryProvider(),
            new WindowsRegistryRunInventoryProvider(),
            new WindowsStartupFolderInventoryProvider(),
            new WindowsScheduledTaskInventoryProvider());

        public static StartupInventoryService CreateDefault(IStartupSnapshotStore snapshotStore)
        {
            ArgumentNullException.ThrowIfNull(snapshotStore);
            return new StartupInventoryService(
                new WindowsServiceInventoryProvider(() => ReadTrackedServiceNames(snapshotStore)),
                new WindowsRegistryRunInventoryProvider(),
                new WindowsStartupFolderInventoryProvider(),
                new WindowsScheduledTaskInventoryProvider());
        }

        internal bool TracksManagedManualServices =>
            _serviceProvider is WindowsServiceInventoryProvider { TracksManagedServices: true };

        private static IReadOnlyCollection<string> ReadTrackedServiceNames(IStartupSnapshotStore snapshotStore)
        {
            var snapshot = snapshotStore.Load();
            if (snapshot == null)
                return [];

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var applied in snapshot.AppliedEntries)
            {
                if (applied.Source == StartupEntrySource.WindowsService &&
                    applied.Decision == StartupDecision.OnDemand &&
                    !string.IsNullOrWhiteSpace(applied.ServiceName))
                {
                    names.Add(applied.ServiceName);
                }
            }

            foreach (var original in snapshot.Originals)
            {
                if (original.Source == StartupEntrySource.WindowsService &&
                    !string.IsNullOrWhiteSpace(original.ServiceName))
                {
                    names.Add(original.ServiceName);
                }
            }

            return names;
        }

        public StartupInventorySnapshot CaptureReadOnlyInventory()
        {
            var rawEntries = new List<RawStartupEntry>();
            rawEntries.AddRange(_serviceProvider.EnumerateAutomaticServices());
            rawEntries.AddRange(_registryRunProvider.EnumerateRunEntries());
            rawEntries.AddRange(_startupFolderProvider.EnumerateStartupFolderEntries());
            rawEntries.AddRange(_scheduledTaskProvider.EnumerateScheduledTasks());

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var classified = new List<StartupEntry>(rawEntries.Count);

            foreach (var raw in rawEntries)
            {
                if (string.IsNullOrWhiteSpace(raw.EntryId) || !seen.Add(raw.EntryId))
                    continue;

                classified.Add(_protectionPolicy.Classify(raw));
            }

            classified.Sort(static (a, b) =>
            {
                int sourceCmp = a.Source.CompareTo(b.Source);
                return sourceCmp != 0
                    ? sourceCmp
                    : StringComparer.OrdinalIgnoreCase.Compare(a.EntryId, b.EntryId);
            });

            return new StartupInventorySnapshot(_clock(), classified);
        }
    }
}

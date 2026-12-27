using System.Collections.Concurrent;
using WinGovernor.Models;
using WinGovernor.Services.StartupOrchestration;

namespace WinGovernor.Tests;

public sealed class StartupOrchestrationTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"WinGovernor.StartupTests.{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    // -------------------------------------------------------------------------
    // 1. Read-only inventory & protection classification
    // -------------------------------------------------------------------------

    [Fact]
    public void Inventory_aggregates_all_four_sources_and_protects_os_drivers_security_and_trigger_services()
    {
        var inventoryService = new StartupInventoryService(
            new FakeServiceProvider([
                new RawStartupEntry
                {
                    EntryId = "service:VendorSyncSvc",
                    DisplayName = "Vendor Sync Service",
                    Source = StartupEntrySource.WindowsService,
                    Location = @"HKLM\SYSTEM\CurrentControlSet\Services\VendorSyncSvc",
                    Command = @"C:\Program Files\Vendor\SyncSvc.exe",
                    ServiceName = "VendorSyncSvc",
                    ServiceStartType = ServiceStartupType.AutomaticDelayed,
                    IsDelayedAutoStart = true,
                },
                new RawStartupEntry
                {
                    EntryId = "service:WinDefend",
                    DisplayName = "Microsoft Defender Antivirus Service",
                    Source = StartupEntrySource.WindowsService,
                    Location = @"HKLM\SYSTEM\CurrentControlSet\Services\WinDefend",
                    Command = @"C:\ProgramData\Microsoft\Windows Defender\Platform\MsMpEng.exe",
                    ServiceName = "WinDefend",
                    ServiceStartType = ServiceStartupType.Automatic,
                },
                new RawStartupEntry
                {
                    EntryId = "service:StorageFilterDrv",
                    DisplayName = "Storage Filter Driver",
                    Source = StartupEntrySource.WindowsService,
                    Location = @"HKLM\SYSTEM\CurrentControlSet\Services\StorageFilterDrv",
                    Command = @"System32\drivers\storflt.sys",
                    ServiceName = "StorageFilterDrv",
                    ServiceStartType = ServiceStartupType.Boot,
                    IsDriver = true,
                },
                new RawStartupEntry
                {
                    EntryId = "service:TriggerPrinterSvc",
                    DisplayName = "Trigger Printer Helper",
                    Source = StartupEntrySource.WindowsService,
                    Location = @"HKLM\SYSTEM\CurrentControlSet\Services\TriggerPrinterSvc",
                    Command = @"C:\Program Files\Printer\Helper.exe",
                    ServiceName = "TriggerPrinterSvc",
                    ServiceStartType = ServiceStartupType.Automatic,
                    IsTriggerStarted = true,
                },
                new RawStartupEntry
                {
                    EntryId = "service:EventLog",
                    DisplayName = "Windows Event Log",
                    Source = StartupEntrySource.WindowsService,
                    Location = @"HKLM\SYSTEM\CurrentControlSet\Services\EventLog",
                    Command = @"%SystemRoot%\System32\svchost.exe -k LocalServiceNetworkRestricted",
                    ServiceName = "EventLog",
                    ServiceStartType = ServiceStartupType.Automatic,
                },
            ]),
            new FakeRunProvider([
                new RawStartupEntry
                {
                    EntryId = "run:HKCU:ChatApp",
                    DisplayName = "ChatApp",
                    Source = StartupEntrySource.RegistryRunCurrentUser,
                    Location = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run\ChatApp",
                    Command = @"C:\Program Files\ChatApp\ChatApp.exe --minimized",
                    RegistryValueKind = "String",
                },
                new RawStartupEntry
                {
                    EntryId = "run:HKLM:SecurityHealth",
                    DisplayName = "SecurityHealth",
                    Source = StartupEntrySource.RegistryRunLocalMachine,
                    Location = @"HKLM\Software\Microsoft\Windows\CurrentVersion\Run\SecurityHealth",
                    Command = @"%windir%\system32\SecurityHealthSystray.exe",
                    RegistryValueKind = "ExpandString",
                },
            ]),
            new FakeStartupFolderProvider([
                new RawStartupEntry
                {
                    EntryId = "startupfolder:user:Notes.lnk",
                    DisplayName = "Notes",
                    Source = StartupEntrySource.StartupFolderCurrentUser,
                    Location = @"C:\Users\Public\Startup\Notes.lnk",
                    Command = @"C:\Users\Public\Startup\Notes.lnk",
                },
            ]),
            new FakeScheduledTaskProvider([
                new RawStartupEntry
                {
                    EntryId = @"task:\Microsoft\Windows\Defrag\ScheduledDefrag",
                    DisplayName = "ScheduledDefrag",
                    Source = StartupEntrySource.ScheduledTask,
                    Location = @"\Microsoft\Windows\Defrag\ScheduledDefrag",
                    Command = @"%windir%\system32\defrag.exe -c",
                    Publisher = "Microsoft Windows",
                },
                new RawStartupEntry
                {
                    EntryId = @"task:\Vendor\Updater",
                    DisplayName = "Vendor Updater",
                    Source = StartupEntrySource.ScheduledTask,
                    Location = @"\Vendor\Updater",
                    Command = @"C:\Program Files\Vendor\Updater.exe",
                    Publisher = "Vendor Inc.",
                },
                new RawStartupEntry
                {
                    EntryId = @"task:\WinGovernor_Autostart",
                    DisplayName = "WinGovernor_Autostart",
                    Source = StartupEntrySource.ScheduledTask,
                    Location = @"\WinGovernor_Autostart",
                    Command = @"C:\Program Files\WinGovernor\WinGovernor.exe --autostart",
                },
            ]));

        var snapshot = inventoryService.CaptureReadOnlyInventory();
        var byId = snapshot.Entries.ToDictionary(e => e.EntryId, StringComparer.OrdinalIgnoreCase);

        Assert.Equal(11, snapshot.Entries.Count);

        // Eligible third-party entries across all 4 sources
        AssertEligible(byId["service:VendorSyncSvc"]);
        Assert.True(byId["service:VendorSyncSvc"].IsDelayedAutoStart);
        AssertEligible(byId["run:HKCU:ChatApp"]);
        AssertEligible(byId["startupfolder:user:Notes.lnk"]);
        AssertEligible(byId[@"task:\Vendor\Updater"]);

        // Protected entries forced to LeaveUnderWindowsControl
        AssertProtected(byId["service:WinDefend"], StartupProtectionReason.SecuritySoftware);
        AssertProtected(byId["service:StorageFilterDrv"], StartupProtectionReason.Driver);
        AssertProtected(byId["service:TriggerPrinterSvc"], StartupProtectionReason.TriggerStartedService);
        AssertProtected(byId["service:EventLog"], StartupProtectionReason.WindowsComponent);
        AssertProtected(byId["run:HKLM:SecurityHealth"], StartupProtectionReason.SecuritySoftware);
        AssertProtected(byId[@"task:\Microsoft\Windows\Defrag\ScheduledDefrag"], StartupProtectionReason.WindowsComponent);
        AssertProtected(byId[@"task:\WinGovernor_Autostart"], StartupProtectionReason.SelfManaged);
    }

    // -------------------------------------------------------------------------
    // 2. Mandatory review gate
    // -------------------------------------------------------------------------

    [Fact]
    public void Apply_is_rejected_with_zero_mutations_when_any_eligible_entry_is_undecided()
    {
        var inventory = CreateStandardInventory();
        var store = new InMemorySnapshotStore();
        var mutator = new RecordingMutator();
        var manager = new StartupSnapshotManager(store, mutator);

        var incompletePlan = new StartupProfilePlan(
            "dev-profile",
            "Dev Profile",
            new Dictionary<string, StartupDecision>
            {
                ["service:VendorSyncSvc"] = StartupDecision.OnDemand,
                ["run:HKCU:ChatApp"] = StartupDecision.Undecided, // explicitly undecided
                // startupfolder:user:Notes.lnk missing completely
            });

        var result = manager.ApplyProfile(inventory, incompletePlan);

        Assert.False(result.Succeeded);
        Assert.False(result.Validation.IsValid);
        Assert.Contains("run:HKCU:ChatApp", result.Validation.UndecidedEntryIds);
        Assert.Contains("startupfolder:user:Notes.lnk", result.Validation.UndecidedEntryIds);
        Assert.Empty(mutator.AppliedCalls);
        Assert.Null(store.Load());
    }

    [Fact]
    public void Apply_is_rejected_when_attempting_to_override_a_protected_entry()
    {
        var inventory = CreateStandardInventory();
        var store = new InMemorySnapshotStore();
        var mutator = new RecordingMutator();
        var manager = new StartupSnapshotManager(store, mutator);

        var planWithProtectedOverride = new StartupProfilePlan(
            "bad-profile",
            "Bad Profile",
            new Dictionary<string, StartupDecision>
            {
                ["service:VendorSyncSvc"] = StartupDecision.OnDemand,
                ["run:HKCU:ChatApp"] = StartupDecision.StartAutomatically,
                ["startupfolder:user:Notes.lnk"] = StartupDecision.LeaveUnderWindowsControl,
                ["service:WinDefend"] = StartupDecision.OnDemand, // forbidden override
            });

        var result = manager.ApplyProfile(inventory, planWithProtectedOverride);

        Assert.False(result.Succeeded);
        Assert.False(result.Validation.IsValid);
        Assert.Contains("service:WinDefend", result.Validation.ProtectedOverrideEntryIds);
        Assert.Empty(mutator.AppliedCalls);
        Assert.Null(store.Load());
    }

    // -------------------------------------------------------------------------
    // 3. Snapshot capture, interrupted apply, conflict pause & independent recovery
    // -------------------------------------------------------------------------

    [Fact]
    public void Apply_captures_delayed_auto_start_before_write_and_preserves_originals_on_reapply()
    {
        var inventory = CreateStandardInventory();
        var store = new InMemorySnapshotStore();
        StartupOrchestrationSnapshot? snapshotAtFirstMutation = null;
        var mutator = new RecordingMutator(onApply: (_, _) =>
        {
            snapshotAtFirstMutation ??= store.Load();
        });
        var manager = new StartupSnapshotManager(store, mutator);

        var plan = new StartupProfilePlan(
            "focus-profile",
            "Focus Profile",
            new Dictionary<string, StartupDecision>
            {
                ["service:VendorSyncSvc"] = StartupDecision.OnDemand,
                ["run:HKCU:ChatApp"] = StartupDecision.OnDemand,
                ["startupfolder:user:Notes.lnk"] = StartupDecision.LeaveUnderWindowsControl,
            });

        var result = manager.ApplyProfile(inventory, plan);

        Assert.True(result.Succeeded);
        Assert.NotNull(snapshotAtFirstMutation);
        Assert.Equal(StartupApplyStatus.InProgress, snapshotAtFirstMutation!.ApplyStatus);

        var saved = store.Load();
        Assert.NotNull(saved);
        Assert.Equal(StartupApplyStatus.Applied, saved!.ApplyStatus);

        var svcOriginal = Assert.Single(saved.Originals, o => o.EntryId == "service:VendorSyncSvc");
        Assert.Equal(ServiceStartupType.AutomaticDelayed, svcOriginal.OriginalServiceStartType);
        Assert.True(svcOriginal.OriginalDelayedAutoStart);

        // Re-apply after service is now Manual: true original (AutomaticDelayed) must win.
        var postApplyInventory = new StartupInventorySnapshot(
            DateTimeOffset.UtcNow,
            inventory.Entries.Select(e => e.EntryId == "service:VendorSyncSvc"
                ? e with { ServiceStartType = ServiceStartupType.Manual, IsDelayedAutoStart = false }
                : e).ToList());

        var secondResult = manager.ApplyProfile(postApplyInventory, plan);
        Assert.True(secondResult.Succeeded);

        var savedAfterSecond = store.Load()!;
        var preservedOriginal = Assert.Single(savedAfterSecond.Originals, o => o.EntryId == "service:VendorSyncSvc");
        Assert.Equal(ServiceStartupType.AutomaticDelayed, preservedOriginal.OriginalServiceStartType);
        Assert.True(preservedOriginal.OriginalDelayedAutoStart);
    }

    [Fact]
    public void Interrupted_apply_retains_original_snapshot_and_allows_clean_recovery()
    {
        var inventory = CreateStandardInventory();
        var store = new InMemorySnapshotStore();
        var mutator = new RecordingMutator(onApply: (entry, _) =>
        {
            if (entry.EntryId == "run:HKCU:ChatApp")
                throw new IOException("Simulated crash/interruption during apply.");
        });
        var manager = new StartupSnapshotManager(store, mutator, bootServiceProbe: new FakeBootServiceProbe(isRunning: false));

        var plan = new StartupProfilePlan(
            "focus-profile",
            "Focus Profile",
            new Dictionary<string, StartupDecision>
            {
                ["service:VendorSyncSvc"] = StartupDecision.OnDemand,
                ["run:HKCU:ChatApp"] = StartupDecision.OnDemand,
                ["startupfolder:user:Notes.lnk"] = StartupDecision.LeaveUnderWindowsControl,
            });

        var applyResult = manager.ApplyProfile(inventory, plan);

        Assert.False(applyResult.Succeeded);
        Assert.Equal("run:HKCU:ChatApp", applyResult.FailedEntryId);
        Assert.Equal(["service:VendorSyncSvc"], applyResult.AppliedEntryIds);
        Assert.Equal(StartupApplyStatus.PartiallyApplied, store.Load()!.ApplyStatus);
        Assert.Equal(2, store.Load()!.Originals.Count);

        var recovery = manager.RestoreOriginalStartup();
        Assert.True(recovery.Succeeded);
        Assert.False(recovery.BootServiceWasRunning);
        Assert.Contains("service:VendorSyncSvc", recovery.RestoredEntryIds);
        Assert.Contains("run:HKCU:ChatApp", recovery.RestoredEntryIds);
        Assert.Equal(0, recovery.RetainedRecordCount);
        Assert.Null(store.Load());
    }

    [Fact]
    public async Task Conflict_detection_pauses_affected_managed_launches_until_resolved()
    {
        var inventory = CreateStandardInventory();
        var store = new InMemorySnapshotStore();
        var mutator = new RecordingMutator();
        var manager = new StartupSnapshotManager(store, mutator);

        var plan = new StartupProfilePlan(
            "work-profile",
            "Work Profile",
            new Dictionary<string, StartupDecision>
            {
                ["service:VendorSyncSvc"] = StartupDecision.OnDemand,
                ["run:HKCU:ChatApp"] = StartupDecision.OnDemand,
                ["startupfolder:user:Notes.lnk"] = StartupDecision.LeaveUnderWindowsControl,
            });
        Assert.True(manager.ApplyProfile(inventory, plan).Succeeded);

        // External installer flips VendorSyncSvc back to Automatic and changes ChatApp command.
        var driftedEntries = inventory.Entries.Select(e => e.EntryId switch
        {
            "service:VendorSyncSvc" => e with { ServiceStartType = ServiceStartupType.Automatic, IsDelayedAutoStart = false, IsEnabled = true },
            "run:HKCU:ChatApp" => e with { IsEnabled = false, Command = @"C:\Program Files\ChatApp\ChatAppV2.exe" },
            _ => e,
        }).ToList();

        var report = manager.DetectConflicts(new StartupInventorySnapshot(DateTimeOffset.UtcNow, driftedEntries));

        Assert.True(report.HasConflicts);
        Assert.Contains(report.Conflicts, c => c.EntryId == "service:VendorSyncSvc" && c.Kind == StartupConflictKind.ModifiedStartState);
        Assert.Contains(report.Conflicts, c => c.EntryId == "run:HKCU:ChatApp" && c.Kind == StartupConflictKind.ModifiedCommand);
        Assert.Contains("service:VendorSyncSvc", report.PausedEntryIds);
        Assert.Contains("run:HKCU:ChatApp", report.PausedEntryIds);

        // Attempting on-demand launch while paused must withhold launch.
        var serviceControl = new FakeServiceControlAdapter(new Dictionary<string, ServiceRuntimeState>
        {
            ["VendorSyncSvc"] = ServiceRuntimeState.Stopped,
        });
        var launcher = new OnDemandDependencyLauncher(serviceControl, new FakeProcessLauncher(), store);
        var launchProfile = new OnDemandLaunchProfile(
            "vendor-app",
            "Vendor App",
            @"C:\Program Files\Vendor\App.exe",
            Dependencies: [new ServiceDependencySpec("VendorSyncSvc")],
            ManagedEntryIds: ["service:VendorSyncSvc"]);

        var blocked = await launcher.LaunchAsync(launchProfile);
        Assert.False(blocked.Succeeded);
        Assert.Equal(OnDemandLaunchFailureKind.PausedDueToConflict, blocked.FailureKind);
        Assert.False(blocked.AppLaunched);
        Assert.NotEmpty(blocked.BlockingConflicts);

        // Resolving conflict unpauses the managed launch.
        manager.ResolveConflicts(["service:VendorSyncSvc"]);
        var unblocked = await launcher.LaunchAsync(launchProfile);
        Assert.True(unblocked.Succeeded);
        Assert.True(unblocked.AppLaunched);
    }

    [Fact]
    public void Conflict_detection_detects_new_startup_entry_and_pauses_managed_entries()
    {
        var inventory = CreateStandardInventory();
        var store = new InMemorySnapshotStore();
        var manager = new StartupSnapshotManager(store, new RecordingMutator());

        var plan = new StartupProfilePlan(
            "work-profile",
            "Work Profile",
            new Dictionary<string, StartupDecision>
            {
                ["service:VendorSyncSvc"] = StartupDecision.OnDemand,
                ["run:HKCU:ChatApp"] = StartupDecision.StartAutomatically,
                ["startupfolder:user:Notes.lnk"] = StartupDecision.LeaveUnderWindowsControl,
            });
        Assert.True(manager.ApplyProfile(inventory, plan).Succeeded);

        // Post-apply state matches expected, except a brand-new Run key appeared.
        var updatedEntries = inventory.Entries.Select(e => e.EntryId == "service:VendorSyncSvc"
            ? e with { ServiceStartType = ServiceStartupType.Manual, IsDelayedAutoStart = false }
            : e).ToList();

        updatedEntries.Add(new StartupEntry
        {
            EntryId = "run:HKCU:NewUpdater",
            DisplayName = "NewUpdater",
            Source = StartupEntrySource.RegistryRunCurrentUser,
            Location = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run\NewUpdater",
            Command = @"C:\Program Files\NewUpdater\update.exe",
            Eligibility = StartupEligibility.Eligible,
        });

        var report = manager.DetectConflicts(new StartupInventorySnapshot(DateTimeOffset.UtcNow, updatedEntries));

        Assert.True(report.HasConflicts);
        Assert.Contains(report.Conflicts, c => c.EntryId == "run:HKCU:NewUpdater" && c.Kind == StartupConflictKind.NewEntry);
        Assert.Contains("service:VendorSyncSvc", report.PausedEntryIds);
    }

    [Fact]
    public void Recovery_works_with_boot_service_stopped_and_retains_failed_records_for_retry()
    {
        var inventory = CreateStandardInventory();
        var store = new InMemorySnapshotStore();
        bool failChatAppRestore = true;

        var mutator = new RecordingMutator(onRestore: orig =>
        {
            if (orig.EntryId == "run:HKCU:ChatApp" && failChatAppRestore)
                throw new UnauthorizedAccessException("Transient registry lock.");
        });
        var manager = new StartupSnapshotManager(store, mutator, bootServiceProbe: new FakeBootServiceProbe(isRunning: false));

        var plan = new StartupProfilePlan(
            "focus-profile",
            "Focus Profile",
            new Dictionary<string, StartupDecision>
            {
                ["service:VendorSyncSvc"] = StartupDecision.OnDemand,
                ["run:HKCU:ChatApp"] = StartupDecision.OnDemand,
                ["startupfolder:user:Notes.lnk"] = StartupDecision.LeaveUnderWindowsControl,
            });
        Assert.True(manager.ApplyProfile(inventory, plan).Succeeded);

        // First recovery attempt: VendorSyncSvc succeeds (including delayed auto-start), ChatApp fails and is retained.
        var firstRecovery = manager.RestoreOriginalStartup();
        Assert.False(firstRecovery.Succeeded);
        Assert.False(firstRecovery.BootServiceWasRunning);
        Assert.Equal(["service:VendorSyncSvc"], firstRecovery.RestoredEntryIds);
        Assert.Single(firstRecovery.FailedEntries, f => f.EntryId == "run:HKCU:ChatApp");
        Assert.Equal(1, firstRecovery.RetainedRecordCount);

        var restoredSvc = Assert.Single(mutator.RestoredCalls, r => r.EntryId == "service:VendorSyncSvc");
        Assert.True(restoredSvc.OriginalDelayedAutoStart);
        Assert.Equal(ServiceStartupType.AutomaticDelayed, restoredSvc.OriginalServiceStartType);

        var retainedSnapshot = store.Load();
        Assert.NotNull(retainedSnapshot);
        Assert.Single(retainedSnapshot!.Originals, o => o.EntryId == "run:HKCU:ChatApp");

        // Retry after lock clears: remaining record is restored and store is cleared.
        failChatAppRestore = false;
        var retryRecovery = manager.RestoreOriginalStartup();
        Assert.True(retryRecovery.Succeeded);
        Assert.Equal(["run:HKCU:ChatApp"], retryRecovery.RestoredEntryIds);
        Assert.Empty(retryRecovery.FailedEntries);
        Assert.Equal(0, retryRecovery.RetainedRecordCount);
        Assert.Null(store.Load());
    }

    // -------------------------------------------------------------------------
    // 4. On-demand dependency launcher contract
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Launcher_resolves_topological_order_reuses_running_services_and_launches_app()
    {
        var serviceControl = new FakeServiceControlAdapter(new Dictionary<string, ServiceRuntimeState>
        {
            ["BaseDb"] = ServiceRuntimeState.Running, // already running -> must be reused
            ["AuthSvc"] = ServiceRuntimeState.Stopped,
            ["WorkerSvc"] = ServiceRuntimeState.Stopped,
            ["ApiGateway"] = ServiceRuntimeState.Stopped,
        });
        var processLauncher = new FakeProcessLauncher();
        var launcher = new OnDemandDependencyLauncher(serviceControl, processLauncher);

        // Intentionally declare out of dependency order: ApiGateway -> WorkerSvc -> AuthSvc -> BaseDb
        var profile = new OnDemandLaunchProfile(
            "studio-suite",
            "Studio Suite",
            @"C:\Program Files\Studio\Studio.exe",
            Arguments: "--project demo",
            Dependencies:
            [
                new ServiceDependencySpec("ApiGateway", DependsOn: ["WorkerSvc", "AuthSvc"]),
                new ServiceDependencySpec("WorkerSvc", DependsOn: ["AuthSvc"]),
                new ServiceDependencySpec("AuthSvc", DependsOn: ["BaseDb"]),
                new ServiceDependencySpec("BaseDb"),
            ]);

        var result = await launcher.LaunchAsync(profile);

        Assert.True(result.Succeeded);
        Assert.True(result.AppLaunched);
        Assert.Equal(4242, result.ProcessId);
        Assert.Equal(["BaseDb", "AuthSvc", "WorkerSvc", "ApiGateway"], result.Steps.Select(s => s.ServiceName).ToArray());
        Assert.Equal(DependencyStepOutcome.ReusedRunning, result.Steps[0].Outcome);
        Assert.Equal(DependencyStepOutcome.Started, result.Steps[1].Outcome);
        Assert.Equal(DependencyStepOutcome.Started, result.Steps[2].Outcome);
        Assert.Equal(DependencyStepOutcome.Started, result.Steps[3].Outcome);

        // BaseDb was already running and must never have Start called on it.
        Assert.Equal(["AuthSvc", "WorkerSvc", "ApiGateway"], serviceControl.StartedOrder.ToArray());
        Assert.Equal(1, processLauncher.LaunchCount);
    }

    [Fact]
    public async Task Launcher_withholds_app_launch_on_missing_dependency_and_reports_failing_step()
    {
        var serviceControl = new FakeServiceControlAdapter(new Dictionary<string, ServiceRuntimeState>
        {
            ["BaseSvc"] = ServiceRuntimeState.Stopped,
            ["MissingSvc"] = ServiceRuntimeState.Missing,
        });
        var processLauncher = new FakeProcessLauncher();
        var launcher = new OnDemandDependencyLauncher(serviceControl, processLauncher);

        var profile = new OnDemandLaunchProfile(
            "cad-app",
            "CAD App",
            @"C:\Program Files\CAD\cad.exe",
            Dependencies:
            [
                new ServiceDependencySpec("BaseSvc"),
                new ServiceDependencySpec("MissingSvc", DependsOn: ["BaseSvc"]),
            ]);

        var result = await launcher.LaunchAsync(profile);

        Assert.False(result.Succeeded);
        Assert.False(result.AppLaunched);
        Assert.Equal(OnDemandLaunchFailureKind.MissingDependency, result.FailureKind);
        Assert.Equal("MissingSvc", result.FailingStep);
        Assert.Equal(0, processLauncher.LaunchCount);
    }

    [Fact]
    public async Task Launcher_withholds_app_launch_on_dependency_timeout_and_reports_failing_step()
    {
        var serviceControl = new FakeServiceControlAdapter(
            new Dictionary<string, ServiceRuntimeState>
            {
                ["FastSvc"] = ServiceRuntimeState.Stopped,
                ["SlowSvc"] = ServiceRuntimeState.Stopped,
            },
            timedOutServices: ["SlowSvc"]);
        var processLauncher = new FakeProcessLauncher();
        var launcher = new OnDemandDependencyLauncher(serviceControl, processLauncher);

        var profile = new OnDemandLaunchProfile(
            "render-app",
            "Render App",
            @"C:\Program Files\Render\render.exe",
            Dependencies:
            [
                new ServiceDependencySpec("FastSvc"),
                new ServiceDependencySpec("SlowSvc", DependsOn: ["FastSvc"], Timeout: TimeSpan.FromMilliseconds(50)),
            ]);

        var result = await launcher.LaunchAsync(profile);

        Assert.False(result.Succeeded);
        Assert.False(result.AppLaunched);
        Assert.Equal(OnDemandLaunchFailureKind.DependencyTimeout, result.FailureKind);
        Assert.Equal("SlowSvc", result.FailingStep);
        Assert.Equal(0, processLauncher.LaunchCount);
    }

    [Fact]
    public async Task Launcher_detects_cyclic_dependency_and_withholds_launch()
    {
        var serviceControl = new FakeServiceControlAdapter(new Dictionary<string, ServiceRuntimeState>
        {
            ["SvcA"] = ServiceRuntimeState.Stopped,
            ["SvcB"] = ServiceRuntimeState.Stopped,
        });
        var processLauncher = new FakeProcessLauncher();
        var launcher = new OnDemandDependencyLauncher(serviceControl, processLauncher);

        var profile = new OnDemandLaunchProfile(
            "cyclic-app",
            "Cyclic App",
            @"C:\Program Files\App\app.exe",
            Dependencies:
            [
                new ServiceDependencySpec("SvcA", DependsOn: ["SvcB"]),
                new ServiceDependencySpec("SvcB", DependsOn: ["SvcA"]),
            ]);

        var result = await launcher.LaunchAsync(profile);

        Assert.False(result.Succeeded);
        Assert.False(result.AppLaunched);
        Assert.Equal(OnDemandLaunchFailureKind.CyclicDependency, result.FailureKind);
        Assert.Equal("SvcA", result.FailingStep);
        Assert.Empty(serviceControl.StartedOrder);
        Assert.Equal(0, processLauncher.LaunchCount);
    }

    [Fact]
    public async Task Launcher_serializes_and_deduplicates_concurrent_requests_for_same_profile()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serviceControl = new FakeServiceControlAdapter(
            new Dictionary<string, ServiceRuntimeState>
            {
                ["SharedSvc"] = ServiceRuntimeState.Stopped,
            },
            startGate: gate.Task);
        var processLauncher = new FakeProcessLauncher();
        var launcher = new OnDemandDependencyLauncher(serviceControl, processLauncher);

        var profile = new OnDemandLaunchProfile(
            "concurrent-app",
            "Concurrent App",
            @"C:\Program Files\App\app.exe",
            Dependencies: [new ServiceDependencySpec("SharedSvc")]);

        var tasks = Enumerable.Range(0, 5)
            .Select(_ => launcher.LaunchAsync(profile))
            .ToArray();

        // Allow all 5 callers to hit the launcher before releasing the service start gate.
        await Task.Delay(30);
        gate.SetResult();

        var results = await Task.WhenAll(tasks);

        Assert.All(results, r =>
        {
            Assert.True(r.Succeeded);
            Assert.True(r.AppLaunched);
        });
        Assert.Equal(1, results.Count(r => !r.Coalesced));
        Assert.Equal(4, results.Count(r => r.Coalesced));
        Assert.Single(serviceControl.StartedOrder);
        Assert.Equal(1, processLauncher.LaunchCount);

        // A subsequent request after completion runs freshly (not coalesced).
        var followUp = await launcher.LaunchAsync(profile);
        Assert.True(followUp.Succeeded);
        Assert.False(followUp.Coalesced);
        Assert.Equal(2, processLauncher.LaunchCount);
    }

    [Fact]
    public void FileStartupSnapshotStore_persists_and_clears_snapshots_atomically()
    {
        string path = Path.Combine(_tempDir, "startup-snapshot.json");
        var store = new FileStartupSnapshotStore(path);

        Assert.Null(store.Load());

        var snapshot = new StartupOrchestrationSnapshot
        {
            SnapshotId = "snap-01",
            ProfileId = "work",
            CreatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            ApplyStatus = StartupApplyStatus.Applied,
            Originals =
            [
                new StartupOriginalState
                {
                    EntryId = "service:VendorSyncSvc",
                    Source = StartupEntrySource.WindowsService,
                    Location = @"HKLM\SYSTEM\CurrentControlSet\Services\VendorSyncSvc",
                    ServiceName = "VendorSyncSvc",
                    OriginalEnabled = true,
                    OriginalServiceStartType = ServiceStartupType.AutomaticDelayed,
                    OriginalDelayedAutoStart = true,
                    CapturedAtUtc = DateTimeOffset.UtcNow,
                },
            ],
            PausedEntryIds = ["service:VendorSyncSvc"],
        };

        store.Save(snapshot);

        var loaded = store.Load();
        Assert.NotNull(loaded);
        Assert.Equal("snap-01", loaded!.SnapshotId);
        Assert.Single(loaded.Originals);
        Assert.True(loaded.Originals[0].OriginalDelayedAutoStart);
        Assert.Equal(["service:VendorSyncSvc"], loaded.PausedEntryIds);

        store.Clear();
        Assert.Null(store.Load());
    }

    // -------------------------------------------------------------------------
    // Helpers & test doubles
    // -------------------------------------------------------------------------

    private static StartupInventorySnapshot CreateStandardInventory()
    {
        var policy = new StartupProtectionPolicy();
        RawStartupEntry[] raw =
        [
            new RawStartupEntry
            {
                EntryId = "service:VendorSyncSvc",
                DisplayName = "Vendor Sync Service",
                Source = StartupEntrySource.WindowsService,
                Location = @"HKLM\SYSTEM\CurrentControlSet\Services\VendorSyncSvc",
                Command = @"C:\Program Files\Vendor\SyncSvc.exe",
                ServiceName = "VendorSyncSvc",
                ServiceStartType = ServiceStartupType.AutomaticDelayed,
                IsDelayedAutoStart = true,
            },
            new RawStartupEntry
            {
                EntryId = "service:WinDefend",
                DisplayName = "Microsoft Defender Antivirus Service",
                Source = StartupEntrySource.WindowsService,
                Location = @"HKLM\SYSTEM\CurrentControlSet\Services\WinDefend",
                Command = @"C:\ProgramData\Microsoft\Windows Defender\Platform\MsMpEng.exe",
                ServiceName = "WinDefend",
                ServiceStartType = ServiceStartupType.Automatic,
            },
            new RawStartupEntry
            {
                EntryId = "run:HKCU:ChatApp",
                DisplayName = "ChatApp",
                Source = StartupEntrySource.RegistryRunCurrentUser,
                Location = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run\ChatApp",
                Command = @"C:\Program Files\ChatApp\ChatApp.exe",
                RegistryValueKind = "String",
            },
            new RawStartupEntry
            {
                EntryId = "startupfolder:user:Notes.lnk",
                DisplayName = "Notes",
                Source = StartupEntrySource.StartupFolderCurrentUser,
                Location = @"C:\Users\Public\Startup\Notes.lnk",
                Command = @"C:\Users\Public\Startup\Notes.lnk",
            },
        ];

        return new StartupInventorySnapshot(DateTimeOffset.UtcNow, raw.Select(policy.Classify).ToList());
    }

    private static void AssertEligible(StartupEntry entry)
    {
        Assert.True(entry.IsEligible);
        Assert.Equal(StartupEligibility.Eligible, entry.Eligibility);
        Assert.Equal(StartupProtectionReason.None, entry.ProtectionReason);
        Assert.Null(entry.ForcedDecision);
    }

    private static void AssertProtected(StartupEntry entry, StartupProtectionReason expectedReason)
    {
        Assert.False(entry.IsEligible);
        Assert.Equal(StartupEligibility.Protected, entry.Eligibility);
        Assert.Equal(expectedReason, entry.ProtectionReason);
        Assert.Equal(StartupDecision.LeaveUnderWindowsControl, entry.ForcedDecision);
    }

    private sealed class FakeServiceProvider(IReadOnlyList<RawStartupEntry> entries) : IWindowsServiceInventoryProvider
    {
        public IReadOnlyList<RawStartupEntry> EnumerateAutomaticServices() => entries;
    }

    private sealed class FakeRunProvider(IReadOnlyList<RawStartupEntry> entries) : IRegistryRunInventoryProvider
    {
        public IReadOnlyList<RawStartupEntry> EnumerateRunEntries() => entries;
    }

    private sealed class FakeStartupFolderProvider(IReadOnlyList<RawStartupEntry> entries) : IStartupFolderInventoryProvider
    {
        public IReadOnlyList<RawStartupEntry> EnumerateStartupFolderEntries() => entries;
    }

    private sealed class FakeScheduledTaskProvider(IReadOnlyList<RawStartupEntry> entries) : IScheduledTaskInventoryProvider
    {
        public IReadOnlyList<RawStartupEntry> EnumerateScheduledTasks() => entries;
    }

    private sealed class InMemorySnapshotStore : IStartupSnapshotStore
    {
        private StartupOrchestrationSnapshot? _snapshot;

        public StartupOrchestrationSnapshot? Load() => _snapshot;
        public void Save(StartupOrchestrationSnapshot snapshot) => _snapshot = snapshot;
        public void Clear() => _snapshot = null;
    }

    private sealed class FakeBootServiceProbe(bool isRunning) : IBootServiceProbe
    {
        public bool IsBootServiceRunning() => isRunning;
    }

    private sealed class RecordingMutator(
        Action<StartupEntry, StartupDecision>? onApply = null,
        Action<StartupOriginalState>? onRestore = null) : IStartupStateMutator
    {
        public List<(StartupEntry Entry, StartupDecision Decision)> AppliedCalls { get; } = [];
        public List<StartupOriginalState> RestoredCalls { get; } = [];

        public void ApplyDecision(StartupEntry entry, StartupDecision decision)
        {
            onApply?.Invoke(entry, decision);
            AppliedCalls.Add((entry, decision));
        }

        public void RestoreOriginal(StartupOriginalState original)
        {
            onRestore?.Invoke(original);
            RestoredCalls.Add(original);
        }
    }

    private sealed class FakeServiceControlAdapter : IServiceControlAdapter
    {
        private readonly ConcurrentDictionary<string, ServiceRuntimeState> _states;
        private readonly HashSet<string> _timedOut;
        private readonly Task? _startGate;

        public ConcurrentQueue<string> StartedOrder { get; } = new();

        public FakeServiceControlAdapter(
            IDictionary<string, ServiceRuntimeState> initialStates,
            IEnumerable<string>? timedOutServices = null,
            Task? startGate = null)
        {
            _states = new ConcurrentDictionary<string, ServiceRuntimeState>(initialStates, StringComparer.OrdinalIgnoreCase);
            _timedOut = new HashSet<string>(timedOutServices ?? [], StringComparer.OrdinalIgnoreCase);
            _startGate = startGate;
        }

        public Task<ServiceRuntimeState> GetStateAsync(string serviceName, CancellationToken cancellationToken = default) =>
            Task.FromResult(_states.TryGetValue(serviceName, out var state) ? state : ServiceRuntimeState.Missing);

        public async Task<ServiceStartWaitResult> StartAndWaitRunningAsync(string serviceName, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            if (_startGate != null)
                await _startGate.WaitAsync(cancellationToken).ConfigureAwait(false);

            StartedOrder.Enqueue(serviceName);

            if (_timedOut.Contains(serviceName))
                return new ServiceStartWaitResult(ReachedRunning: false, TimedOut: true, $"Timed out starting '{serviceName}'.");

            _states[serviceName] = ServiceRuntimeState.Running;
            return new ServiceStartWaitResult(ReachedRunning: true, TimedOut: false);
        }
    }

    private sealed class FakeProcessLauncher : IProcessLauncher
    {
        private int _launchCount;
        public int LaunchCount => Volatile.Read(ref _launchCount);

        public Task<ProcessLaunchResult> LaunchAsync(
            string executablePath,
            string arguments,
            string? workingDirectory,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _launchCount);
            return Task.FromResult(new ProcessLaunchResult(Started: true, ProcessId: 4242));
        }
    }
}

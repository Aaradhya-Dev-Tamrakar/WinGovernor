using System.Text.Json;
using System.Windows;
using WinGovernor.Models;
using WinGovernor.Services;
using WinGovernor.Services.StartupOrchestration;
using WinGovernor.Views;

namespace WinGovernor.Tests;

public sealed class StartupOrchestrationUiTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"WinGovernor.StartupUiTests.{Guid.NewGuid():N}");

    public StartupOrchestrationUiTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private static StartupEntry MakeEligibleEntry(string id, string name = "Vendor App") => new()
    {
        EntryId = id,
        DisplayName = name,
        Source = StartupEntrySource.RegistryRunCurrentUser,
        Location = $@"HKCU\Software\Microsoft\Windows\CurrentVersion\Run\{name}",
        Command = @"C:\Apps\Vendor.exe",
        Eligibility = StartupEligibility.Eligible,
        ProtectionReason = StartupProtectionReason.None,
    };

    private static StartupEntry MakeProtectedEntry(string id, string name = "WinDefend") => new()
    {
        EntryId = id,
        DisplayName = name,
        Source = StartupEntrySource.WindowsService,
        Location = $@"HKLM\SYSTEM\CurrentControlSet\Services\{name}",
        Command = @"C:\ProgramData\Defender\MsMpEng.exe",
        ServiceName = name,
        ServiceStartType = ServiceStartupType.Automatic,
        Eligibility = StartupEligibility.Protected,
        ProtectionReason = StartupProtectionReason.SecuritySoftware,
        ForcedDecision = StartupDecision.LeaveUnderWindowsControl,
    };

    [Fact]
    public void ReviewGate_blocks_plan_when_eligible_row_is_undecided()
    {
        var eligible = MakeEligibleEntry("run:HKCU:ChatApp", "ChatApp");
        var protectedEntry = MakeProtectedEntry("service:WinDefend");
        var inventory = new StartupInventorySnapshot(DateTimeOffset.UtcNow, [eligible, protectedEntry]);

        var rows = new[]
        {
            new StartupEntryRow(eligible, StartupDecision.Undecided),
            new StartupEntryRow(protectedEntry, StartupDecision.OnDemand), // must be ignored/locked
        };

        Assert.False(rows[1].IsEditable);
        Assert.Equal(StartupDecision.LeaveUnderWindowsControl, rows[1].Decision);

        var plan = StartupAndTweaksView.BuildProfilePlan(rows);
        var validation = new StartupReviewGate().Validate(inventory, plan);

        Assert.False(validation.IsValid);
        Assert.Equal(["run:HKCU:ChatApp"], validation.UndecidedEntryIds);
        Assert.Empty(validation.ProtectedOverrideEntryIds);
    }

    [Fact]
    public void ReviewGate_passes_when_all_eligible_rows_have_explicit_decisions()
    {
        var eligible = MakeEligibleEntry("run:HKCU:ChatApp", "ChatApp");
        var protectedEntry = MakeProtectedEntry("service:WinDefend");
        var inventory = new StartupInventorySnapshot(DateTimeOffset.UtcNow, [eligible, protectedEntry]);

        var rows = new[]
        {
            new StartupEntryRow(eligible, StartupDecision.OnDemand),
            new StartupEntryRow(protectedEntry, StartupDecision.LeaveUnderWindowsControl),
        };

        Assert.Equal(Visibility.Visible, rows[0].CanLaunchOnDemand);
        Assert.Equal(Visibility.Collapsed, rows[1].CanLaunchOnDemand);

        var plan = StartupAndTweaksView.BuildProfilePlan(rows);
        var validation = new StartupReviewGate().Validate(inventory, plan);

        Assert.True(validation.IsValid);
        Assert.Empty(validation.Errors);
    }

    [Theory]
    [InlineData(new[] { "--launch-managed", "app-1" }, true, "app-1")]
    [InlineData(new[] { "--LAUNCH-MANAGED", "service:VendorSvc" }, true, "service:VendorSvc")]
    [InlineData(new[] { "--launch-managed=app-2" }, true, "app-2")]
    [InlineData(new[] { "--launch-managed=\"app-3\"" }, true, "app-3")]
    [InlineData(new[] { "--launch-managed" }, false, "")]
    [InlineData(new[] { "--launch-managed", "--quiet" }, false, "")]
    [InlineData(new[] { "--launch-managed=" }, false, "")]
    [InlineData(new[] { "--other" }, false, "")]
    public void TryParseLaunchManagedArg_handles_expected_formats(string[] args, bool expectedOk, string expectedId)
    {
        bool ok = Program.TryParseLaunchManagedArg(args, out string parsedId);
        Assert.Equal(expectedOk, ok);
        Assert.Equal(expectedId, parsedId);
    }

    [Fact]
    public void RunLaunchManaged_returns_2_when_profile_missing()
    {
        int code = Program.RunLaunchManaged("missing-id", launcher: null, profileResolver: _ => null);
        Assert.Equal(2, code);
    }

    [Fact]
    public void RunLaunchManaged_returns_0_on_success_and_3_when_paused_for_conflict()
    {
        var profile = new OnDemandLaunchProfile(
            ProfileId: "vendor-suite",
            AppName: "Vendor Suite",
            ExecutablePath: @"C:\Apps\Vendor.exe",
            ManagedEntryIds: ["service:VendorSvc"]);

        var store = new InMemorySnapshotStore();
        var launcher = new OnDemandDependencyLauncher(
            new FakeServiceControl(),
            new FakeProcessLauncher(started: true, pid: 4242),
            store);

        Assert.Equal(0, Program.RunLaunchManaged("vendor-suite", launcher, _ => profile));

        store.Save(new StartupOrchestrationSnapshot
        {
            SnapshotId = "snap-1",
            ProfileId = "user-reviewed",
            PausedEntryIds = ["service:VendorSvc"],
        });

        Assert.Equal(3, Program.RunLaunchManaged("vendor-suite", launcher, _ => profile));
    }

    [Fact]
    public void ResolveDefaultProfile_matches_profile_id_and_managed_entry_id()
    {
        string path = Path.Combine(_tempDir, "profiles.json");
        var profiles = new[]
        {
            new OnDemandLaunchProfile(
                ProfileId: "cad-suite",
                AppName: "CAD Suite",
                ExecutablePath: @"C:\Apps\CAD.exe",
                ManagedEntryIds: ["service:CadLicenseSvc"]),
        };
        File.WriteAllText(path, JsonSerializer.Serialize(profiles));

        Assert.NotNull(Program.ResolveDefaultProfile("cad-suite", path));
        Assert.NotNull(Program.ResolveDefaultProfile("service:CadLicenseSvc", path));
        Assert.Null(Program.ResolveDefaultProfile("unknown", path));
    }

    [Fact]
    public void Uninstaller_restores_startup_snapshot_and_clears_when_all_succeed()
    {
        var snapshotPath = Path.Combine(_tempDir, "startup-orchestration-snapshot.json");
        var store = new FileStartupSnapshotStore(snapshotPath);
        var mutator = new FakeMutator();
        var manager = new StartupSnapshotManager(store, mutator);

        var entry = MakeEligibleEntry("run:HKCU:Tool", "Tool");
        var inventory = new StartupInventorySnapshot(DateTimeOffset.UtcNow, [entry]);
        var plan = new StartupProfilePlan("p1", "P1", new Dictionary<string, StartupDecision> { [entry.EntryId] = StartupDecision.OnDemand });

        Assert.True(manager.ApplyProfile(inventory, plan).Succeeded);
        Assert.True(File.Exists(snapshotPath));

        var recovery = Uninstaller.RestoreStartupOrchestrationSnapshot(manager);
        Assert.True(recovery.Succeeded);
        Assert.Equal(["run:HKCU:Tool"], recovery.RestoredEntryIds);
        Assert.False(Uninstaller.ShouldPreserveSnapshotFile(recovery));
        Assert.False(File.Exists(snapshotPath));
    }

    [Fact]
    public void Uninstaller_preserves_snapshot_file_when_restore_partially_fails()
    {
        var snapshotPath = Path.Combine(_tempDir, "startup-orchestration-snapshot.json");
        var otherFile = Path.Combine(_tempDir, "prefs.json");
        File.WriteAllText(otherFile, "{}");

        var store = new FileStartupSnapshotStore(snapshotPath);
        var mutator = new FakeMutator(failRestoreIds: ["run:HKCU:Locked"]);
        var manager = new StartupSnapshotManager(store, mutator);

        var okEntry = MakeEligibleEntry("run:HKCU:Ok", "Ok");
        var failEntry = MakeEligibleEntry("run:HKCU:Locked", "Locked");
        var inventory = new StartupInventorySnapshot(DateTimeOffset.UtcNow, [okEntry, failEntry]);
        var plan = new StartupProfilePlan("p1", "P1", new Dictionary<string, StartupDecision>
        {
            [okEntry.EntryId] = StartupDecision.OnDemand,
            [failEntry.EntryId] = StartupDecision.OnDemand,
        });

        Assert.True(manager.ApplyProfile(inventory, plan).Succeeded);

        var recovery = Uninstaller.RestoreStartupOrchestrationSnapshot(manager);
        Assert.False(recovery.Succeeded);
        Assert.Equal(["run:HKCU:Ok"], recovery.RestoredEntryIds);
        Assert.Equal(1, recovery.RetainedRecordCount);
        Assert.True(Uninstaller.ShouldPreserveSnapshotFile(recovery));

        Uninstaller.DeleteDirectoryPreservingFile(_tempDir, Path.GetFileName(snapshotPath));
        Assert.False(File.Exists(otherFile));
        Assert.True(File.Exists(snapshotPath));
    }

    [Fact]
    public void Startup_and_storage_templates_instantiate_without_xaml_parse_exception()
    {
        WpfTestHost.Run(() =>
        {
            ThemeService.Apply(AppTheme.Dark, persist: false);
            var startupView = new StartupAndTweaksView(
                new StartupManagerService(),
                new SystemTweakService());
            var inventory = StartupInventoryService.CreateDefault().CaptureReadOnlyInventory();
            var ic = Assert.IsType<System.Windows.Controls.ItemsControl>(startupView.FindName("IcStartupEntries"));
            var rows = inventory.Entries
                .Take(20)
                .Select(e => new StartupEntryRow(e, e.IsEligible ? StartupDecision.Undecided : StartupDecision.LeaveUnderWindowsControl))
                .ToList();
            if (rows.Count == 0)
            {
                rows.Add(new StartupEntryRow(MakeEligibleEntry("run:HKCU:App1", "App One"), StartupDecision.Undecided));
                rows.Add(new StartupEntryRow(MakeProtectedEntry("svc:WinDefend", "Windows Defender"), StartupDecision.LeaveUnderWindowsControl));
            }
            ic.ItemsSource = rows;

            var host = new System.Windows.Window
            {
                Left = -20000,
                Top = -20000,
                Width = 1000,
                Height = 800,
                ShowActivated = false,
                ShowInTaskbar = false,
                Content = startupView,
            };
            try
            {
                host.Show();
                host.UpdateLayout();
                System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
                    () => { },
                    System.Windows.Threading.DispatcherPriority.ApplicationIdle);

                var storageView = new StorageView();
                host.Content = storageView;
                host.UpdateLayout();
                System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
                    () => { },
                    System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
            finally
            {
                host.Close();
            }
        });
    }

    private sealed class InMemorySnapshotStore : IStartupSnapshotStore
    {
        private StartupOrchestrationSnapshot? _snapshot;
        public StartupOrchestrationSnapshot? Load() => _snapshot;
        public void Save(StartupOrchestrationSnapshot snapshot) => _snapshot = snapshot;
        public void Clear() => _snapshot = null;
    }

    private sealed class FakeMutator(IEnumerable<string>? failRestoreIds = null) : IStartupStateMutator
    {
        private readonly HashSet<string> _failIds = new(failRestoreIds ?? [], StringComparer.OrdinalIgnoreCase);

        public void ApplyDecision(StartupEntry entry, StartupDecision decision) { }

        public void RestoreOriginal(StartupOriginalState original)
        {
            if (_failIds.Contains(original.EntryId))
                throw new InvalidOperationException("Access denied");
        }
    }

    private sealed class FakeServiceControl : IServiceControlAdapter
    {
        public Task<ServiceRuntimeState> GetStateAsync(string serviceName, CancellationToken cancellationToken = default) =>
            Task.FromResult(ServiceRuntimeState.Running);

        public Task<ServiceStartWaitResult> StartAndWaitRunningAsync(string serviceName, TimeSpan timeout, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ServiceStartWaitResult(true, false));
    }

    private sealed class FakeProcessLauncher(bool started, int? pid = null) : IProcessLauncher
    {
        public Task<ProcessLaunchResult> LaunchAsync(string executablePath, string arguments, string? workingDirectory, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProcessLaunchResult(started, pid));
    }
}

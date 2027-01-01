using System.Text.Json;
using WinGovernor.Models;
using WinGovernor.Services.StartupOrchestration;

namespace WinGovernor.Tests;

public sealed class StartupOrchestrationV2Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"WinGovernor.StartupV2.{Guid.NewGuid():N}");

    public StartupOrchestrationV2Tests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData(new[] { "--restore-startup" }, true)]
    [InlineData(new[] { "--RESTORE-STARTUP" }, true)]
    [InlineData(new[] { "--restore-startup=true" }, false)]
    [InlineData(new[] { "--launch-managed", "app" }, false)]
    public void RestoreStartupFlag_accepts_only_standalone_flag(string[] args, bool expected)
    {
        Assert.Equal(expected, Program.HasRestoreStartupFlag(args));
    }

    [Fact]
    public void RunRestoreStartup_returns_zero_for_empty_or_restored_snapshot()
    {
        Assert.Equal(0, Program.RunRestoreStartup(new StartupSnapshotManager(
            new MemorySnapshotStore(),
            new RecordingMutator())));

        var store = new MemorySnapshotStore(SnapshotWithOneOriginal());
        Assert.Equal(0, Program.RunRestoreStartup(new StartupSnapshotManager(store, new RecordingMutator())));
        Assert.Null(store.Load());
    }

    [Fact]
    public void RunRestoreStartup_returns_one_and_retains_failed_recovery_records()
    {
        var store = new MemorySnapshotStore(SnapshotWithOneOriginal());
        int exitCode = Program.RunRestoreStartup(new StartupSnapshotManager(store, new RecordingMutator(fail: true)));

        Assert.Equal(1, exitCode);
        Assert.Single(store.Load()!.Originals);
    }

    [Fact]
    public void Packaged_startup_tasks_are_protected_and_left_under_windows_control()
    {
        var entry = new StartupProtectionPolicy().Classify(new RawStartupEntry
        {
            EntryId = "packaged:sample",
            DisplayName = "Sample task",
            Source = StartupEntrySource.PackagedStartupTask,
            Location = @"HKCU\Software\...\State\Sample",
        });

        Assert.Equal(StartupEligibility.Protected, entry.Eligibility);
        Assert.Equal(StartupDecision.LeaveUnderWindowsControl, entry.ForcedDecision);
    }

    [Fact]
    public void StartupShortcutGenerator_validates_profile_fields_and_paths()
    {
        string executable = CreateExecutable();
        Assert.Throws<ArgumentException>(() => StartupShortcutGenerator.ValidateProfile(
            new OnDemandLaunchProfile("", "Sample", executable)));
        Assert.Throws<ArgumentException>(() => StartupShortcutGenerator.ValidateProfile(
            new OnDemandLaunchProfile("sample", "Bad\nName", executable)));
        Assert.Throws<ArgumentException>(() => StartupShortcutGenerator.ValidateProfile(
            new OnDemandLaunchProfile("sample", "Sample", Path.Combine(_root, "..", "missing.exe"))));
        Assert.Throws<ArgumentException>(() => StartupShortcutGenerator.ValidateProfile(
            new OnDemandLaunchProfile("sample", "Sample", Path.Combine(_root, "missing.exe"))));

        StartupShortcutGenerator.ValidateProfile(new OnDemandLaunchProfile("sample", "Sample", executable));
    }

    [Fact]
    public void StartupShortcutGenerator_atomically_upserts_profile_and_writes_managed_wrapper_arguments()
    {
        string executable = CreateExecutable();
        string profilesPath = Path.Combine(_root, "profiles.json");
        string shortcutPath = Path.Combine(_root, "Sample.lnk");
        var writer = new RecordingShortcutWriter();
        var generator = new StartupShortcutGenerator(
            profilesPath,
            writer,
            Path.Combine(_root, "WinGovernor.exe"));

        generator.CreateShortcut(new OnDemandLaunchProfile("sample-id", "Sample", executable), shortcutPath);
        generator.CreateShortcut(new OnDemandLaunchProfile("sample-id", "Updated Sample", executable), shortcutPath);

        var profiles = JsonSerializer.Deserialize<List<OnDemandLaunchProfile>>(
            File.ReadAllText(profilesPath),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(profiles);
        Assert.Single(profiles);
        Assert.Equal("Updated Sample", profiles[0].AppName);
        Assert.Equal(shortcutPath, writer.ShortcutPath);
        Assert.Equal(Path.Combine(_root, "WinGovernor.exe"), writer.TargetPath);
        Assert.Equal("--launch-managed \"sample-id\"", writer.Arguments);
        Assert.Equal(_root, writer.WorkingDirectory);
        Assert.Empty(Directory.EnumerateFiles(_root, "profiles.json.tmp.*"));
    }

    private string CreateExecutable()
    {
        string path = Path.Combine(_root, "Sample.exe");
        File.WriteAllText(path, "test");
        return path;
    }

    private static StartupOrchestrationSnapshot SnapshotWithOneOriginal() => new()
    {
        SnapshotId = "snapshot",
        ProfileId = "reviewed",
        CreatedAtUtc = DateTimeOffset.UtcNow,
        UpdatedAtUtc = DateTimeOffset.UtcNow,
        Originals = new List<StartupOriginalState>
        {
            new()
            {
                EntryId = "run:sample",
                Source = StartupEntrySource.RegistryRunCurrentUser,
                Location = @"HKCU\Run\Sample",
                OriginalEnabled = true,
                CapturedAtUtc = DateTimeOffset.UtcNow,
            },
        },
    };

    private sealed class MemorySnapshotStore(StartupOrchestrationSnapshot? snapshot = null) : IStartupSnapshotStore
    {
        private StartupOrchestrationSnapshot? _snapshot = snapshot;
        public StartupOrchestrationSnapshot? Load() => _snapshot;
        public void Save(StartupOrchestrationSnapshot value) => _snapshot = value;
        public void Clear() => _snapshot = null;
    }

    private sealed class RecordingMutator(bool fail = false) : IStartupStateMutator
    {
        public void ApplyDecision(StartupEntry entry, StartupDecision decision) { }
        public void RestoreOriginal(StartupOriginalState original)
        {
            if (fail)
                throw new InvalidOperationException("restore failed");
        }
    }

    private sealed class RecordingShortcutWriter : IShortcutWriter
    {
        public string? ShortcutPath { get; private set; }
        public string? TargetPath { get; private set; }
        public string? Arguments { get; private set; }
        public string? WorkingDirectory { get; private set; }

        public void Write(string shortcutPath, string targetPath, string arguments, string workingDirectory)
        {
            ShortcutPath = shortcutPath;
            TargetPath = targetPath;
            Arguments = arguments;
            WorkingDirectory = workingDirectory;
        }
    }
}

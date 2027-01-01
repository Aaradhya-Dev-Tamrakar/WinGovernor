using System.Diagnostics;
using Microsoft.Win32;
using WinGovernor.Services;

namespace WinGovernor.Tests;

public sealed class UninstallerTests : IDisposable
{
    private readonly string _keyPath = $@"Software\WinGovernor.Tests\{Guid.NewGuid():N}";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"wg uninstall {Guid.NewGuid():N}");
    private string Exe => Path.Combine(_dir, "WinGovernor.exe");

    public UninstallerTests()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(Exe, new byte[4096]);
    }

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(_keyPath, throwOnMissingSubKey: false);
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void An_update_refreshes_the_entry_but_keeps_the_install_date()
    {
        Uninstaller.WriteEntry(Registry.CurrentUser, _keyPath, Exe, new Version(2, 6, 1, 0));
        using var key = Registry.CurrentUser.OpenSubKey(_keyPath, writable: true)!;
        Assert.Equal("WinGovernor", key.GetValue("DisplayName"));
        Assert.Equal("2.6.1", key.GetValue("DisplayVersion"));
        Assert.Equal(4, key.GetValue("EstimatedSize"));
        Assert.Equal($"\"{Exe}\" --uninstall", key.GetValue("UninstallString"));
        Assert.Equal($"\"{Exe}\" --uninstall --quiet", key.GetValue("QuietUninstallString"));
        Assert.Equal("https://aaradhyadt.github.io/WinGovernor/", key.GetValue("URLInfoAbout"));

        key.SetValue("InstallDate", "20200101");
        Uninstaller.WriteEntry(Registry.CurrentUser, _keyPath, Exe, new Version(2, 7, 0, 12));
        Assert.Equal("2.7.0.12", key.GetValue("DisplayVersion"));
        Assert.Equal("20200101", key.GetValue("InstallDate"));
    }

    [Fact]
    public void A_copy_that_is_not_installed_adds_no_entry()
    {
        const string entry = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\WinGovernor";
        string? Version() { using var key = Registry.LocalMachine.OpenSubKey(entry); return key?.GetValue("DisplayVersion") as string; }
        string? before = Version();
        Uninstaller.Register(); // the test host is not the installed exe
        Assert.Equal(before, Version());
    }

    [Fact]
    public void The_entry_stays_until_the_exe_is_gone()
    {
        Uninstaller.WriteEntry(Registry.CurrentUser, _keyPath, Exe, new Version(2, 6, 1, 0));
        bool Listed() { using var key = Registry.CurrentUser.OpenSubKey(_keyPath); return key != null; }

        Process cleanup;
        using (File.Open(Exe, FileMode.Open, FileAccess.Read, FileShare.Read)) // in use, like a running exe
        {
            cleanup = Process.Start(Uninstaller.CleanupCommand(Exe, $@"HKCU\{_keyPath}"))!;
            Assert.False(cleanup.WaitForExit(2500));
            Assert.True(File.Exists(Exe));
            Assert.True(Listed());
        }

        using (cleanup) Assert.True(cleanup.WaitForExit(20000));
        Assert.False(Directory.Exists(_dir));
        Assert.False(Listed());
    }

    [Fact]
    public void ShortcutsToRemove_picks_only_matching_targets()
    {
        string other = Path.Combine(_dir, "Other.exe");
        File.WriteAllBytes(other, new byte[128]);
        string matchLnk = Path.Combine(_dir, "WinGovernor.lnk");
        string otherLnk = Path.Combine(_dir, "Other.lnk");
        ShellShortcuts.CreateOrUpdate(matchLnk, Exe, _dir);
        ShellShortcuts.CreateOrUpdate(otherLnk, other, _dir);

        var found = Uninstaller.ShortcutsToRemove([_dir, Path.Combine(_dir, "missing")], Exe).ToList();
        Assert.Equal([matchLnk], found);
    }

    [Fact]
    public void CanDeleteMachineAppKey_keeps_key_when_retired_original_exists()
    {
        using (var originals = Registry.CurrentUser.CreateSubKey($@"{_keyPath}\Originals"))
            originals.SetValue("RetiredTweakId", "[]", RegistryValueKind.String);

        Assert.False(Uninstaller.CanDeleteMachineAppKey(Registry.CurrentUser, _keyPath, pausedServiceCount: 0));
    }

    [Fact]
    public void CanDeleteMachineAppKey_keeps_key_when_paused_services_exist()
    {
        Assert.False(Uninstaller.CanDeleteMachineAppKey(Registry.CurrentUser, _keyPath, pausedServiceCount: 1));
    }

    [Fact]
    public void CanDeleteMachineAppKey_allows_delete_when_originals_missing_or_empty()
    {
        Assert.True(Uninstaller.CanDeleteMachineAppKey(Registry.CurrentUser, _keyPath, pausedServiceCount: 0));
        using (Registry.CurrentUser.CreateSubKey($@"{_keyPath}\Originals")) { }
        Assert.True(Uninstaller.CanDeleteMachineAppKey(Registry.CurrentUser, _keyPath, pausedServiceCount: 0));
    }

    [Fact]
    public void WriteEntry_sets_all_required_programs_and_features_fields()
    {
        Uninstaller.WriteEntry(Registry.CurrentUser, _keyPath, Exe, new Version(2, 7, 0, 0));
        using var key = Registry.CurrentUser.OpenSubKey(_keyPath)!;

        Assert.Equal("WinGovernor", key.GetValue("DisplayName"));
        Assert.Equal(Exe, key.GetValue("DisplayIcon"));
        Assert.Equal("2.7.0", key.GetValue("DisplayVersion"));
        Assert.Equal("Aaradhya Dev Tamrakar", key.GetValue("Publisher"));
        Assert.Equal(_dir, key.GetValue("InstallLocation"));
        Assert.Equal(4, key.GetValue("EstimatedSize"));
        Assert.Equal($"\"{Exe}\" --uninstall", key.GetValue("UninstallString"));
        Assert.Equal($"\"{Exe}\" --uninstall --quiet", key.GetValue("QuietUninstallString"));
        Assert.Equal("https://aaradhyadt.github.io/WinGovernor/", key.GetValue("URLInfoAbout"));
        Assert.Equal(1, key.GetValue("NoModify"));
        Assert.Equal(1, key.GetValue("NoRepair"));
        string? installDate = key.GetValue("InstallDate") as string;
        Assert.NotNull(installDate);
        Assert.Equal(8, installDate.Length);
        Assert.All(installDate, c => Assert.True(char.IsDigit(c)));
    }

    [Fact]
    public void Run_returns_exit_code_2_for_non_managed_executable_in_quiet_mode()
    {
        // The test runner is not located under Program Files\WinGovernor\WinGovernor.exe.
        Assert.Equal(2, Uninstaller.Run(quiet: true));
    }

    [Fact]
    public void CleanupCommand_uses_system_cmd_without_window()
    {
        ProcessStartInfo psi = Uninstaller.CleanupCommand(Exe, $@"HKCU\{_keyPath}");

        Assert.Equal(Path.Combine(Environment.SystemDirectory, "cmd.exe"), psi.FileName);
        Assert.Equal(Environment.SystemDirectory, psi.WorkingDirectory);
        Assert.True(psi.CreateNoWindow);
        Assert.False(psi.UseShellExecute);
        Assert.Contains(Exe, psi.Arguments, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($@"HKCU\{_keyPath}", psi.Arguments, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Startup_snapshot_store_path_targets_ProgramData_not_LocalAppData()
    {
        string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        Assert.StartsWith(Path.Combine(programData, "WinGovernor"), Program.DefaultStartupDataDirectory, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(Program.DefaultStartupDataDirectory, Program.DefaultStartupSnapshotPath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DeleteDirectoryPreservingFile_keeps_snapshot_and_removes_other_files_and_subdirectories()
    {
        string targetDir = Path.Combine(_dir, "data");
        string subDir = Path.Combine(targetDir, "logs");
        Directory.CreateDirectory(subDir);
        string snapshotFile = Path.Combine(targetDir, "startup-orchestration-snapshot.json");
        string otherFile = Path.Combine(targetDir, "other.json");
        string logFile = Path.Combine(subDir, "app.log");
        File.WriteAllText(snapshotFile, "{}");
        File.WriteAllText(otherFile, "{}");
        File.WriteAllText(logFile, "log");

        Uninstaller.DeleteDirectoryPreservingFile(targetDir, Path.GetFileName(snapshotFile));

        Assert.True(File.Exists(snapshotFile));
        Assert.False(File.Exists(otherFile));
        Assert.False(Directory.Exists(subDir));
    }
}

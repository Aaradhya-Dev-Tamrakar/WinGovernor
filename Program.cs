using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.ServiceProcess;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using WinGovernor.Models;
using WinGovernor.Services.StartupOrchestration;
using WinGovernor.Services.Storage;

namespace WinGovernor
{
    public static class Program
    {
        internal const string LaunchManagedArgument = "--launch-managed";

        private static readonly JsonSerializerOptions ProfileJsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
        };

        internal static string DefaultStartupSnapshotPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WinGovernor", "startup-orchestration-snapshot.json");

        internal static string DefaultStartupProfilesPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WinGovernor", "startup-orchestration-profiles.json");

        [STAThread]
        public static int Main(string[] args)
        {
            if (Array.Exists(args, static arg =>
                string.Equals(arg, StorageInventoryWorker.WorkerArgument, StringComparison.OrdinalIgnoreCase)))
            {
                return StorageInventoryWorker.RunFromStdIo();
            }

            if (HasLaunchManagedFlag(args))
            {
                if (!TryParseLaunchManagedArg(args, out string entryId))
                {
                    Console.Error.WriteLine($"launch failed: missing entryId for {LaunchManagedArgument}");
                    return 2;
                }

                return RunLaunchManaged(entryId);
            }

            var app = new App();
            app.InitializeComponent();
            return app.Run();
        }

        internal static bool HasLaunchManagedFlag(string[]? args) =>
            args != null && Array.Exists(args, static arg =>
                string.Equals(arg, LaunchManagedArgument, StringComparison.OrdinalIgnoreCase) ||
                arg.StartsWith(LaunchManagedArgument + "=", StringComparison.OrdinalIgnoreCase));

        internal static bool TryParseLaunchManagedArg(string[]? args, out string entryId)
        {
            entryId = string.Empty;
            if (args == null || args.Length == 0)
                return false;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (string.Equals(arg, LaunchManagedArgument, StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 >= args.Length)
                        return false;

                    string candidate = args[i + 1].Trim();
                    if (string.IsNullOrEmpty(candidate) || candidate.StartsWith("--", StringComparison.Ordinal))
                        return false;

                    entryId = candidate;
                    return true;
                }

                if (arg.StartsWith(LaunchManagedArgument + "=", StringComparison.OrdinalIgnoreCase))
                {
                    string candidate = arg[(LaunchManagedArgument.Length + 1)..].Trim().Trim('"');
                    if (string.IsNullOrEmpty(candidate))
                        return false;

                    entryId = candidate;
                    return true;
                }
            }

            return false;
        }

        internal static int RunLaunchManaged(
            string entryId,
            OnDemandDependencyLauncher? launcher = null,
            Func<string, OnDemandLaunchProfile?>? profileResolver = null)
        {
            if (string.IsNullOrWhiteSpace(entryId))
            {
                Console.Error.WriteLine("launch failed: entryId is empty");
                return 2;
            }

            try
            {
                OnDemandLaunchProfile? profile = profileResolver != null
                    ? profileResolver(entryId)
                    : ResolveDefaultProfile(entryId);

                if (profile == null)
                {
                    Console.Error.WriteLine($"launch failed: profile not found for '{entryId}'");
                    return 2;
                }

                var activeLauncher = launcher ?? new OnDemandDependencyLauncher(
                    new WindowsServiceControlAdapter(),
                    new WindowsProcessLauncher(),
                    new FileStartupSnapshotStore(DefaultStartupSnapshotPath));

                OnDemandLaunchResult result = activeLauncher.LaunchAsync(profile).GetAwaiter().GetResult();
                if (result.Succeeded)
                    return 0;

                Console.Error.WriteLine($"launch failed: {result.FailureKind} ({result.FailingStep})");
                return result.FailureKind == OnDemandLaunchFailureKind.PausedDueToConflict ? 3 : 1;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"launch failed: {ex.GetType().Name}");
                return 1;
            }
        }

        internal static OnDemandLaunchProfile? ResolveDefaultProfile(string entryId, string? profilesPath = null)
        {
            string path = profilesPath ?? DefaultStartupProfilesPath;
            if (!File.Exists(path))
                return null;

            string json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json))
                return null;

            var profiles = JsonSerializer.Deserialize<List<OnDemandLaunchProfile>>(json, ProfileJsonOptions);
            if (profiles == null || profiles.Count == 0)
                return null;

            return profiles.FirstOrDefault(p =>
                string.Equals(p.ProfileId, entryId, StringComparison.OrdinalIgnoreCase) ||
                (p.ManagedEntryIds != null &&
                 p.ManagedEntryIds.Any(id => string.Equals(id, entryId, StringComparison.OrdinalIgnoreCase))));
        }

        internal sealed class WindowsServiceControlAdapter : IServiceControlAdapter
        {
            public Task<ServiceRuntimeState> GetStateAsync(string serviceName, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}", writable: false);
                    if (key == null)
                        return Task.FromResult(ServiceRuntimeState.Missing);

                    if (key.GetValue("Start") is int start && start == 4)
                        return Task.FromResult(ServiceRuntimeState.Disabled);

                    using var sc = new ServiceController(serviceName);
                    return Task.FromResult(sc.Status switch
                    {
                        ServiceControllerStatus.Running => ServiceRuntimeState.Running,
                        ServiceControllerStatus.StartPending => ServiceRuntimeState.StartPending,
                        ServiceControllerStatus.StopPending => ServiceRuntimeState.StopPending,
                        ServiceControllerStatus.Paused => ServiceRuntimeState.Paused,
                        _ => ServiceRuntimeState.Stopped,
                    });
                }
                catch (InvalidOperationException)
                {
                    return Task.FromResult(ServiceRuntimeState.Missing);
                }
            }

            public Task<ServiceStartWaitResult> StartAndWaitRunningAsync(
                string serviceName,
                TimeSpan timeout,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    using var sc = new ServiceController(serviceName);
                    if (sc.Status == ServiceControllerStatus.Running)
                        return Task.FromResult(new ServiceStartWaitResult(true, false));

                    if (sc.Status != ServiceControllerStatus.StartPending)
                        sc.Start();

                    sc.WaitForStatus(ServiceControllerStatus.Running, timeout);
                    return Task.FromResult(new ServiceStartWaitResult(true, false));
                }
                catch (System.ServiceProcess.TimeoutException)
                {
                    return Task.FromResult(new ServiceStartWaitResult(false, true, $"Timed out waiting for '{serviceName}'."));
                }
                catch (Exception ex)
                {
                    return Task.FromResult(new ServiceStartWaitResult(false, false, ex.Message));
                }
            }
        }

        internal sealed class WindowsProcessLauncher : IProcessLauncher
        {
            public Task<ProcessLaunchResult> LaunchAsync(
                string executablePath,
                string arguments,
                string? workingDirectory,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = executablePath,
                        Arguments = arguments ?? string.Empty,
                        WorkingDirectory = !string.IsNullOrWhiteSpace(workingDirectory)
                            ? workingDirectory
                            : (Path.GetDirectoryName(executablePath) ?? string.Empty),
                        UseShellExecute = false,
                    };

                    using var proc = Process.Start(psi);
                    if (proc == null)
                        return Task.FromResult(new ProcessLaunchResult(false, null, "Process failed to start."));

                    return Task.FromResult(new ProcessLaunchResult(true, proc.Id));
                }
                catch (Exception ex)
                {
                    return Task.FromResult(new ProcessLaunchResult(false, null, ex.Message));
                }
            }
        }

        internal sealed class WindowsStartupStateMutator : IStartupStateMutator
        {
            private const string DisabledSuffix = ".wg-disabled";

            public void ApplyDecision(StartupEntry entry, StartupDecision decision)
            {
                if (decision == StartupDecision.LeaveUnderWindowsControl)
                    return;

                switch (entry.Source)
                {
                    case StartupEntrySource.WindowsService:
                        ApplyServiceDecision(entry.ServiceName, entry.ServiceStartType, entry.IsDelayedAutoStart, decision);
                        break;

                    case StartupEntrySource.RegistryRunCurrentUser:
                    case StartupEntrySource.RegistryRunLocalMachine:
                        ApplyRegistryRunDecision(entry, decision);
                        break;

                    case StartupEntrySource.StartupFolderCurrentUser:
                    case StartupEntrySource.StartupFolderCommon:
                        ApplyStartupFolderDecision(entry, decision);
                        break;

                    case StartupEntrySource.ScheduledTask:
                        ApplyScheduledTaskDecision(entry.Location, decision);
                        break;
                }
            }

            public void RestoreOriginal(StartupOriginalState original)
            {
                switch (original.Source)
                {
                    case StartupEntrySource.WindowsService:
                        RestoreService(original);
                        break;

                    case StartupEntrySource.RegistryRunCurrentUser:
                    case StartupEntrySource.RegistryRunLocalMachine:
                        RestoreRegistryRun(original);
                        break;

                    case StartupEntrySource.StartupFolderCurrentUser:
                    case StartupEntrySource.StartupFolderCommon:
                        RestoreStartupFolder(original);
                        break;

                    case StartupEntrySource.ScheduledTask:
                        SetScheduledTaskEnabled(original.Location, original.OriginalEnabled);
                        break;
                }
            }

            private static void ApplyServiceDecision(
                string? serviceName,
                ServiceStartupType currentStartType,
                bool currentlyDelayed,
                StartupDecision decision)
            {
                if (string.IsNullOrWhiteSpace(serviceName))
                    throw new InvalidOperationException("Service name is missing.");

                if (decision == StartupDecision.OnDemand)
                {
                    SetServiceStartType(serviceName, ServiceStartupType.Manual, delayed: false);
                }
                else if (decision == StartupDecision.StartAutomatically)
                {
                    var target = currentStartType is ServiceStartupType.Automatic or ServiceStartupType.AutomaticDelayed
                        ? currentStartType
                        : ServiceStartupType.Automatic;
                    SetServiceStartType(serviceName, target, currentlyDelayed);
                }
            }

            private static void RestoreService(StartupOriginalState original)
            {
                if (string.IsNullOrWhiteSpace(original.ServiceName))
                    throw new InvalidOperationException("Service name is missing in snapshot.");

                SetServiceStartType(original.ServiceName, original.OriginalServiceStartType, original.OriginalDelayedAutoStart);
            }

            private static void SetServiceStartType(string serviceName, ServiceStartupType startType, bool delayed)
            {
                string mode = startType switch
                {
                    ServiceStartupType.AutomaticDelayed => "delayed-auto",
                    ServiceStartupType.Automatic => delayed ? "delayed-auto" : "auto",
                    ServiceStartupType.Manual => "demand",
                    ServiceStartupType.Disabled => "disabled",
                    _ => throw new InvalidOperationException($"Unsupported service start type '{startType}'."),
                };

                RunTool("sc.exe", $"config \"{serviceName}\" start= {mode}");
            }

            private static void ApplyRegistryRunDecision(StartupEntry entry, StartupDecision decision)
            {
                if (!TrySplitRegistryLocation(entry.Location, out var root, out string subKeyPath, out string valueName))
                    throw new InvalidOperationException($"Unrecognized registry location '{entry.Location}'.");

                using var key = root.CreateSubKey(subKeyPath, writable: true)
                    ?? throw new InvalidOperationException($"Unable to open registry key '{subKeyPath}'.");

                if (decision == StartupDecision.OnDemand)
                {
                    key.DeleteValue(valueName, throwOnMissingValue: false);
                }
                else if (decision == StartupDecision.StartAutomatically)
                {
                    var kind = Enum.TryParse<RegistryValueKind>(entry.RegistryValueKind, out var parsed)
                        ? parsed
                        : RegistryValueKind.String;
                    key.SetValue(valueName, entry.Command, kind);
                }
            }

            private static void RestoreRegistryRun(StartupOriginalState original)
            {
                if (!TrySplitRegistryLocation(original.Location, out var root, out string subKeyPath, out string valueName))
                    throw new InvalidOperationException($"Unrecognized registry location '{original.Location}'.");

                using var key = root.CreateSubKey(subKeyPath, writable: true)
                    ?? throw new InvalidOperationException($"Unable to open registry key '{subKeyPath}'.");

                if (original.OriginalEnabled)
                {
                    var kind = Enum.TryParse<RegistryValueKind>(original.OriginalRegistryValueKind, out var parsed)
                        ? parsed
                        : RegistryValueKind.String;
                    key.SetValue(valueName, original.OriginalCommand, kind);
                }
                else
                {
                    key.DeleteValue(valueName, throwOnMissingValue: false);
                }
            }

            private static void ApplyStartupFolderDecision(StartupEntry entry, StartupDecision decision)
            {
                string activePath = entry.Location;
                string disabledPath = activePath + DisabledSuffix;

                if (decision == StartupDecision.OnDemand)
                {
                    if (File.Exists(activePath))
                        File.Move(activePath, disabledPath, overwrite: true);
                }
                else if (decision == StartupDecision.StartAutomatically)
                {
                    if (File.Exists(disabledPath) && !File.Exists(activePath))
                        File.Move(disabledPath, activePath, overwrite: false);
                }
            }

            private static void RestoreStartupFolder(StartupOriginalState original)
            {
                string activePath = original.Location;
                string disabledPath = activePath + DisabledSuffix;

                if (original.OriginalEnabled)
                {
                    if (File.Exists(disabledPath))
                        File.Move(disabledPath, activePath, overwrite: true);
                }
                else
                {
                    if (File.Exists(activePath))
                        File.Move(activePath, disabledPath, overwrite: true);
                }
            }

            private static void ApplyScheduledTaskDecision(string taskPath, StartupDecision decision)
            {
                if (decision == StartupDecision.OnDemand)
                    SetScheduledTaskEnabled(taskPath, false);
                else if (decision == StartupDecision.StartAutomatically)
                    SetScheduledTaskEnabled(taskPath, true);
            }

            private static void SetScheduledTaskEnabled(string taskPath, bool enabled)
            {
                string flag = enabled ? "/enable" : "/disable";
                RunTool("schtasks.exe", $"/change /tn \"{taskPath}\" {flag}");
            }

            private static bool TrySplitRegistryLocation(string location, out RegistryKey root, out string subKeyPath, out string valueName)
            {
                root = Registry.CurrentUser;
                subKeyPath = string.Empty;
                valueName = string.Empty;

                int firstSlash = location.IndexOf('\\');
                int lastSlash = location.LastIndexOf('\\');
                if (firstSlash <= 0 || lastSlash <= firstSlash)
                    return false;

                string hive = location[..firstSlash];
                root = hive.Equals("HKLM", StringComparison.OrdinalIgnoreCase)
                    ? Registry.LocalMachine
                    : hive.Equals("HKCU", StringComparison.OrdinalIgnoreCase)
                        ? Registry.CurrentUser
                        : throw new InvalidOperationException($"Unsupported registry hive '{hive}'.");

                subKeyPath = location[(firstSlash + 1)..lastSlash];
                valueName = location[(lastSlash + 1)..];
                return !string.IsNullOrEmpty(subKeyPath) && !string.IsNullOrEmpty(valueName);
            }

            private static void RunTool(string fileName, string arguments)
            {
                var psi = new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.SystemDirectory, fileName),
                    Arguments = arguments,
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };

                using var proc = Process.Start(psi)
                    ?? throw new InvalidOperationException($"Could not start {fileName}.");
                string stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit(10000);
                if (proc.ExitCode != 0)
                    throw new InvalidOperationException($"{fileName} exited with code {proc.ExitCode}: {stderr.Trim()}");
            }
        }
    }
}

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
        internal const string RestoreStartupArgument = "--restore-startup";

        private static readonly JsonSerializerOptions ProfileJsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
        };

        internal static string DefaultStartupDataDirectory =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "WinGovernor");

        internal static string DefaultStartupSnapshotPath =>
            Path.Combine(DefaultStartupDataDirectory, "startup-orchestration-snapshot.json");

        internal static string DefaultStartupProfilesPath =>
            Path.Combine(DefaultStartupDataDirectory, "startup-orchestration-profiles.json");

        internal static string LegacyStartupSnapshotPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WinGovernor", "startup-orchestration-snapshot.json");

        internal static string LegacyStartupProfilesPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WinGovernor", "startup-orchestration-profiles.json");

        internal static bool HasLegacyStartupSnapshot(string? legacyPath = null, string? protectedPath = null)
        {
            string legacy = legacyPath ?? LegacyStartupSnapshotPath;
            string current = protectedPath ?? DefaultStartupSnapshotPath;
            if (File.Exists(current) || !File.Exists(legacy))
                return false;

            var info = new FileInfo(legacy);
            return (info.Attributes & FileAttributes.ReparsePoint) == 0;
        }

        [STAThread]
        public static int Main(string[] args)
        {
            if (Array.Exists(args, static arg =>
                string.Equals(arg, StorageInventoryWorker.WorkerArgument, StringComparison.OrdinalIgnoreCase)))
            {
                return StorageInventoryWorker.RunFromStdIo();
            }

            if (HasRestoreStartupFlag(args))
                return RunRestoreStartup();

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

        internal static bool HasRestoreStartupFlag(string[]? args) =>
            args != null && Array.Exists(args, static arg =>
                string.Equals(arg, RestoreStartupArgument, StringComparison.OrdinalIgnoreCase));

        internal static int RunRestoreStartup(StartupSnapshotManager? snapshotManager = null)
        {
            try
            {
                var manager = snapshotManager ?? new StartupSnapshotManager(
                    FileStartupSnapshotStore.CreateProtected(DefaultStartupSnapshotPath),
                    new WindowsStartupStateMutator());
                StartupRecoveryResult result = manager.RestoreOriginalStartup();
                if (!result.Succeeded)
                {
                    Console.Error.WriteLine(
                        $"startup restore incomplete: {result.RestoredEntryIds.Count} restored, {result.FailedEntries.Count} failed; {result.RetainedRecordCount} record(s) retained for retry.");
                    return 1;
                }

                Console.Out.WriteLine(result.RestoredEntryIds.Count == 0
                    ? "No active startup snapshot to restore."
                    : $"Startup restore complete: {result.RestoredEntryIds.Count} item(s) restored.");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"startup restore failed: {ex.GetType().Name}");
                return 1;
            }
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
                    FileStartupSnapshotStore.CreateProtected(DefaultStartupSnapshotPath));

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

        internal static OnDemandLaunchProfile? ResolveDefaultProfile(
            string entryId,
            string? profilesPath = null,
            bool? enforceProtectedAcl = null)
        {
            string path = profilesPath ?? DefaultStartupProfilesPath;
            bool enforce = enforceProtectedAcl ?? (profilesPath == null);

            if (enforce)
            {
                if (!StartupOrchestrationStoreSecurity.VerifyProtectedReadableFile(path))
                    return null;
            }
            else
            {
                if (!File.Exists(path))
                    return null;
                StartupOrchestrationStoreSecurity.RejectReparsePoint(new FileInfo(path), "Startup profiles file");
            }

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
                string validatedName = ValidateServiceName(serviceName);
                string mode = startType switch
                {
                    ServiceStartupType.AutomaticDelayed => "delayed-auto",
                    ServiceStartupType.Automatic => delayed ? "delayed-auto" : "auto",
                    ServiceStartupType.Manual => "demand",
                    ServiceStartupType.Disabled => "disabled",
                    _ => throw new InvalidOperationException($"Unsupported service start type '{startType}'."),
                };

                RunTool("sc.exe", ["config", validatedName, "start=", mode]);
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
                string activePath = ValidateStartupFolderFilePath(entry.Location);
                string disabledPath = activePath + DisabledSuffix;
                StartupOrchestrationStoreSecurity.RejectReparsePoint(new FileInfo(disabledPath), "Startup folder disabled target");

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
                string activePath = ValidateStartupFolderFilePath(original.Location);
                string disabledPath = activePath + DisabledSuffix;
                StartupOrchestrationStoreSecurity.RejectReparsePoint(new FileInfo(disabledPath), "Startup folder disabled target");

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
                string validatedPath = ValidateScheduledTaskPath(taskPath);
                string flag = enabled ? "/enable" : "/disable";
                RunTool("schtasks.exe", ["/change", "/tn", validatedPath, flag]);
            }

            internal static string ValidateServiceName(string? serviceName)
            {
                if (string.IsNullOrWhiteSpace(serviceName))
                    throw new ArgumentException("Service name cannot be empty.", nameof(serviceName));

                if (serviceName is "." or "..")
                    throw new ArgumentException($"Invalid service name '{serviceName}'.", nameof(serviceName));

                foreach (char c in serviceName)
                {
                    if (char.IsWhiteSpace(c) || char.IsControl(c) || c is '"' or '\'' or '\\' or '/')
                        throw new ArgumentException($"Service name '{serviceName}' contains disallowed characters.", nameof(serviceName));
                }

                return serviceName;
            }

            internal static string ValidateScheduledTaskPath(string? taskPath)
            {
                if (string.IsNullOrWhiteSpace(taskPath))
                    throw new ArgumentException("Scheduled task path cannot be empty.", nameof(taskPath));

                if (!taskPath.StartsWith('\\') || taskPath.Length < 2 || taskPath.EndsWith('\\'))
                    throw new ArgumentException($"Scheduled task path '{taskPath}' must start with '\\' and name a task.", nameof(taskPath));

                foreach (char c in taskPath)
                {
                    if (char.IsControl(c) || c == '"')
                        throw new ArgumentException($"Scheduled task path '{taskPath}' contains disallowed characters.", nameof(taskPath));
                }

                foreach (string segment in taskPath.Split('\\', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (segment is "." or "..")
                        throw new ArgumentException($"Scheduled task path '{taskPath}' cannot contain traversal segments.", nameof(taskPath));
                }

                return taskPath;
            }

            internal static string ValidateStartupFolderFilePath(string? filePath, IEnumerable<string>? allowedRoots = null)
            {
                if (string.IsNullOrWhiteSpace(filePath))
                    throw new ArgumentException("Startup folder path cannot be empty.", nameof(filePath));

                foreach (char c in filePath)
                {
                    if (char.IsControl(c))
                        throw new ArgumentException("Startup folder path contains control characters.", nameof(filePath));
                }

                string fullPath = Path.GetFullPath(filePath);
                string fileName = Path.GetFileName(fullPath);
                if (string.IsNullOrEmpty(fileName) || fileName.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Startup folder path must reference an active base file name.", nameof(filePath));

                IEnumerable<string> roots = allowedRoots ??
                [
                    Environment.GetFolderPath(Environment.SpecialFolder.Startup),
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup),
                ];

                string? parentDir = Path.GetDirectoryName(fullPath);
                string? matchedRoot = null;
                foreach (string rawRoot in roots)
                {
                    if (string.IsNullOrWhiteSpace(rawRoot))
                        continue;

                    string rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawRoot));
                    string rootPrefix = rootFull + Path.DirectorySeparatorChar;
                    if (fullPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(Path.TrimEndingDirectorySeparator(parentDir ?? string.Empty), rootFull, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedRoot = rootFull;
                        break;
                    }
                }

                if (matchedRoot == null)
                    throw new UnauthorizedAccessException($"Startup folder path '{filePath}' is outside allowed Windows Startup folders.");

                var dirInfo = new DirectoryInfo(matchedRoot);
                while (dirInfo != null)
                {
                    StartupOrchestrationStoreSecurity.RejectReparsePoint(dirInfo, "Startup folder directory");
                    dirInfo = dirInfo.Parent;
                }

                StartupOrchestrationStoreSecurity.RejectReparsePoint(new FileInfo(fullPath), "Startup folder entry");
                return fullPath;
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

            private static string RunTool(string fileName, IReadOnlyList<string> arguments, int timeoutMs = 10000) =>
                RunToolExecutable(Path.Combine(Environment.SystemDirectory, fileName), arguments, timeoutMs);

            internal static string RunToolExecutable(string executablePath, IReadOnlyList<string> arguments, int timeoutMs = 10000)
            {
                var psi = new ProcessStartInfo
                {
                    FileName = executablePath,
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                foreach (string arg in arguments)
                    psi.ArgumentList.Add(arg);

                string toolLabel = Path.GetFileName(executablePath);
                using var proc = Process.Start(psi)
                    ?? throw new InvalidOperationException($"Could not start {toolLabel}.");

                Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync();
                Task<string> stderrTask = proc.StandardError.ReadToEndAsync();

                if (!proc.WaitForExit(timeoutMs))
                {
                    try { proc.Kill(entireProcessTree: true); }
                    catch { }
                    try { proc.WaitForExit(2000); }
                    catch { }
                    throw new System.TimeoutException($"{toolLabel} timed out after {timeoutMs} ms.");
                }

                // Wait briefly for redirected pipes to flush after exit (bounded in case a child inherited them).
                bool drained = Task.WhenAll(stdoutTask, stderrTask).Wait(TimeSpan.FromSeconds(2));
                string stdout = drained && stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : string.Empty;
                string stderr = drained && stderrTask.IsCompletedSuccessfully ? stderrTask.Result : string.Empty;

                if (proc.ExitCode != 0)
                {
                    string detail = !string.IsNullOrWhiteSpace(stderr) ? stderr.Trim() : stdout.Trim();
                    throw new InvalidOperationException(string.IsNullOrEmpty(detail)
                        ? $"{toolLabel} exited with code {proc.ExitCode}."
                        : $"{toolLabel} exited with code {proc.ExitCode}: {detail}");
                }

                return stdout;
            }
        }
    }
}

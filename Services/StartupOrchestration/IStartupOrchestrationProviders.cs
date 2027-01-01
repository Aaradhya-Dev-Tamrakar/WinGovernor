using System;
using System.Collections.Generic;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WinGovernor.Models;

namespace WinGovernor.Services.StartupOrchestration
{
    public interface IWindowsServiceInventoryProvider
    {
        IReadOnlyList<RawStartupEntry> EnumerateAutomaticServices();
    }

    public interface IRegistryRunInventoryProvider
    {
        IReadOnlyList<RawStartupEntry> EnumerateRunEntries();
    }

    public interface IStartupFolderInventoryProvider
    {
        IReadOnlyList<RawStartupEntry> EnumerateStartupFolderEntries();
    }

    public interface IScheduledTaskInventoryProvider
    {
        IReadOnlyList<RawStartupEntry> EnumerateScheduledTasks();
    }

    /// <summary>
    /// Applies and restores startup state mutations. Separated from read-only inventory providers.
    /// </summary>
    public interface IStartupStateMutator
    {
        void ApplyDecision(StartupEntry entry, StartupDecision decision);
        void RestoreOriginal(StartupOriginalState original);
    }

    public interface IStartupSnapshotStore
    {
        StartupOrchestrationSnapshot? Load();
        void Save(StartupOrchestrationSnapshot snapshot);
        void Clear();
    }

    public interface IBootServiceProbe
    {
        bool IsBootServiceRunning();
    }

    public enum ServiceRuntimeState
    {
        Missing,
        Stopped,
        StartPending,
        Running,
        StopPending,
        Paused,
        Disabled,
    }

    public sealed record ServiceStartWaitResult(
        bool ReachedRunning,
        bool TimedOut,
        string? ErrorMessage = null);

    public interface IServiceControlAdapter
    {
        Task<ServiceRuntimeState> GetStateAsync(string serviceName, CancellationToken cancellationToken = default);
        Task<ServiceStartWaitResult> StartAndWaitRunningAsync(string serviceName, TimeSpan timeout, CancellationToken cancellationToken = default);
    }

    public sealed record ProcessLaunchResult(
        bool Started,
        int? ProcessId = null,
        string? ErrorMessage = null);

    public interface IProcessLauncher
    {
        Task<ProcessLaunchResult> LaunchAsync(
            string executablePath,
            string arguments,
            string? workingDirectory,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Enforces Administrator/SYSTEM-only write ACLs and reparse-point rejection for
    /// authoritative startup orchestration files under %ProgramData%\WinGovernor\.
    /// Mirrors <c>ManagedInstall</c> security invariants.
    /// </summary>
    internal static class StartupOrchestrationStoreSecurity
    {
        private const string Administrators = "S-1-5-32-544";
        private const string LocalSystem = "S-1-5-18";
        private const string TrustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

        private const int ModificationRights =
            (int)(FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteAttributes |
            FileSystemRights.WriteExtendedAttributes | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
            FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership) |
            0x40000000 | 0x10000000; // GENERIC_WRITE and GENERIC_ALL

        internal static bool IsRegular(FileSystemInfo entry) =>
            entry.Exists && (entry.Attributes & FileAttributes.ReparsePoint) == 0;

        internal static void RejectReparsePoint(FileSystemInfo entry, string label)
        {
            if (entry.Exists && (entry.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException($"{label} cannot be a reparse point.");
        }

        internal static bool IsTrustedWriter(string? sid) =>
            sid is Administrators or LocalSystem or TrustedInstaller;

        internal static bool IsTrustedOwner(FileSystemSecurity security) =>
            IsTrustedWriter(security.GetOwner(typeof(SecurityIdentifier))?.Value);

        internal static bool IsProtected(FileSystemSecurity security)
        {
            if (!IsTrustedOwner(security))
                return false;

            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType == AccessControlType.Allow &&
                    (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 &&
                    ((int)rule.FileSystemRights & ModificationRights) != 0 &&
                    !IsTrustedWriter(rule.IdentityReference.Value))
                {
                    return false;
                }
            }

            return true;
        }

        internal static bool IsProtectedDirectory(string directoryPath)
        {
            if (string.IsNullOrWhiteSpace(directoryPath))
                return false;

            var directory = new DirectoryInfo(directoryPath);
            return IsRegular(directory) && IsProtected(directory.GetAccessControl());
        }

        internal static bool IsProtectedFile(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                return false;

            var file = new FileInfo(filePath);
            return IsRegular(file) && IsProtected(file.GetAccessControl());
        }

        /// <summary>
        /// Ensures <paramref name="directoryPath"/> exists with Administrators/SYSTEM FullControl
        /// and read-only Users access, rejecting reparse points and untrusted parents or existing ACLs.
        /// </summary>
        internal static void EnsureProtectedDirectory(string directoryPath)
        {
            if (string.IsNullOrWhiteSpace(directoryPath))
                throw new ArgumentException("Directory path cannot be empty.", nameof(directoryPath));

            string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));
            string? parentPath = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrWhiteSpace(parentPath) || !Directory.Exists(parentPath))
                throw new UnauthorizedAccessException("Startup orchestration store parent directory is missing or unsafe.");

            // Reject reparse points along the ancestor chain.
            var ancestor = new DirectoryInfo(parentPath);
            while (ancestor != null)
            {
                RejectReparsePoint(ancestor, "Startup orchestration store ancestor directory");
                ancestor = ancestor.Parent;
            }

            // On Windows, %ProgramData% allows Users to create child folders, so require a trusted owner
            // and no reparse points on the parent, then enforce full write-only protection on our child directory.
            var parentDir = new DirectoryInfo(parentPath);
            if (!IsRegular(parentDir) || !IsTrustedOwner(parentDir.GetAccessControl()))
                throw new UnauthorizedAccessException("Startup orchestration store parent directory owner is untrusted.");

            var directory = new DirectoryInfo(fullPath);
            if (!directory.Exists)
            {
                var security = new DirectorySecurity();
                var administrators = new SecurityIdentifier(Administrators);
                security.SetOwner(administrators);
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                const InheritanceFlags inheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
                security.AddAccessRule(new FileSystemAccessRule(administrators, FileSystemRights.FullControl,
                    inheritance, PropagationFlags.None, AccessControlType.Allow));
                security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(LocalSystem), FileSystemRights.FullControl,
                    inheritance, PropagationFlags.None, AccessControlType.Allow));
                security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                    FileSystemRights.ReadAndExecute, inheritance, PropagationFlags.None, AccessControlType.Allow));
                directory.Create(security);
            }

            if (!IsProtectedDirectory(fullPath))
                throw new UnauthorizedAccessException("Startup orchestration store directory permissions are unsafe.");
        }

        internal static void ProtectFile(string filePath)
        {
            var file = new FileInfo(filePath);
            if (!IsRegular(file))
                throw new UnauthorizedAccessException("Startup orchestration store file is not a regular file.");

            var security = new FileSecurity();
            var administrators = new SecurityIdentifier(Administrators);
            security.SetOwner(administrators);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(administrators, FileSystemRights.FullControl,
                AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(LocalSystem), FileSystemRights.FullControl,
                AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                FileSystemRights.ReadAndExecute, AccessControlType.Allow));
            file.SetAccessControl(security);

            if (!IsProtected(file.GetAccessControl()))
                throw new UnauthorizedAccessException("Startup orchestration store file permissions are unsafe.");
        }

        /// <summary>
        /// Returns false if the directory or file does not yet exist; throws
        /// <see cref="UnauthorizedAccessException"/> if either exists with reparse points or unsafe ACLs.
        /// </summary>
        internal static bool VerifyProtectedReadableFile(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                return false;

            string fullPath = Path.GetFullPath(filePath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                return false;

            if (!IsProtectedDirectory(dir))
                throw new UnauthorizedAccessException("Startup orchestration store directory permissions are unsafe.");

            if (!File.Exists(fullPath))
                return false;

            if (!IsProtectedFile(fullPath))
                throw new UnauthorizedAccessException("Startup orchestration store file permissions are unsafe.");

            return true;
        }
    }

    /// <summary>
    /// File-backed JSON store for startup orchestration snapshots with atomic temp-file replacement
    /// and optional Administrator/SYSTEM ACL enforcement for the authoritative machine store.
    /// </summary>
    public sealed class FileStartupSnapshotStore : IStartupSnapshotStore
    {
        private static readonly JsonSerializerOptions SerializerOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        };

        private readonly string _filePath;
        private readonly bool _enforceProtectedAcl;
        private readonly object _sync = new();

        public FileStartupSnapshotStore(string filePath)
            : this(filePath, enforceProtectedAcl: false)
        {
        }

        public FileStartupSnapshotStore(string filePath, bool enforceProtectedAcl)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                throw new ArgumentException("Snapshot file path cannot be empty.", nameof(filePath));
            _filePath = Path.GetFullPath(filePath);
            _enforceProtectedAcl = enforceProtectedAcl;
        }

        public static FileStartupSnapshotStore CreateProtected(string filePath) =>
            new(filePath, enforceProtectedAcl: true);

        public StartupOrchestrationSnapshot? Load()
        {
            lock (_sync)
            {
                if (_enforceProtectedAcl)
                {
                    if (!StartupOrchestrationStoreSecurity.VerifyProtectedReadableFile(_filePath))
                        return null;
                }
                else
                {
                    if (!File.Exists(_filePath)) return null;
                    StartupOrchestrationStoreSecurity.RejectReparsePoint(new FileInfo(_filePath), "Startup snapshot file");
                }

                string json = File.ReadAllText(_filePath);
                if (string.IsNullOrWhiteSpace(json)) return null;
                return JsonSerializer.Deserialize<StartupOrchestrationSnapshot>(json, SerializerOptions);
            }
        }

        public void Save(StartupOrchestrationSnapshot snapshot)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            lock (_sync)
            {
                string? dir = Path.GetDirectoryName(_filePath);
                if (_enforceProtectedAcl)
                {
                    if (string.IsNullOrEmpty(dir))
                        throw new UnauthorizedAccessException("Startup orchestration store directory is invalid.");

                    StartupOrchestrationStoreSecurity.EnsureProtectedDirectory(dir);
                    if (File.Exists(_filePath) && !StartupOrchestrationStoreSecurity.IsProtectedFile(_filePath))
                        throw new UnauthorizedAccessException("Existing startup snapshot file permissions are unsafe.");
                }
                else
                {
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);

                    if (File.Exists(_filePath))
                        StartupOrchestrationStoreSecurity.RejectReparsePoint(new FileInfo(_filePath), "Startup snapshot file");
                }

                string tempPath = _filePath + $".tmp.{Guid.NewGuid():N}";
                try
                {
                    string json = JsonSerializer.Serialize(snapshot, SerializerOptions);
                    File.WriteAllText(tempPath, json);

                    if (_enforceProtectedAcl)
                        StartupOrchestrationStoreSecurity.ProtectFile(tempPath);

                    File.Move(tempPath, _filePath, overwrite: true);

                    if (_enforceProtectedAcl && !StartupOrchestrationStoreSecurity.IsProtectedFile(_filePath))
                        throw new UnauthorizedAccessException("Saved startup snapshot file permissions are unsafe.");
                }
                finally
                {
                    if (File.Exists(tempPath))
                    {
                        try { File.Delete(tempPath); }
                        catch { }
                    }
                }
            }
        }

        public void Clear()
        {
            lock (_sync)
            {
                if (_enforceProtectedAcl)
                {
                    if (!StartupOrchestrationStoreSecurity.VerifyProtectedReadableFile(_filePath))
                        return;
                }
                else
                {
                    if (!File.Exists(_filePath))
                        return;
                    StartupOrchestrationStoreSecurity.RejectReparsePoint(new FileInfo(_filePath), "Startup snapshot file");
                }

                File.Delete(_filePath);
            }
        }
    }
}

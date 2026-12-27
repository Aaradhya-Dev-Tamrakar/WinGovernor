using System;
using System.Collections.Generic;
using System.IO;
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
    /// File-backed JSON store for startup orchestration snapshots with atomic temp-file replacement.
    /// </summary>
    public sealed class FileStartupSnapshotStore : IStartupSnapshotStore
    {
        private static readonly JsonSerializerOptions SerializerOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        };

        private readonly string _filePath;
        private readonly object _sync = new();

        public FileStartupSnapshotStore(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                throw new ArgumentException("Snapshot file path cannot be empty.", nameof(filePath));
            _filePath = filePath;
        }

        public StartupOrchestrationSnapshot? Load()
        {
            lock (_sync)
            {
                if (!File.Exists(_filePath)) return null;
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
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                string tempPath = _filePath + $".tmp.{Guid.NewGuid():N}";
                try
                {
                    string json = JsonSerializer.Serialize(snapshot, SerializerOptions);
                    File.WriteAllText(tempPath, json);
                    File.Move(tempPath, _filePath, overwrite: true);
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
                if (File.Exists(_filePath))
                    File.Delete(_filePath);
            }
        }
    }
}

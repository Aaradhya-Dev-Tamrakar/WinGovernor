using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using WinGovernor.Models;
using WinGovernor.Native;

namespace WinGovernor.Services
{
    public class RamOptimizerService : IDisposable
    {
        private const double DefaultInUseThreshold = 85.0;
        private const double DefaultStandbyThreshold = 20.0;
        private const double DefaultLowFreeThreshold = 5.0;
        private const double DefaultMinimumStandbyThreshold = 5.0;

        internal enum AutoCleanAction
        {
            None,
            StandbyOnly,
            Full
        }

        private readonly object _timerLock = new();
        private readonly object _settingsLock = new();
        private readonly Microsoft.Win32.RegistryKey _registryRoot;
        private readonly string _registryPath;
        private Timer? _watchdogTimer;
        private bool _disposed;
        private bool? _autoCleanEnabled;
        public bool AutoCleanEnabled
        {
            get
            {
                lock (_settingsLock)
                {
                    if (!_autoCleanEnabled.HasValue)
                    {
                        _autoCleanEnabled = ReadAutoCleanEnabled(() =>
                        {
                            using var key = _registryRoot.OpenSubKey(_registryPath);
                            return key?.GetValue("AutoCleanEnabled");
                        });
                    }
                    return _autoCleanEnabled.Value;
                }
            }
            set
            {
                lock (_settingsLock)
                {
                    _autoCleanEnabled = value;
                    try
                    {
                        using var key = _registryRoot.CreateSubKey(_registryPath);
                        key?.SetValue("AutoCleanEnabled", value ? 1 : 0, Microsoft.Win32.RegistryValueKind.DWord);
                    }
                    catch { }
                }
            }
        }

        internal static bool ReadAutoCleanEnabled(Func<object?> readValue)
        {
            try
            {
                return readValue() is int i ? (i != 0) : true;
            }
            catch
            {
                return true;
            }
        }
        // All triggers are shares of total RAM so they behave the same on 8 GB and 32 GB machines.
        public double AutoCleanThresholdPercent { get; set; } = DefaultInUseThreshold;
        public double AutoCleanStandbyPercent { get; set; } = DefaultStandbyThreshold;
        public double AutoCleanLowFreePercent { get; set; } = DefaultLowFreeThreshold;
        public double AutoCleanMinStandbyPercent { get; set; } = DefaultMinimumStandbyThreshold;

        public bool ShouldAutoClean(MemoryMetrics m) => GetConfiguredAutoCleanAction(m) != AutoCleanAction.None;

        private AutoCleanAction GetConfiguredAutoCleanAction(MemoryMetrics metrics) =>
            GetAutoCleanAction(metrics, AutoCleanThresholdPercent, AutoCleanStandbyPercent,
                AutoCleanLowFreePercent, AutoCleanMinStandbyPercent);

        internal static AutoCleanAction GetAutoCleanAction(MemoryMetrics metrics,
            double inUseThreshold = DefaultInUseThreshold,
            double standbyThreshold = DefaultStandbyThreshold,
            double lowFreeThreshold = DefaultLowFreeThreshold,
            double minimumStandbyThreshold = DefaultMinimumStandbyThreshold)
        {
            if (metrics.TotalPhysicalBytes == 0)
                return AutoCleanAction.None;

            if (metrics.InUsePercent >= inUseThreshold)
                return AutoCleanAction.Full;

            // Standby counts as available, so free RAM can run low before in-use RAM reaches its threshold.
            if (metrics.StandbyPercent is double standby &&
                (standby >= standbyThreshold ||
                    (metrics.FreePercent is double free && free < lowFreeThreshold && standby >= minimumStandbyThreshold)))
                return AutoCleanAction.StandbyOnly;

            return AutoCleanAction.None;
        }

        public string DescribeAutoCleanTriggers(double totalGB) =>
            $"At {AutoCleanThresholdPercent:F0}% in-use RAM, WinGovernor trims working sets and purges the standby cache. " +
            $"Otherwise, it purges only the standby cache when standby reaches {AutoCleanStandbyPercent:F0}% of RAM " +
            $"({totalGB * AutoCleanStandbyPercent / 100:F1} GB), or when free RAM falls below {AutoCleanLowFreePercent:F0}% " +
            $"and standby holds at least {AutoCleanMinStandbyPercent:F0}%.";

        public event Action<long>? OnAutoCleanPerformed;

        public RamOptimizerService()
            : this(Microsoft.Win32.Registry.CurrentUser, @"Software\WinGovernor")
        {
        }

        internal RamOptimizerService(Microsoft.Win32.RegistryKey registryRoot, string registryPath)
        {
            _registryRoot = registryRoot;
            _registryPath = registryPath;

            // Acquire required NT privileges at startup
            NativeMethods.SetIncreasePrivilege(NativeMethods.SE_PROFILE_SINGLE_PROCESS_NAME);
            NativeMethods.SetIncreasePrivilege(NativeMethods.SE_INCREASE_QUOTA_NAME);

            // Watchdog ticks every 15 seconds
            _watchdogTimer = new Timer(WatchdogTick, null, 15000, 15000);
        }

        private void WatchdogTick(object? state)
        {
            lock (_timerLock)
            {
                if (_disposed || !AutoCleanEnabled) return;

                // Pause timer to prevent reentrancy during long purges
                try { _watchdogTimer?.Change(Timeout.Infinite, Timeout.Infinite); }
                catch (ObjectDisposedException) { return; }
            }

            try
            {
                var metrics = GetMemoryMetrics();
                long changedBytes = GetConfiguredAutoCleanAction(metrics) switch
                {
                    AutoCleanAction.Full => DeepCleanRam(),
                    AutoCleanAction.StandbyOnly => PurgeStandbyList()
                        ? GetStandbyReduction(metrics.StandbyBytes, StandbyMemoryCounters.ReadBytes())
                        : 0,
                    _ => 0
                };
                if (changedBytes > 0)
                    OnAutoCleanPerformed?.Invoke(changedBytes);
            }
            catch
            {
                // Silent fail in background watchdog
            }
            finally
            {
                // Resume 15-second tick if not disposed
                lock (_timerLock)
                {
                    if (!_disposed)
                    {
                        try { _watchdogTimer?.Change(15000, 15000); }
                        catch { }
                    }
                }
            }
        }

        internal bool IsWatchdogTimerActive
        {
            get
            {
                lock (_timerLock)
                {
                    return !_disposed && _watchdogTimer != null;
                }
            }
        }

        internal void TriggerWatchdogTickForTest() => WatchdogTick(null);

        public MemoryMetrics GetMemoryMetrics() => MemoryStatusReader.Read();

        public bool PurgeStandbyList()
        {
            try
            {
                NativeMethods.SetIncreasePrivilege(NativeMethods.SE_PROFILE_SINGLE_PROCESS_NAME);
                int cmd = (int)NativeMethods.SYSTEM_MEMORY_LIST_COMMAND.MemoryPurgeStandbyList;
                uint result = NativeMethods.NtSetSystemInformation(
                    NativeMethods.SystemMemoryListInformation,
                    ref cmd,
                    sizeof(int));

                int lowCmd = (int)NativeMethods.SYSTEM_MEMORY_LIST_COMMAND.MemoryPurgeLowPriorityStandbyList;
                NativeMethods.NtSetSystemInformation(
                    NativeMethods.SystemMemoryListInformation,
                    ref lowCmd,
                    sizeof(int));

                return result == 0;
            }
            catch
            {
                return false;
            }
        }

        internal static bool ShouldSkipWorkingSetTrim(int pid, string processName, int currentPid, int foregroundPid, bool excludeForeground) =>
            pid <= 4 ||
            pid == currentPid ||
            (excludeForeground && foregroundPid > 0 && pid == foregroundPid) ||
            SystemProcessAllowlist.IsProtected(processName);

        public int OptimizeWorkingSets() => OptimizeWorkingSets(excludeForeground: true);

        public int OptimizeWorkingSets(bool excludeForeground)
        {
            int currentPid = Environment.ProcessId;
            int foregroundPid = excludeForeground ? NativeMethods.GetForegroundProcessId() : 0;
            int trimmedCount = 0;

            Process[] processes = Process.GetProcesses();
            Parallel.ForEach(processes, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8) }, proc =>
            {
                try
                {
                    if (ShouldSkipWorkingSetTrim(proc.Id, proc.ProcessName, currentPid, foregroundPid, excludeForeground)) return;

                    IntPtr hProc = NativeMethods.OpenProcess(
                        NativeMethods.PROCESS_SET_QUOTA | NativeMethods.PROCESS_QUERY_INFORMATION, 
                        false, 
                        proc.Id);

                    if (hProc != IntPtr.Zero)
                    {
                        try
                        {
                            if (NativeMethods.EmptyWorkingSet(hProc) != 0)
                                Interlocked.Increment(ref trimmedCount);
                        }
                        finally
                        {
                            NativeMethods.CloseHandle(hProc);
                        }
                    }
                }
                catch
                {
                    // Ignore inaccessible processes
                }
                finally
                {
                    proc.Dispose();
                }
            });

            return trimmedCount;
        }

        public Task<long> DeepCleanRamAsync()
        {
            return Task.Run(() => DeepCleanRam());
        }

        public long DeepCleanRam() => DeepCleanRam(excludeForeground: true);

        public long DeepCleanRam(bool excludeForeground)
        {
            var before = GetMemoryMetrics();
            ulong beforeAvail = before.AvailableBytes;

            // 1. Trim process working sets
            OptimizeWorkingSets(excludeForeground);

            // 2. Purge Standby List (ISLC / RAMMap technique)
            PurgeStandbyList();

            var after = GetMemoryMetrics();
            ulong afterAvail = after.AvailableBytes;

            if (afterAvail > beforeAvail)
            {
                return (long)(afterAvail - beforeAvail);
            }

            return GetStandbyReduction(before.StandbyBytes, after.StandbyBytes);
        }

        private static long GetStandbyReduction(ulong? before, ulong? after) =>
            before is ulong beforeBytes && after is ulong afterBytes && beforeBytes > afterBytes
                ? (long)(beforeBytes - afterBytes)
                : 0;

        public void Dispose()
        {
            lock (_timerLock)
            {
                if (_disposed) return;
                _disposed = true;

                try
                {
                    _watchdogTimer?.Dispose();
                }
                catch { }
                _watchdogTimer = null;
            }
        }
    }
}

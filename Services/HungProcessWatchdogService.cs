using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using WinGovernor.Models;
using WinGovernor.Native;

namespace WinGovernor.Services
{
    public class HungProcessWatchdogService : IDisposable
    {
        private const int MaxCachedRecords = 1000;
        internal const long DefaultMaxLogBytes = 2 * 1024 * 1024;
        internal const int MaxRetainedLinesOnRotate = MaxCachedRecords;
        private readonly ConcurrentDictionary<int, HungProcessRecord> _activeHangs = new();
        private readonly ConcurrentDictionary<int, long> _activeHangStartTicks = new();
        private readonly ConcurrentDictionary<int, ulong> _activeHangCreationFileTimes = new();
        private readonly List<HungProcessRecord> _cachedRecords = new();
        private readonly Timer _watchTimer;
        private readonly object _fileLock = new();
        private readonly object _disposeGate = new();
        private readonly ManualResetEventSlim _scanIdle = new(initialState: true);
        private int _scanThreadId;
        private bool _disposed;
        private int _scanning;
        private HashSet<int> _seenHungLastScan = new();
        private readonly ConcurrentDictionary<int, byte> _killing = new(); // PIDs mid-kill: scans must not reopen them

        private bool IsDisposed => Volatile.Read(ref _disposed);
        internal bool IsDisposedForTest => IsDisposed;

        // Auto-kill settings
        private bool? _autoKillEnabled;
        private int? _autoKillTimeoutSeconds;

        /// <summary>
        /// When enabled, hung processes exceeding AutoKillTimeoutSeconds are automatically terminated.
        /// </summary>
        public bool AutoKillEnabled
        {
            get
            {
                if (!_autoKillEnabled.HasValue)
                {
                    try
                    {
                        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\WinGovernor");
                        var val = key?.GetValue("AutoKillHungEnabled");
                        _autoKillEnabled = val is int i && i != 0;
                    }
                    catch { _autoKillEnabled = false; }
                }
                return _autoKillEnabled.Value;
            }
            set
            {
                _autoKillEnabled = value;
                try
                {
                    using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\WinGovernor");
                    key?.SetValue("AutoKillHungEnabled", value ? 1 : 0, Microsoft.Win32.RegistryValueKind.DWord);
                }
                catch { }
            }
        }

        /// <summary>
        /// Number of seconds a process must remain hung before auto-kill triggers. Default 30.
        /// </summary>
        public int AutoKillTimeoutSeconds
        {
            get
            {
                if (!_autoKillTimeoutSeconds.HasValue)
                {
                    try
                    {
                        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\WinGovernor");
                        var val = key?.GetValue("AutoKillHungTimeout");
                        _autoKillTimeoutSeconds = val is int i && i >= 5 ? i : 30;
                    }
                    catch { _autoKillTimeoutSeconds = 30; }
                }
                return _autoKillTimeoutSeconds.Value;
            }
            set
            {
                int clamped = Math.Clamp(value, 5, 300);
                _autoKillTimeoutSeconds = clamped;
                try
                {
                    using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\WinGovernor");
                    key?.SetValue("AutoKillHungTimeout", clamped, Microsoft.Win32.RegistryValueKind.DWord);
                }
                catch { }
            }
        }

        /// <summary>
        /// Fired when a new hung process is first detected (not on every tick).
        /// </summary>
        public event Action<HungProcessRecord>? OnHungDetected;

        /// <summary>
        /// Fired when a previously-hung process recovers on its own.
        /// </summary>
        public event Action<HungProcessRecord>? OnHungRecovered;

        /// <summary>
        /// Fired when a hung process is killed (manually or via auto-kill).
        /// </summary>
        public event Action<HungProcessRecord>? OnHungKilled;

        public HungProcessWatchdogService()
        {
            Directory.CreateDirectory(HangLogLocation.DirectoryPath);
            LoadRecordsInitial();
            // Run every 3 seconds
            _watchTimer = new Timer(ScanCallback, null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3));
        }

        private void LoadRecordsInitial()
        {
            lock (_fileLock)
            {
                if (!File.Exists(HangLogLocation.FilePath)) return;
                try
                {
                    RotateLogIfNeeded(HangLogLocation.FilePath);
                    var lines = ReadTailLines(HangLogLocation.FilePath, MaxCachedRecords * 2);
                    // Each episode is appended at detection and again at its end: keep the last line per episode.
                    var episodes = new Dictionary<(int, DateTime), int>();
                    foreach (var line in lines)
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        try
                        {
                            var record = JsonSerializer.Deserialize<HungProcessRecord>(line);
                            if (record == null) continue;
                            if (episodes.TryGetValue((record.PID, record.Timestamp), out int idx))
                                _cachedRecords[idx] = record;
                            else
                            {
                                episodes[(record.PID, record.Timestamp)] = _cachedRecords.Count;
                                _cachedRecords.Add(record);
                            }
                        }
                        catch { }
                    }
                    if (_cachedRecords.Count > MaxCachedRecords)
                        _cachedRecords.RemoveRange(0, _cachedRecords.Count - MaxCachedRecords);
                    // Episodes still open from a previous run can't be acted on: their PID may now be another process.
                    foreach (var r in _cachedRecords)
                        if (!r.Recovered && !r.KilledByUser) r.Exited = true;
                }
                catch { }
            }
        }

        /// <summary>
        /// Reads at most <paramref name="maxLines"/> trailing non-empty lines from a potentially large UTF-8 log file
        /// without loading the entire file into memory.
        /// </summary>
        internal static List<string> ReadTailLines(string logPath, int maxLines)
        {
            var result = new List<string>();
            if (maxLines <= 0 || !File.Exists(logPath)) return result;

            using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length == 0) return result;

            const int chunkSize = 64 * 1024;
            var chunks = new List<byte[]>();
            long position = stream.Length;
            int newlineCount = 0;

            // Count one extra newline to account for a trailing newline at EOF.
            int targetNewlines = maxLines + 1;
            while (position > 0 && newlineCount <= targetNewlines)
            {
                int toRead = (int)Math.Min(chunkSize, position);
                position -= toRead;
                stream.Position = position;

                var buffer = new byte[toRead];
                int read = 0;
                while (read < toRead)
                {
                    int n = stream.Read(buffer, read, toRead - read);
                    if (n == 0) break;
                    read += n;
                }
                if (read < toRead) Array.Resize(ref buffer, read);

                for (int i = 0; i < buffer.Length; i++)
                {
                    if (buffer[i] == (byte)'\n') newlineCount++;
                }
                chunks.Add(buffer);
            }

            chunks.Reverse();
            int totalBytes = chunks.Sum(c => c.Length);
            var combined = new byte[totalBytes];
            int offset = 0;
            foreach (var chunk in chunks)
            {
                Buffer.BlockCopy(chunk, 0, combined, offset, chunk.Length);
                offset += chunk.Length;
            }

            // If we started mid-file, discard the leading partial line before the first newline.
            int startIndex = 0;
            if (position > 0)
            {
                int firstNewline = Array.IndexOf(combined, (byte)'\n');
                if (firstNewline >= 0) startIndex = firstNewline + 1;
            }

            string text = System.Text.Encoding.UTF8.GetString(combined, startIndex, combined.Length - startIndex);
            var lines = text.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
            int skip = Math.Max(0, lines.Length - maxLines);
            for (int i = skip; i < lines.Length; i++)
            {
                result.Add(lines[i]);
            }
            return result;
        }

        /// <summary>
        /// Caps the JSONL log file size by retaining only the newest <paramref name="maxLinesToKeep"/> lines
        /// when the file exceeds <paramref name="maxBytes"/>.
        /// </summary>
        internal static bool RotateLogIfNeeded(string logPath, long maxBytes = DefaultMaxLogBytes, int maxLinesToKeep = MaxRetainedLinesOnRotate)
        {
            if (maxBytes <= 0 || maxLinesToKeep <= 0 || !File.Exists(logPath)) return false;

            var info = new FileInfo(logPath);
            if (info.Length <= maxBytes) return false;

            var tail = ReadTailLines(logPath, maxLinesToKeep);
            string tempPath = $"{logPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllLines(tempPath, tail, System.Text.Encoding.UTF8);
                File.Move(tempPath, logPath, overwrite: true);
                return true;
            }
            catch
            {
                try { File.Delete(tempPath); } catch { }
                return false;
            }
        }

        private bool TryEnterScan()
        {
            lock (_disposeGate)
            {
                if (_disposed) return false;
                if (Interlocked.Exchange(ref _scanning, 1) == 1) return false;
                Volatile.Write(ref _scanThreadId, Environment.CurrentManagedThreadId);
                _scanIdle.Reset();
                return true;
            }
        }

        private void ExitScan()
        {
            lock (_disposeGate)
            {
                Volatile.Write(ref _scanThreadId, 0);
                Volatile.Write(ref _scanning, 0);
                _scanIdle.Set();
            }
        }

        private void ScanCallback(object? state)
        {
            // System.Threading.Timer callbacks overlap if a scan runs long; skip instead of racing.
            if (!TryEnterScan()) return;
            try
            {
                if (IsDisposed) return;
                Scan();
            }
            catch
            {
                // Never let the watchdog crash the app
            }
            finally
            {
                ExitScan();
            }
        }

        internal bool RunScanWithFenceForTest(Action scanAction)
        {
            if (!TryEnterScan()) return false;
            try
            {
                if (IsDisposed) return false;
                scanAction();
                return true;
            }
            finally
            {
                ExitScan();
            }
        }

        internal void TriggerScanCallbackForTest() => ScanCallback(null);

        internal static double CalculateElapsedSeconds(long startTimestamp, long endTimestamp)
        {
            if (endTimestamp <= startTimestamp) return 0.0;
            return Stopwatch.GetElapsedTime(startTimestamp, endTimestamp).TotalSeconds;
        }

        /// <summary>
        /// PIDs owning a visible, uncloaked top-level window that Windows reports as hung
        /// (no message pumping for 5s) — the same windows Task Manager flags "Not responding".
        /// </summary>
        private static HashSet<int> GetHungPids()
        {
            var hung = new HashSet<int>();
            int self = Environment.ProcessId;
            NativeMethods.EnumWindows((hWnd, lParam) =>
            {
                try
                {
                    // Hidden helper windows and cloaked ones (suspended Store apps) are not user-facing hangs.
                    if (NativeMethods.IsWindowVisible(hWnd)
                        && !(NativeMethods.DwmGetWindowAttribute(hWnd, NativeMethods.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                        && NativeMethods.IsHungAppWindow(hWnd))
                    {
                        NativeMethods.GetWindowThreadProcessId(hWnd, out uint pid);
                        if (pid > 4 && pid != self)
                            hung.Add((int)pid);
                    }
                }
                catch { }
                return true;
            }, IntPtr.Zero);
            return hung;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessTimes(IntPtr hProcess, out NativeMethods.FILETIME creationTime,
            out NativeMethods.FILETIME exitTime, out NativeMethods.FILETIME kernelTime, out NativeMethods.FILETIME userTime);

        internal static ulong? TryGetCreationFileTimeUtc(int pid)
        {
            IntPtr hProc = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc == IntPtr.Zero) return null;
            try
            {
                if (!GetProcessTimes(hProc, out var creationTime, out _, out _, out _)) return null;
                return creationTime.ToUlong();
            }
            catch { return null; }
            finally { NativeMethods.CloseHandle(hProc); }
        }

        private static DateTime? TryGetStartTimeNative(int pid)
        {
            var creationFileTime = TryGetCreationFileTimeUtc(pid);
            if (!creationFileTime.HasValue) return null;
            try
            {
                return DateTime.FromFileTimeUtc((long)creationFileTime.Value);
            }
            catch { return null; }
        }

        internal static DateTime? TryGetStartTime(int pid)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                return p.StartTime;
            }
            catch
            {
                return TryGetStartTimeNative(pid);
            }
        }

        internal static ulong? ToUtcFileTime(DateTime? value)
        {
            if (value == null) return null;
            try
            {
                long fileTime = value.Value.ToFileTimeUtc();
                return fileTime >= 0 ? (ulong)fileTime : null;
            }
            catch
            {
                return null;
            }
        }

        internal static bool IsMatchingCreationFileTime(ulong? recordedFileTimeUtc, ulong? currentFileTimeUtc) =>
            recordedFileTimeUtc.HasValue && currentFileTimeUtc.HasValue && recordedFileTimeUtc.Value == currentFileTimeUtc.Value;

        internal static bool IsMatchingProcessStart(DateTime? recordedStartTime, DateTime? currentStartTime) =>
            IsMatchingCreationFileTime(ToUtcFileTime(recordedStartTime), ToUtcFileTime(currentStartTime));

        /// <summary>True if the process in the record is still running (same PID and UTC start time). Fails closed when start time is unknown.</summary>
        internal static bool IsSameProcessAlive(HungProcessRecord record, Func<int, DateTime?>? startTimeLookup = null)
        {
            if (record.ProcessStartTime == null) return false;
            var start = (startTimeLookup ?? TryGetStartTime)(record.PID);
            return IsMatchingProcessStart(record.ProcessStartTime, start);
        }

        private void Scan()
        {
            var hungNow = GetHungPids();
            // A hang must show on two consecutive scans before it's recorded, so brief stalls don't flap.
            var currentlyHungPids = new HashSet<int>(hungNow.Where(pid => _activeHangs.ContainsKey(pid) || _seenHungLastScan.Contains(pid)));
            _seenHungLastScan = hungNow;

            foreach (int pid in currentlyHungPids)
            {
                if (IsDisposed) return;
                try
                {
                    if (_killing.ContainsKey(pid)) continue;

                    // Already tracking this hang episode?
                    if (_activeHangs.TryGetValue(pid, out var existing))
                    {
                        existing.HangDurationSeconds = _activeHangStartTicks.TryGetValue(pid, out long startTicks)
                            ? CalculateElapsedSeconds(startTicks, Stopwatch.GetTimestamp())
                            : Math.Max(0.0, (DateTime.Now - existing.Timestamp).TotalSeconds);
                        continue;
                    }

                    // --- New hang detected! Build the forensic record ---
                    long detectedTicks = Stopwatch.GetTimestamp();
                    ulong? creationFileTimeUtc = TryGetCreationFileTimeUtc(pid);
                    string procName = $"PID {pid}";
                    string filePath = string.Empty;
                    string description = procName;
                    double workingSetMB = 0;
                    double cpuPercent = 0;
                    DateTime? startTime = null;

                    if (creationFileTimeUtc is ulong ft)
                    {
                        try { startTime = DateTime.FromFileTimeUtc((long)ft); } catch { }
                    }

                    try
                    {
                        using var p = Process.GetProcessById(pid);
                        procName = p.ProcessName;
                        description = procName;
                        if (startTime == null)
                        {
                            try { startTime = p.StartTime.ToUniversalTime(); } catch { startTime = TryGetStartTimeNative(pid); }
                        }

                        try { workingSetMB = p.WorkingSet64 / (1024.0 * 1024.0); } catch { }
                        try
                        {
                            DateTime? cpuStart = startTime ?? TryGetStartTimeNative(pid);
                            if (cpuStart is { } st)
                            {
                                double elapsedMs = (DateTime.UtcNow - st.ToUniversalTime()).TotalMilliseconds;
                                if (elapsedMs > 0)
                                {
                                    cpuPercent = Math.Round(p.TotalProcessorTime.TotalMilliseconds /
                                        (Environment.ProcessorCount * elapsedMs) * 100.0, 1);
                                    if (double.IsNaN(cpuPercent) || double.IsInfinity(cpuPercent)) cpuPercent = 0;
                                }
                            }
                        }
                        catch { }
                    }
                    catch { }

                    try
                    {
                        string? path = NativeMethods.GetProcessFilePath(pid);
                        if (!string.IsNullOrEmpty(path))
                        {
                            filePath = path;
                            if (File.Exists(path))
                            {
                                var vi = FileVersionInfo.GetVersionInfo(path);
                                description = vi.FileDescription ?? procName;
                            }
                        }
                    }
                    catch { }

                    int parentPid = NativeMethods.GetParentProcessId(pid);
                    string parentProcessName = "(unknown)";
                    if (parentPid > 0)
                    {
                        try
                        {
                            using var parentProc = Process.GetProcessById(parentPid);
                            parentProcessName = parentProc.ProcessName;
                        }
                        catch
                        {
                            parentProcessName = "(exited)";
                        }
                    }

                    var record = new HungProcessRecord
                    {
                        Timestamp = DateTime.Now,
                        ProcessName = procName,
                        PID = pid,
                        FilePath = filePath,
                        Description = string.IsNullOrWhiteSpace(description) ? procName : description,
                        WorkingSetMB = workingSetMB,
                        CpuPercent = cpuPercent,
                        ParentPID = parentPid,
                        ParentProcessName = parentProcessName,
                        ProcessStartTime = startTime,
                        Recovered = false
                    };

                    if (IsDisposed) return;
                    _activeHangStartTicks[pid] = detectedTicks;
                    if (creationFileTimeUtc is ulong recordedFt)
                        _activeHangCreationFileTimes[pid] = recordedFt;
                    _activeHangs[pid] = record;
                    AppendRecord(record);
                    if (!IsDisposed) OnHungDetected?.Invoke(record);
                }
                catch
                {
                    // Ignore per-process errors
                }
            }

            // --- Check for recoveries: previously hung PIDs that are now responding ---
            foreach (var kvp in _activeHangs.ToArray())
            {
                if (IsDisposed) return;
                int pid = kvp.Key;
                if (currentlyHungPids.Contains(pid))
                    continue; // Still hung

                // Process is either responding again or has exited
                if (_activeHangs.TryRemove(pid, out var endedRecord))
                {
                    bool hasStartTicks = _activeHangStartTicks.TryRemove(pid, out long startTicks);
                    bool hasCreationFt = _activeHangCreationFileTimes.TryRemove(pid, out ulong recordedCreationFt);
                    bool alive = hasCreationFt
                        ? IsMatchingCreationFileTime(recordedCreationFt, TryGetCreationFileTimeUtc(pid))
                        : IsSameProcessAlive(endedRecord);
                    endedRecord.Recovered = alive;
                    endedRecord.Exited = !alive;
                    endedRecord.RecoveredAt = DateTime.Now;
                    endedRecord.HangDurationSeconds = hasStartTicks
                        ? CalculateElapsedSeconds(startTicks, Stopwatch.GetTimestamp())
                        : Math.Max(0.0, (endedRecord.RecoveredAt.Value - endedRecord.Timestamp).TotalSeconds);

                    if (IsDisposed) return;
                    AppendRecord(endedRecord);
                    if (alive && !IsDisposed) OnHungRecovered?.Invoke(endedRecord);
                }
            }

            // --- Auto-kill: terminate processes that have been hung longer than the timeout ---
            if (AutoKillEnabled && !IsDisposed)
            {
                foreach (var kvp in _activeHangs.ToArray())
                {
                    if (IsDisposed) return;
                    if (!kvp.Value.KillFailed && kvp.Value.HangDurationSeconds >= AutoKillTimeoutSeconds)
                    {
                        KillHungProcess(kvp.Key, isAutoKill: true);
                    }
                }
            }
        }

        /// <summary>
        /// Terminates a hung process the watchdog is currently tracking. Returns true only once the process has exited.
        /// Refuses untracked PIDs, a PID now owned by a different process, processes that have
        /// started responding again, and protected system processes (csrss, dwm, lsass, etc.).
        /// </summary>
        public bool KillHungProcess(int pid, bool isAutoKill = false)
        {
            // Claim the episode first so a concurrent scan can't also close it.
            if (!_activeHangs.TryRemove(pid, out var record))
            {
                Debug.WriteLine($"[HungWatchdog] Refused kill of PID {pid}: not a tracked active hang");
                return false;
            }

            bool hasStartTicks = _activeHangStartTicks.TryRemove(pid, out long startTicks);
            bool hasCreationFt = _activeHangCreationFileTimes.TryRemove(pid, out ulong recordedCreationFt);
            _killing[pid] = 0;
            bool killed = false, reopen = false;
            try
            {
                if (!hasCreationFt && record.ProcessStartTime == null)
                {
                    Debug.WriteLine($"[HungWatchdog] Refused kill of PID {pid}: missing recorded start time");
                    return false; // finally: closed as exited
                }

                using var proc = Process.GetProcessById(pid);

                if (hasCreationFt)
                {
                    ulong? currentCreationFt = TryGetCreationFileTimeUtc(pid);
                    if (!IsMatchingCreationFileTime(recordedCreationFt, currentCreationFt))
                    {
                        Debug.WriteLine($"[HungWatchdog] Refused kill of PID {pid}: PID now belongs to another process or start time unavailable");
                        return false; // finally: closed as exited
                    }
                }
                else
                {
                    DateTime? currentStartTime;
                    try { currentStartTime = proc.StartTime; }
                    catch { currentStartTime = TryGetStartTimeNative(pid); }

                    if (!IsMatchingProcessStart(record.ProcessStartTime, currentStartTime))
                    {
                        Debug.WriteLine($"[HungWatchdog] Refused kill of PID {pid}: PID now belongs to another process or start time unavailable");
                        return false; // finally: closed as exited
                    }
                }

                if (SystemProcessAllowlist.IsProtected(proc.ProcessName, includeExplorer: true))
                {
                    Debug.WriteLine($"[HungWatchdog] Blocked kill of protected process: {proc.ProcessName} (PID {pid})");
                    record.KillFailed = true;
                    reopen = true;
                    return false;
                }

                if (!GetHungPids().Contains(pid))
                {
                    Debug.WriteLine($"[HungWatchdog] Skipped kill of {proc.ProcessName} (PID {pid}): responding again");
                    reopen = true; // next scan records the recovery
                    return false;
                }

                proc.Kill();
                if (!proc.WaitForExit(3000))
                {
                    Debug.WriteLine($"[HungWatchdog] {proc.ProcessName} (PID {pid}) did not exit after termination");
                    record.KillFailed = true;
                    reopen = true;
                    return false;
                }

                killed = true;
                Debug.WriteLine($"[HungWatchdog] {(isAutoKill ? "Auto-killed" : "User killed")} hung process: {proc.ProcessName} (PID {pid})");
                return true;
            }
            catch (ArgumentException)
            {
                return false; // already exited; finally closes the episode as exited
            }
            catch (Exception ex)
            {
                // e.g. access denied on an elevated process
                Debug.WriteLine($"[HungWatchdog] Failed to kill PID {pid}: {ex.Message}");
                record.KillFailed = true;
                reopen = true;
                return false;
            }
            finally
            {
                _killing.TryRemove(pid, out _);
                if (reopen)
                {
                    if (_activeHangs.TryAdd(pid, record))
                    {
                        if (hasStartTicks) _activeHangStartTicks.TryAdd(pid, startTicks);
                        if (hasCreationFt) _activeHangCreationFileTimes.TryAdd(pid, recordedCreationFt);
                    }
                }
                else
                {
                    record.KilledByUser = killed;
                    record.Exited = !killed;
                    record.Recovered = false;
                    record.RecoveredAt = DateTime.Now;
                    record.HangDurationSeconds = hasStartTicks
                        ? CalculateElapsedSeconds(startTicks, Stopwatch.GetTimestamp())
                        : Math.Max(0.0, (record.RecoveredAt.Value - record.Timestamp).TotalSeconds);
                    if (!IsDisposed)
                    {
                        AppendRecord(record);
                        if (killed && !IsDisposed) OnHungKilled?.Invoke(record);
                    }
                }
            }
        }

        /// <summary>
        /// Terminates all currently active hung processes. Returns the count of successfully killed processes.
        /// </summary>
        public int KillAllActiveHangs()
        {
            int killed = 0;
            foreach (var kvp in _activeHangs.ToArray())
            {
                if (KillHungProcess(kvp.Key))
                    killed++;
            }
            return killed;
        }

        private void AppendRecord(HungProcessRecord record)
        {
            if (IsDisposed) return;
            try
            {
                string json = JsonSerializer.Serialize(record,
                    new JsonSerializerOptions { WriteIndented = false });

                lock (_fileLock)
                {
                    if (IsDisposed) return;
                    // An episode's end re-appends the same object: one cache entry per episode.
                    if (!_cachedRecords.Contains(record)) _cachedRecords.Add(record);
                    if (_cachedRecords.Count > MaxCachedRecords)
                    {
                        _cachedRecords.RemoveAt(0);
                    }
                    File.AppendAllText(HangLogLocation.FilePath, json + Environment.NewLine);
                    RotateLogIfNeeded(HangLogLocation.FilePath);
                }
            }
            catch
            {
                // Don't crash if we can't write
            }
        }

        internal void AppendRecordForTest(HungProcessRecord record) => AppendRecord(record);

        /// <summary>
        /// Returns all records from the log file (cached in memory for high speed).
        /// </summary>
        public List<HungProcessRecord> GetAllRecords()
        {
            lock (_fileLock)
            {
                return new List<HungProcessRecord>(_cachedRecords);
            }
        }

        /// <summary>
        /// Returns repeat offenders grouped by process name + path, sorted by hang count descending.
        /// </summary>
        public List<HungProcessSummary> GetRepeatOffenders()
        {
            var records = GetAllRecords();

            return records
                .GroupBy(r => new { r.ProcessName, r.FilePath })
                .Select(g => new HungProcessSummary
                {
                    ProcessName = g.Key.ProcessName,
                    FilePath = g.Key.FilePath,
                    HangCount = g.Count(),
                    LastHung = g.Max(r => r.Timestamp),
                    AvgDurationSeconds = g.Average(r => r.HangDurationSeconds),
                    TotalRamWastedMB = g.Sum(r => r.WorkingSetMB),
                    RecoveryCount = g.Count(r => r.Recovered)
                })
                .OrderByDescending(s => s.HangCount)
                .ToList();
        }

        /// <summary>
        /// Gets records from the last N hours.
        /// </summary>
        public List<HungProcessRecord> GetRecentRecords(int hours = 24)
        {
            var cutoff = DateTime.Now.AddHours(-hours);
            return GetAllRecords().Where(r => r.Timestamp >= cutoff).ToList();
        }

        /// <summary>
        /// Returns the number of currently-tracked active hangs.
        /// </summary>
        public int GetActiveHangCount() => _activeHangs.Count;

        /// <summary>
        /// Gets the currently active hang records (live).
        /// </summary>
        public List<HungProcessRecord> GetActiveHangs() => _activeHangs.Values.ToList();

        /// <summary>
        /// Clears the persistent log file.
        /// </summary>
        public void ClearLog()
        {
            lock (_fileLock)
            {
                try
                {
                    _cachedRecords.Clear();
                    File.WriteAllText(HangLogLocation.FilePath, string.Empty);
                }
                catch { }
            }
        }

        /// <summary>
        /// Exports log records to a CSV file safely.
        /// </summary>
        public bool ExportCsv(string outputPath)
        {
            try
            {
                var records = GetAllRecords();
                var lines = new List<string>
                {
                    "Timestamp,Process Name,PID,File Path,Description,CPU%,RAM (MB),Parent Process,Parent PID,Hang Duration (s),Recovered,Recovered At,Killed By User,Exited"
                };

                foreach (var r in records)
                {
                    lines.Add(string.Join(",",
                        Escape(r.DisplayTimestamp),
                        Escape(r.ProcessName),
                        r.PID,
                        Escape(r.FilePath),
                        Escape(r.Description),
                        r.CpuPercent,
                        $"{r.WorkingSetMB:F1}",
                        Escape(r.ParentProcessName),
                        r.ParentPID,
                        $"{r.HangDurationSeconds:F1}",
                        r.Recovered,
                        r.RecoveredAt?.ToString("yyyy-MM-dd HH:mm:ss") ?? "",
                        r.KilledByUser,
                        r.Exited
                    ));
                }

                File.WriteAllLines(outputPath, lines);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string Escape(string value)
        {
            if (string.IsNullOrEmpty(value)) return "\"\"";
            if (value.Contains(',') || value.Contains('"') || value.Contains('\n'))
                return $"\"{value.Replace("\"", "\"\"")}\"";
            return value;
        }

        public void Dispose()
        {
            bool reentrantOnScanThread;
            lock (_disposeGate)
            {
                if (_disposed) return;
                Volatile.Write(ref _disposed, true);
                _watchTimer.Dispose();
                reentrantOnScanThread = Volatile.Read(ref _scanThreadId) == Environment.CurrentManagedThreadId;
            }

            if (!reentrantOnScanThread)
            {
                _scanIdle.Wait();
            }
        }
    }
}

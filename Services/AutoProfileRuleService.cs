using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using WinGovernor.Native;

namespace WinGovernor.Services
{
    public sealed record AutoProfileProcessSample(
        int Pid,
        string ProcessName,
        bool HasVisibleWindow,
        bool IsForeground);

    public sealed class AutoProfileRuleService
    {
        private const string SettingsKeyPath = @"Software\WinGovernor";
        private const string EnabledValueName = "AutoProfileRulesEnabled";
        private readonly object _stateLock = new();
        private readonly Func<string, object?> _readSetting;
        private readonly Action<string, object?> _writeSetting;
        private BoostProfile _pendingProfile;
        private int _consecutiveMatches;
        private int _requiredConsecutiveMatches = 2;
        private volatile bool _isManuallyOverridden;

        public AutoProfileRuleService(
            Func<string, object?>? readSetting = null,
            Action<string, object?>? writeSetting = null)
        {
            _readSetting = readSetting ?? ReadRegistrySetting;
            _writeSetting = writeSetting ?? WriteRegistrySetting;
            CallModeProcessNames = new HashSet<string>(
                new[] { "Zoom", "Teams", "ms-teams", "WhatsApp", "WhatsApp.Root" },
                StringComparer.OrdinalIgnoreCase);
            GameModeProcessNames = new HashSet<string>(
                new[]
                {
                    "cs2", "valorant-win64-shipping", "FortniteClient-Win64-Shipping",
                    "Overwatch", "LeagueClient", "RocketLeague", "RobloxPlayerBeta",
                    "Minecraft", "Minecraft.Windows", "GTA5", "Cyberpunk2077", "r5apex"
                },
                StringComparer.OrdinalIgnoreCase);
        }

        public ISet<string> CallModeProcessNames { get; }

        public ISet<string> GameModeProcessNames { get; }

        public int RequiredConsecutiveMatches
        {
            get => _requiredConsecutiveMatches;
            set
            {
                if (value < 1)
                {
                    throw new ArgumentOutOfRangeException(nameof(value), "At least one matching evaluation is required.");
                }

                _requiredConsecutiveMatches = value;
            }
        }

        public bool Enabled
        {
            get
            {
                try
                {
                    object? value = _readSetting(EnabledValueName);
                    return value switch
                    {
                        bool enabled => enabled,
                        int number => number != 0,
                        long number => number != 0,
                        string text when bool.TryParse(text, out bool enabled) => enabled,
                        string text when int.TryParse(text, out int number) => number != 0,
                        _ => false
                    };
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException
                                          or SecurityException
                                          or IOException
                                          or ObjectDisposedException
                                          or InvalidOperationException)
                {
                    return false;
                }
            }
            set => _writeSetting(EnabledValueName, value ? 1 : 0);
        }

        public bool IsManuallyOverridden => _isManuallyOverridden;

        public void MarkManualOverride()
        {
            lock (_stateLock)
            {
                _isManuallyOverridden = true;
                ResetHysteresis();
            }
        }

        public void ClearManualOverride()
        {
            lock (_stateLock)
            {
                _isManuallyOverridden = false;
                ResetHysteresis();
            }
        }

        public static bool IsActiveCandidate(AutoProfileProcessSample sample) =>
            sample != null
            && !string.IsNullOrWhiteSpace(sample.ProcessName)
            && (sample.HasVisibleWindow || sample.IsForeground);

        public BoostProfile EvaluateTargetProfile(
            IEnumerable<AutoProfileProcessSample> processes,
            BoostProfile currentProfile,
            bool isManuallyOverridden)
        {
            ArgumentNullException.ThrowIfNull(processes);

            var activeNames = new List<string>();
            foreach (AutoProfileProcessSample sample in processes)
            {
                if (IsActiveCandidate(sample))
                {
                    activeNames.Add(sample.ProcessName);
                }
            }

            return EvaluateTargetProfile(activeNames, currentProfile, isManuallyOverridden);
        }

        public BoostProfile EvaluateTargetProfile(
            IEnumerable<string> runningProcessNames,
            BoostProfile currentProfile,
            bool isManuallyOverridden)
        {
            ArgumentNullException.ThrowIfNull(runningProcessNames);

            lock (_stateLock)
            {
                if (!Enabled || isManuallyOverridden)
                {
                    ResetHysteresis();
                    return currentProfile;
                }

                BoostProfile target = GetMatchedProfile(runningProcessNames);
                if (target == currentProfile)
                {
                    ResetHysteresis();
                    return currentProfile;
                }

                if (target == _pendingProfile)
                {
                    _consecutiveMatches++;
                }
                else
                {
                    _pendingProfile = target;
                    _consecutiveMatches = 1;
                }

                if (_consecutiveMatches < RequiredConsecutiveMatches)
                {
                    return currentProfile;
                }

                ResetHysteresis();
                return target;
            }
        }

        private BoostProfile GetMatchedProfile(IEnumerable<string> runningProcessNames)
        {
            bool callMatched = false;
            bool gameMatched = false;
            foreach (string processName in runningProcessNames)
            {
                if (string.IsNullOrWhiteSpace(processName))
                {
                    continue;
                }

                string normalizedName = Path.GetFileNameWithoutExtension(processName.Trim());
                if (CallModeProcessNames.Contains(normalizedName))
                {
                    callMatched = true;
                    break;
                }

                if (GameModeProcessNames.Contains(normalizedName))
                {
                    gameMatched = true;
                }
            }

            if (callMatched)
            {
                return BoostProfile.CallMode;
            }

            return gameMatched ? BoostProfile.GameMode : BoostProfile.None;
        }

        private void ResetHysteresis()
        {
            _pendingProfile = BoostProfile.None;
            _consecutiveMatches = 0;
        }

        private static object? ReadRegistrySetting(string valueName)
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(SettingsKeyPath);
            return key?.GetValue(valueName);
        }

        private static void WriteRegistrySetting(string valueName, object? value)
        {
            ArgumentNullException.ThrowIfNull(value);
            using RegistryKey? key = Registry.CurrentUser.CreateSubKey(SettingsKeyPath);
            if (key is null)
            {
                throw new UnauthorizedAccessException("Unable to open WinGovernor settings.");
            }

            key.SetValue(valueName, value, RegistryValueKind.DWord);
        }
    }

    /// <summary>
    /// Background evaluator for opt-in <see cref="AutoProfileRuleService"/> rules that continues
    /// running while WinGovernor is minimized to the tray or showing another view.
    /// </summary>
    public sealed class AutoProfileMonitor : IDisposable
    {
        public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(5);

        private readonly AutoProfileRuleService _rules;
        private readonly Func<BoostProfile> _getActiveProfile;
        private readonly Func<BoostProfile, Task> _applyProfileAsync;
        private readonly Func<IReadOnlyList<AutoProfileProcessSample>> _sampleProcesses;
        private readonly TimeSpan _interval;
        private readonly Action<string>? _onNotice;
        private readonly object _gate = new();
        private Timer? _timer;
        private int _evaluating;
        private bool _disposed;

        public AutoProfileMonitor(
            AutoProfileRuleService rules,
            TurboBoostService turboBoost,
            TimeSpan? interval = null,
            Action<string>? onNotice = null)
            : this(
                rules,
                () => turboBoost.ActiveProfile,
                profile => profile == BoostProfile.None
                    ? turboBoost.DeactivateBoostAsync()
                    : turboBoost.ActivateBoostAsync(profile),
                sampleProcesses: null,
                interval: interval,
                onNotice: onNotice)
        {
            ArgumentNullException.ThrowIfNull(turboBoost);
        }

        public AutoProfileMonitor(
            AutoProfileRuleService rules,
            Func<BoostProfile> getActiveProfile,
            Func<BoostProfile, Task> applyProfileAsync,
            Func<IReadOnlyList<AutoProfileProcessSample>>? sampleProcesses = null,
            TimeSpan? interval = null,
            Action<string>? onNotice = null)
        {
            _rules = rules ?? throw new ArgumentNullException(nameof(rules));
            _getActiveProfile = getActiveProfile ?? throw new ArgumentNullException(nameof(getActiveProfile));
            _applyProfileAsync = applyProfileAsync ?? throw new ArgumentNullException(nameof(applyProfileAsync));
            _sampleProcesses = sampleProcesses ?? SampleActiveProcesses;
            _interval = interval ?? DefaultInterval;
            if (_interval <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(interval), "Evaluation interval must be positive.");
            }
            _onNotice = onNotice;
        }

        public void Start()
        {
            lock (_gate)
            {
                if (_disposed || _timer != null) return;
                _timer = new Timer(OnTimerTick, null, _interval, Timeout.InfiniteTimeSpan);
            }
        }

        private void OnTimerTick(object? state)
        {
            _ = EvaluateTickAsync();
        }

        internal async Task EvaluateTickAsync()
        {
            lock (_gate)
            {
                if (_disposed) return;
            }

            if (Interlocked.CompareExchange(ref _evaluating, 1, 0) != 0)
            {
                return;
            }

            try
            {
                await EvaluateOnceAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _onNotice?.Invoke($"[Auto-Profile] Evaluation failed: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _evaluating, 0);
                lock (_gate)
                {
                    if (!_disposed)
                    {
                        _timer?.Change(_interval, Timeout.InfiniteTimeSpan);
                    }
                }
            }
        }

        internal async Task<bool> EvaluateOnceAsync()
        {
            lock (_gate)
            {
                if (_disposed) return false;
            }

            if (!_rules.Enabled || _rules.IsManuallyOverridden)
            {
                return false;
            }

            IReadOnlyList<AutoProfileProcessSample> samples = _sampleProcesses();

            lock (_gate)
            {
                if (_disposed) return false;
            }

            if (!_rules.Enabled || _rules.IsManuallyOverridden)
            {
                return false;
            }

            BoostProfile currentProfile = _getActiveProfile();
            BoostProfile targetProfile = _rules.EvaluateTargetProfile(samples, currentProfile, _rules.IsManuallyOverridden);
            if (targetProfile == currentProfile)
            {
                return false;
            }

            if (!_rules.Enabled || _rules.IsManuallyOverridden)
            {
                return false;
            }

            await _applyProfileAsync(targetProfile).ConfigureAwait(false);
            return true;
        }

        public static IReadOnlyList<AutoProfileProcessSample> SampleActiveProcesses()
        {
            int foregroundPid = NativeMethods.GetForegroundProcessId();
            int currentPid = Environment.ProcessId;
            var samples = new List<AutoProfileProcessSample>();

            foreach (Process process in Process.GetProcesses())
            {
                using (process)
                {
                    try
                    {
                        int pid = process.Id;
                        if (pid <= 4 || pid == currentPid) continue;

                        IntPtr mainWindow = process.MainWindowHandle;
                        bool hasVisibleWindow = mainWindow != IntPtr.Zero && NativeMethods.IsWindowVisible(mainWindow);
                        bool isForeground = pid == foregroundPid && pid > 0;
                        if (!hasVisibleWindow && !isForeground) continue;

                        samples.Add(new AutoProfileProcessSample(pid, process.ProcessName, hasVisibleWindow, isForeground));
                    }
                    catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                    {
                        // A process may exit or deny access during enumeration.
                    }
                }
            }

            return samples;
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                _timer?.Dispose();
                _timer = null;
            }
        }
    }
}

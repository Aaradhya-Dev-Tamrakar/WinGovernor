using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WinGovernor.Core;
using WinGovernor.Models;

namespace WinGovernor.Services.Ipc
{
    public sealed class WinGovernorIpcBackend : IWinGovernorBackend
    {
        private readonly RamOptimizerService _ramOptimizer;
        private readonly CpuOptimizerService _cpuOptimizer;
        private readonly TurboBoostService _turboBoost;
        private readonly PowerPlanService _powerPlanService;
        private readonly HungProcessWatchdogService _hungWatchdog;
        private readonly SystemTweakService _systemTweaks;
        private readonly Func<bool> _isControlEnabled;
        private readonly Action<string>? _onMutationNotice;
        private readonly Action? _onManualBoostOverride;

        public WinGovernorIpcBackend(
            RamOptimizerService ramOptimizer,
            CpuOptimizerService cpuOptimizer,
            TurboBoostService turboBoost,
            PowerPlanService powerPlanService,
            HungProcessWatchdogService hungWatchdog,
            SystemTweakService systemTweaks,
            Func<bool> isControlEnabled,
            Action<string>? onMutationNotice = null,
            Action? onManualBoostOverride = null)
        {
            _ramOptimizer = ramOptimizer ?? throw new ArgumentNullException(nameof(ramOptimizer));
            _cpuOptimizer = cpuOptimizer ?? throw new ArgumentNullException(nameof(cpuOptimizer));
            _turboBoost = turboBoost ?? throw new ArgumentNullException(nameof(turboBoost));
            _powerPlanService = powerPlanService ?? throw new ArgumentNullException(nameof(powerPlanService));
            _hungWatchdog = hungWatchdog ?? throw new ArgumentNullException(nameof(hungWatchdog));
            _systemTweaks = systemTweaks ?? throw new ArgumentNullException(nameof(systemTweaks));
            _isControlEnabled = isControlEnabled ?? throw new ArgumentNullException(nameof(isControlEnabled));
            _onMutationNotice = onMutationNotice;
            _onManualBoostOverride = onManualBoostOverride;
        }

        public async Task<SystemStatusDto> GetSystemStatusAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            DateTimeOffset sampledAt = DateTimeOffset.UtcNow;
            MemoryStatusDto memory = MapMemoryMetrics(_ramOptimizer.GetMemoryMetrics(), sampledAt);
            double cpuPercent = _cpuOptimizer.GetSystemCpuUsage();
            List<PowerPlanInfo> plans = await Task.Run(_powerPlanService.GetPlans, cancellationToken).ConfigureAwait(false);
            PowerPlanInfo? active = plans.FirstOrDefault(p => p.IsActive);
            PowerPlanDto? activePowerPlan = active is null
                ? null
                : new PowerPlanDto(active.Id, active.Name, active.IsActive);

            return new SystemStatusDto(
                AppVersion: TelemetryService.AppVersion(),
                AppRunning: true,
                LocalIpcControlEnabled: EvaluateControlEnabled(),
                Memory: memory,
                CpuPercent: cpuPercent,
                ActiveBoostProfile: _turboBoost.ActiveProfile.ToString(),
                ActivePowerPlan: activePowerPlan,
                AutoCleanEnabled: _ramOptimizer.AutoCleanEnabled,
                AutoTameEnabled: _cpuOptimizer.AutoTameEnabled,
                AutoKillHungEnabled: _hungWatchdog.AutoKillEnabled,
                ActiveHangCount: _hungWatchdog.GetActiveHangCount(),
                SampledAtUtc: DateTimeOffset.UtcNow);
        }

        public Task<MemoryStatusDto> GetMemoryStatusAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            MemoryMetrics metrics = _ramOptimizer.GetMemoryMetrics();
            return Task.FromResult(MapMemoryMetrics(metrics, DateTimeOffset.UtcNow));
        }

        public async Task<CpuStatusDto> GetCpuStatusAsync(int topCount, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            double overallCpu = _cpuOptimizer.GetSystemCpuUsage();
            List<CpuHogItem> hogs = await _cpuOptimizer.GetTopCpuHogsAsync(topCount, cancellationToken).ConfigureAwait(false);

            CpuHogDto[] projected = hogs
                .Select(h => new CpuHogDto(
                    Pid: h.Pid,
                    Name: h.Name,
                    CpuPercent: h.CpuPercent,
                    IsForeground: h.IsForeground,
                    Priority: h.Priority))
                .ToArray();

            return new CpuStatusDto(
                OverallCpuPercent: overallCpu,
                TopHogs: projected,
                SampledAtUtc: DateTimeOffset.UtcNow);
        }

        public Task<HangHistoryDto> ListRecentHangsAsync(int limit, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (limit <= 0)
            {
                throw new ArgumentException("Parameter 'limit' must be positive.", nameof(limit));
            }

            List<HungProcessRecord> records = _hungWatchdog.GetAllRecords();
            HangRecordDto[] projected = records
                .OrderByDescending(r => r.Timestamp)
                .Take(limit)
                .Select(r => new HangRecordDto(
                    Timestamp: ToDateTimeOffset(r.Timestamp),
                    Pid: r.PID,
                    ProcessName: r.ProcessName,
                    HangDurationSeconds: r.HangDurationSeconds,
                    Recovered: r.Recovered,
                    RecoveredAt: r.RecoveredAt.HasValue ? ToDateTimeOffset(r.RecoveredAt.Value) : null,
                    KilledByUser: r.KilledByUser,
                    Exited: r.Exited))
                .ToArray();

            return Task.FromResult(new HangHistoryDto(
                Status: "ok",
                Records: projected,
                SkippedEntries: 0));
        }

        public Task<BoostStatusDto> GetBoostStatusAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new BoostStatusDto(
                ActiveProfile: _turboBoost.ActiveProfile.ToString(),
                AvailableProfiles: Enum.GetNames<BoostProfile>()));
        }

        public async Task<PowerPlanListDto> ListPowerPlansAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            List<PowerPlanInfo> plans = await Task.Run(_powerPlanService.GetPlans, cancellationToken).ConfigureAwait(false);
            PowerPlanDto[] mapped = plans
                .Select(p => new PowerPlanDto(p.Id, p.Name, p.IsActive))
                .ToArray();
            return new PowerPlanListDto(mapped);
        }

        public async Task<TweakListDto> ListTweaksAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            List<TweakItem> tweaks = await Task.Run(_systemTweaks.GetTweaks, cancellationToken).ConfigureAwait(false);
            TweakStatusDto[] mapped = tweaks
                .Select(t => new TweakStatusDto(
                    Id: t.Id,
                    Title: t.Title,
                    Description: t.Description,
                    Category: t.Category,
                    IsApplied: t.IsApplied,
                    HasOriginals: _systemTweaks.HasOriginals(t.Id)))
                .ToArray();
            return new TweakListDto(mapped);
        }

        public async Task<RamPurgeResultDto> PurgeRamAsync(string mode, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IpcMethodRouter.NormalizeRamPurgeMode(mode, out string normalizedMode))
            {
                throw new ArgumentException("Parameter 'mode' must be 'standby' or 'full'.", nameof(mode));
            }

            MemoryMetrics beforeMetrics = _ramOptimizer.GetMemoryMetrics();
            MemoryStatusDto beforeDto = MapMemoryMetrics(beforeMetrics, DateTimeOffset.UtcNow);

            if (normalizedMode == "full")
            {
                long reclaimed = await _ramOptimizer.DeepCleanRamAsync().ConfigureAwait(false);
                if (reclaimed < 0)
                {
                    reclaimed = 0;
                }

                MemoryMetrics afterMetrics = _ramOptimizer.GetMemoryMetrics();
                MemoryStatusDto afterDto = MapMemoryMetrics(afterMetrics, DateTimeOffset.UtcNow);

                double mb = reclaimed / (1024.0 * 1024.0);
                NotifyMutation(mb > 0
                    ? $"Local IPC: full RAM purge freed {mb:F0} MB."
                    : "Local IPC: full RAM purge completed.");

                return new RamPurgeResultDto(
                    Mode: "full",
                    Succeeded: true,
                    ReclaimedBytes: reclaimed,
                    Before: beforeDto,
                    After: afterDto);
            }

            bool ok = await Task.Run(_ramOptimizer.PurgeStandbyList, cancellationToken).ConfigureAwait(false);
            MemoryMetrics afterStandbyMetrics = _ramOptimizer.GetMemoryMetrics();
            MemoryStatusDto afterStandbyDto = MapMemoryMetrics(afterStandbyMetrics, DateTimeOffset.UtcNow);
            long standbyReclaimed = ok
                ? ComputeStandbyReclaimedBytes(beforeMetrics, afterStandbyMetrics)
                : 0;

            if (ok)
            {
                double mb = standbyReclaimed / (1024.0 * 1024.0);
                NotifyMutation(mb > 0
                    ? $"Local IPC: standby RAM purge freed {mb:F0} MB."
                    : "Local IPC: standby RAM purge completed.");
            }
            else
            {
                NotifyMutation("▲ Local IPC: standby RAM purge did not succeed.");
            }

            return new RamPurgeResultDto(
                Mode: "standby",
                Succeeded: ok,
                ReclaimedBytes: standbyReclaimed,
                Before: beforeDto,
                After: afterStandbyDto);
        }

        public async Task<BoostSetResultDto> SetBoostProfileAsync(string profile, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IpcMethodRouter.NormalizeBoostProfile(profile, out string canonical) ||
                !Enum.TryParse<BoostProfile>(canonical, ignoreCase: false, out BoostProfile parsed))
            {
                throw new ArgumentException(
                    "Parameter 'profile' must be one of: None, GameMode, WorkMode, StudyMode, CallMode, IdleMode.",
                    nameof(profile));
            }

            _onManualBoostOverride?.Invoke();
            bool ok = await _turboBoost.ActivateBoostAsync(parsed).ConfigureAwait(false);
            string activeProfile = _turboBoost.ActiveProfile.ToString();

            NotifyMutation(parsed == BoostProfile.None
                ? "Local IPC: restored Standard boost mode."
                : $"Local IPC: activated {parsed}.");

            return new BoostSetResultDto(
                RequestedProfile: canonical,
                ActiveProfile: activeProfile,
                Succeeded: ok);
        }

        public async Task<CpuTameResultDto> TameCpuHogsAsync(double minCpuThreshold, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!double.IsFinite(minCpuThreshold) ||
                minCpuThreshold < IpcMethodRouter.MinCpuThreshold ||
                minCpuThreshold > IpcMethodRouter.MaxCpuThreshold)
            {
                throw new ArgumentException(
                    $"Parameter 'minCpuThreshold' must be between {IpcMethodRouter.MinCpuThreshold:0.0} and {IpcMethodRouter.MaxCpuThreshold:0.0}.",
                    nameof(minCpuThreshold));
            }

            CpuCleanResult result = await _cpuOptimizer.CleanCpuBusyProcessesAsync(minCpuThreshold).ConfigureAwait(false);
            if (result.TamedCount > 0)
            {
                NotifyMutation(
                    $"Local IPC: {result.TamedCount} background {(result.TamedCount == 1 ? "process" : "processes")} set to EcoQoS.");
            }

            return new CpuTameResultDto(
                TamedCount: result.TamedCount,
                EstimatedCpuFreed: result.EstimatedCpuFreed,
                TamedProcesses: result.TamedProcesses.ToArray(),
                Summary: result.Summary);
        }

        public async Task<PowerSetResultDto> SetPowerPlanAsync(string planSelector, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(planSelector))
            {
                throw new ArgumentException("Parameter 'plan' must be a non-empty string.", nameof(planSelector));
            }

            List<PowerPlanInfo> plans = await Task.Run(_powerPlanService.GetPlans, cancellationToken).ConfigureAwait(false);
            PowerPlanInfo target = ResolvePowerPlan(plans, planSelector);

            bool ok = await Task.Run(() => _powerPlanService.SetActivePlan(target.Id), cancellationToken).ConfigureAwait(false);
            PowerPlanDto? activePlan;
            if (ok)
            {
                activePlan = new PowerPlanDto(target.Id, target.Name, IsActive: true);
                NotifyMutation($"Local IPC: power plan switched to {target.Name}.");
            }
            else
            {
                List<PowerPlanInfo> refreshed = await Task.Run(_powerPlanService.GetPlans, cancellationToken).ConfigureAwait(false);
                PowerPlanInfo? current = refreshed.FirstOrDefault(p => p.IsActive);
                activePlan = current is null ? null : new PowerPlanDto(current.Id, current.Name, current.IsActive);
            }

            return new PowerSetResultDto(
                ActivePlan: activePlan,
                Succeeded: ok);
        }

        internal static MemoryStatusDto MapMemoryMetrics(MemoryMetrics metrics, DateTimeOffset sampledAtUtc)
        {
            bool hasTotal = metrics.TotalPhysicalBytes > 0;
            bool hasStandby = metrics.StandbyBytes.HasValue;

            string status = (hasTotal, hasStandby) switch
            {
                (true, true) => "ok",
                (true, false) or (false, true) => "partial",
                _ => "unavailable"
            };

            return new MemoryStatusDto(
                Status: status,
                SampledAtUtc: sampledAtUtc,
                TotalPhysicalBytes: hasTotal ? metrics.TotalPhysicalBytes : null,
                AvailableBytes: hasTotal ? metrics.AvailableBytes : null,
                InUseBytes: hasTotal ? metrics.InUseBytes : null,
                StandbyBytes: metrics.StandbyBytes,
                FreeBytes: metrics.FreeBytes,
                InUsePercent: hasTotal ? metrics.InUsePercent : null,
                StandbyPercent: metrics.StandbyPercent,
                FreePercent: metrics.FreePercent);
        }

        internal static long ComputeStandbyReclaimedBytes(MemoryMetrics before, MemoryMetrics after)
        {
            if (before.StandbyBytes is ulong beforeStandby &&
                after.StandbyBytes is ulong afterStandby &&
                beforeStandby > afterStandby)
            {
                return (long)Math.Min(beforeStandby - afterStandby, (ulong)long.MaxValue);
            }

            if (after.AvailableBytes > before.AvailableBytes)
            {
                return (long)Math.Min(after.AvailableBytes - before.AvailableBytes, (ulong)long.MaxValue);
            }

            return 0;
        }

        internal static PowerPlanInfo ResolvePowerPlan(IReadOnlyList<PowerPlanInfo> plans, string planSelector)
        {
            if (string.IsNullOrWhiteSpace(planSelector))
            {
                throw new ArgumentException("Parameter 'plan' must be a non-empty string.", nameof(planSelector));
            }

            string selector = planSelector.Trim();
            if (Guid.TryParse(selector, out Guid targetGuid))
            {
                PowerPlanInfo? byId = plans.FirstOrDefault(p => p.Id == targetGuid);
                if (byId is null)
                {
                    throw new ArgumentException($"Power plan '{selector}' was not found.", nameof(planSelector));
                }

                return byId;
            }

            List<PowerPlanInfo> matches = plans
                .Where(p => string.Equals(p.Name, selector, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (matches.Count == 0)
            {
                throw new ArgumentException($"Power plan '{selector}' was not found.", nameof(planSelector));
            }

            if (matches.Count > 1)
            {
                throw new ArgumentException(
                    $"Power plan name '{selector}' matched multiple plans; specify the plan GUID instead.",
                    nameof(planSelector));
            }

            return matches[0];
        }

        internal static DateTimeOffset ToDateTimeOffset(DateTime value)
        {
            if (value.Kind == DateTimeKind.Utc)
            {
                return new DateTimeOffset(value, TimeSpan.Zero);
            }

            try
            {
                return new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Local));
            }
            catch (ArgumentOutOfRangeException)
            {
                return new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc), TimeSpan.Zero);
            }
        }

        private bool EvaluateControlEnabled()
        {
            try
            {
                return _isControlEnabled();
            }
            catch
            {
                return false;
            }
        }

        private void NotifyMutation(string message)
        {
            try
            {
                _onMutationNotice?.Invoke(message);
            }
            catch
            {
                // UI notifications must never break IPC mutation responses.
            }
        }
    }
}

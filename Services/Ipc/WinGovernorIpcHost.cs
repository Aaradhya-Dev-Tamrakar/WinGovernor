using System;
using System.Diagnostics;
using System.Threading;
using WinGovernor.Core;

namespace WinGovernor.Services.Ipc
{
    public sealed class WinGovernorIpcHost : IDisposable
    {
        private readonly NamedPipeIpcServer _server;
        private int _started;
        private int _disposed;

        public string PipeName => _server.PipeName;
        public bool IsStarted => Volatile.Read(ref _started) != 0;

        public WinGovernorIpcHost(
            RamOptimizerService ramOptimizer,
            CpuOptimizerService cpuOptimizer,
            TurboBoostService turboBoost,
            PowerPlanService powerPlanService,
            HungProcessWatchdogService hungWatchdog,
            SystemTweakService systemTweaks,
            Action<string>? onMutationNotice = null,
            Action? onManualBoostOverride = null)
            : this(
                new WinGovernorIpcBackend(
                    ramOptimizer,
                    cpuOptimizer,
                    turboBoost,
                    powerPlanService,
                    hungWatchdog,
                    systemTweaks,
                    () => AppPreferences.LocalIpcControlEnabled,
                    onMutationNotice,
                    onManualBoostOverride),
                () => AppPreferences.LocalIpcControlEnabled,
                IpcProtocol.GetDefaultPipeName())
        {
        }

        internal WinGovernorIpcHost(
            IWinGovernorBackend backend,
            Func<bool> isControlEnabled,
            string pipeName)
        {
            ArgumentNullException.ThrowIfNull(backend);
            ArgumentNullException.ThrowIfNull(isControlEnabled);

            var router = new IpcMethodRouter(backend, isControlEnabled);
            _server = new NamedPipeIpcServer(pipeName, router);
        }

        public bool TryStart()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            try
            {
                _server.Start();
                Volatile.Write(ref _started, 1);
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WinGovernorIpcHost] Failed to start IPC server '{PipeName}': {ex}");
                return false;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            Volatile.Write(ref _started, 0);
            try
            {
                _server.Dispose();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WinGovernorIpcHost] Error disposing IPC server '{PipeName}': {ex}");
            }
        }
    }
}

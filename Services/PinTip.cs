using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace WinGovernor.Services
{
    internal enum PinPromptReadiness
    {
        Ready,
        AlreadyPinned,
        NotManagedInstall,
        BlockedByPolicy,
        NotificationsDisabled
    }

    internal sealed record PinPromptDiagnostic(
        PinPromptReadiness Readiness,
        bool IsManagedInstall,
        bool IsAlreadyPinned,
        bool PolicyAllowsPinning,
        bool NotificationsAllowed,
        string Summary)
    {
        public bool CanRequestPrompt => Readiness == PinPromptReadiness.Ready;
    }

    /// <summary>
    /// Decides when to suggest pinning to the taskbar (once, on the second opening of an installed app)
    /// and performs read-only prerequisite diagnostics before any Windows taskbar pin prompt is attempted.
    /// </summary>
    internal static class PinTip
    {
        private const string ValueName = "PinTip"; // 1 = opened once, 2 = nothing left to show
        internal const string PushNotificationsKeyPath = @"Software\Microsoft\Windows\CurrentVersion\PushNotifications";
        internal const string NotificationSettingsKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings";
        internal const string ExplorerPolicyKeyPath = @"Software\Policies\Microsoft\Windows\Explorer";
        internal const string ToastEnabledValueName = "ToastEnabled";
        internal const string GlobalToastsEnabledValueName = "NOC_GLOBAL_SETTING_TOASTS_ENABLED";
        internal const string AppNotificationsEnabledValueName = "Enabled";
        internal const string NoPinningToTaskbarValueName = "NoPinningToTaskbar";

        private static string PinnedFolder => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");

        /// <summary>Call each time the window opens. True only for the opening that should show the tip.</summary>
        public static bool ShouldShow()
        {
            try
            {
                return ManagedInstall.IsManagedExecutable(Environment.ProcessPath) &&
                    ShouldShow(Registry.CurrentUser, @"Software\WinGovernor", PinnedFolder);
            }
            catch (Exception ex) // a tip must never stop the window from opening
            {
                Debug.WriteLine($"[PinTip] {ex.Message}");
                return false;
            }
        }

        internal static bool ShouldShow(RegistryKey root, string keyPath, string pinnedFolder)
        {
            using var key = root.CreateSubKey(keyPath);
            int state = key.GetValue(ValueName) as int? ?? 0;
            if (state >= 2) return false;

            // shortcut: finds the pin by its file name, so a renamed pin still gets the one tip.
            bool pinned = IsPinned(pinnedFolder);
            key.SetValue(ValueName, pinned ? 2 : state + 1, RegistryValueKind.DWord);
            return !pinned && state == 1;
        }

        internal static bool IsPinned(string pinnedFolder) =>
            !string.IsNullOrWhiteSpace(pinnedFolder) &&
            Directory.Exists(pinnedFolder) &&
            Directory.EnumerateFiles(pinnedFolder, "WinGovernor*.lnk").Any();

        /// <summary>
        /// Runs read-only prerequisite checks (install state, existing pin, Explorer policy, and Windows notification
        /// permission) before attempting Windows taskbar pin APIs such as RequestPinCurrentAppAsync.
        /// </summary>
        public static PinPromptDiagnostic DiagnosePromptReadiness(string? appUserModelId = null)
        {
            try
            {
                bool isManaged = ManagedInstall.IsManagedExecutable(Environment.ProcessPath);
                return DiagnosePromptReadiness(
                    Registry.CurrentUser,
                    PinnedFolder,
                    isManaged,
                    appUserModelId ?? ShellShortcuts.AppId);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PinTip] Diagnostic failed: {ex.Message}");
                return new PinPromptDiagnostic(
                    PinPromptReadiness.NotificationsDisabled,
                    IsManagedInstall: false,
                    IsAlreadyPinned: false,
                    PolicyAllowsPinning: true,
                    NotificationsAllowed: false,
                    Summary: "Could not verify Windows taskbar pin prerequisites; use the manual taskbar pin tip instead.");
            }
        }

        internal static PinPromptDiagnostic DiagnosePromptReadiness(
            RegistryKey root,
            string pinnedFolder,
            bool isManagedInstall,
            string? appUserModelId = null,
            string pushNotificationsKeyPath = PushNotificationsKeyPath,
            string notificationSettingsKeyPath = NotificationSettingsKeyPath,
            string explorerPolicyKeyPath = ExplorerPolicyKeyPath)
        {
            bool isPinned = IsPinned(pinnedFolder);
            bool policyAllows = IsPinningAllowedByPolicy(root, explorerPolicyKeyPath);
            bool notificationsAllowed = AreNotificationsAllowed(
                root,
                appUserModelId,
                pushNotificationsKeyPath,
                notificationSettingsKeyPath);

            if (isPinned)
            {
                return new PinPromptDiagnostic(
                    PinPromptReadiness.AlreadyPinned,
                    isManagedInstall,
                    IsAlreadyPinned: true,
                    PolicyAllowsPinning: policyAllows,
                    NotificationsAllowed: notificationsAllowed,
                    Summary: "WinGovernor is already pinned to the taskbar.");
            }

            if (!isManagedInstall)
            {
                return new PinPromptDiagnostic(
                    PinPromptReadiness.NotManagedInstall,
                    IsManagedInstall: false,
                    IsAlreadyPinned: false,
                    PolicyAllowsPinning: policyAllows,
                    NotificationsAllowed: notificationsAllowed,
                    Summary: "Install WinGovernor in Program Files before pinning to the taskbar.");
            }

            if (!policyAllows)
            {
                return new PinPromptDiagnostic(
                    PinPromptReadiness.BlockedByPolicy,
                    IsManagedInstall: true,
                    IsAlreadyPinned: false,
                    PolicyAllowsPinning: false,
                    NotificationsAllowed: notificationsAllowed,
                    Summary: "Taskbar pinning is disabled by Windows policy (NoPinningToTaskbar).");
            }

            if (!notificationsAllowed)
            {
                return new PinPromptDiagnostic(
                    PinPromptReadiness.NotificationsDisabled,
                    IsManagedInstall: true,
                    IsAlreadyPinned: false,
                    PolicyAllowsPinning: true,
                    NotificationsAllowed: false,
                    Summary: "Windows notifications are disabled; enable notifications before requesting the taskbar pin prompt.");
            }

            return new PinPromptDiagnostic(
                PinPromptReadiness.Ready,
                IsManagedInstall: true,
                IsAlreadyPinned: false,
                PolicyAllowsPinning: true,
                NotificationsAllowed: true,
                Summary: "Windows taskbar pin prerequisites are satisfied.");
        }

        /// <summary>
        /// Read-only check of HKCU notification settings required by Windows before RequestPinCurrentAppAsync
        /// can present its confirmation prompt. Missing values default to allowed.
        /// </summary>
        internal static bool AreNotificationsAllowed(
            RegistryKey root,
            string? appUserModelId = null,
            string pushNotificationsKeyPath = PushNotificationsKeyPath,
            string notificationSettingsKeyPath = NotificationSettingsKeyPath)
        {
            if (ReadDword(root, pushNotificationsKeyPath, ToastEnabledValueName) == 0)
                return false;

            if (ReadDword(root, notificationSettingsKeyPath, GlobalToastsEnabledValueName) == 0)
                return false;

            if (!string.IsNullOrWhiteSpace(appUserModelId))
            {
                string appKeyPath = $@"{notificationSettingsKeyPath}\{appUserModelId.Trim()}";
                if (ReadDword(root, appKeyPath, AppNotificationsEnabledValueName) == 0)
                    return false;
            }

            return true;
        }

        internal static bool IsPinningAllowedByPolicy(
            RegistryKey root,
            string explorerPolicyKeyPath = ExplorerPolicyKeyPath) =>
            ReadDword(root, explorerPolicyKeyPath, NoPinningToTaskbarValueName) != 1;

        public static string GetFallbackTipMessage(PinPromptDiagnostic diagnostic) =>
            diagnostic.Readiness switch
            {
                PinPromptReadiness.AlreadyPinned =>
                    "WinGovernor is already pinned to your taskbar.",
                PinPromptReadiness.NotManagedInstall =>
                    "Install WinGovernor in Program Files, then right-click its taskbar icon and choose Pin to taskbar.",
                PinPromptReadiness.BlockedByPolicy =>
                    "Taskbar pinning is restricted by Windows policy on this device.",
                PinPromptReadiness.NotificationsDisabled =>
                    "Windows notifications are turned off, so the automatic pin prompt is unavailable. Right-click WinGovernor on the taskbar and choose Pin to taskbar.",
                _ =>
                    "Right-click WinGovernor on the taskbar and choose Pin to taskbar for one-click access."
            };

        internal static bool CanShowPinButton(PinPromptDiagnostic diagnostic, Func<bool>? isOsPinningAllowed = null)
        {
            if (!diagnostic.CanRequestPrompt) return false;
            try
            {
                return (isOsPinningAllowed ?? TryIsPinningAllowed)();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PinTip] OS pinning probe failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Direct WinRT/COM check against Windows.UI.Shell.TaskbarManager without referencing the Windows SDK projection.
        /// Returns true only when the OS reports both IsSupported and IsPinningAllowed.
        /// </summary>
        internal static bool TryIsPinningAllowed() => TaskbarManagerInterop.TryIsPinningAllowed();

        /// <summary>
        /// Requests the Windows taskbar pin confirmation prompt if and only if local diagnostics pass
        /// and Windows reports pinning is allowed. Returns true if the user accepted the pin prompt.
        /// </summary>
        public static Task<bool> RequestPinCurrentAppAsync(string? appUserModelId = null, TimeSpan? timeout = null)
        {
            PinPromptDiagnostic diagnostic = DiagnosePromptReadiness(appUserModelId);
            if (!diagnostic.CanRequestPrompt) return Task.FromResult(false);
            return RequestPinCurrentAppAsync(diagnostic, () => TaskbarManagerInterop.RequestPinCurrentApp(timeout ?? TimeSpan.FromMinutes(2)));
        }

        internal static Task<bool> RequestPinCurrentAppAsync(PinPromptDiagnostic diagnostic, Func<bool> requestAction)
        {
            if (!diagnostic.CanRequestPrompt) return Task.FromResult(false);
            return Task.Run(() =>
            {
                try
                {
                    return requestAction();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[PinTip] RequestPinCurrentAppAsync failed: {ex.Message}");
                    return false;
                }
            });
        }

        private static int? ReadDword(RegistryKey root, string subKeyPath, string valueName)
        {
            try
            {
                using RegistryKey? key = root.OpenSubKey(subKeyPath);
                return key?.GetValue(valueName) is int value ? value : null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Minimal direct WinRT COM interop for Windows.UI.Shell.TaskbarManager (avoids ~25 MB SDK projection package).
        /// GUIDs and vtable slots match Windows.UI.Shell and Windows.Foundation WinMD definitions.
        /// </summary>
        private static class TaskbarManagerInterop
        {
            private const string RuntimeClass = "Windows.UI.Shell.TaskbarManager";
            private const int AsyncStatusStarted = 0;
            private const int AsyncStatusCompleted = 1;
            private const int SlotStaticsGetDefault = 6;
            private const int SlotManagerGetIsSupported = 6;
            private const int SlotManagerGetIsPinningAllowed = 7;
            private const int SlotManagerRequestPinCurrentAppAsync = 10;
            private const int SlotAsyncOperationGetResults = 8;
            private const int SlotAsyncInfoGetStatus = 7;
            private const int SlotAsyncInfoClose = 10;

            private static readonly Guid IidTaskbarManagerStatics = new("db32ab74-de52-4fe6-b7b6-95ff9f8395df");
            private static readonly Guid IidAsyncInfo = new("00000036-0000-0000-c000-000000000046");

            [UnmanagedFunctionPointer(CallingConvention.StdCall)]
            private delegate int GetDefaultDelegate(IntPtr self, out IntPtr taskbarManager);

            [UnmanagedFunctionPointer(CallingConvention.StdCall)]
            private delegate int GetBooleanDelegate(IntPtr self, out byte value);

            [UnmanagedFunctionPointer(CallingConvention.StdCall)]
            private delegate int RequestPinDelegate(IntPtr self, out IntPtr asyncOperation);

            [UnmanagedFunctionPointer(CallingConvention.StdCall)]
            private delegate int GetStatusDelegate(IntPtr self, out int status);

            [UnmanagedFunctionPointer(CallingConvention.StdCall)]
            private delegate int CloseDelegate(IntPtr self);

            [DllImport("combase.dll", ExactSpelling = true, PreserveSig = true)]
            private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

            [DllImport("combase.dll", ExactSpelling = true, PreserveSig = true)]
            private static extern int WindowsCreateString(
                [MarshalAs(UnmanagedType.LPWStr)] string sourceString,
                uint length,
                out IntPtr hstring);

            [DllImport("combase.dll", ExactSpelling = true, PreserveSig = true)]
            private static extern int WindowsDeleteString(IntPtr hstring);

            public static bool TryIsPinningAllowed()
            {
                IntPtr manager = GetDefaultManager();
                if (manager == IntPtr.Zero) return false;
                try
                {
                    return IsSupportedAndAllowed(manager);
                }
                finally
                {
                    Marshal.Release(manager);
                }
            }

            public static bool RequestPinCurrentApp(TimeSpan timeout)
            {
                IntPtr manager = GetDefaultManager();
                if (manager == IntPtr.Zero) return false;
                try
                {
                    if (!IsSupportedAndAllowed(manager)) return false;

                    var requestPin = GetVTableMethod<RequestPinDelegate>(manager, SlotManagerRequestPinCurrentAppAsync);
                    int hr = requestPin(manager, out IntPtr asyncOp);
                    if (hr < 0 || asyncOp == IntPtr.Zero) return false;
                    try
                    {
                        return WaitForBooleanResult(asyncOp, timeout);
                    }
                    finally
                    {
                        Marshal.Release(asyncOp);
                    }
                }
                finally
                {
                    Marshal.Release(manager);
                }
            }

            private static bool IsSupportedAndAllowed(IntPtr manager)
            {
                var getSupported = GetVTableMethod<GetBooleanDelegate>(manager, SlotManagerGetIsSupported);
                if (getSupported(manager, out byte isSupported) < 0 || isSupported == 0) return false;

                var getAllowed = GetVTableMethod<GetBooleanDelegate>(manager, SlotManagerGetIsPinningAllowed);
                return getAllowed(manager, out byte isAllowed) >= 0 && isAllowed != 0;
            }

            private static IntPtr GetDefaultManager()
            {
                IntPtr hClass = IntPtr.Zero;
                IntPtr factory = IntPtr.Zero;
                try
                {
                    if (WindowsCreateString(RuntimeClass, (uint)RuntimeClass.Length, out hClass) < 0 || hClass == IntPtr.Zero)
                        return IntPtr.Zero;

                    Guid iid = IidTaskbarManagerStatics;
                    if (RoGetActivationFactory(hClass, ref iid, out factory) < 0 || factory == IntPtr.Zero)
                        return IntPtr.Zero;

                    var getDefault = GetVTableMethod<GetDefaultDelegate>(factory, SlotStaticsGetDefault);
                    return getDefault(factory, out IntPtr manager) >= 0 ? manager : IntPtr.Zero;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[PinTip] TaskbarManager activation failed: {ex.Message}");
                    return IntPtr.Zero;
                }
                finally
                {
                    if (factory != IntPtr.Zero) Marshal.Release(factory);
                    if (hClass != IntPtr.Zero) WindowsDeleteString(hClass);
                }
            }

            private static bool WaitForBooleanResult(IntPtr asyncOp, TimeSpan timeout)
            {
                Guid iidInfo = IidAsyncInfo;
                if (Marshal.QueryInterface(asyncOp, in iidInfo, out IntPtr asyncInfo) < 0 || asyncInfo == IntPtr.Zero)
                    return false;

                try
                {
                    var getStatus = GetVTableMethod<GetStatusDelegate>(asyncInfo, SlotAsyncInfoGetStatus);
                    var sw = Stopwatch.StartNew();
                    int status = AsyncStatusStarted;
                    while (sw.Elapsed < timeout)
                    {
                        if (getStatus(asyncInfo, out status) < 0) return false;
                        if (status != AsyncStatusStarted) break;
                        System.Threading.Thread.Sleep(50);
                    }

                    if (status != AsyncStatusCompleted) return false;

                    var getResults = GetVTableMethod<GetBooleanDelegate>(asyncOp, SlotAsyncOperationGetResults);
                    return getResults(asyncOp, out byte pinned) >= 0 && pinned != 0;
                }
                finally
                {
                    try
                    {
                        var close = GetVTableMethod<CloseDelegate>(asyncInfo, SlotAsyncInfoClose);
                        close(asyncInfo);
                    }
                    catch { }
                    Marshal.Release(asyncInfo);
                }
            }

            private static T GetVTableMethod<T>(IntPtr comObject, int slotIndex) where T : Delegate
            {
                IntPtr vtable = Marshal.ReadIntPtr(comObject);
                IntPtr fnPtr = Marshal.ReadIntPtr(vtable, slotIndex * IntPtr.Size);
                return Marshal.GetDelegateForFunctionPointer<T>(fnPtr);
            }
        }
    }
}

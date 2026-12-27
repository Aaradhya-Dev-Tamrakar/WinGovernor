using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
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
                    appUserModelId);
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
    }
}

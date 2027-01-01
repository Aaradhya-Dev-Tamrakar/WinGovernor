using System;
using Microsoft.Win32;
using WinGovernor.Models;

namespace WinGovernor.Services
{
    internal static class AppPreferences
    {
        internal const string DefaultKeyPath = @"Software\WinGovernor";
        internal const string MachineKeyPath = @"SOFTWARE\WinGovernor";
        internal const string PaletteValueName = "Palette";
        internal const string MinimizeToTrayValueName = "MinimizeToTray";
        internal const string AutoUpdateValueName = "AutoUpdate";
        internal const string LocalIpcControlEnabledValueName = "LocalIpcControlEnabled";
        internal const string StorageMaxWorkersValueName = "StorageMaxWorkers";
        internal const string StorageWorkerTimeoutSecondsValueName = "StorageWorkerTimeoutSeconds";
        internal const string AdvisorEnabledValueName = "AdvisorEnabled";
        internal const string AdvisorConsentAcceptedValueName = "AdvisorConsentAccepted";
        internal const string AdvisorBaseUrlValueName = "AdvisorBaseUrl";
        internal const string AdvisorModelValueName = "AdvisorModel";
        internal const string AdvisorMaxGroupsPerRequestValueName = "AdvisorMaxGroupsPerRequest";

        internal const int DefaultStorageMaxWorkers = 3;
        internal const int MinTimeoutSeconds = 30;
        internal const int MaxTimeoutSeconds = 600;
        internal const int DefaultTimeoutSeconds = 120;

        public static AppPalette Palette
        {
            get => GetPalette(Registry.CurrentUser, DefaultKeyPath);
            set => SetPalette(Registry.CurrentUser, DefaultKeyPath, value);
        }

        public static bool MinimizeToTray
        {
            get => GetMinimizeToTray(Registry.CurrentUser, DefaultKeyPath);
            set => SetMinimizeToTray(Registry.CurrentUser, DefaultKeyPath, value);
        }

        public static bool AutoUpdate
        {
            get => GetAutoUpdate(Registry.CurrentUser, DefaultKeyPath);
            set => SetAutoUpdate(Registry.CurrentUser, DefaultKeyPath, value);
        }

        public static bool LocalIpcControlEnabled
        {
            get => GetLocalIpcControlEnabled(Registry.LocalMachine, MachineKeyPath);
            set => SetLocalIpcControlEnabled(Registry.LocalMachine, MachineKeyPath, value);
        }

        public static int StorageMaxWorkers
        {
            get => GetStorageMaxWorkers(Registry.CurrentUser, DefaultKeyPath);
            set => SetStorageMaxWorkers(Registry.CurrentUser, DefaultKeyPath, value);
        }

        public static int StorageWorkerTimeoutSeconds
        {
            get => GetStorageWorkerTimeoutSeconds(Registry.CurrentUser, DefaultKeyPath);
            set => SetStorageWorkerTimeoutSeconds(Registry.CurrentUser, DefaultKeyPath, value);
        }

        public static StorageScanOptions BuildScanOptions() =>
            BuildScanOptions(Registry.CurrentUser, DefaultKeyPath);

        public static bool AdvisorEnabled
        {
            get => GetAdvisorEnabled(Registry.CurrentUser, DefaultKeyPath);
            set => SetAdvisorEnabled(Registry.CurrentUser, DefaultKeyPath, value);
        }

        public static bool AdvisorConsentAccepted
        {
            get => GetAdvisorConsentAccepted(Registry.CurrentUser, DefaultKeyPath);
            set => SetAdvisorConsentAccepted(Registry.CurrentUser, DefaultKeyPath, value);
        }

        public static string AdvisorBaseUrl
        {
            get => GetAdvisorBaseUrl(Registry.CurrentUser, DefaultKeyPath);
            set => SetAdvisorBaseUrl(Registry.CurrentUser, DefaultKeyPath, value);
        }

        public static string AdvisorModel
        {
            get => GetAdvisorModel(Registry.CurrentUser, DefaultKeyPath);
            set => SetAdvisorModel(Registry.CurrentUser, DefaultKeyPath, value);
        }

        public static int AdvisorMaxGroupsPerRequest
        {
            get => GetAdvisorMaxGroupsPerRequest(Registry.CurrentUser, DefaultKeyPath);
            set => SetAdvisorMaxGroupsPerRequest(Registry.CurrentUser, DefaultKeyPath, value);
        }

        public static StorageAdvisorSettings BuildAdvisorSettings() =>
            BuildAdvisorSettings(Registry.CurrentUser, DefaultKeyPath);

        internal static AppPalette GetPalette(RegistryKey root, string subKeyPath)
        {
            string value = GetString(root, subKeyPath, PaletteValueName, nameof(AppPalette.Clay));
            return Enum.TryParse<AppPalette>(value, ignoreCase: true, out AppPalette parsed)
                ? parsed
                : AppPalette.Clay;
        }

        internal static void SetPalette(RegistryKey root, string subKeyPath, AppPalette value) =>
            _ = TrySetPalette(root, subKeyPath, value);

        internal static bool TrySetPalette(RegistryKey root, string subKeyPath, AppPalette value) =>
            TrySetString(root, subKeyPath, PaletteValueName, value.ToString());

        internal static bool GetMinimizeToTray(RegistryKey root, string subKeyPath) =>
            GetInt(root, subKeyPath, MinimizeToTrayValueName, 1) != 0;

        internal static void SetMinimizeToTray(RegistryKey root, string subKeyPath, bool value) =>
            _ = TrySetMinimizeToTray(root, subKeyPath, value);

        internal static bool TrySetMinimizeToTray(RegistryKey root, string subKeyPath, bool value) =>
            TrySetInt(root, subKeyPath, MinimizeToTrayValueName, value ? 1 : 0);

        internal static bool GetAutoUpdate(RegistryKey root, string subKeyPath) =>
            GetInt(root, subKeyPath, AutoUpdateValueName, 1) != 0;

        internal static void SetAutoUpdate(RegistryKey root, string subKeyPath, bool value) =>
            _ = TrySetAutoUpdate(root, subKeyPath, value);

        internal static bool TrySetAutoUpdate(RegistryKey root, string subKeyPath, bool value) =>
            TrySetInt(root, subKeyPath, AutoUpdateValueName, value ? 1 : 0);

        internal static bool GetLocalIpcControlEnabled(RegistryKey root, string subKeyPath) =>
            GetInt(root, subKeyPath, LocalIpcControlEnabledValueName, 0) != 0;

        internal static void SetLocalIpcControlEnabled(RegistryKey root, string subKeyPath, bool value) =>
            _ = TrySetLocalIpcControlEnabled(root, subKeyPath, value);

        internal static bool TrySetLocalIpcControlEnabled(RegistryKey root, string subKeyPath, bool value) =>
            TrySetInt(root, subKeyPath, LocalIpcControlEnabledValueName, value ? 1 : 0);

        internal static int GetStorageMaxWorkers(RegistryKey root, string subKeyPath) =>
            Math.Clamp(
                GetInt(root, subKeyPath, StorageMaxWorkersValueName, DefaultStorageMaxWorkers),
                StorageScanOptions.MinWorkers,
                StorageScanOptions.MaxSupportedWorkers);

        internal static void SetStorageMaxWorkers(RegistryKey root, string subKeyPath, int value) =>
            SetInt(
                root,
                subKeyPath,
                StorageMaxWorkersValueName,
                Math.Clamp(value, StorageScanOptions.MinWorkers, StorageScanOptions.MaxSupportedWorkers));

        internal static int GetStorageWorkerTimeoutSeconds(RegistryKey root, string subKeyPath) =>
            Math.Clamp(
                GetInt(root, subKeyPath, StorageWorkerTimeoutSecondsValueName, DefaultTimeoutSeconds),
                MinTimeoutSeconds,
                MaxTimeoutSeconds);

        internal static void SetStorageWorkerTimeoutSeconds(RegistryKey root, string subKeyPath, int value) =>
            SetInt(
                root,
                subKeyPath,
                StorageWorkerTimeoutSecondsValueName,
                Math.Clamp(value, MinTimeoutSeconds, MaxTimeoutSeconds));

        internal static StorageScanOptions BuildScanOptions(RegistryKey root, string subKeyPath) => new()
        {
            MaxWorkers = GetStorageMaxWorkers(root, subKeyPath),
            WorkerTimeout = TimeSpan.FromSeconds(GetStorageWorkerTimeoutSeconds(root, subKeyPath))
        };

        internal static bool GetAdvisorEnabled(RegistryKey root, string subKeyPath) =>
            GetInt(root, subKeyPath, AdvisorEnabledValueName, 0) != 0;

        internal static void SetAdvisorEnabled(RegistryKey root, string subKeyPath, bool value) =>
            SetInt(root, subKeyPath, AdvisorEnabledValueName, value ? 1 : 0);

        internal static bool GetAdvisorConsentAccepted(RegistryKey root, string subKeyPath) =>
            GetInt(root, subKeyPath, AdvisorConsentAcceptedValueName, 0) != 0;

        internal static void SetAdvisorConsentAccepted(RegistryKey root, string subKeyPath, bool value) =>
            SetInt(root, subKeyPath, AdvisorConsentAcceptedValueName, value ? 1 : 0);

        internal static string GetAdvisorBaseUrl(RegistryKey root, string subKeyPath)
        {
            string value = GetString(root, subKeyPath, AdvisorBaseUrlValueName, StorageAdvisorConstants.DefaultBaseUrl);
            return string.IsNullOrWhiteSpace(value) ? StorageAdvisorConstants.DefaultBaseUrl : value.Trim();
        }

        internal static void SetAdvisorBaseUrl(RegistryKey root, string subKeyPath, string value)
        {
            string normalized = string.IsNullOrWhiteSpace(value)
                ? StorageAdvisorConstants.DefaultBaseUrl
                : value.Trim();
            SetString(root, subKeyPath, AdvisorBaseUrlValueName, normalized);
        }

        internal static string GetAdvisorModel(RegistryKey root, string subKeyPath)
        {
            string value = GetString(root, subKeyPath, AdvisorModelValueName, StorageAdvisorConstants.DefaultModel);
            return string.IsNullOrWhiteSpace(value) ? StorageAdvisorConstants.DefaultModel : value.Trim();
        }

        internal static void SetAdvisorModel(RegistryKey root, string subKeyPath, string value)
        {
            string normalized = string.IsNullOrWhiteSpace(value)
                ? StorageAdvisorConstants.DefaultModel
                : value.Trim();
            SetString(root, subKeyPath, AdvisorModelValueName, normalized);
        }

        internal static int GetAdvisorMaxGroupsPerRequest(RegistryKey root, string subKeyPath) =>
            Math.Clamp(
                GetInt(root, subKeyPath, AdvisorMaxGroupsPerRequestValueName, StorageAdvisorConstants.DefaultMaxGroupsPerRequest),
                StorageAdvisorConstants.MinGroupsPerRequest,
                StorageAdvisorConstants.MaxGroupsPerRequest);

        internal static void SetAdvisorMaxGroupsPerRequest(RegistryKey root, string subKeyPath, int value) =>
            SetInt(
                root,
                subKeyPath,
                AdvisorMaxGroupsPerRequestValueName,
                Math.Clamp(
                    value,
                    StorageAdvisorConstants.MinGroupsPerRequest,
                    StorageAdvisorConstants.MaxGroupsPerRequest));

        internal static StorageAdvisorSettings BuildAdvisorSettings(RegistryKey root, string subKeyPath) => new(
            Enabled: GetAdvisorEnabled(root, subKeyPath),
            ConsentAccepted: GetAdvisorConsentAccepted(root, subKeyPath),
            BaseUrl: GetAdvisorBaseUrl(root, subKeyPath),
            Model: GetAdvisorModel(root, subKeyPath),
            MaxGroupsPerRequest: GetAdvisorMaxGroupsPerRequest(root, subKeyPath));

        private static int GetInt(RegistryKey root, string subKeyPath, string valueName, int defaultValue)
        {
            try
            {
                using RegistryKey? key = root.OpenSubKey(subKeyPath);
                return key?.GetValue(valueName) is int value ? value : defaultValue;
            }
            catch
            {
                return defaultValue;
            }
        }

        private static void SetInt(RegistryKey root, string subKeyPath, string valueName, int value) =>
            _ = TrySetInt(root, subKeyPath, valueName, value);

        internal static bool TrySetInt(RegistryKey root, string subKeyPath, string valueName, int value)
        {
            try
            {
                using RegistryKey? key = root.CreateSubKey(subKeyPath);
                if (key == null) return false;
                key.SetValue(valueName, value, RegistryValueKind.DWord);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string GetString(RegistryKey root, string subKeyPath, string valueName, string defaultValue)
        {
            try
            {
                using RegistryKey? key = root.OpenSubKey(subKeyPath);
                return key?.GetValue(valueName) is string value ? value : defaultValue;
            }
            catch
            {
                return defaultValue;
            }
        }

        private static void SetString(RegistryKey root, string subKeyPath, string valueName, string value) =>
            _ = TrySetString(root, subKeyPath, valueName, value);

        internal static bool TrySetString(RegistryKey root, string subKeyPath, string valueName, string value)
        {
            try
            {
                using RegistryKey? key = root.CreateSubKey(subKeyPath);
                if (key == null) return false;
                key.SetValue(valueName, value, RegistryValueKind.String);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}

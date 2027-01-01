using System;
using System.Collections.Generic;
using System.IO;
using System.Security;
using Microsoft.Win32;

namespace WinGovernor.Services
{
    public sealed class AutoProfileRuleService
    {
        private const string SettingsKeyPath = @"Software\WinGovernor";
        private const string EnabledValueName = "AutoProfileRulesEnabled";
        private readonly Func<string, object?> _readSetting;
        private readonly Action<string, object?> _writeSetting;
        private BoostProfile _pendingProfile;
        private int _consecutiveMatches;
        private int _requiredConsecutiveMatches = 2;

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

        public BoostProfile EvaluateTargetProfile(
            IEnumerable<string> runningProcessNames,
            BoostProfile currentProfile,
            bool isManuallyOverridden)
        {
            ArgumentNullException.ThrowIfNull(runningProcessNames);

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
}

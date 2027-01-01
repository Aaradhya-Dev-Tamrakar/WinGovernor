using System;
using System.Collections.Generic;
using WinGovernor.Models;

namespace WinGovernor.Services.StartupOrchestration
{
    /// <summary>
    /// Classifies raw startup entries into eligible vs protected.
    /// Windows components, drivers, security software, trigger-started services, and WinGovernor itself
    /// are always protected and forced to <see cref="StartupDecision.LeaveUnderWindowsControl"/>.
    /// </summary>
    public sealed class StartupProtectionPolicy
    {
        private static readonly HashSet<string> SecurityServiceNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "WinDefend",
            "WdNisSvc",
            "Sense",
            "SecurityHealthService",
            "mpssvc",
            "wscsvc",
            "MDCoreSvc",
            "MsSecFlt",
            "CSFalconService",
            "SentinelAgent",
            "SentinelStaticEngine",
            "MBAMService",
            "ekrn",
            "bdagent",
            "vsserv",
            "avp",
            "AvastSvc",
            "AVG",
            "SAVService",
            "Sophos",
            "McShield",
            "NortonSecurity",
            "TMBMServer",
        };

        private static readonly string[] SecurityTokens =
        [
            "windows defender",
            "msmpeng.exe",
            "securityhealth",
            "crowdstrike",
            "csfalcon",
            "sentinelone",
            "malwarebytes",
            "bitdefender",
            "kaspersky",
            "eset",
            "sophos",
            "symantec",
            "norton",
            "mcafee",
            "avast",
            "trend micro",
        ];

        private static readonly HashSet<string> CoreWindowsServices = new(StringComparer.OrdinalIgnoreCase)
        {
            "RpcSs",
            "DcomLaunch",
            "BrokerInfrastructure",
            "Power",
            "SystemEventsBroker",
            "LSM",
            "SamSs",
            "EventLog",
            "EventSystem",
            "PlugPlay",
            "ProfSvc",
            "Schedule",
            "BFE",
            "Dhcp",
            "Dnscache",
            "LanmanServer",
            "LanmanWorkstation",
            "Netman",
            "NlaSvc",
            "nsi",
            "Themes",
            "UserManager",
            "Winmgmt",
            "CryptSvc",
            "CoreMessagingRegistrar",
            "Audiosrv",
            "AudioEndpointBuilder",
            "FontCache",
            "gpsvc",
            "W32Time",
            "wuauserv",
            "UsoSvc",
            "TrustedInstaller",
        };

        public StartupEntry Classify(RawStartupEntry raw)
        {
            ArgumentNullException.ThrowIfNull(raw);

            StartupProtectionReason reason = EvaluateProtectionReason(raw);
            bool isProtected = reason != StartupProtectionReason.None;

            return new StartupEntry
            {
                EntryId = raw.EntryId,
                DisplayName = raw.DisplayName,
                Source = raw.Source,
                Location = raw.Location,
                Command = raw.Command,
                Publisher = raw.Publisher,
                ServiceName = raw.ServiceName,
                ServiceStartType = raw.ServiceStartType,
                IsDelayedAutoStart = raw.IsDelayedAutoStart,
                IsTriggerStarted = raw.IsTriggerStarted,
                IsDriver = raw.IsDriver,
                IsEnabled = raw.IsEnabled,
                RegistryValueKind = raw.RegistryValueKind,
                Eligibility = isProtected ? StartupEligibility.Protected : StartupEligibility.Eligible,
                ProtectionReason = reason,
                ForcedDecision = isProtected ? StartupDecision.LeaveUnderWindowsControl : null,
            };
        }

        public StartupProtectionReason EvaluateProtectionReason(RawStartupEntry raw)
        {
            if (raw.Source == StartupEntrySource.PackagedStartupTask)
                return StartupProtectionReason.WindowsComponent;

            if (IsSelfManaged(raw))
                return StartupProtectionReason.SelfManaged;

            if (raw.IsDriver || IsDriverEntry(raw))
                return StartupProtectionReason.Driver;

            if (raw.IsSecuritySoftware || IsSecurityEntry(raw))
                return StartupProtectionReason.SecuritySoftware;

            if (raw.Source == StartupEntrySource.WindowsService && raw.IsTriggerStarted)
                return StartupProtectionReason.TriggerStartedService;

            if (IsWindowsComponent(raw))
                return StartupProtectionReason.WindowsComponent;

            return StartupProtectionReason.None;
        }

        private static bool IsSelfManaged(RawStartupEntry raw) =>
            ContainsToken(raw.DisplayName, "WinGovernor") ||
            ContainsToken(raw.Location, "WinGovernor") ||
            ContainsToken(raw.Command, "WinGovernor.exe") ||
            ContainsToken(raw.ServiceName, "WinGovernor") ||
            ContainsToken(raw.Location, "NovaOptimizer");

        private static bool IsDriverEntry(RawStartupEntry raw)
        {
            if (raw.ServiceStartType is ServiceStartupType.Boot or ServiceStartupType.System)
                return true;

            string cmd = NormalizePath(raw.Command);
            return cmd.Contains(@"\system32\drivers\", StringComparison.OrdinalIgnoreCase) ||
                   cmd.EndsWith(".sys", StringComparison.OrdinalIgnoreCase) ||
                   cmd.Contains(".sys ", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsSecurityEntry(RawStartupEntry raw)
        {
            if (!string.IsNullOrWhiteSpace(raw.ServiceName) && SecurityServiceNames.Contains(raw.ServiceName))
                return true;

            foreach (string token in SecurityTokens)
            {
                if (ContainsToken(raw.DisplayName, token) ||
                    ContainsToken(raw.Command, token) ||
                    ContainsToken(raw.Publisher, token) ||
                    ContainsToken(raw.Location, token))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsWindowsComponent(RawStartupEntry raw)
        {
            if (!string.IsNullOrWhiteSpace(raw.ServiceName) && CoreWindowsServices.Contains(raw.ServiceName))
                return true;

            if (raw.Source == StartupEntrySource.ScheduledTask &&
                raw.Location.StartsWith(@"\Microsoft\Windows\", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (string.Equals(raw.Publisher?.Trim(), "Microsoft Windows", StringComparison.OrdinalIgnoreCase))
                return true;

            string cmd = NormalizePath(raw.Command);
            if (cmd.Contains(@"\windows\system32\", StringComparison.OrdinalIgnoreCase) ||
                cmd.Contains(@"\windows\syswow64\", StringComparison.OrdinalIgnoreCase) ||
                cmd.Contains(@"%systemroot%\system32\", StringComparison.OrdinalIgnoreCase) ||
                cmd.Contains(@"%windir%\system32\", StringComparison.OrdinalIgnoreCase) ||
                cmd.Contains("svchost.exe", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        private static string NormalizePath(string value) =>
            string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim().Trim('"').Replace('/', '\\');

        private static bool ContainsToken(string? text, string token) =>
            !string.IsNullOrWhiteSpace(text) &&
            text.Contains(token, StringComparison.OrdinalIgnoreCase);
    }
}

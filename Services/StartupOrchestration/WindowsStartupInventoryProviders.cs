using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Xml.Linq;
using Microsoft.Win32;
using WinGovernor.Models;

namespace WinGovernor.Services.StartupOrchestration
{
    /// <summary>
    /// Default read-only Windows Services provider reading HKLM\SYSTEM\CurrentControlSet\Services.
    /// Captures Automatic and Automatic (Delayed Start) services along with driver and trigger-start flags,
    /// and optionally inspects snapshot-tracked OnDemand services even when set to Manual (3) or Disabled (4).
    /// </summary>
    public sealed class WindowsServiceInventoryProvider : IWindowsServiceInventoryProvider
    {
        private const string ServicesKeyPath = @"SYSTEM\CurrentControlSet\Services";
        private const int StartBoot = 0;
        private const int StartSystem = 1;
        private const int StartAuto = 2;
        private const int StartManual = 3;
        private const int StartDisabled = 4;
        private const int TypeKernelDriver = 0x1;
        private const int TypeFileSystemDriver = 0x2;

        private readonly Func<IReadOnlyCollection<string>>? _trackedServiceNamesProvider;

        public WindowsServiceInventoryProvider()
            : this(trackedServiceNamesProvider: null)
        {
        }

        public WindowsServiceInventoryProvider(Func<IReadOnlyCollection<string>>? trackedServiceNamesProvider)
        {
            _trackedServiceNamesProvider = trackedServiceNamesProvider;
        }

        internal bool TracksManagedServices => _trackedServiceNamesProvider != null;

        public IReadOnlyList<RawStartupEntry> EnumerateAutomaticServices()
        {
            var results = new List<RawStartupEntry>();
            var trackedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (_trackedServiceNamesProvider != null)
            {
                foreach (string name in _trackedServiceNamesProvider())
                {
                    if (!string.IsNullOrWhiteSpace(name))
                        trackedNames.Add(name);
                }
            }

            try
            {
                using var servicesRoot = Registry.LocalMachine.OpenSubKey(ServicesKeyPath, writable: false);
                if (servicesRoot == null) return results;

                foreach (string serviceName in servicesRoot.GetSubKeyNames())
                {
                    try
                    {
                        using var key = servicesRoot.OpenSubKey(serviceName, writable: false);
                        if (key == null) continue;

                        if (key.GetValue("Start") is not int startValue) continue;
                        bool isTracked = trackedNames.Contains(serviceName);
                        if (startValue is not (StartAuto or StartBoot or StartSystem) && !isTracked) continue;

                        int serviceType = key.GetValue("Type") is int t ? t : 0;
                        bool isDriver = (serviceType & (TypeKernelDriver | TypeFileSystemDriver)) != 0 ||
                                        startValue is StartBoot or StartSystem;

                        bool isDelayed = startValue == StartAuto &&
                                         key.GetValue("DelayedAutostart") is int delayed && delayed != 0;
                        bool isTriggerStarted = HasTriggerInfo(key);

                        ServiceStartupType startType = MapServiceStartType(startValue, isDelayed);

                        string displayName = key.GetValue("DisplayName") as string ?? serviceName;
                        string imagePath = key.GetValue("ImagePath", string.Empty, RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? string.Empty;

                        results.Add(new RawStartupEntry
                        {
                            EntryId = $"service:{serviceName}",
                            DisplayName = displayName,
                            Source = StartupEntrySource.WindowsService,
                            Location = $@"HKLM\{ServicesKeyPath}\{serviceName}",
                            Command = imagePath,
                            ServiceName = serviceName,
                            ServiceStartType = startType,
                            IsDelayedAutoStart = isDelayed,
                            IsTriggerStarted = isTriggerStarted,
                            IsDriver = isDriver,
                            IsEnabled = startValue != StartDisabled,
                        });
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[StartupInventory] Skipping service '{serviceName}': {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[StartupInventory] Could not enumerate services: {ex.Message}");
            }

            return results;
        }

        internal static ServiceStartupType MapServiceStartType(int startValue, bool isDelayed) => startValue switch
        {
            StartBoot => ServiceStartupType.Boot,
            StartSystem => ServiceStartupType.System,
            StartAuto when isDelayed => ServiceStartupType.AutomaticDelayed,
            StartAuto => ServiceStartupType.Automatic,
            StartManual => ServiceStartupType.Manual,
            StartDisabled => ServiceStartupType.Disabled,
            _ => ServiceStartupType.Unknown,
        };

        private static bool HasTriggerInfo(RegistryKey serviceKey)
        {
            using var triggerKey = serviceKey.OpenSubKey("TriggerInfo", writable: false);
            return triggerKey != null && triggerKey.SubKeyCount > 0;
        }
    }

    /// <summary>
    /// Default read-only HKCU and HKLM Run key provider.
    /// </summary>
    public sealed class WindowsRegistryRunInventoryProvider : IRegistryRunInventoryProvider
    {
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string Wow64RunKeyPath = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";

        public IReadOnlyList<RawStartupEntry> EnumerateRunEntries()
        {
            var results = new List<RawStartupEntry>();
            ReadRunKey(Registry.CurrentUser, "HKCU", RunKeyPath, StartupEntrySource.RegistryRunCurrentUser, results);
            ReadRunKey(Registry.LocalMachine, "HKLM", RunKeyPath, StartupEntrySource.RegistryRunLocalMachine, results);
            ReadRunKey(Registry.LocalMachine, "HKLM", Wow64RunKeyPath, StartupEntrySource.RegistryRunLocalMachine, results);
            return results;
        }

        private static void ReadRunKey(
            RegistryKey root,
            string hiveName,
            string subKeyPath,
            StartupEntrySource source,
            List<RawStartupEntry> results)
        {
            try
            {
                using var key = root.OpenSubKey(subKeyPath, writable: false);
                if (key == null) return;

                foreach (string valueName in key.GetValueNames())
                {
                    if (string.IsNullOrWhiteSpace(valueName)) continue;
                    string command = key.GetValue(valueName, string.Empty, RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString() ?? string.Empty;
                    var kind = key.GetValueKind(valueName);

                    results.Add(new RawStartupEntry
                    {
                        EntryId = $"run:{hiveName}:{subKeyPath}:{valueName}",
                        DisplayName = valueName,
                        Source = source,
                        Location = $@"{hiveName}\{subKeyPath}\{valueName}",
                        Command = command,
                        IsEnabled = true,
                        RegistryValueKind = kind.ToString(),
                    });
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[StartupInventory] Could not read {hiveName}\\{subKeyPath}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Default read-only Startup folder provider covering current-user and common startup folders.
    /// Recognizes <c>*.wg-disabled</c> entries as disabled (<c>IsEnabled = false</c>) under their base entry ID.
    /// </summary>
    public sealed class WindowsStartupFolderInventoryProvider : IStartupFolderInventoryProvider
    {
        internal const string DisabledSuffix = ".wg-disabled";

        private readonly IReadOnlyList<(string FolderPath, StartupEntrySource Source, string ScopeTag)> _folders;

        public WindowsStartupFolderInventoryProvider()
            : this(
            [
                (Environment.GetFolderPath(Environment.SpecialFolder.Startup), StartupEntrySource.StartupFolderCurrentUser, "user"),
                (Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), StartupEntrySource.StartupFolderCommon, "common"),
            ])
        {
        }

        internal WindowsStartupFolderInventoryProvider(
            IReadOnlyList<(string FolderPath, StartupEntrySource Source, string ScopeTag)> folders)
        {
            _folders = folders ?? throw new ArgumentNullException(nameof(folders));
        }

        public IReadOnlyList<RawStartupEntry> EnumerateStartupFolderEntries()
        {
            var results = new List<RawStartupEntry>();
            foreach (var (folderPath, source, scopeTag) in _folders)
                ReadFolder(folderPath, source, scopeTag, results);
            return results;
        }

        private static void ReadFolder(string folderPath, StartupEntrySource source, string scopeTag, List<RawStartupEntry> results)
        {
            if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
                return;

            try
            {
                var activeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var disabledFiles = new List<(string BaseFileName, string BasePath)>();

                foreach (string filePath in Directory.EnumerateFiles(folderPath))
                {
                    string fileName = Path.GetFileName(filePath);
                    if (string.Equals(fileName, "desktop.ini", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (fileName.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase) &&
                        fileName.Length > DisabledSuffix.Length)
                    {
                        string baseFileName = fileName[..^DisabledSuffix.Length];
                        disabledFiles.Add((baseFileName, Path.Combine(folderPath, baseFileName)));
                        continue;
                    }

                    activeNames.Add(fileName);
                    results.Add(new RawStartupEntry
                    {
                        EntryId = $"startupfolder:{scopeTag}:{fileName}",
                        DisplayName = Path.GetFileNameWithoutExtension(fileName),
                        Source = source,
                        Location = filePath,
                        Command = filePath,
                        IsEnabled = true,
                    });
                }

                // If both Foo.lnk and Foo.lnk.wg-disabled exist, keep only the active entry
                // so conflict detection flags the unexpected re-enabling.
                foreach (var (baseFileName, basePath) in disabledFiles)
                {
                    if (activeNames.Contains(baseFileName))
                        continue;

                    results.Add(new RawStartupEntry
                    {
                        EntryId = $"startupfolder:{scopeTag}:{baseFileName}",
                        DisplayName = Path.GetFileNameWithoutExtension(baseFileName),
                        Source = source,
                        Location = basePath,
                        Command = basePath,
                        IsEnabled = false,
                    });
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[StartupInventory] Could not enumerate startup folder '{folderPath}': {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Default read-only Scheduled Task provider enumerating tasks with Boot or Logon triggers.
    /// </summary>
    public sealed class WindowsScheduledTaskInventoryProvider : IScheduledTaskInventoryProvider
    {
        public IReadOnlyList<RawStartupEntry> EnumerateScheduledTasks()
        {
            var results = new List<RawStartupEntry>();
            try
            {
                var schedulerType = Type.GetTypeFromProgID("Schedule.Service");
                if (schedulerType == null) return results;

                dynamic scheduler = Activator.CreateInstance(schedulerType)!;
                scheduler.Connect();
                dynamic rootFolder = scheduler.GetFolder("\\");
                WalkFolder(rootFolder, results);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[StartupInventory] Could not enumerate scheduled tasks: {ex.Message}");
            }

            results.AddRange(new WindowsPackagedStartupTaskInventoryProvider().EnumeratePackagedStartupTasks());
            return results;
        }

        private static void WalkFolder(dynamic folder, List<RawStartupEntry> results)
        {
            try
            {
                dynamic tasks = folder.GetTasks(0);
                foreach (dynamic task in tasks)
                {
                    try
                    {
                        string path = (string)task.Path;
                        string name = (string)task.Name;
                        bool enabled = (bool)task.Enabled;
                        string xml = (string)task.Xml;

                        if (!HasStartupTrigger(xml, out string command, out string? author))
                            continue;

                        results.Add(new RawStartupEntry
                        {
                            EntryId = $"task:{path}",
                            DisplayName = name,
                            Source = StartupEntrySource.ScheduledTask,
                            Location = path,
                            Command = command,
                            Publisher = author,
                            IsEnabled = enabled,
                        });
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[StartupInventory] Skipping scheduled task: {ex.Message}");
                    }
                }

                dynamic subFolders = folder.GetFolders(0);
                foreach (dynamic sub in subFolders)
                    WalkFolder(sub, results);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[StartupInventory] Skipping task folder: {ex.Message}");
            }
        }

        private static bool HasStartupTrigger(string xml, out string command, out string? author)
        {
            command = string.Empty;
            author = null;
            if (string.IsNullOrWhiteSpace(xml)) return false;

            var doc = XDocument.Parse(xml);
            var root = doc.Root;
            if (root == null) return false;

            var ns = root.Name.Namespace;
            var triggers = root.Element(ns + "Triggers");
            if (triggers == null) return false;

            bool hasBootOrLogon = triggers.Element(ns + "BootTrigger") != null ||
                                  triggers.Element(ns + "LogonTrigger") != null;
            if (!hasBootOrLogon) return false;

            author = root.Element(ns + "RegistrationInfo")?.Element(ns + "Author")?.Value;
            var exec = root.Element(ns + "Actions")?.Element(ns + "Exec");
            if (exec != null)
            {
                string exe = exec.Element(ns + "Command")?.Value.Trim() ?? string.Empty;
                string args = exec.Element(ns + "Arguments")?.Value.Trim() ?? string.Empty;
                command = string.IsNullOrEmpty(args) ? exe : $"{exe} {args}";
            }

            return true;
        }
    }

    /// <summary>
    /// Read-only inventory of packaged StartupTask state stored by Windows for the current user.
    /// </summary>
    public sealed class WindowsPackagedStartupTaskInventoryProvider
    {
        private const string SystemAppDataKeyPath =
            @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData";

        public IReadOnlyList<RawStartupEntry> EnumeratePackagedStartupTasks()
        {
            var results = new List<RawStartupEntry>();
            try
            {
                using var systemAppData = Registry.CurrentUser.OpenSubKey(SystemAppDataKeyPath, writable: false);
                if (systemAppData == null)
                    return results;

                foreach (string packageFamilyName in systemAppData.GetSubKeyNames())
                {
                    try
                    {
                        using var packageKey = systemAppData.OpenSubKey(packageFamilyName, writable: false);
                        if (packageKey == null)
                            continue;

                        foreach (string appId in packageKey.GetSubKeyNames())
                        {
                            try
                            {
                                using var stateKey = packageKey.OpenSubKey($@"{appId}\State", writable: false);
                                if (stateKey == null)
                                    continue;

                                foreach (string taskName in stateKey.GetValueNames())
                                {
                                    try
                                    {
                                        if (string.IsNullOrWhiteSpace(taskName) ||
                                            stateKey.GetValue(taskName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not int state)
                                            continue;

                                        string location = $@"HKCU\{SystemAppDataKeyPath}\{packageFamilyName}\{appId}\State\{taskName}";
                                        results.Add(new RawStartupEntry
                                        {
                                            EntryId = $"packaged-startup:{packageFamilyName}:{appId}:{taskName}",
                                            DisplayName = taskName,
                                            Source = StartupEntrySource.PackagedStartupTask,
                                            Location = location,
                                            Command = string.Empty,
                                            Publisher = packageFamilyName,
                                            IsEnabled = state is 2 or 4 or 6,
                                            RegistryValueKind = "StartupTaskState",
                                        });
                                    }
                                    catch (Exception ex)
                                    {
                                        Debug.WriteLine($"[StartupInventory] Skipping packaged startup task: {ex.Message}");
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                Debug.WriteLine($"[StartupInventory] Skipping packaged app state: {ex.Message}");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[StartupInventory] Skipping packaged app package: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[StartupInventory] Could not enumerate packaged startup tasks: {ex.Message}");
            }

            return results;
        }
    }
}

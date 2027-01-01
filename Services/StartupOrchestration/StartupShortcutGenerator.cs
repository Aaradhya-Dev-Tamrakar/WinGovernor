using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text.Json;
using WinGovernor.Models;
using WinGovernor.Services;

namespace WinGovernor.Services.StartupOrchestration
{
    public interface IShortcutWriter
    {
        void Write(string shortcutPath, string targetPath, string arguments, string workingDirectory);
    }

    /// <summary>
    /// Persists an approved on-demand launch profile and creates a shortcut that dispatches to WinGovernor.
    /// </summary>
    public sealed class StartupShortcutGenerator
    {
        private static readonly ConcurrentDictionary<string, object> StoreLocks = new(StringComparer.OrdinalIgnoreCase);
        private static readonly JsonSerializerOptions SerializerOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            WriteIndented = true,
        };

        private readonly string _profilesPath;
        private readonly bool _enforceProtectedAcl;
        private readonly IShortcutWriter _shortcutWriter;
        private readonly string _winGovernorExecutablePath;

        public StartupShortcutGenerator(
            string? profilesPath = null,
            IShortcutWriter? shortcutWriter = null,
            string? winGovernorExecutablePath = null)
        {
            _profilesPath = Path.GetFullPath(profilesPath ?? Program.DefaultStartupProfilesPath);
            _enforceProtectedAcl = string.Equals(
                _profilesPath,
                Path.GetFullPath(Program.DefaultStartupProfilesPath),
                StringComparison.OrdinalIgnoreCase);
            _shortcutWriter = shortcutWriter ?? new ShellShortcutWriter();
            _winGovernorExecutablePath = Path.GetFullPath(
                winGovernorExecutablePath ?? Environment.ProcessPath
                    ?? throw new InvalidOperationException("WinGovernor executable path is unavailable."));
        }

        public void CreateShortcut(OnDemandLaunchProfile profile, string shortcutPath)
        {
            ValidateProfile(profile);
            string outputPath = ValidateShortcutPath(shortcutPath);
            PersistProfile(profile);

            string workingDirectory = Path.GetDirectoryName(_winGovernorExecutablePath)
                ?? throw new InvalidOperationException("WinGovernor executable directory is unavailable.");
            _shortcutWriter.Write(
                outputPath,
                _winGovernorExecutablePath,
                $"--launch-managed \"{profile.ProfileId}\"",
                workingDirectory);
        }

        public static void ValidateProfile(OnDemandLaunchProfile profile)
        {
            ArgumentNullException.ThrowIfNull(profile);
            RequireText(profile.ProfileId, nameof(profile.ProfileId));
            RequireText(profile.AppName, nameof(profile.AppName));
            RequireText(profile.ExecutablePath, nameof(profile.ExecutablePath));
            RejectControlCharacters(profile.Arguments, nameof(profile.Arguments));

            if (profile.ProfileId is "." or ".." ||
                profile.ProfileId.IndexOfAny(['/', '\\', '"']) >= 0 ||
                profile.ProfileId.Contains("..", StringComparison.Ordinal))
            {
                throw new ArgumentException("Profile ID contains an unsafe path component.", nameof(profile));
            }

            ValidateExistingPath(profile.ExecutablePath, requireFile: true, nameof(profile.ExecutablePath));
            if (!string.IsNullOrWhiteSpace(profile.WorkingDirectory))
                ValidateExistingPath(profile.WorkingDirectory, requireFile: false, nameof(profile.WorkingDirectory));
        }

        private void PersistProfile(OnDemandLaunchProfile profile)
        {
            string? directory = Path.GetDirectoryName(_profilesPath);
            if (string.IsNullOrEmpty(directory))
                throw new InvalidOperationException("Startup profiles store directory is invalid.");

            if (_enforceProtectedAcl)
            {
                StartupOrchestrationStoreSecurity.EnsureProtectedDirectory(directory);
                if (File.Exists(_profilesPath) && !StartupOrchestrationStoreSecurity.IsProtectedFile(_profilesPath))
                    throw new UnauthorizedAccessException("Existing startup profiles file permissions are unsafe.");
            }
            else
            {
                Directory.CreateDirectory(directory);
                RejectPathReparsePoints(directory, "Startup profiles store directory", isDirectory: true);
                if (File.Exists(_profilesPath))
                    StartupOrchestrationStoreSecurity.RejectReparsePoint(new FileInfo(_profilesPath), "Startup profiles file");
            }

            lock (StoreLocks.GetOrAdd(_profilesPath, static _ => new object()))
            {
                var profiles = ReadProfiles();
                int existingIndex = profiles.FindIndex(existing =>
                    string.Equals(existing.ProfileId, profile.ProfileId, StringComparison.OrdinalIgnoreCase));
                if (existingIndex >= 0)
                    profiles[existingIndex] = profile;
                else
                    profiles.Add(profile);

                string tempPath = _profilesPath + $".tmp.{Guid.NewGuid():N}";
                try
                {
                    File.WriteAllText(tempPath, JsonSerializer.Serialize(profiles, SerializerOptions));
                    if (_enforceProtectedAcl)
                        StartupOrchestrationStoreSecurity.ProtectFile(tempPath);

                    File.Move(tempPath, _profilesPath, overwrite: true);
                    if (_enforceProtectedAcl && !StartupOrchestrationStoreSecurity.IsProtectedFile(_profilesPath))
                        throw new UnauthorizedAccessException("Saved startup profiles file permissions are unsafe.");
                }
                finally
                {
                    if (File.Exists(tempPath))
                    {
                        try { File.Delete(tempPath); }
                        catch { }
                    }
                }
            }
        }

        private List<OnDemandLaunchProfile> ReadProfiles()
        {
            if (!File.Exists(_profilesPath))
                return new List<OnDemandLaunchProfile>();

            string json = File.ReadAllText(_profilesPath);
            if (string.IsNullOrWhiteSpace(json))
                return new List<OnDemandLaunchProfile>();

            return JsonSerializer.Deserialize<List<OnDemandLaunchProfile>>(json, SerializerOptions)
                ?? throw new InvalidDataException("Startup profiles store has an invalid format.");
        }

        private static string ValidateShortcutPath(string shortcutPath)
        {
            if (string.IsNullOrWhiteSpace(shortcutPath) || !Path.IsPathRooted(shortcutPath))
                throw new ArgumentException("Shortcut path must be rooted.", nameof(shortcutPath));

            string fullPath = Path.GetFullPath(shortcutPath);
            if (!string.Equals(Path.GetExtension(fullPath), ".lnk", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Shortcut path must use the .lnk extension.", nameof(shortcutPath));

            string? directory = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
                throw new DirectoryNotFoundException("Shortcut destination directory does not exist.");

            RejectPathReparsePoints(directory, "Shortcut destination directory", isDirectory: true);
            if (File.Exists(fullPath))
                StartupOrchestrationStoreSecurity.RejectReparsePoint(new FileInfo(fullPath), "Shortcut file");
            return fullPath;
        }

        private static void ValidateExistingPath(string path, bool requireFile, string parameterName)
        {
            RejectControlCharacters(path, parameterName);
            if (!Path.IsPathRooted(path) || HasTraversalSegment(path))
                throw new ArgumentException("Path must be rooted and cannot contain traversal components.", parameterName);

            string fullPath = Path.GetFullPath(path);
            if (requireFile ? !File.Exists(fullPath) : !Directory.Exists(fullPath))
                throw new ArgumentException("Path does not exist.", parameterName);

            RejectPathReparsePoints(fullPath, parameterName, isDirectory: !requireFile);
        }

        private static void RejectPathReparsePoints(string path, string label, bool isDirectory)
        {
            string fullPath = Path.GetFullPath(path);
            var current = isDirectory ? new DirectoryInfo(fullPath) : new FileInfo(fullPath).Directory;
            while (current != null)
            {
                StartupOrchestrationStoreSecurity.RejectReparsePoint(current, label);
                current = current.Parent;
            }

            if (!isDirectory)
                StartupOrchestrationStoreSecurity.RejectReparsePoint(new FileInfo(fullPath), label);
        }

        private static bool HasTraversalSegment(string path) =>
            path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries)
                .Any(segment => segment == "..");

        private static void RequireText(string value, string parameterName)
        {
            if (string.IsNullOrWhiteSpace(value))
                throw new ArgumentException("Value cannot be empty.", parameterName);
            RejectControlCharacters(value, parameterName);
        }

        private static void RejectControlCharacters(string? value, string parameterName)
        {
            if (value?.Any(char.IsControl) == true)
                throw new ArgumentException("Value cannot contain control characters.", parameterName);
        }

        private sealed class ShellShortcutWriter : IShortcutWriter
        {
            public void Write(string shortcutPath, string targetPath, string arguments, string workingDirectory)
            {
                // Intentionally do not call ShellShortcuts.CreateOrUpdate here so generated on-demand
                // app shortcuts never inherit WinGovernor's AppUserModelID or pin-repair matching.
                var link = (IShellLinkW)new ShellLink();
                try
                {
                    link.SetPath(targetPath);
                    link.SetArguments(arguments);
                    link.SetWorkingDirectory(workingDirectory);
                    ((IPersistFile)link).Save(shortcutPath, true);
                }
                finally
                {
                    Marshal.FinalReleaseComObject(link);
                }
            }
        }

        [ComImport]
        [Guid("00021401-0000-0000-C000-000000000046")]
        private class ShellLink { }

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("000214F9-0000-0000-C000-000000000046")]
        private interface IShellLinkW
        {
            void GetPath([MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder path, int maxPath, IntPtr fileData, uint flags);
            void GetIDList(out IntPtr itemIdList);
            void SetIDList(IntPtr itemIdList);
            void GetDescription([MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder description, int maxDescription);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string description);
            void GetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder directory, int maxPath);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
            void GetArguments([MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder arguments, int maxPath);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
            void GetHotkey(out short hotkey);
            void SetHotkey(short hotkey);
            void GetShowCmd(out int showCommand);
            void SetShowCmd(int showCommand);
            void GetIconLocation([MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder iconPath, int maxPath, out int iconIndex);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string iconPath, int iconIndex);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
            void Resolve(IntPtr window, uint flags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
        }
    }
}

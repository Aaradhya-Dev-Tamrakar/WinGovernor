using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using WinGovernor.Models;
using WinGovernor.Native;

namespace WinGovernor.Services.Storage
{
    public sealed class DuplicateBuildAnalyzer
    {
        private static readonly HashSet<string> DependencyDirectories =
            new(StringComparer.OrdinalIgnoreCase)
            {
                "node_modules", "site-packages", "packages", ".venv", "venv",
                ".nuget", "vendor", "bower_components",
            };

        [StructLayout(LayoutKind.Sequential)]
        private struct BY_HANDLE_FILE_INFORMATION
        {
            public uint FileAttributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(
            string fileName,
            uint desiredAccess,
            uint shareMode,
            IntPtr securityAttributes,
            uint creationDisposition,
            uint flagsAndAttributes,
            IntPtr templateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(
            SafeFileHandle hFile,
            out BY_HANDLE_FILE_INFORMATION lpFileInformation);

        private const uint GENERIC_READ = 0x80000000;
        private const uint FILE_SHARE_READ = 1;
        private const uint FILE_SHARE_WRITE = 2;
        private const uint FILE_SHARE_DELETE = 4;
        private const uint OPEN_EXISTING = 3;

        public IReadOnlyList<DuplicateBuildFinding> Analyze(
            string scanRoot,
            DuplicateScanOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(scanRoot))
                throw new ArgumentException("A scan root is required.", nameof(scanRoot));

            string root = StorageNativeMethods.ExpandLongPath(Path.GetFullPath(scanRoot));
            options ??= new DuplicateScanOptions();
            var groups = new Dictionary<(string Name, long Size), List<FileRecord>>();
            var hardLinkKeys = new HashSet<(uint Volume, ulong Index)>();

            foreach (string file in EnumerateFiles(root, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var info = new FileInfo(file);
                    if (info.Length <= 0) continue;
                    var record = new FileRecord(file, info.Length);
                    if (TryGetHardLinkKey(file, out var key)
                        && !hardLinkKeys.Add(key))
                        continue;

                    var groupKey = (Name: info.Name, Size: info.Length);
                    if (!groups.TryGetValue(groupKey, out var files))
                    {
                        files = new List<FileRecord>();
                        groups.Add(groupKey, files);
                    }
                    files.Add(record);
                }
                catch
                {
                }
            }

            var findings = new List<DuplicateBuildFinding>();
            foreach (var group in groups.Where(static g => g.Value.Count > 1)
                .OrderBy(static g => g.Key.Name, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string[] paths = group.Value.Select(static r => r.Path)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                if (paths.Length < 2) continue;

                if (options.VerifyContentHash)
                {
                    var byHash = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                    foreach (string path in paths)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        string? sha = TryGetSha256(path);
                        if (sha == null) continue;
                        if (!byHash.TryGetValue(sha, out var bucket))
                        {
                            bucket = new List<string>();
                            byHash.Add(sha, bucket);
                        }
                        bucket.Add(path);
                    }

                    foreach (var hashGroup in byHash.Where(static g => g.Value.Count > 1))
                    {
                        findings.Add(CreateFinding(group.Key.Name, group.Key.Size,
                            hashGroup.Value.ToArray(),
                            DuplicateMatchKind.ContentHash, hashGroup.Key, cancellationToken));
                    }
                }
                else
                {
                    findings.Add(CreateFinding(group.Key.Name, group.Key.Size, paths,
                        DuplicateMatchKind.HintOnly, null, cancellationToken));
                }
            }
            return findings;
        }

        private IEnumerable<string> EnumerateFiles(
            string root,
            CancellationToken cancellationToken)
        {
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string current = pending.Pop();
                if (!SafeDirectoryExists(current)) continue;

                foreach (string file in SafeEnumerateFiles(current))
                    yield return file;

                foreach (string directory in SafeEnumerateDirectories(current))
                {
                    string name = Path.GetFileName(directory);
                    if (DependencyDirectories.Contains(name)
                        || StorageScanPolicy.IsExcludedName(name)
                        || !StorageNativeMethods.TryGetFileAttributes(directory, out uint attrs)
                        || StorageScanPolicy.IsBlockedAttributes(attrs, isDriveRoot: false))
                        continue;
                    pending.Push(directory);
                }
            }
        }

        private DuplicateBuildFinding CreateFinding(
            string fileName,
            long size,
            string[] paths,
            DuplicateMatchKind kind,
            string? sha,
            CancellationToken cancellationToken)
        {
            StorageClassificationResult? classification = null;
            foreach (string path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? parent = Path.GetDirectoryName(path);
                if (string.IsNullOrEmpty(parent)) continue;
                StorageClassificationResult result = StorageClassifier.ClassifyDirectory(parent,
                    Path.GetDirectoryName(parent));
                if (result.Role == StorageArtifactRole.GeneratedOutput
                    || IsBuildLikeFolder(parent))
                {
                    classification = result;
                    break;
                }
                classification ??= result;
            }
            return new DuplicateBuildFinding(fileName, size, paths, kind, sha, classification);
        }

        private static bool IsBuildLikeFolder(string directory)
        {
            string name = Path.GetFileName(directory.TrimEnd('\\', '/'));
            return name.Equals("build", StringComparison.OrdinalIgnoreCase)
                || name.Equals("dist", StringComparison.OrdinalIgnoreCase)
                || name.Equals("bin", StringComparison.OrdinalIgnoreCase)
                || name.Equals("obj", StringComparison.OrdinalIgnoreCase)
                || name.Equals("target", StringComparison.OrdinalIgnoreCase)
                || name.Equals("out", StringComparison.OrdinalIgnoreCase);
        }

        private static string? TryGetSha256(string path)
        {
            try
            {
                using var sha = SHA256.Create();
                using Stream stream = File.OpenRead(path);
                byte[] hash = sha.ComputeHash(stream);
                return Convert.ToHexString(hash);
            }
            catch
            {
                return null;
            }
        }

        private static bool TryGetHardLinkKey(string path, out (uint Volume, ulong Index) key)
        {
            key = default;
            try
            {
                SafeFileHandle handle = CreateFileW(
                    path,
                    GENERIC_READ,
                    FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    0,
                    IntPtr.Zero);
                if (handle.IsInvalid)
                {
                    handle.Dispose();
                    return false;
                }

                using (handle)
                {
                    if (!GetFileInformationByHandle(handle, out BY_HANDLE_FILE_INFORMATION info))
                        return false;
                    ulong index = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
                    key = (info.VolumeSerialNumber, index);
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        private sealed record FileRecord(string Path, long Size);

        private static bool SafeDirectoryExists(string path)
        {
            try { return Directory.Exists(path); } catch { return false; }
        }

        private static string[] SafeEnumerateFiles(string path)
        {
            try { return Directory.EnumerateFiles(path).ToArray(); }
            catch { return Array.Empty<string>(); }
        }

        private static string[] SafeEnumerateDirectories(string path)
        {
            try { return Directory.EnumerateDirectories(path).ToArray(); }
            catch { return Array.Empty<string>(); }
        }
    }
}

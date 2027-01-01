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
        private const int PartialHashWindowBytes = 4096;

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
        private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;

        public IReadOnlyList<DuplicateBuildFinding> Analyze(
            string scanRoot,
            DuplicateScanOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(scanRoot))
                throw new ArgumentException("A scan root is required.", nameof(scanRoot));

            string root = StorageNativeMethods.ExpandLongPath(Path.GetFullPath(scanRoot));
            options ??= new DuplicateScanOptions();
            var groups = new Dictionary<(string Name, long Size), List<FileRecord>>(NameSizeComparer.Instance);

            foreach (string file in EnumerateFiles(root, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (!IsSafeFile(file))
                        continue;

                    var info = new FileInfo(StorageNativeMethods.ToExtendedPath(file));
                    if (info.Length <= 0)
                        continue;

                    string name = Path.GetFileName(file);
                    var record = new FileRecord(file, info.Length);
                    var groupKey = (Name: name, Size: info.Length);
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
                string[] rawPaths = group.Value.Select(static r => r.Path)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                if (rawPaths.Length < 2)
                    continue;

                var uniquePaths = new List<string>(rawPaths.Length);
                var hardLinkKeys = new HashSet<(uint Volume, ulong Index)>();
                foreach (string path in rawPaths)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!IsSafeFile(path))
                        continue;

                    if (TryGetHardLinkKey(path, out var key, out bool blocked))
                    {
                        if (!hardLinkKeys.Add(key))
                            continue;
                    }
                    else if (blocked)
                    {
                        continue;
                    }

                    uniquePaths.Add(path);
                }

                if (uniquePaths.Count < 2)
                    continue;

                if (options.VerifyContentHash)
                {
                    List<string[]> candidateBuckets = group.Key.Size > PartialHashWindowBytes * 2L
                        ? FilterByPartialDigest(uniquePaths, group.Key.Size, cancellationToken)
                        : new List<string[]> { uniquePaths.ToArray() };

                    foreach (string[] candidates in candidateBuckets)
                    {
                        var byHash = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                        foreach (string path in candidates)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            string? sha = TryGetSha256(path);
                            if (sha == null)
                                continue;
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
                }
                else
                {
                    findings.Add(CreateFinding(group.Key.Name, group.Key.Size, uniquePaths.ToArray(),
                        DuplicateMatchKind.HintOnly, null, cancellationToken));
                }
            }
            return findings;
        }

        private static List<string[]> FilterByPartialDigest(
            List<string> paths,
            long expectedSize,
            CancellationToken cancellationToken)
        {
            var byPartial = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? partial = TryGetPartialDigest(path, expectedSize);
                if (partial == null)
                    continue;
                if (!byPartial.TryGetValue(partial, out var bucket))
                {
                    bucket = new List<string>();
                    byPartial.Add(partial, bucket);
                }
                bucket.Add(path);
            }

            return byPartial.Values
                .Where(static b => b.Count > 1)
                .Select(static b => b.ToArray())
                .ToList();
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

        private static bool IsSafeFile(string path) =>
            StorageNativeMethods.TryGetFileAttributes(path, out uint attrs)
            && (attrs & StorageNativeMethods.FILE_ATTRIBUTE_DIRECTORY) == 0
            && !StorageScanPolicy.IsBlockedAttributes(attrs, isDriveRoot: false);

        internal static string? TryGetPartialDigest(string path, long expectedSize)
        {
            try
            {
                if (!IsSafeFile(path))
                    return null;

                using SafeFileHandle handle = OpenSafeReadHandle(path, out BY_HANDLE_FILE_INFORMATION info, out bool blocked);
                if (handle.IsInvalid || blocked)
                    return null;

                long length = ((long)info.FileSizeHigh << 32) | info.FileSizeLow;
                if (length != expectedSize || length <= 0)
                    return null;

                using var stream = new FileStream(handle, FileAccess.Read, bufferSize: PartialHashWindowBytes, isAsync: false);
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] buffer = new byte[PartialHashWindowBytes];

                int headRead = ReadUpTo(stream, buffer, PartialHashWindowBytes);
                hasher.AppendData(buffer, 0, headRead);

                if (length > PartialHashWindowBytes * 2L)
                {
                    stream.Seek(-PartialHashWindowBytes, SeekOrigin.End);
                    int tailRead = ReadUpTo(stream, buffer, PartialHashWindowBytes);
                    hasher.AppendData(buffer, 0, tailRead);
                }
                else if (length > headRead)
                {
                    int read;
                    while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                        hasher.AppendData(buffer, 0, read);
                }

                return Convert.ToHexString(hasher.GetHashAndReset());
            }
            catch
            {
                return null;
            }
        }

        private static string? TryGetSha256(string path)
        {
            try
            {
                if (!IsSafeFile(path))
                    return null;

                using SafeFileHandle handle = OpenSafeReadHandle(path, out _, out bool blocked);
                if (handle.IsInvalid || blocked)
                    return null;

                using var stream = new FileStream(handle, FileAccess.Read, bufferSize: 65536, isAsync: false);
                return Convert.ToHexString(SHA256.HashData(stream));
            }
            catch
            {
                return null;
            }
        }

        private static bool TryGetHardLinkKey(
            string path,
            out (uint Volume, ulong Index) key,
            out bool blocked)
        {
            key = default;
            blocked = false;
            try
            {
                using SafeFileHandle handle = OpenSafeReadHandle(path, out BY_HANDLE_FILE_INFORMATION info, out blocked);
                if (handle.IsInvalid || blocked)
                    return false;

                ulong index = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
                key = (info.VolumeSerialNumber, index);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static SafeFileHandle OpenSafeReadHandle(
            string path,
            out BY_HANDLE_FILE_INFORMATION info,
            out bool blocked)
        {
            info = default;
            blocked = false;

            SafeFileHandle handle = CreateFileW(
                StorageNativeMethods.ToExtendedPath(path),
                GENERIC_READ,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_FLAG_OPEN_REPARSE_POINT,
                IntPtr.Zero);

            if (handle.IsInvalid)
                return handle;

            if (!GetFileInformationByHandle(handle, out info))
            {
                handle.Dispose();
                return new SafeFileHandle(IntPtr.Zero, ownsHandle: false);
            }

            if ((info.FileAttributes & StorageNativeMethods.FILE_ATTRIBUTE_DIRECTORY) != 0
                || StorageScanPolicy.IsBlockedAttributes(info.FileAttributes, isDriveRoot: false))
            {
                blocked = true;
                handle.Dispose();
                return new SafeFileHandle(IntPtr.Zero, ownsHandle: false);
            }

            return handle;
        }

        private static int ReadUpTo(Stream stream, byte[] buffer, int count)
        {
            int total = 0;
            while (total < count)
            {
                int read = stream.Read(buffer, total, count - total);
                if (read <= 0)
                    break;
                total += read;
            }
            return total;
        }

        private sealed class NameSizeComparer : IEqualityComparer<(string Name, long Size)>
        {
            public static readonly NameSizeComparer Instance = new();

            public bool Equals((string Name, long Size) x, (string Name, long Size) y) =>
                x.Size == y.Size
                && string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);

            public int GetHashCode((string Name, long Size) obj)
            {
                var hash = new HashCode();
                hash.Add(obj.Name, StringComparer.OrdinalIgnoreCase);
                hash.Add(obj.Size);
                return hash.ToHashCode();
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

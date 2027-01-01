using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;
using WinGovernor.Models;
using WinGovernor.Native;

namespace WinGovernor.Services.Storage
{
    public static class StorageCleanupManifestBuilder
    {
        private const uint GENERIC_READ = 0x80000000;
        private const uint FILE_READ_ATTRIBUTES = 0x00000080;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint FILE_SHARE_DELETE = 0x00000004;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
        private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
        private const uint VOLUME_NAME_DOS = 0x0;

        internal sealed class StoragePathSafetyException : InvalidOperationException
        {
            public StoragePathSafetyException(StorageDriftKind kind, string message) : base(message)
            {
                Kind = kind;
            }

            public StorageDriftKind Kind { get; }
        }

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() },
        };

        [StructLayout(LayoutKind.Sequential)]
        private struct BY_HANDLE_FILE_INFORMATION
        {
            public uint dwFileAttributes;
            public NativeMethods.FILETIME ftCreationTime;
            public NativeMethods.FILETIME ftLastAccessTime;
            public NativeMethods.FILETIME ftLastWriteTime;
            public uint dwVolumeSerialNumber;
            public uint nFileSizeHigh;
            public uint nFileSizeLow;
            public uint nNumberOfLinks;
            public uint nFileIndexHigh;
            public uint nFileIndexLow;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(
            SafeFileHandle hFile,
            out BY_HANDLE_FILE_INFORMATION lpFileInformation);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(
            SafeFileHandle hFile,
            StringBuilder lpszFilePath,
            uint cchFilePath,
            uint dwFlags);

        public static StorageCleanupManifest Build(
            string rootPath,
            IEnumerable<(string RelativePath, string Category, string Reason)> targets,
            string? manifestId = null,
            DateTimeOffset? createdUtc = null)
        {
            if (string.IsNullOrWhiteSpace(rootPath))
                throw new ArgumentException("Root path is required.", nameof(rootPath));

            string normalizedRoot = NormalizeRoot(rootPath);
            var entries = new List<StorageManifestEntry>();
            foreach ((string relativePath, string category, string reason) in targets)
            {
                string cleanRelative = NormalizeRelativePath(relativePath);
                ValidateRelativeSegments(cleanRelative);
                string fullPath = ResolveContainedPath(normalizedRoot, cleanRelative);
                StorageFileIdentity identity = CaptureIdentity(normalizedRoot, fullPath, cleanRelative);
                entries.Add(new StorageManifestEntry(cleanRelative, category, reason, identity));
            }

            return new StorageCleanupManifest(
                ManifestId: string.IsNullOrWhiteSpace(manifestId) ? $"manifest-{Guid.NewGuid():N}" : manifestId,
                RootPath: normalizedRoot,
                CreatedUtc: createdUtc ?? DateTimeOffset.UtcNow,
                ApprovedUtc: null,
                ApprovalToken: null,
                Entries: entries);
        }

        public static StorageCleanupManifest Approve(
            StorageCleanupManifest manifest,
            DateTimeOffset? approvedUtc = null)
        {
            ArgumentNullException.ThrowIfNull(manifest);
            string token = ComputeApprovalToken(manifest);
            return manifest with
            {
                ApprovedUtc = approvedUtc ?? DateTimeOffset.UtcNow,
                ApprovalToken = token,
            };
        }

        public static string ComputeApprovalToken(StorageCleanupManifest manifest)
        {
            ArgumentNullException.ThrowIfNull(manifest);
            var sb = new StringBuilder();
            sb.Append("v1\n");
            sb.Append(manifest.ManifestId).Append('\n');
            sb.Append(NormalizeRoot(manifest.RootPath).ToUpperInvariant()).Append('\n');

            foreach (StorageManifestEntry entry in manifest.Entries
                .OrderBy(static e => e.RelativePath, StringComparer.OrdinalIgnoreCase))
            {
                StorageFileIdentity id = entry.Identity;
                sb.Append(NormalizeRelativePath(id.RelativePath).ToUpperInvariant()).Append('|')
                  .Append(id.SizeBytes).Append('|')
                  .Append(id.CreationTimeUtcTicks).Append('|')
                  .Append(id.LastWriteTimeUtcTicks).Append('|')
                  .Append(id.VolumeSerialNumber).Append('|')
                  .Append(id.FileIndex).Append('|')
                  .Append(id.Sha256Hex.ToUpperInvariant()).Append('\n');
            }

            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
            return Convert.ToHexString(hash);
        }

        public static StorageManifestValidationResult ValidateForExecution(StorageCleanupManifest manifest)
        {
            ArgumentNullException.ThrowIfNull(manifest);
            var findings = new List<StorageDriftFinding>();

            if (!manifest.IsApproved)
                return new StorageManifestValidationResult(false, "Manifest is not explicitly approved.", findings);

            string expectedToken = ComputeApprovalToken(manifest);
            if (!string.Equals(manifest.ApprovalToken, expectedToken, StringComparison.OrdinalIgnoreCase))
                return new StorageManifestValidationResult(false, "Manifest approval token does not match current entries.", findings);

            if (string.IsNullOrWhiteSpace(manifest.RootPath) || !Directory.Exists(manifest.RootPath))
                return new StorageManifestValidationResult(false, "Manifest root directory does not exist.", findings);

            string normalizedRoot = NormalizeRoot(manifest.RootPath);
            if (StorageNativeMethods.TryGetFileAttributes(normalizedRoot, out uint rootAttrs)
                && (rootAttrs & StorageNativeMethods.FILE_ATTRIBUTE_REPARSE_POINT) != 0)
            {
                findings.Add(new StorageDriftFinding(".", StorageDriftKind.ReparsePoint, "Root path is a reparse point."));
                return new StorageManifestValidationResult(false, "Root path is a reparse point.", findings);
            }

            foreach (StorageManifestEntry entry in manifest.Entries)
            {
                string cleanRelative;
                try
                {
                    cleanRelative = NormalizeRelativePath(entry.RelativePath);
                }
                catch (Exception ex)
                {
                    findings.Add(new StorageDriftFinding(entry.RelativePath, StorageDriftKind.PathEscapesRoot, ex.Message));
                    continue;
                }

                if (HasExcludedSegment(cleanRelative, out string excludedSegment))
                {
                    findings.Add(new StorageDriftFinding(cleanRelative, StorageDriftKind.ExcludedName, $"Segment '{excludedSegment}' is protected by exclusion policy."));
                    continue;
                }

                string fullPath;
                try
                {
                    fullPath = ResolveContainedPath(normalizedRoot, cleanRelative);
                }
                catch (InvalidOperationException ex)
                {
                    findings.Add(new StorageDriftFinding(cleanRelative, StorageDriftKind.PathEscapesRoot, ex.Message));
                    continue;
                }

                if (TryValidateAncestorSegments(normalizedRoot, cleanRelative, out StorageDriftKind ancestorKind, out string ancestorDetail))
                {
                    findings.Add(new StorageDriftFinding(cleanRelative, ancestorKind, ancestorDetail));
                    continue;
                }

                if (!StorageNativeMethods.TryGetFileAttributes(fullPath, out uint attrs))
                {
                    findings.Add(new StorageDriftFinding(cleanRelative, StorageDriftKind.Missing, "File no longer exists."));
                    continue;
                }

                if ((attrs & StorageNativeMethods.FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                {
                    findings.Add(new StorageDriftFinding(cleanRelative, StorageDriftKind.ReparsePoint, "File is a reparse point or symlink."));
                    continue;
                }

                if (StorageScanPolicy.IsBlockedAttributes(attrs, isDriveRoot: false))
                {
                    findings.Add(new StorageDriftFinding(cleanRelative, StorageDriftKind.BlockedAttribute, $"Blocked attributes: 0x{attrs:X}."));
                    continue;
                }

                StorageFileIdentity current;
                try
                {
                    current = CaptureIdentity(normalizedRoot, fullPath, cleanRelative);
                }
                catch (StoragePathSafetyException ex)
                {
                    findings.Add(new StorageDriftFinding(cleanRelative, ex.Kind, ex.Message));
                    continue;
                }
                catch (Exception ex)
                {
                    findings.Add(new StorageDriftFinding(cleanRelative, StorageDriftKind.Missing, ex.Message));
                    continue;
                }

                StorageFileIdentity expected = entry.Identity;
                if (current.SizeBytes != expected.SizeBytes)
                {
                    findings.Add(new StorageDriftFinding(cleanRelative, StorageDriftKind.SizeChanged, $"Size changed from {expected.SizeBytes} to {current.SizeBytes}."));
                }
                if (current.CreationTimeUtcTicks != expected.CreationTimeUtcTicks
                    || current.LastWriteTimeUtcTicks != expected.LastWriteTimeUtcTicks)
                {
                    findings.Add(new StorageDriftFinding(cleanRelative, StorageDriftKind.TimestampChanged, "File timestamps changed."));
                }
                if (current.VolumeSerialNumber != expected.VolumeSerialNumber
                    || current.FileIndex != expected.FileIndex)
                {
                    findings.Add(new StorageDriftFinding(cleanRelative, StorageDriftKind.FileIndexChanged, "Volume serial or file index changed."));
                }
                if (!string.Equals(current.Sha256Hex, expected.Sha256Hex, StringComparison.OrdinalIgnoreCase))
                {
                    findings.Add(new StorageDriftFinding(cleanRelative, StorageDriftKind.HashChanged, "SHA-256 content hash changed."));
                }
            }

            if (findings.Count > 0)
                return new StorageManifestValidationResult(false, $"Manifest drift detected ({findings.Count} finding(s)).", findings);

            return new StorageManifestValidationResult(true, null, findings);
        }

        public static StorageFileIdentity CaptureIdentity(string rootPath, string fullPath, string relativePath)
        {
            string normalizedRoot = NormalizeRoot(rootPath);
            string cleanRelative = NormalizeRelativePath(relativePath);
            string resolved = ResolveContainedPath(normalizedRoot, cleanRelative);
            if (!string.Equals(resolved, Path.GetFullPath(fullPath), StringComparison.OrdinalIgnoreCase))
                throw new StoragePathSafetyException(StorageDriftKind.PathEscapesRoot, "Resolved path does not match target path.");

            if (TryValidateAncestorSegments(normalizedRoot, cleanRelative, out StorageDriftKind ancestorKind, out string ancestorDetail))
            {
                if (ancestorKind == StorageDriftKind.Missing)
                    throw new DirectoryNotFoundException(ancestorDetail);
                throw new StoragePathSafetyException(ancestorKind, ancestorDetail);
            }

            if (!StorageNativeMethods.TryGetFileAttributes(resolved, out uint attrs))
                throw new FileNotFoundException("Target file not found.", resolved);

            if ((attrs & StorageNativeMethods.FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                throw new StoragePathSafetyException(StorageDriftKind.ReparsePoint, "Reparse points are refused.");

            if ((attrs & StorageNativeMethods.FILE_ATTRIBUTE_DIRECTORY) != 0)
                throw new InvalidOperationException("Manifest entries must reference files, not directories.");

            if (StorageScanPolicy.IsBlockedAttributes(attrs, isDriveRoot: false))
                throw new StoragePathSafetyException(StorageDriftKind.BlockedAttribute, $"Target has blocked attributes (0x{attrs:X}).");

            using SafeFileHandle handle = CreateFileW(
                StorageNativeMethods.ToExtendedPath(resolved),
                GENERIC_READ,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
                IntPtr.Zero);

            if (handle.IsInvalid)
                throw new Win32Exception(Marshal.GetLastWin32Error());

            if (!GetFileInformationByHandle(handle, out BY_HANDLE_FILE_INFORMATION info))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            if ((info.dwFileAttributes & StorageNativeMethods.FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                throw new StoragePathSafetyException(StorageDriftKind.ReparsePoint, "Reparse points are refused.");

            if ((info.dwFileAttributes & StorageNativeMethods.FILE_ATTRIBUTE_DIRECTORY) != 0)
                throw new InvalidOperationException("Manifest entries must reference files, not directories.");

            if (StorageScanPolicy.IsBlockedAttributes(info.dwFileAttributes, isDriveRoot: false))
                throw new StoragePathSafetyException(StorageDriftKind.BlockedAttribute, $"Target has blocked attributes (0x{info.dwFileAttributes:X}).");

            VerifyFinalPathContainment(handle, normalizedRoot);

            long sizeBytes = ((long)info.nFileSizeHigh << 32) | info.nFileSizeLow;
            ulong fileIndex = ((ulong)info.nFileIndexHigh << 32) | info.nFileIndexLow;
            long creationTicks = ToUtcTicks(info.ftCreationTime);
            long writeTicks = ToUtcTicks(info.ftLastWriteTime);

            string sha256Hex;
            using (var stream = new FileStream(handle, FileAccess.Read, bufferSize: 65536, isAsync: false))
            {
                sha256Hex = Convert.ToHexString(SHA256.HashData(stream));
            }

            return new StorageFileIdentity(
                RelativePath: cleanRelative,
                SizeBytes: sizeBytes,
                CreationTimeUtcTicks: creationTicks,
                LastWriteTimeUtcTicks: writeTicks,
                VolumeSerialNumber: info.dwVolumeSerialNumber,
                FileIndex: fileIndex,
                Sha256Hex: sha256Hex);
        }

        internal static void VerifySafeTargetFile(string rootPath, string fullPath, string relativePath)
        {
            string normalizedRoot = NormalizeRoot(rootPath);
            string cleanRelative = NormalizeRelativePath(relativePath);
            string resolved = ResolveContainedPath(normalizedRoot, cleanRelative);
            if (!string.Equals(resolved, Path.GetFullPath(fullPath), StringComparison.OrdinalIgnoreCase))
                throw new StoragePathSafetyException(StorageDriftKind.PathEscapesRoot, "Resolved path does not match target path.");

            if (StorageNativeMethods.TryGetFileAttributes(normalizedRoot, out uint rootAttrs)
                && (rootAttrs & StorageNativeMethods.FILE_ATTRIBUTE_REPARSE_POINT) != 0)
            {
                throw new StoragePathSafetyException(StorageDriftKind.ReparsePoint, "Root path is a reparse point.");
            }

            if (TryValidateAncestorSegments(normalizedRoot, cleanRelative, out StorageDriftKind ancestorKind, out string ancestorDetail))
            {
                if (ancestorKind == StorageDriftKind.Missing)
                    throw new DirectoryNotFoundException(ancestorDetail);
                throw new StoragePathSafetyException(ancestorKind, ancestorDetail);
            }

            if (!StorageNativeMethods.TryGetFileAttributes(resolved, out uint attrs))
                throw new FileNotFoundException("Target file not found.", resolved);

            if ((attrs & StorageNativeMethods.FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                throw new StoragePathSafetyException(StorageDriftKind.ReparsePoint, "Reparse points are refused.");

            if ((attrs & StorageNativeMethods.FILE_ATTRIBUTE_DIRECTORY) != 0)
                throw new InvalidOperationException("Target must be a regular file, not a directory.");

            if (StorageScanPolicy.IsBlockedAttributes(attrs, isDriveRoot: false))
                throw new StoragePathSafetyException(StorageDriftKind.BlockedAttribute, $"Target has blocked attributes (0x{attrs:X}).");

            using SafeFileHandle handle = CreateFileW(
                StorageNativeMethods.ToExtendedPath(resolved),
                FILE_READ_ATTRIBUTES,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
                IntPtr.Zero);

            if (handle.IsInvalid)
                throw new Win32Exception(Marshal.GetLastWin32Error());

            if (!GetFileInformationByHandle(handle, out BY_HANDLE_FILE_INFORMATION info))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            if ((info.dwFileAttributes & StorageNativeMethods.FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                throw new StoragePathSafetyException(StorageDriftKind.ReparsePoint, "Reparse points are refused.");

            if ((info.dwFileAttributes & StorageNativeMethods.FILE_ATTRIBUTE_DIRECTORY) != 0)
                throw new InvalidOperationException("Target must be a regular file, not a directory.");

            if (StorageScanPolicy.IsBlockedAttributes(info.dwFileAttributes, isDriveRoot: false))
                throw new StoragePathSafetyException(StorageDriftKind.BlockedAttribute, $"Target has blocked attributes (0x{info.dwFileAttributes:X}).");

            VerifyFinalPathContainment(handle, normalizedRoot);
        }

        internal static bool TryGetVolumeSerialNumber(string path, out uint volumeSerialNumber)
        {
            volumeSerialNumber = 0;
            string? probe = path;
            while (!string.IsNullOrEmpty(probe) && !Directory.Exists(probe) && !File.Exists(probe))
            {
                string? parent = Path.GetDirectoryName(probe.TrimEnd('\\'));
                if (string.Equals(parent, probe, StringComparison.OrdinalIgnoreCase))
                    break;
                probe = parent;
            }

            if (string.IsNullOrEmpty(probe) || (!Directory.Exists(probe) && !File.Exists(probe)))
                return false;

            using SafeFileHandle handle = CreateFileW(
                StorageNativeMethods.ToExtendedPath(probe),
                FILE_READ_ATTRIBUTES,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
                IntPtr.Zero);

            if (handle.IsInvalid)
                return false;

            if (!GetFileInformationByHandle(handle, out BY_HANDLE_FILE_INFORMATION info))
                return false;

            volumeSerialNumber = info.dwVolumeSerialNumber;
            return true;
        }

        private static bool TryValidateAncestorSegments(
            string normalizedRoot,
            string cleanRelative,
            out StorageDriftKind kind,
            out string detail)
        {
            string[] parts = cleanRelative.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            string current = normalizedRoot;
            for (int i = 0; i < parts.Length - 1; i++)
            {
                current = Path.Combine(current, parts[i]);
                string relativePrefix = string.Join('\\', parts, 0, i + 1);
                if (!StorageNativeMethods.TryGetFileAttributes(current, out uint segAttrs))
                {
                    kind = StorageDriftKind.Missing;
                    detail = $"Ancestor directory '{relativePrefix}' no longer exists.";
                    return true;
                }

                if ((segAttrs & StorageNativeMethods.FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                {
                    kind = StorageDriftKind.ReparsePoint;
                    detail = $"Ancestor directory '{relativePrefix}' is a reparse point or symlink.";
                    return true;
                }

                if (StorageScanPolicy.IsBlockedAttributes(segAttrs, isDriveRoot: false))
                {
                    kind = StorageDriftKind.BlockedAttribute;
                    detail = $"Ancestor directory '{relativePrefix}' has blocked attributes: 0x{segAttrs:X}.";
                    return true;
                }
            }

            kind = StorageDriftKind.None;
            detail = string.Empty;
            return false;
        }

        private static void VerifyFinalPathContainment(SafeFileHandle fileHandle, string normalizedRoot)
        {
            string finalRoot = GetFinalRootPath(normalizedRoot);
            string finalFile = GetFinalPath(fileHandle);
            string finalRootPrefix = finalRoot.EndsWith('\\') ? finalRoot : finalRoot + @"\";
            if (!finalFile.StartsWith(finalRootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new StoragePathSafetyException(
                    StorageDriftKind.PathEscapesRoot,
                    "Opened file handle resolves outside the manifest root.");
            }
        }

        private static string GetFinalRootPath(string normalizedRoot)
        {
            using SafeFileHandle rootHandle = CreateFileW(
                StorageNativeMethods.ToExtendedPath(normalizedRoot),
                FILE_READ_ATTRIBUTES,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
                IntPtr.Zero);

            if (rootHandle.IsInvalid)
                throw new Win32Exception(Marshal.GetLastWin32Error());

            if (!GetFileInformationByHandle(rootHandle, out BY_HANDLE_FILE_INFORMATION rootInfo))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            if ((rootInfo.dwFileAttributes & StorageNativeMethods.FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                throw new StoragePathSafetyException(StorageDriftKind.ReparsePoint, "Root path is a reparse point.");

            string finalPath = GetFinalPath(rootHandle);
            string? driveRoot = Path.GetPathRoot(finalPath);
            if (driveRoot != null && string.Equals(finalPath.TrimEnd('\\'), driveRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                return driveRoot;
            return finalPath.TrimEnd('\\');
        }

        private static string GetFinalPath(SafeFileHandle handle)
        {
            var buffer = new StringBuilder(32768);
            uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, VOLUME_NAME_DOS);
            if (length == 0 || length >= buffer.Capacity)
                throw new Win32Exception(Marshal.GetLastWin32Error());

            string path = buffer.ToString();
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                return @"\\" + path.Substring(8);
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
                return path.Substring(4);
            return path;
        }

        public static void Save(StorageCleanupManifest manifest, string filePath)
        {
            ArgumentNullException.ThrowIfNull(manifest);
            string json = JsonSerializer.Serialize(manifest, JsonOptions);
            WriteTextAtomically(filePath, json);
        }

        public static StorageCleanupManifest Load(string filePath)
        {
            string json = File.ReadAllText(filePath, Encoding.UTF8);
            return JsonSerializer.Deserialize<StorageCleanupManifest>(json, JsonOptions)
                ?? throw new InvalidDataException("Manifest JSON deserialized to null.");
        }

        internal static void WriteTextAtomically(string targetPath, string content)
        {
            string fullPath = Path.GetFullPath(targetPath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string tempPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
                {
                    writer.Write(content);
                    writer.Flush();
                    fs.Flush(flushToDisk: true);
                }

                File.Move(tempPath, fullPath, overwrite: true);
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch
                {
                }
                throw;
            }
        }

        internal static string NormalizeRoot(string rootPath)
        {
            string full = Path.GetFullPath(rootPath.Replace('/', '\\'));
            string expanded = Directory.Exists(full) ? StorageNativeMethods.ExpandLongPath(full) : full;
            string? root = Path.GetPathRoot(expanded);
            if (root != null && string.Equals(expanded.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                return root;
            return expanded.TrimEnd('\\');
        }

        internal static string NormalizeRelativePath(string relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath))
                throw new InvalidOperationException("Relative path is empty.");
            if (Path.IsPathRooted(relativePath))
                throw new InvalidOperationException("Manifest entry must be a relative path.");

            string normalized = relativePath.Replace('/', '\\').TrimStart('\\');
            if (normalized.Contains(':'))
                throw new InvalidOperationException("Drive or stream syntax is not allowed in relative paths.");

            return normalized;
        }

        internal static bool HasExcludedSegment(string relativePath, out string excludedSegment)
        {
            foreach (string part in relativePath.Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                if (StorageScanPolicy.IsExcludedName(part))
                {
                    excludedSegment = part;
                    return true;
                }
            }

            excludedSegment = string.Empty;
            return false;
        }

        internal static void ValidateRelativeSegments(string relativePath)
        {
            string[] parts = relativePath.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                throw new InvalidOperationException("Relative path contains no segments.");

            foreach (string part in parts)
            {
                if (part is "." or "..")
                    throw new InvalidOperationException("Path traversal segments are not allowed.");
                if (StorageScanPolicy.IsExcludedName(part))
                    throw new InvalidOperationException($"Segment '{part}' is excluded by storage safety policy.");
            }
        }

        internal static string ResolveContainedPath(string normalizedRoot, string relativePath)
        {
            string cleanRelative = NormalizeRelativePath(relativePath);
            string[] parts = cleanRelative.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Any(static p => p is "." or ".."))
                throw new InvalidOperationException("Path traversal segments are not allowed.");

            string combined = Path.GetFullPath(Path.Combine(normalizedRoot, cleanRelative));
            string prefix = normalizedRoot.EndsWith('\\') ? normalizedRoot : normalizedRoot + @"\";
            if (!combined.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Resolved path escapes manifest root.");

            return combined;
        }

        private static long ToUtcTicks(NativeMethods.FILETIME ft)
        {
            long fileTime = ((long)ft.dwHighDateTime << 32) | (uint)ft.dwLowDateTime;
            return DateTime.FromFileTimeUtc(fileTime).Ticks;
        }
    }
}

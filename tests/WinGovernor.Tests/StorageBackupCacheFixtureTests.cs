using System.Security.Cryptography;
using WinGovernor.Models;
using WinGovernor.Native;
using WinGovernor.Services.Storage;

namespace WinGovernor.Tests;

public sealed class StorageBackupCacheFixtureTests : IDisposable
{
    private readonly string _sandbox;

    public StorageBackupCacheFixtureTests()
    {
        string raw = Path.Combine(Path.GetTempPath(), $"wg-bk-{Guid.NewGuid():N}");
        Directory.CreateDirectory(raw);
        _sandbox = StorageNativeMethods.ExpandLongPath(Path.GetFullPath(raw));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_sandbox))
                Directory.Delete(_sandbox, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public void Keeps_dictionaries_credentials_sessions_and_profile_settings_intact()
    {
        string profile = CreateSyntheticAppProfile("with-caches");
        string quarantineRoot = Path.Combine(_sandbox, "quarantine-a");
        string journalPath = Path.Combine(_sandbox, "journal-a.json");

        Dictionary<string, string> protectedBefore = SnapshotProtectedState(profile);

        StorageCleanupManifest cacheManifest = StorageCleanupManifestBuilder.Approve(
            StorageCleanupManifestBuilder.Build(
                profile,
                [
                    ("cache/http/page_001.bin", "cache", "HTTP cache"),
                    ("cache/http/index.dat", "cache", "HTTP cache index"),
                    ("cache/previews/thumb_001.bin", "cache", "Preview thumbnail cache"),
                    ("cache/previews/thumb_002.bin", "cache", "Preview thumbnail cache"),
                ]));

        StorageQuarantineResult result = StorageQuarantineService.Quarantine(cacheManifest, quarantineRoot, journalPath);

        Assert.True(result.Succeeded);
        Assert.Equal(4, result.MovedCount);

        Dictionary<string, string> protectedAfter = SnapshotProtectedState(profile);
        Assert.Equal(protectedBefore, protectedAfter);
    }

    [Fact]
    public void Offline_restoration_with_and_without_http_and_preview_caches_matches_protected_state_and_rolls_back()
    {
        string withCaches = CreateSyntheticAppProfile("restore-with-caches");
        string withoutCaches = CreateSyntheticAppProfile("restore-without-caches");
        string quarantineRoot = Path.Combine(_sandbox, "quarantine-b");
        string journalPath = Path.Combine(_sandbox, "journal-b.json");

        // Ensure both synthetic copies start identical in logical content.
        Assert.Equal(SnapshotAllFiles(withCaches), SnapshotAllFiles(withoutCaches));

        long totalBefore = TotalBytes(withoutCaches);
        long cacheBytes = TotalBytes(Path.Combine(withoutCaches, "cache"));

        StorageCleanupManifest cacheManifest = StorageCleanupManifestBuilder.Approve(
            StorageCleanupManifestBuilder.Build(
                withoutCaches,
                [
                    ("cache/http/page_001.bin", "cache", "HTTP cache"),
                    ("cache/http/index.dat", "cache", "HTTP cache index"),
                    ("cache/previews/thumb_001.bin", "cache", "Preview thumbnail cache"),
                    ("cache/previews/thumb_002.bin", "cache", "Preview thumbnail cache"),
                ]));

        StorageQuarantineResult stripped = StorageQuarantineService.Quarantine(cacheManifest, quarantineRoot, journalPath);
        Assert.True(stripped.Succeeded);

        // Offline copy without caches keeps 100% identical protected state while saving exact cache bytes.
        Assert.Equal(SnapshotProtectedState(withCaches), SnapshotProtectedState(withoutCaches));
        Assert.Equal(totalBefore - cacheBytes, TotalBytes(withoutCaches));
        Assert.True(cacheBytes > 0);

        // Full offline rollback restores byte-for-byte parity with the full-cache copy.
        StorageRollbackResult rollback = StorageQuarantineService.Rollback(journalPath);
        Assert.True(rollback.Succeeded);
        Assert.Equal(SnapshotAllFiles(withCaches), SnapshotAllFiles(withoutCaches));
    }

    [Fact]
    public void Rejects_manifest_if_protected_credential_or_session_entry_is_injected()
    {
        string profile = CreateSyntheticAppProfile("tamper-check");
        StorageCleanupManifest cacheOnly = StorageCleanupManifestBuilder.Build(
            profile,
            [("cache/http/page_001.bin", "cache", "HTTP cache")]);

        // Inject a synthetic credential entry into a manifest and re-approve it; validation must still refuse.
        var injected = new StorageManifestEntry(
            RelativePath: @"credentials\token.vault",
            Category: "cache",
            Reason: "injected",
            Identity: new StorageFileIdentity(@"credentials\token.vault", 10, 0, 0, 0, 0, new string('0', 64)));

        StorageCleanupManifest badManifest = StorageCleanupManifestBuilder.Approve(
            cacheOnly with { Entries = [.. cacheOnly.Entries, injected] });

        StorageManifestValidationResult validation = StorageCleanupManifestBuilder.ValidateForExecution(badManifest);
        Assert.False(validation.IsValid);
        Assert.Contains(validation.Findings, f => f.Kind == StorageDriftKind.ExcludedName);
    }

    private string CreateSyntheticAppProfile(string name)
    {
        string root = Path.Combine(_sandbox, name);
        WriteFixtureFile(root, "dictionaries/custom.dic", "synthetictoken\nlocalword\n");
        WriteFixtureFile(root, "credentials/token.vault", "SYNTHETIC-PLACEHOLDER-CREDENTIAL");
        WriteFixtureFile(root, "sessions/active.session", "session-id=synthetic-001");
        WriteFixtureFile(root, "profile/settings.json", "{\"theme\":\"dark\",\"lang\":\"en\"}");
        WriteFixtureFile(root, "cache/http/page_001.bin", new string('H', 1024));
        WriteFixtureFile(root, "cache/http/index.dat", new string('I', 256));
        WriteFixtureFile(root, "cache/previews/thumb_001.bin", new string('P', 512));
        WriteFixtureFile(root, "cache/previews/thumb_002.bin", new string('Q', 768));
        return root;
    }

    private static void WriteFixtureFile(string root, string relativePath, string content)
    {
        string full = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private static Dictionary<string, string> SnapshotProtectedState(string root)
    {
        string[] protectedPaths =
        [
            "dictionaries/custom.dic",
            "credentials/token.vault",
            "sessions/active.session",
            "profile/settings.json",
        ];

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string rel in protectedPaths)
        {
            string full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(full), $"Protected file missing: {rel}");
            result[rel] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(full)));
        }
        return result;
    }

    private static Dictionary<string, string> SnapshotAllFiles(string root)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase))
        {
            string rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            result[rel] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
        }
        return result;
    }

    private static long TotalBytes(string directory) =>
        Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Sum(static p => new FileInfo(p).Length);
}

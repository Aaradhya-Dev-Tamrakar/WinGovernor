using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using WinGovernor.Models;
using WinGovernor.Native;
using WinGovernor.Services.Storage;

namespace WinGovernor.Tests;

public sealed class StorageSafetyRegressionTests : IDisposable
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    private readonly string _sandbox;
    private readonly string _workspaceRoot;
    private readonly string _externalSentinel;
    private readonly string _quarantineRoot;
    private readonly string _journalPath;
    private readonly List<string> _junctions = new();

    public StorageSafetyRegressionTests()
    {
        string raw = Path.Combine(Path.GetTempPath(), $"wg-reg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(raw);
        _sandbox = StorageNativeMethods.ExpandLongPath(Path.GetFullPath(raw));
        _workspaceRoot = Path.Combine(_sandbox, "workspace");
        _externalSentinel = Path.Combine(_sandbox, "external-sentinel");
        _quarantineRoot = Path.Combine(_sandbox, "quarantine");
        _journalPath = Path.Combine(_sandbox, "quarantine-journal.json");

        Directory.CreateDirectory(_workspaceRoot);
        Directory.CreateDirectory(_externalSentinel);
        Directory.CreateDirectory(_quarantineRoot);
    }

    public void Dispose()
    {
        for (int i = _junctions.Count - 1; i >= 0; i--)
        {
            try
            {
                if (Directory.Exists(_junctions[i]))
                    Directory.Delete(_junctions[i], recursive: false);
            }
            catch
            {
            }
        }

        try
        {
            if (!Directory.Exists(_sandbox)) return;
            foreach (string entry in Directory.EnumerateFileSystemEntries(_sandbox, "*", SearchOption.AllDirectories))
            {
                try { File.SetAttributes(entry, FileAttributes.Normal); } catch { }
            }
            Directory.Delete(_sandbox, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public async Task Combined_tree_end_to_end_pipeline_preserves_safety_invariants_and_quarantine_rollback_parity()
    {
        // External sentinel target for junction escape trap (must never be counted or modified).
        string sentinelFile = Path.Combine(_externalSentinel, "sentinel-outside.bin");
        File.WriteAllBytes(sentinelFile, new byte[4096]);

        // 1. Deep path branch (>= 255 char directory, >= 270 char file) inside cache/.
        string deepCacheRoot = Path.Combine(_workspaceRoot, "deep-proj", "cache");
        string deepDir = CreateDeepDirectory(deepCacheRoot, minDirectoryLength: 255);
        string deepPayload = Path.Combine(deepDir, "deep-blob.bin");
        File.WriteAllBytes(deepPayload, new byte[512]);
        File.WriteAllText(Path.Combine(deepDir, "api-token.txt"), "excluded-secret");
        string deepJunction = Path.Combine(deepDir, "deep-junction");
        CreateJunction(deepJunction, _externalSentinel);

        // 2. Source-in-cache preservation (C# source and Android Smali inside misleading cache/).
        string misleadingCache = Path.Combine(_workspaceRoot, "misleading-src", "cache");
        Directory.CreateDirectory(misleadingCache);
        string protectedCs = Path.Combine(misleadingCache, "ServiceEngine.cs");
        File.WriteAllText(protectedCs, "public sealed class ServiceEngine {}");

        string apkRoot = Path.Combine(_workspaceRoot, "apk-decompiled");
        string apkCache = Path.Combine(apkRoot, "cache");
        Directory.CreateDirectory(apkCache);
        File.WriteAllText(Path.Combine(apkRoot, "apktool.yml"), "version: 2.9");
        string protectedSmali = Path.Combine(apkCache, "MainActivity.smali");
        File.WriteAllText(protectedSmali, ".class public LMainActivity;");

        // 3. Confirmed cleanable artifacts + installed dependencies + excluded secret names.
        string webApp = Path.Combine(_workspaceRoot, "web-app");
        string webDist = Path.Combine(webApp, "dist");
        string webNodeModulesPkg = Path.Combine(webApp, "node_modules", "sample-pkg");
        Directory.CreateDirectory(webDist);
        Directory.CreateDirectory(webNodeModulesPkg);
        File.WriteAllText(Path.Combine(webApp, "package.json"), "{\"name\":\"sample\"}");
        File.WriteAllText(Path.Combine(webNodeModulesPkg, "package.json"), "{\"name\":\"sample-pkg\"}");
        File.WriteAllBytes(Path.Combine(webNodeModulesPkg, "dup-candidate.bin"), [10, 20, 30, 40]);
        string webBundle = Path.Combine(webDist, "bundle.bin");
        File.WriteAllBytes(webBundle, [1, 2, 3, 4, 5, 6, 7, 8]);
        string secretCred = Path.Combine(webDist, "credentials.json");
        File.WriteAllText(secretCred, "{\"excluded\":true}");
        string secretEnv = Path.Combine(webDist, ".env");
        File.WriteAllText(secretEnv, "EXCLUDED=1");

        string stdCacheRoot = Path.Combine(_workspaceRoot, "std-cache", ".cache");
        Directory.CreateDirectory(stdCacheRoot);
        File.WriteAllText(Path.Combine(stdCacheRoot, "CACHEDIR.TAG"), "Signature: 8a477f597d28d172789f06886806bc55");
        string stdCacheEntry = Path.Combine(stdCacheRoot, "entry.bin");
        File.WriteAllBytes(stdCacheEntry, [11, 22, 33, 44, 55]);
        File.WriteAllText(Path.Combine(stdCacheRoot, "id_ed25519"), "excluded-key");

        string secretsFolder = Path.Combine(_workspaceRoot, "secrets");
        Directory.CreateDirectory(secretsFolder);
        File.WriteAllBytes(Path.Combine(secretsFolder, "vault.bin"), new byte[1024]);

        // 4. Python environments: active InUse, single-project associated, and orphan cleanup candidate.
        string activeVenv = CreateSyntheticVenv(Path.Combine(_workspaceRoot, "py-active", ".venv"));
        string associatedProject = Path.Combine(_workspaceRoot, "py-associated");
        Directory.CreateDirectory(associatedProject);
        File.WriteAllText(Path.Combine(associatedProject, "pyproject.toml"), "[project]\nname = \"sample\"\n");
        string associatedVenv = CreateSyntheticVenv(Path.Combine(associatedProject, ".venv"));
        string orphanVenv = CreateSyntheticVenv(Path.Combine(_workspaceRoot, "orphan-venv"));

        // 5. Duplicate builds vs hard-linked builds.
        string dupBuildA = Path.Combine(_workspaceRoot, "dup-a", "build");
        string dupBuildB = Path.Combine(_workspaceRoot, "dup-b", "build");
        Directory.CreateDirectory(dupBuildA);
        Directory.CreateDirectory(dupBuildB);
        byte[] dupBytes = [42, 43, 44, 45, 46, 47, 48, 49, 50];
        File.WriteAllBytes(Path.Combine(dupBuildA, "artifact.bin"), dupBytes);
        string dupTargetB = Path.Combine(dupBuildB, "artifact.bin");
        File.WriteAllBytes(dupTargetB, dupBytes);

        string hlBuildA = Path.Combine(_workspaceRoot, "hl-a", "build");
        string hlBuildB = Path.Combine(_workspaceRoot, "hl-b", "build");
        Directory.CreateDirectory(hlBuildA);
        Directory.CreateDirectory(hlBuildB);
        string hlOriginal = Path.Combine(hlBuildA, "linked.bin");
        string hlClone = Path.Combine(hlBuildB, "linked.bin");
        File.WriteAllBytes(hlOriginal, [70, 71, 72, 73, 74, 75]);
        Assert.True(CreateHardLinkW(hlClone, hlOriginal, IntPtr.Zero));

        // Top-level junction pointing outside workspace root.
        string topJunction = Path.Combine(_workspaceRoot, "escape-junction");
        CreateJunction(topJunction, _externalSentinel);

        Dictionary<string, FileSnapshot> baselineSnapshot = SnapshotWorkspaceFiles(_workspaceRoot);

        // --- Stage A: StorageInventoryEngine (1-worker vs 4-worker parity, zero errors, read-only) ---
        var engine = new StorageInventoryEngine();
        StorageInventorySummary single = await engine.ScanAsync(_workspaceRoot, new StorageScanOptions { MaxWorkers = 1 });
        StorageInventorySummary multi = await engine.ScanAsync(_workspaceRoot, new StorageScanOptions { MaxWorkers = 4 });

        Assert.Equal(0, single.Errors);
        Assert.Equal(0, multi.Errors);
        Assert.False(single.TimedOut);
        Assert.False(multi.TimedOut);
        Assert.Equal(single.Directories, multi.Directories);
        Assert.Equal(single.Files, multi.Files);
        Assert.Equal(single.Excluded, multi.Excluded);
        Assert.Equal(single.EnvBytes, multi.EnvBytes);
        Assert.Equal(single.CacheBytes, multi.CacheBytes);
        Assert.Equal(single.BuildBytes, multi.BuildBytes);
        Assert.Equal(single.TotalBytes, multi.TotalBytes);

        // Deep payload (512 bytes) must be counted in CacheBytes; 4096-byte external sentinel must not.
        Assert.True(single.CacheBytes >= 512 + 5);
        Assert.True(single.TotalBytes < 4096);
        Assert.True(single.Excluded >= 6); // secrets dir, credentials.json, .env, id_ed25519, api-token.txt, junctions

        // --- Stage B: StorageClassifier (source-in-cache protection & role separation) ---
        StorageClassificationResult misleadingResult = StorageClassifier.ClassifyDirectory(misleadingCache, Path.GetDirectoryName(misleadingCache));
        Assert.Equal(StorageArtifactRole.SourceCode, misleadingResult.Role);
        Assert.True(misleadingResult.ProtectedSource);

        StorageClassificationResult smaliResult = StorageClassifier.ClassifyDirectory(apkCache, apkRoot);
        Assert.Equal("Android Smali", smaliResult.Owner);
        Assert.Equal(StorageArtifactRole.SourceCode, smaliResult.Role);
        Assert.True(smaliResult.ProtectedSource);

        IReadOnlyList<StorageClassificationItem> topGroups = StorageClassifier.ClassifyTopLevelGroups(_workspaceRoot);
        Assert.Contains(topGroups, g => g.RelativeLabel == "web-app/dist" && g.Classification.Role == StorageArtifactRole.GeneratedOutput);
        Assert.Contains(topGroups, g => g.RelativeLabel == "web-app/node_modules" && g.Classification.Role == StorageArtifactRole.InstalledDependency);
        Assert.Contains(topGroups, g => g.RelativeLabel == "std-cache/.cache" && g.Classification.Role == StorageArtifactRole.ApplicationCache);
        Assert.Contains(topGroups, g => g.RelativeLabel == "misleading-src/cache" && g.Classification.ProtectedSource);
        Assert.Contains(topGroups, g => g.RelativeLabel == "apk-decompiled" && g.Classification.Owner == "Android Smali" && g.Classification.ProtectedSource);
        Assert.DoesNotContain(topGroups, g => g.RelativeLabel.Contains("secrets", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(topGroups, g => g.RelativeLabel.Contains("escape-junction", StringComparison.OrdinalIgnoreCase));

        // --- Stage C: PythonEnvironmentAnalyzer ---
        var pyContext = new PythonEnvAnalysisContext
        {
            EnvironmentVariables = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["VIRTUAL_ENV"] = activeVenv,
            },
        };
        IReadOnlyList<PythonEnvironmentFinding> pyFindings = new PythonEnvironmentAnalyzer().Analyze(_workspaceRoot, pyContext);
        Assert.Contains(pyFindings, f => PathsEqual(f.EnvironmentPath, activeVenv) && f.Disposition == PythonEnvironmentDisposition.InUse && !f.IsCleanupSuggestion);
        Assert.Contains(pyFindings, f => PathsEqual(f.EnvironmentPath, associatedVenv) && f.Disposition == PythonEnvironmentDisposition.SingleProjectAssociated && !f.IsCleanupSuggestion);
        Assert.Contains(pyFindings, f => PathsEqual(f.EnvironmentPath, orphanVenv) && f.Disposition == PythonEnvironmentDisposition.SuggestForCleanup && f.IsCleanupSuggestion);

        // --- Stage D: DuplicateBuildAnalyzer (hard-link dedup + content hash verification) ---
        IReadOnlyList<DuplicateBuildFinding> dupFindings = new DuplicateBuildAnalyzer().Analyze(
            _workspaceRoot,
            new DuplicateScanOptions { VerifyContentHash = true });
        DuplicateBuildFinding artifactDup = Assert.Single(dupFindings, f => f.FileName.Equals("artifact.bin", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(DuplicateMatchKind.ContentHash, artifactDup.MatchKind);
        Assert.Equal(2, artifactDup.Paths.Count);
        Assert.DoesNotContain(dupFindings, f => f.FileName.Equals("linked.bin", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(dupFindings, f => f.FileName.Equals("dup-candidate.bin", StringComparison.OrdinalIgnoreCase));

        // Verify all read-only analysis stages left the workspace completely untouched.
        AssertSnapshotsEqual(baselineSnapshot, SnapshotWorkspaceFiles(_workspaceRoot));

        // --- Stage E: StorageCleanupManifestBuilder + StorageQuarantineService (safety gates + rollback parity) ---
        Assert.Throws<InvalidOperationException>(() =>
            StorageCleanupManifestBuilder.Build(_workspaceRoot, [("web-app/dist/credentials.json", "build", "must refuse")]));
        Assert.Throws<InvalidOperationException>(() =>
            StorageCleanupManifestBuilder.Build(_workspaceRoot, [("web-app/dist/.env", "build", "must refuse")]));

        StorageCleanupManifest manifest = StorageCleanupManifestBuilder.Approve(
            StorageCleanupManifestBuilder.Build(
                _workspaceRoot,
                [
                    ("web-app/dist/bundle.bin", "build", "confirmed node dist output"),
                    ("std-cache/.cache/entry.bin", "cache", "confirmed CACHEDIR.TAG cache"),
                    ("dup-b/build/artifact.bin", "build", "verified duplicate build output"),
                ]));

        StorageQuarantineResult qResult = StorageQuarantineService.Quarantine(manifest, _quarantineRoot, _journalPath);
        Assert.True(qResult.Succeeded, qResult.Error);
        Assert.Equal(StorageQuarantineJournalState.Quarantined, qResult.FinalState);
        Assert.Equal(3, qResult.MovedCount);

        Assert.False(File.Exists(webBundle));
        Assert.False(File.Exists(stdCacheEntry));
        Assert.False(File.Exists(dupTargetB));

        // Protected sources, secrets, and external sentinel remain intact during quarantine.
        Assert.True(File.Exists(protectedCs));
        Assert.True(File.Exists(protectedSmali));
        Assert.True(File.Exists(secretCred));
        Assert.True(File.Exists(secretEnv));
        Assert.True(File.Exists(sentinelFile));

        // Rollback restores exact byte-for-byte workspace parity.
        StorageRollbackResult rollback = StorageQuarantineService.Rollback(_journalPath);
        Assert.True(rollback.Succeeded, rollback.Error);
        Assert.Equal(StorageQuarantineJournalState.RolledBack, rollback.FinalState);
        Assert.Equal(3, rollback.RestoredCount);
        AssertSnapshotsEqual(baselineSnapshot, SnapshotWorkspaceFiles(_workspaceRoot));

        // Idempotent second rollback.
        StorageRollbackResult secondRollback = StorageQuarantineService.Rollback(_journalPath);
        Assert.True(secondRollback.Succeeded, secondRollback.Error);
        Assert.Equal(0, secondRollback.RestoredCount);
        Assert.Equal(3, secondRollback.AlreadyRestoredCount);
    }

    [Fact]
    public async Task Extended_length_paths_over_250_chars_scan_without_errors_and_preserve_junction_and_secret_exclusions()
    {
        File.WriteAllBytes(Path.Combine(_externalSentinel, "outside.bin"), new byte[8192]);

        string cacheBase = Path.Combine(_workspaceRoot, "long-tree", "cache");
        string deepDir = CreateDeepDirectory(cacheBase, minDirectoryLength: 256);
        Assert.True(deepDir.Length >= 256);

        string deepFile = Path.Combine(deepDir, "deep-item.bin");
        Assert.True(deepFile.Length >= 270);
        File.WriteAllBytes(deepFile, new byte[640]);
        File.WriteAllText(Path.Combine(deepDir, "private-key.pem"), "excluded");

        string deepJunction = Path.Combine(deepDir, "junction-out");
        CreateJunction(deepJunction, _externalSentinel);

        // Direct directory inspection on >= 256-char path succeeds with zero errors.
        DirectoryInspectResult dirResult = StorageDirectoryScanner.InspectDirectory(
            new StoragePartitionJob(deepDir, cacheBase, "cache"));
        Assert.Equal(0, dirResult.Summary.Errors);
        Assert.Equal(1, dirResult.Summary.Directories);
        Assert.Equal(1, dirResult.Summary.Files);
        Assert.Equal(640, dirResult.Summary.TotalBytes);
        Assert.Equal(640, dirResult.Summary.CacheBytes);
        Assert.Equal(2, dirResult.Summary.Excluded); // private-key.pem + junction-out
        Assert.Empty(dirResult.Children);

        // Direct inspection of the deep junction itself must exclude it rather than traversing or erroring.
        DirectoryInspectResult junctionResult = StorageDirectoryScanner.InspectDirectory(
            new StoragePartitionJob(deepJunction, cacheBase, "cache"));
        Assert.Equal(0, junctionResult.Summary.Errors);
        Assert.Equal(0, junctionResult.Summary.Directories);
        Assert.Equal(1, junctionResult.Summary.Excluded);

        // Full engine scan (1 worker and 4 workers) must report zero errors and exclude sentinel bytes.
        var engine = new StorageInventoryEngine();
        StorageInventorySummary single = await engine.ScanAsync(_workspaceRoot, new StorageScanOptions { MaxWorkers = 1 });
        StorageInventorySummary multi = await engine.ScanAsync(_workspaceRoot, new StorageScanOptions { MaxWorkers = 4 });

        Assert.Equal(0, single.Errors);
        Assert.Equal(0, multi.Errors);
        Assert.Equal(640, single.TotalBytes);
        Assert.Equal(640, single.CacheBytes);
        Assert.Equal(single.TotalBytes, multi.TotalBytes);
        Assert.Equal(single.Excluded, multi.Excluded);
        Assert.Equal(2, single.Excluded);
    }

    [Fact]
    public void Extended_path_helper_and_scanner_preserve_network_device_and_prefix_invariants()
    {
        // Network, device, already-extended, and relative paths must never be rewritten.
        Assert.Equal(@"\\server\share\dir", StorageNativeMethods.ToExtendedPath(@"\\server\share\dir"));
        Assert.Equal("//server/share/dir", StorageNativeMethods.ToExtendedPath("//server/share/dir"));
        Assert.Equal(@"\\.\PhysicalDrive0", StorageNativeMethods.ToExtendedPath(@"\\.\PhysicalDrive0"));
        Assert.Equal(@"\\?\C:\already\extended", StorageNativeMethods.ToExtendedPath(@"\\?\C:\already\extended"));
        Assert.Equal(@"relative\path", StorageNativeMethods.ToExtendedPath(@"relative\path"));

        // Local drive paths >= threshold receive \\?\ prefix; short paths stay unprefixed.
        string shortPath = @"C:\short\folder";
        Assert.Equal(shortPath, StorageNativeMethods.ToExtendedPath(shortPath));

        string longPath = @"C:\" + string.Join('\\', Enumerable.Range(0, 12).Select(i => $"segment-{i:D2}-padding-dir"));
        Assert.True(longPath.Length >= StorageNativeMethods.ExtendedPathThreshold);
        Assert.Equal(@"\\?\" + longPath, StorageNativeMethods.ToExtendedPath(longPath));

        // Direct scanner calls with UNC, device, or \\?\ prefixes are excluded without touching I/O.
        foreach (string refused in new[] { @"\\server\share\folder", @"\\?\C:\folder", "//server/share" })
        {
            DirectoryInspectResult res = StorageDirectoryScanner.InspectDirectory(
                new StoragePartitionJob(refused, null, null));
            Assert.Equal(0, res.Summary.Directories);
            Assert.Equal(0, res.Summary.Errors);
            Assert.Equal(1, res.Summary.Excluded);
        }
    }

    [Fact]
    public void Quarantine_refuses_reparse_point_swap_and_rolls_back_mid_flight_failure_with_exact_parity()
    {
        string f1 = CreateFile("cache/alpha.bin", "alpha-payload-111");
        string f2 = CreateFile("cache/beta.bin", "beta-payload-222");
        string f3 = CreateFile("cache/gamma.bin", "gamma-payload-333");

        Dictionary<string, FileSnapshot> baseline = SnapshotWorkspaceFiles(_workspaceRoot);

        StorageCleanupManifest approved = StorageCleanupManifestBuilder.Approve(
            StorageCleanupManifestBuilder.Build(
                _workspaceRoot,
                [
                    ("cache/alpha.bin", "cache", "synthetic"),
                    ("cache/beta.bin", "cache", "synthetic"),
                    ("cache/gamma.bin", "cache", "synthetic"),
                ]));

        // Mid-flight failure after second move must roll back automatically with exact SHA-256 parity.
        StorageQuarantineResult failed = StorageQuarantineService.Quarantine(
            approved,
            _quarantineRoot,
            _journalPath,
            afterEachMoveHook: (index, _) =>
            {
                if (index == 1)
                    throw new IOException("Simulated interruption during quarantine.");
            });

        Assert.False(failed.Succeeded);
        Assert.Equal(StorageQuarantineJournalState.RolledBack, failed.FinalState);
        Assert.Equal(2, failed.MovedCount);
        Assert.Equal(2, failed.RolledBackCount);
        AssertSnapshotsEqual(baseline, SnapshotWorkspaceFiles(_workspaceRoot));

        // If a manifest root is swapped for a junction before execution, Quarantine must refuse with zero mutations.
        string junctionRoot = Path.Combine(_sandbox, "junction-root");
        CreateJunction(junctionRoot, _workspaceRoot);
        StorageCleanupManifest junctionManifest = StorageCleanupManifestBuilder.Approve(
            StorageCleanupManifestBuilder.Build(
                _workspaceRoot,
                [("cache/alpha.bin", "cache", "synthetic")]));
        StorageCleanupManifest redirected = StorageCleanupManifestBuilder.Approve(
            junctionManifest with { RootPath = junctionRoot });

        string secondJournal = Path.Combine(_sandbox, "journal-junction.json");
        StorageQuarantineResult refused = StorageQuarantineService.Quarantine(redirected, _quarantineRoot, secondJournal);

        Assert.False(refused.Succeeded);
        Assert.Equal(0, refused.MovedCount);
        Assert.Contains(refused.DriftFindings, f => f.Kind == StorageDriftKind.ReparsePoint);
        Assert.True(File.Exists(f1));
        Assert.True(File.Exists(f2));
        Assert.True(File.Exists(f3));
    }

    [Fact]
    public void Intermediate_ancestor_junction_is_rejected_with_ReparsePoint_without_mutation()
    {
        string targetFile = CreateFile("cache/sub/nested/item.bin", "ancestor-junction-payload");
        StorageCleanupManifest approved = StorageCleanupManifestBuilder.Approve(
            StorageCleanupManifestBuilder.Build(
                _workspaceRoot,
                [("cache/sub/nested/item.bin", "cache", "synthetic")]));

        // Move the real intermediate directory aside and replace it with a junction pointing back to it.
        string subDir = Path.Combine(_workspaceRoot, "cache", "sub");
        string movedDir = Path.Combine(_workspaceRoot, "cache", "sub-real");
        Directory.Move(subDir, movedDir);
        CreateJunction(subDir, movedDir);

        StorageManifestValidationResult validation = StorageCleanupManifestBuilder.ValidateForExecution(approved);
        Assert.False(validation.IsValid);
        Assert.Contains(validation.Findings, f =>
            f.RelativePath == @"cache\sub\nested\item.bin" && f.Kind == StorageDriftKind.ReparsePoint);

        StorageQuarantineResult qResult = StorageQuarantineService.Quarantine(approved, _quarantineRoot, _journalPath);
        Assert.False(qResult.Succeeded);
        Assert.Equal(0, qResult.MovedCount);
        Assert.Contains(qResult.DriftFindings, f => f.Kind == StorageDriftKind.ReparsePoint);
        Assert.True(File.Exists(Path.Combine(movedDir, "nested", "item.bin")));
        Assert.Equal("ancestor-junction-payload", File.ReadAllText(targetFile));

        // CaptureIdentity must also reject the intermediate junction even though target resolves inside root.
        var ex = Assert.Throws<StorageCleanupManifestBuilder.StoragePathSafetyException>(() =>
            StorageCleanupManifestBuilder.CaptureIdentity(_workspaceRoot, targetFile, "cache/sub/nested/item.bin"));
        Assert.Equal(StorageDriftKind.ReparsePoint, ex.Kind);
    }

    [Fact]
    public void Intermediate_ancestor_hidden_directory_is_rejected_with_BlockedAttribute()
    {
        CreateFile("cache/sub/item.bin", "hidden-ancestor-payload");
        StorageCleanupManifest approved = StorageCleanupManifestBuilder.Approve(
            StorageCleanupManifestBuilder.Build(
                _workspaceRoot,
                [("cache/sub/item.bin", "cache", "synthetic")]));

        string subDir = Path.Combine(_workspaceRoot, "cache", "sub");
        File.SetAttributes(subDir, FileAttributes.Directory | FileAttributes.Hidden);
        try
        {
            StorageManifestValidationResult validation = StorageCleanupManifestBuilder.ValidateForExecution(approved);
            Assert.False(validation.IsValid);
            Assert.Contains(validation.Findings, f =>
                f.RelativePath == @"cache\sub\item.bin" && f.Kind == StorageDriftKind.BlockedAttribute);
        }
        finally
        {
            File.SetAttributes(subDir, FileAttributes.Directory);
        }
    }

    [Fact]
    public void CrossVolume_rollback_refuses_to_delete_partial_quarantine_file_behind_junction()
    {
        string origFile = CreateFile("cache/sub/safe.bin", "intact-original");
        StorageFileIdentity origId = StorageCleanupManifestBuilder.CaptureIdentity(_workspaceRoot, origFile, "cache/sub/safe.bin");

        string bucket = Path.Combine(_quarantineRoot, "xvol-junc");
        string realTarget = Path.Combine(_sandbox, "outside-quarantine");
        Directory.CreateDirectory(Path.Combine(realTarget, "sub"));
        string outsideFile = Path.Combine(realTarget, "sub", "safe.bin");
        File.WriteAllText(outsideFile, "do-not-delete-me");

        Directory.CreateDirectory(bucket);
        string quarCache = Path.Combine(bucket, "cache");
        CreateJunction(quarCache, realTarget);

        string quarFile = Path.Combine(bucket, "cache", "sub", "safe.bin");
        var journal = new StorageQuarantineJournal
        {
            JournalId = "q-xvol-junc",
            ManifestId = "xvol-junc",
            ApprovalToken = "token",
            RootPath = _workspaceRoot,
            QuarantineRootPath = bucket,
            State = StorageQuarantineJournalState.Moving,
            CreatedUtc = DateTimeOffset.UtcNow,
            UpdatedUtc = DateTimeOffset.UtcNow,
            IsCrossVolume = true,
            Entries =
            [
                new StorageQuarantineEntryRecord
                {
                    RelativePath = @"cache\sub\safe.bin",
                    OriginalFullPath = origFile,
                    QuarantineFullPath = quarFile,
                    Identity = origId,
                    Moved = false,
                    RolledBack = false,
                },
            ],
        };
        StorageQuarantineService.SaveJournal(journal, _journalPath);

        StorageRollbackResult result = StorageQuarantineService.Rollback(_journalPath);
        Assert.False(result.Succeeded);
        Assert.Equal(StorageQuarantineJournalState.Failed, result.FinalState);
        Assert.True(File.Exists(outsideFile));
        Assert.Equal("do-not-delete-me", File.ReadAllText(outsideFile));
        Assert.Equal("intact-original", File.ReadAllText(origFile));
    }

    private string CreateFile(string relativePath, string content)
    {
        string full = Path.Combine(_workspaceRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }

    private static string CreateDeepDirectory(string baseDir, int minDirectoryLength)
    {
        string current = baseDir;
        Directory.CreateDirectory(current);
        int index = 0;
        while (current.Length < minDirectoryLength)
        {
            current = Path.Combine(current, $"nested-segment-{index:D2}-abcdefghijklmnop");
            Directory.CreateDirectory(current);
            index++;
        }
        return current;
    }

    private static string CreateSyntheticVenv(string venvPath)
    {
        Directory.CreateDirectory(Path.Combine(venvPath, "Scripts"));
        File.WriteAllText(Path.Combine(venvPath, "pyvenv.cfg"), "home = C:\\Python312");
        File.WriteAllBytes(Path.Combine(venvPath, "Scripts", "python.exe"), [0x4D, 0x5A, 0x90, 0x00]);
        return venvPath;
    }

    private void CreateJunction(string linkPath, string targetPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start cmd.exe.");
        proc.WaitForExit(10000);
        if (proc.ExitCode != 0)
        {
            string stderr = proc.StandardError.ReadToEnd();
            throw new InvalidOperationException($"mklink /J failed ({proc.ExitCode}): {stderr}");
        }

        _junctions.Add(linkPath);
    }

    private static Dictionary<string, FileSnapshot> SnapshotWorkspaceFiles(string root)
    {
        var result = new Dictionary<string, FileSnapshot>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            string current = stack.Pop();
            foreach (string file in Directory.EnumerateFiles(current))
            {
                string rel = Path.GetRelativePath(root, file);
                byte[] bytes = File.ReadAllBytes(file);
                result[rel] = new FileSnapshot(bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)));
            }

            foreach (string dir in Directory.EnumerateDirectories(current))
            {
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                    continue;
                stack.Push(dir);
            }
        }

        return result;
    }

    private static void AssertSnapshotsEqual(
        Dictionary<string, FileSnapshot> expected,
        Dictionary<string, FileSnapshot> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        foreach ((string rel, FileSnapshot snap) in expected)
        {
            Assert.True(actual.TryGetValue(rel, out FileSnapshot? other), $"Missing file after operation: {rel}");
            Assert.Equal(snap, other);
        }
    }

    private static bool PathsEqual(string a, string b) =>
        string.Equals(
            Path.GetFullPath(a).TrimEnd('\\', '/'),
            Path.GetFullPath(b).TrimEnd('\\', '/'),
            StringComparison.OrdinalIgnoreCase);

    private sealed record FileSnapshot(long SizeBytes, string Sha256Hex);
}

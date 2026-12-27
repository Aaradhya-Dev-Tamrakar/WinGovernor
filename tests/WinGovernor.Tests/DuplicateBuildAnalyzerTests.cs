using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using WinGovernor.Models;
using WinGovernor.Services.Storage;

namespace WinGovernor.Tests;

public sealed class DuplicateBuildAnalyzerTests : IDisposable
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    private readonly string _root;

    public DuplicateBuildAnalyzerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"dup-build-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void Name_and_size_match_is_hint_only_by_default()
    {
        string project = Path.Combine(_root, "app");
        string dist = Path.Combine(project, "dist");
        Directory.CreateDirectory(dist);
        File.WriteAllText(Path.Combine(project, "package.json"), "{}");
        File.WriteAllBytes(Path.Combine(dist, "bundle.bin"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(_root, "bundle.bin"), [1, 2, 3]);

        DuplicateBuildFinding[] findings =
            new DuplicateBuildAnalyzer().Analyze(_root).ToArray();

        DuplicateBuildFinding finding = Assert.Single(findings,
            f => f.FileName.Equals("bundle.bin", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(DuplicateMatchKind.HintOnly, finding.MatchKind);
        Assert.True(finding.HintOnly);
        Assert.Null(finding.Sha256);
    }

    [Fact]
    public void Content_hash_verification_requires_explicit_opt_in()
    {
        string left = Path.Combine(_root, "left");
        string right = Path.Combine(_root, "right");
        Directory.CreateDirectory(left);
        Directory.CreateDirectory(right);
        File.WriteAllBytes(Path.Combine(left, "artifact.bin"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(right, "artifact.bin"), [1, 2, 4]);

        var analyzer = new DuplicateBuildAnalyzer();
        DuplicateBuildFinding[] hints = analyzer.Analyze(_root).ToArray();
        Assert.Contains(hints, f => f.FileName == "artifact.bin");

        DuplicateBuildFinding[] verified = analyzer.Analyze(_root,
            new DuplicateScanOptions { VerifyContentHash = true }).ToArray();
        Assert.DoesNotContain(verified, f => f.FileName == "artifact.bin");
    }

    [Fact]
    public void Same_named_content_is_reported_after_hash_verification()
    {
        string left = Path.Combine(_root, "left");
        string right = Path.Combine(_root, "right");
        Directory.CreateDirectory(left);
        Directory.CreateDirectory(right);
        File.WriteAllBytes(Path.Combine(left, "artifact.bin"), [5, 6, 7]);
        File.WriteAllBytes(Path.Combine(right, "artifact.bin"), [5, 6, 7]);

        DuplicateBuildFinding[] findings = new DuplicateBuildAnalyzer().Analyze(_root,
            new DuplicateScanOptions { VerifyContentHash = true }).ToArray();

        DuplicateBuildFinding finding = Assert.Single(findings,
            f => f.FileName == "artifact.bin");
        Assert.Equal(DuplicateMatchKind.ContentHash, finding.MatchKind);
        Assert.Equal(64, finding.Sha256?.Length);
    }

    [Fact]
    public void Dependency_directories_are_excluded()
    {
        string[] dependencyDirs =
        {
            "node_modules", "site-packages", "packages", ".venv", "venv",
            ".nuget", "vendor", "bower_components",
        };
        foreach (string dependency in dependencyDirs)
        {
            string dir = Path.Combine(_root, dependency);
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, "artifact.bin"), [1]);
        }
        string outside = Path.Combine(_root, "other");
        Directory.CreateDirectory(outside);
        File.WriteAllBytes(Path.Combine(outside, "artifact.bin"), [1]);

        DuplicateBuildFinding[] findings =
            new DuplicateBuildAnalyzer().Analyze(_root).ToArray();

        Assert.Empty(findings);
    }

    [Fact]
    public void Hard_links_are_deduplicated_and_not_reported_as_duplicates()
    {
        string left = Path.Combine(_root, "left");
        string right = Path.Combine(_root, "right");
        Directory.CreateDirectory(left);
        Directory.CreateDirectory(right);
        string original = Path.Combine(left, "shared.bin");
        string hardLink = Path.Combine(right, "shared.bin");
        File.WriteAllBytes(original, [9, 8, 7, 6]);
        Assert.True(CreateHardLinkW(hardLink, original, IntPtr.Zero));

        DuplicateBuildFinding[] hints = new DuplicateBuildAnalyzer().Analyze(_root).ToArray();
        DuplicateBuildFinding[] verified = new DuplicateBuildAnalyzer().Analyze(_root,
            new DuplicateScanOptions { VerifyContentHash = true }).ToArray();

        Assert.Empty(hints);
        Assert.Empty(verified);
    }

    [Fact]
    public void Content_hash_verification_groups_matching_subset_within_name_size_bucket()
    {
        string dirA = Path.Combine(_root, "a");
        string dirB = Path.Combine(_root, "b");
        string dirC = Path.Combine(_root, "c");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        Directory.CreateDirectory(dirC);
        File.WriteAllBytes(Path.Combine(dirA, "app.bin"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(dirB, "app.bin"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(dirC, "app.bin"), [9, 9, 9]);

        DuplicateBuildFinding[] verified = new DuplicateBuildAnalyzer().Analyze(_root,
            new DuplicateScanOptions { VerifyContentHash = true }).ToArray();

        DuplicateBuildFinding finding = Assert.Single(verified, f => f.FileName == "app.bin");
        Assert.Equal(DuplicateMatchKind.ContentHash, finding.MatchKind);
        Assert.Equal(2, finding.Paths.Count);
        Assert.DoesNotContain(finding.Paths, p => p.StartsWith(dirC, StringComparison.OrdinalIgnoreCase));
    }
}

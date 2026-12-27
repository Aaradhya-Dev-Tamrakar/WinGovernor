using System;
using System.Collections.Generic;
using System.IO;
using WinGovernor.Models;
using WinGovernor.Services.Storage;

namespace WinGovernor.Tests;

public sealed class PythonEnvironmentAnalyzerTests : IDisposable
{
    private readonly string _root;

    public PythonEnvironmentAnalyzerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"py-env-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void Suggests_cleanup_only_when_layout_is_valid_and_no_association_or_active_use()
    {
        string env = Path.Combine(_root, "isolated");
        Directory.CreateDirectory(Path.Combine(env, "Scripts"));
        File.WriteAllText(Path.Combine(env, "pyvenv.cfg"), "home = C:\\Python");
        File.WriteAllText(Path.Combine(env, "Scripts", "python.exe"), "");

        var analyzer = new PythonEnvironmentAnalyzer();
        PythonEnvironmentFinding finding = analyzer.AnalyzeEnvironment(env,
            new PythonEnvAnalysisContext());

        Assert.True(finding.IsCleanupSuggestion);
        Assert.Equal(PythonEnvironmentDisposition.SuggestForCleanup, finding.Disposition);
        Assert.Contains("layout:python-interpreter", finding.Evidence);
    }

    [Fact]
    public void In_use_environment_is_never_a_cleanup_suggestion()
    {
        string env = Path.Combine(_root, ".venv");
        Directory.CreateDirectory(Path.Combine(env, "bin"));
        File.WriteAllText(Path.Combine(env, "pyvenv.cfg"), "home = C:\\Python");
        File.WriteAllText(Path.Combine(env, "bin", "python"), "");

        var context = new PythonEnvAnalysisContext
        {
            ProcessExecutablePaths = new[] { Path.Combine(env, "bin", "python") },
        };
        PythonEnvironmentFinding finding =
            new PythonEnvironmentAnalyzer().AnalyzeEnvironment(env, context);

        Assert.False(finding.IsCleanupSuggestion);
        Assert.Equal(PythonEnvironmentDisposition.InUse, finding.Disposition);
    }

    [Fact]
    public void Single_project_association_is_never_a_cleanup_suggestion()
    {
        string project = Path.Combine(_root, "app");
        string env = Path.Combine(project, ".venv");
        Directory.CreateDirectory(Path.Combine(env, "Scripts"));
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(env, "pyvenv.cfg"), "home = C:\\Python");
        File.WriteAllText(Path.Combine(env, "Scripts", "python.exe"), "");
        File.WriteAllText(Path.Combine(project, "pyproject.toml"), "[project]");

        PythonEnvironmentFinding finding =
            new PythonEnvironmentAnalyzer().AnalyzeEnvironment(env);

        Assert.False(finding.IsCleanupSuggestion);
        Assert.Equal(PythonEnvironmentDisposition.SingleProjectAssociated, finding.Disposition);
    }

    [Fact]
    public void Ambiguous_layout_is_never_a_cleanup_suggestion()
    {
        string env = Path.Combine(_root, "broken");
        Directory.CreateDirectory(env);

        PythonEnvironmentFinding finding =
            new PythonEnvironmentAnalyzer().AnalyzeEnvironment(env);

        Assert.False(finding.IsCleanupSuggestion);
        Assert.Equal(PythonEnvironmentDisposition.Ambiguous, finding.Disposition);
    }

    [Fact]
    public void Scan_finds_environment_without_using_mtime_as_evidence()
    {
        string env = Path.Combine(_root, "old-env");
        Directory.CreateDirectory(Path.Combine(env, "bin"));
        File.WriteAllText(Path.Combine(env, "pyvenv.cfg"), "home = C:\\Python");
        File.WriteAllText(Path.Combine(env, "bin", "python"), "");
        Directory.SetLastWriteTimeUtc(env, DateTime.UtcNow.AddYears(-10));

        IReadOnlyList<PythonEnvironmentFinding> findings =
            new PythonEnvironmentAnalyzer().Analyze(_root);

        Assert.Contains(findings, f => f.EnvironmentPath == env);
        Assert.DoesNotContain(findings, f =>
            f.Evidence.Any(e => e.Contains("mtime", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void Shared_environment_is_never_a_cleanup_suggestion()
    {
        string envsDir = Path.Combine(_root, "envs");
        string sharedEnv = Path.Combine(envsDir, "team-py");
        Directory.CreateDirectory(Path.Combine(sharedEnv, "Scripts"));
        File.WriteAllText(Path.Combine(sharedEnv, "pyvenv.cfg"), "home = C:\\Python");
        File.WriteAllText(Path.Combine(sharedEnv, "Scripts", "python.exe"), "");

        PythonEnvironmentFinding finding =
            new PythonEnvironmentAnalyzer().AnalyzeEnvironment(sharedEnv, new PythonEnvAnalysisContext());

        Assert.False(finding.IsCleanupSuggestion);
        Assert.Equal(PythonEnvironmentDisposition.Shared, finding.Disposition);
    }

    [Fact]
    public void Old_single_project_environment_is_not_flagged_by_age_alone()
    {
        string project = Path.Combine(_root, "legacy-app");
        string env = Path.Combine(project, ".venv");
        Directory.CreateDirectory(Path.Combine(env, "Scripts"));
        File.WriteAllText(Path.Combine(env, "pyvenv.cfg"), "home = C:\\Python");
        File.WriteAllText(Path.Combine(env, "Scripts", "python.exe"), "");
        File.WriteAllText(Path.Combine(project, "requirements.txt"), "requests==2.32.0");
        Directory.SetLastWriteTimeUtc(env, DateTime.UtcNow.AddYears(-10));

        PythonEnvironmentFinding finding =
            new PythonEnvironmentAnalyzer().AnalyzeEnvironment(env, new PythonEnvAnalysisContext());

        Assert.False(finding.IsCleanupSuggestion);
        Assert.Equal(PythonEnvironmentDisposition.SingleProjectAssociated, finding.Disposition);
    }

    [Fact]
    public void Virtual_env_variable_marks_environment_in_use()
    {
        string env = Path.Combine(_root, "active-venv");
        Directory.CreateDirectory(Path.Combine(env, "Scripts"));
        File.WriteAllText(Path.Combine(env, "pyvenv.cfg"), "home = C:\\Python");
        File.WriteAllText(Path.Combine(env, "Scripts", "python.exe"), "");

        var context = new PythonEnvAnalysisContext
        {
            EnvironmentVariables = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["VIRTUAL_ENV"] = env,
            },
        };

        PythonEnvironmentFinding finding =
            new PythonEnvironmentAnalyzer().AnalyzeEnvironment(env, context);

        Assert.False(finding.IsCleanupSuggestion);
        Assert.Equal(PythonEnvironmentDisposition.InUse, finding.Disposition);
        Assert.Contains("environment:VIRTUAL_ENV", finding.ActiveUseEvidence);
    }
}

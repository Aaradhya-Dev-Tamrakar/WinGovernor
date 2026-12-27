using System;
using System.Collections.Generic;

namespace WinGovernor.Models
{
    public enum PythonEnvironmentDisposition
    {
        SuggestForCleanup,
        Shared,
        Ambiguous,
        InUse,
        SingleProjectAssociated,
    }

    public sealed record PythonEnvironmentFinding(
        string EnvironmentPath,
        PythonEnvironmentDisposition Disposition,
        IReadOnlyList<string> AssociatedProjects,
        IReadOnlyList<string> ActiveUseEvidence,
        IReadOnlyList<string> Evidence)
    {
        public bool IsCleanupSuggestion => Disposition == PythonEnvironmentDisposition.SuggestForCleanup;
    }

    public sealed class PythonEnvAnalysisContext
    {
        public IReadOnlyList<string>? ProcessExecutablePaths { get; init; }
        public IReadOnlyDictionary<string, string?>? EnvironmentVariables { get; init; }
        public IReadOnlyList<string>? PathEntries { get; init; }
        public IReadOnlyList<string>? LockFiles { get; init; }

        public Func<IReadOnlyList<string>>? GetProcessExecutablePaths { get; init; }
        public Func<string, string?>? GetEnvironmentVariable { get; init; }
        public Func<IReadOnlyList<string>>? GetPathEntries { get; init; }
        public Func<IReadOnlyList<string>>? GetLockFiles { get; init; }

        public IReadOnlyList<string> ResolveProcessExecutablePaths()
        {
            if (ProcessExecutablePaths != null) return ProcessExecutablePaths;
            return GetProcessExecutablePaths?.Invoke() ?? Array.Empty<string>();
        }

        public string? ResolveEnvironmentVariable(string name)
        {
            if (EnvironmentVariables != null
                && EnvironmentVariables.TryGetValue(name, out string? value))
                return value;
            return GetEnvironmentVariable?.Invoke(name);
        }

        public IReadOnlyList<string> ResolvePathEntries()
        {
            if (PathEntries != null) return PathEntries;
            return GetPathEntries?.Invoke() ?? Array.Empty<string>();
        }

        public IReadOnlyList<string> ResolveLockFiles()
        {
            if (LockFiles != null) return LockFiles;
            return GetLockFiles?.Invoke() ?? Array.Empty<string>();
        }
    }

    public enum DuplicateMatchKind
    {
        HintOnly,
        ContentHash,
    }

    public sealed record DuplicateScanOptions
    {
        public bool VerifyContentHash { get; init; }
    }

    public sealed record DuplicateBuildFinding(
        string FileName,
        long SizeBytes,
        IReadOnlyList<string> Paths,
        DuplicateMatchKind MatchKind,
        string? Sha256,
        StorageClassificationResult? Classification)
    {
        public bool HintOnly => MatchKind == DuplicateMatchKind.HintOnly;
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using WinGovernor.Models;
using WinGovernor.Native;

namespace WinGovernor.Services.Storage
{
    public sealed class PythonEnvironmentAnalyzer
    {
        private static readonly HashSet<string> InterpreterNames =
            new(StringComparer.OrdinalIgnoreCase)
            {
                "python", "python.exe", "python3", "python3.exe",
                "pythonw.exe", "py.exe",
            };

        private static readonly HashSet<string> ProjectMarkers =
            new(StringComparer.OrdinalIgnoreCase)
            {
                ".project", ".sln", "pyproject.toml", "setup.py", "setup.cfg",
                "requirements.txt", "Pipfile", "poetry.lock", "uv.lock",
                "environment.yml", "environment.yaml", "package.json",
            };

        public IReadOnlyList<PythonEnvironmentFinding> Analyze(
            string scanRoot,
            PythonEnvAnalysisContext? context = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(scanRoot))
                throw new ArgumentException("A scan root is required.", nameof(scanRoot));

            string root = StorageNativeMethods.ExpandLongPath(Path.GetFullPath(scanRoot));
            context ??= new PythonEnvAnalysisContext();
            var findings = new List<PythonEnvironmentFinding>();
            foreach (string envPath in FindEnvironmentDirectories(root, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                findings.Add(AnalyzeEnvironment(envPath, context, cancellationToken));
            }
            return findings;
        }

        public PythonEnvironmentFinding AnalyzeEnvironment(
            string environmentPath,
            PythonEnvAnalysisContext? context = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(environmentPath))
                throw new ArgumentException("An environment path is required.", nameof(environmentPath));

            context ??= new PythonEnvAnalysisContext();
            string env = StorageNativeMethods.ExpandLongPath(Path.GetFullPath(environmentPath));
            var evidence = new List<string>();

            bool cfg = SafeFileExists(Path.Combine(env, "pyvenv.cfg"));
            if (cfg) evidence.Add("owner:pyvenv.cfg");

            bool scripts = SafeDirectoryExists(Path.Combine(env, "Scripts"));
            bool bin = SafeDirectoryExists(Path.Combine(env, "bin"));
            if (scripts) evidence.Add("layout:scripts-dir");
            if (bin) evidence.Add("layout:bin-dir");

            bool interpreter = HasInterpreterLayout(env, scripts, bin);
            if (interpreter) evidence.Add("layout:python-interpreter");

            var activeEvidence = new List<string>();
            foreach (string processPath in context.ResolveProcessExecutablePaths())
            {
                if (IsEqualOrSubpath(processPath, env))
                    activeEvidence.Add($"process:{processPath}");
            }

            foreach (string variableName in new[] { "VIRTUAL_ENV", "CONDA_PREFIX" })
            {
                string? value = context.ResolveEnvironmentVariable(variableName);
                if (!string.IsNullOrWhiteSpace(value) && IsEqualOrSubpath(value, env))
                    activeEvidence.Add($"environment:{variableName}");
            }

            foreach (string pathEntry in context.ResolvePathEntries())
            {
                if (IsEqualOrSubpath(pathEntry, env)
                    || IsEqualOrSubpath(pathEntry, Path.Combine(env, "Scripts"))
                    || IsEqualOrSubpath(pathEntry, Path.Combine(env, "bin")))
                    activeEvidence.Add("environment:PATH");
            }

            string? lockEvidence = FindLockFiles(env, context.ResolveLockFiles());
            if (lockEvidence != null) activeEvidence.Add(lockEvidence);
            foreach (string lockFile in DiscoverLockFiles(env))
                activeEvidence.Add($"lockfile:{lockFile}");

            var projects = FindAssociatedProjects(env, cancellationToken);

            PythonEnvironmentDisposition disposition;
            if (!cfg || (!scripts && !bin) || !interpreter)
            {
                disposition = PythonEnvironmentDisposition.Ambiguous;
            }
            else if (activeEvidence.Count > 0)
            {
                disposition = PythonEnvironmentDisposition.InUse;
            }
            else if (projects.Count > 1)
            {
                disposition = PythonEnvironmentDisposition.Shared;
                evidence.Add("association:multiple-projects");
            }
            else if (projects.Count == 1)
            {
                disposition = PythonEnvironmentDisposition.SingleProjectAssociated;
                evidence.Add("association:single-project");
            }
            else if (LooksSharedEnvironment(env))
            {
                disposition = PythonEnvironmentDisposition.Shared;
                evidence.Add("layout:shared-location");
            }
            else
            {
                disposition = PythonEnvironmentDisposition.SuggestForCleanup;
                evidence.Add("safety:no-project-association");
                evidence.Add("safety:no-active-use");
            }

            return new PythonEnvironmentFinding(env, disposition,
                projects.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                activeEvidence.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                evidence);
        }

        private static IEnumerable<string> FindEnvironmentDirectories(
            string root,
            CancellationToken cancellationToken)
        {
            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (SafeFileExists(Path.Combine(root, "pyvenv.cfg")))
                found.Add(root);

            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string current = pending.Pop();
                if (!SafeDirectoryExists(current)) continue;

                foreach (string directory in SafeEnumerateDirectories(current))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!StorageNativeMethods.TryGetFileAttributes(directory, out uint attrs)
                        || StorageScanPolicy.IsBlockedAttributes(attrs, isDriveRoot: false))
                        continue;

                    string dirName = Path.GetFileName(directory);
                    if (!dirName.Equals(".env", StringComparison.OrdinalIgnoreCase)
                        && SafeFileExists(Path.Combine(directory, "pyvenv.cfg")))
                    {
                        found.Add(directory);
                        continue;
                    }

                    if (StorageScanPolicy.IsExcludedName(dirName))
                        continue;

                    pending.Push(directory);
                }
            }
            return found;
        }

        private static bool HasInterpreterLayout(string env, bool scripts, bool bin)
        {
            foreach (string name in new[] { "Scripts", "bin" })
            {
                string dir = Path.Combine(env, name);
                if (!SafeDirectoryExists(dir)) continue;
                foreach (string interpreter in InterpreterNames)
                {
                    if (SafeFileExists(Path.Combine(dir, interpreter)))
                        return true;
                }
            }
            return false;
        }

        private static List<string> FindAssociatedProjects(
            string env,
            CancellationToken cancellationToken)
        {
            var projects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? envParent = Path.GetDirectoryName(env);
            if (!string.IsNullOrEmpty(envParent))
            {
                foreach (string file in SafeEnumerateFiles(envParent))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (IsProjectMarker(file))
                        projects.Add(Path.GetDirectoryName(file) ?? envParent);
                }

                foreach (string workspace in SafeEnumerateFiles(envParent)
                    .Where(static f => f.EndsWith(".code-workspace", StringComparison.OrdinalIgnoreCase)))
                    AddWorkspaceReferences(workspace, env, projects);
            }

            foreach (string file in SafeEnumerateFiles(env)
                .Where(static f => Path.GetFileName(f).Equals(".project",
                    StringComparison.OrdinalIgnoreCase)))
                projects.Add(ReadProjectReference(file, env));

            string? ancestor = envParent;
            for (int level = 0; level < 3 && !string.IsNullOrEmpty(ancestor); level++)
            {
                foreach (string workspace in SafeEnumerateFiles(ancestor)
                    .Where(static f => f.EndsWith(".code-workspace", StringComparison.OrdinalIgnoreCase)))
                    AddWorkspaceReferences(workspace, env, projects);
                ancestor = Path.GetDirectoryName(ancestor);
            }
            return projects.ToList();
        }

        private static bool IsProjectMarker(string path)
        {
            string name = Path.GetFileName(path);
            return name.Equals(".project", StringComparison.OrdinalIgnoreCase)
                || name.Equals(".sln", StringComparison.OrdinalIgnoreCase)
                || name.Equals("requirements.txt", StringComparison.OrdinalIgnoreCase)
                || ProjectMarkers.Contains(name);
        }

        private static void AddWorkspaceReferences(
            string workspacePath,
            string env,
            ISet<string> projects)
        {
            string? text = SafeReadAllText(workspacePath);
            if (string.IsNullOrEmpty(text)) return;

            string normalizedEnv = env.TrimEnd('\\', '/');
            string forwardEnv = normalizedEnv.Replace('\\', '/');
            string escapedEnv = normalizedEnv.Replace("\\", "\\\\");
            string? envParent = Path.GetDirectoryName(normalizedEnv);
            string envName = Path.GetFileName(normalizedEnv);
            string? parentRelative = !string.IsNullOrEmpty(envParent) && !string.IsNullOrEmpty(envName)
                ? $"{Path.GetFileName(envParent)}/{envName}"
                : null;
            string? parentRelativeBackslash = parentRelative?.Replace('/', '\\');

            if (text.IndexOf(normalizedEnv, StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf(forwardEnv, StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf(escapedEnv, StringComparison.OrdinalIgnoreCase) >= 0
                || (parentRelative != null && text.IndexOf(parentRelative, StringComparison.OrdinalIgnoreCase) >= 0)
                || (parentRelativeBackslash != null && text.IndexOf(parentRelativeBackslash, StringComparison.OrdinalIgnoreCase) >= 0))
            {
                projects.Add(Path.GetDirectoryName(workspacePath) ?? workspacePath);
            }
        }

        private static string ReadProjectReference(string projectFile, string env)
        {
            string? text = SafeReadAllText(projectFile);
            if (!string.IsNullOrWhiteSpace(text))
            {
                foreach (string line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string value = line.Trim();
                    if (value.Length > 3 && (value.Contains('\\') || value.Contains('/')))
                    {
                        try { return Path.GetFullPath(value.StartsWith(".")
                            ? Path.Combine(Path.GetDirectoryName(projectFile)!, value)
                            : value); }
                        catch { }
                    }
                }
            }
            return Path.GetDirectoryName(env) ?? env;
        }

        private static bool LooksSharedEnvironment(string env)
        {
            string? parent = Path.GetDirectoryName(env);
            if (string.IsNullOrEmpty(parent)) return false;
            string parentName = Path.GetFileName(parent);
            return parentName.Equals("envs", StringComparison.OrdinalIgnoreCase)
                || parentName.Equals("conda", StringComparison.OrdinalIgnoreCase)
                || parentName.Equals("virtualenvs", StringComparison.OrdinalIgnoreCase)
                || parentName.Equals(".conda", StringComparison.OrdinalIgnoreCase)
                || parentName.Equals(".pyenv", StringComparison.OrdinalIgnoreCase);
        }

        private static string? FindLockFiles(string env, IReadOnlyList<string> lockFiles)
        {
            foreach (string lockFile in lockFiles)
            {
                if (IsEqualOrSubpath(lockFile, env)
                    || string.Equals(Path.GetDirectoryName(lockFile), Path.GetDirectoryName(env),
                        StringComparison.OrdinalIgnoreCase))
                    return $"lockfile:{lockFile}";
            }
            return null;
        }

        private static IEnumerable<string> DiscoverLockFiles(string env)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "poetry.lock", "uv.lock", "Pipfile.lock", "pdm.lock",
                "requirements.lock", "environment.lock.yml", "environment.lock.yaml",
            };
            var directories = new List<string> { env };
            string? parent = Path.GetDirectoryName(env);
            if (!string.IsNullOrEmpty(parent)) directories.Add(parent);

            foreach (string directory in directories)
            {
                foreach (string file in SafeEnumerateFiles(directory)
                    .Where(f => names.Contains(Path.GetFileName(f))))
                    yield return file;
            }
        }

        private static bool IsEqualOrSubpath(string path, string basePath)
        {
            try
            {
                string full = Path.GetFullPath(path).TrimEnd('\\', '/');
                string baseFull = Path.GetFullPath(basePath).TrimEnd('\\', '/');
                return string.Equals(full, baseFull, StringComparison.OrdinalIgnoreCase)
                    || full.StartsWith(baseFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    || full.StartsWith(baseFull + '/', StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static bool SafeFileExists(string path)
        {
            try { return File.Exists(path); } catch { return false; }
        }

        private static bool SafeDirectoryExists(string path)
        {
            try { return Directory.Exists(path); } catch { return false; }
        }

        private static string[] SafeEnumerateDirectories(string path)
        {
            try { return Directory.EnumerateDirectories(path).ToArray(); }
            catch { return Array.Empty<string>(); }
        }

        private static string[] SafeEnumerateFiles(string path)
        {
            try { return Directory.EnumerateFiles(path).ToArray(); }
            catch { return Array.Empty<string>(); }
        }

        private static string? SafeReadAllText(string path)
        {
            try { return File.ReadAllText(path); } catch { return null; }
        }
    }
}

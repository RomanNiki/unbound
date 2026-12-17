using System;
using System.Collections.Generic;
using System.IO;

namespace Unbound.Runtime
{
    /// <summary>Only generated-output locations may receive a session log or its rotated copy.</summary>
    internal static class ConsoleLogPath
    {
        internal static string Validate(string path, string project, string cacheHome) =>
            new Policy(project, cacheHome).Validate(path);

        // One read-only snapshot per Open, shared by the main and rotation destinations.
        // Only the authored hierarchy and its reachable aliases are enumerated. In particular,
        // allowing a cache root does not cause that cache to be scanned.
        internal sealed class Policy
        {
            readonly HashSet<string> directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            readonly HashSet<string> files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            readonly string projectRoot, cacheRoot, validationRoot;

            internal Policy(string project, string cacheHome)
            {
                try
                {
                    if (!string.IsNullOrEmpty(project))
                    {
                        string physicalProject = Resolve(project);
                        projectRoot = Resolve(UnityEngine.ProjectInfo.UnboundDirectory(project));
                        var visited = new HashSet<string>(StringComparer.Ordinal);
                        foreach (string part in new[] { "Assets", "Packages", "ProjectSettings" })
                        {
                            directories.Add(NormalizeSeparators(System.IO.Path.GetFullPath(System.IO.Path.Combine(project, part))));
                            string root = NormalizeSeparators(System.IO.Path.Combine(physicalProject, part));
                            directories.Add(root);
                            // Missing authored roots are normal for a new project. A dangling root
                            // alias, unlike an absent root, must be rejected by Snapshot.
                            if (new FileInfo(root).LinkTarget == null && !Attributes(root).HasValue) continue;
                            Snapshot(root, visited);
                        }
                    }
                    cacheRoot = Resolve(System.IO.Path.Combine(cacheHome, "unbound"));
                    validationRoot = Resolve(System.IO.Path.Combine(cacheHome, "unbound", "validation"));
                }
                catch (Exception e)
                {
                    throw new IOException("cannot establish authored log-path membership: " + e.Message, e);
                }
            }

            internal string Validate(string path)
            {
                string resolved = Resolve(path, Veto);
                if (!Inside(resolved, projectRoot) && !Inside(resolved, cacheRoot) && !Inside(resolved, validationRoot))
                    throw new IOException("log path must be inside this project's Library/Unbound or the global XDG cache/unbound directory");
                return resolved;
            }

            void Veto(string path)
            {
                path = NormalizeSeparators(path);
                // Check lexical membership before resolving any alias, including each target
                // and traversed ancestor. Directory membership covers its entire subtree.
                if (files.Contains(path)) throw new IOException("log path cannot write the project's authored files");
                for (string parent = path; parent != null; parent = System.IO.Path.GetDirectoryName(parent))
                    if (directories.Contains(parent))
                        throw new IOException("log path cannot write the project's authored files");
            }

            void Snapshot(string root, HashSet<string> visited)
            {
                var active = new HashSet<string>(StringComparer.Ordinal);
                var stack = new Stack<(string path, IEnumerator<string> entries)>();
                void Visit(string path, bool canonicalParent = false)
                {
                    string target = new FileInfo(path).LinkTarget;
                    string resolved = canonicalParent && target == null ? NormalizeSeparators(path) : Resolve(path);
                    var attributes = Attributes(resolved);
                    if (!attributes.HasValue) throw new IOException("unresolvable authored entry: " + path);
                    bool directory = (attributes.Value & FileAttributes.Directory) != 0;
                    var membership = directory ? directories : files;
                    membership.Add(NormalizeSeparators(path));
                    if (target != null)
                        membership.Add(QualifyRelativePath(target, System.IO.Path.GetDirectoryName(path) ?? Environment.CurrentDirectory));
                    membership.Add(NormalizeSeparators(resolved));
                    if (!directory) return;
                    if (active.Contains(resolved)) throw new IOException("authored directory alias cycle: " + path);
                    if (!visited.Add(resolved)) return;
                    active.Add(resolved);
                    stack.Push((resolved, Directory.EnumerateFileSystemEntries(resolved).GetEnumerator()));
                }
                try
                {
                    Visit(root);
                    while (stack.Count != 0)
                    {
                        var top = stack.Peek();
                        if (top.entries.MoveNext()) Visit(top.entries.Current, true);
                        else
                        {
                            top.entries.Dispose();
                            stack.Pop();
                            active.Remove(top.path);
                        }
                    }
                }
                finally
                {
                    foreach (var entry in stack) entry.entries.Dispose();
                }
            }
        }

        internal static Func<string, FileAttributes> s_GetAttributes = File.GetAttributes;

        static FileAttributes? Attributes(string path)
        {
            try { return s_GetAttributes(path); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            catch (OverflowException)
            {
                // Under sandboxed iOS Simulator / NativeAOT runtimes, File.GetAttributes computes
                // FileAttributes.ReadOnly via POSIX getgroups() (Interop.Sys.IsMemberOfGroup),
                // which can throw OverflowException. Fall back to stat-only existence checks.
                if (Directory.Exists(path)) return FileAttributes.Directory;
                if (File.Exists(path)) return FileAttributes.Normal;
                return null;
            }
        }

        static readonly char[] s_DirectorySeparators =
            System.IO.Path.DirectorySeparatorChar == System.IO.Path.AltDirectorySeparatorChar
                ? new[] { System.IO.Path.DirectorySeparatorChar }
                : new[] { System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar };

        static StringComparison PathComparison =>
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        internal static string NormalizeSeparators(string path, char separator, char altSeparator) =>
            path != null && altSeparator != separator ? path.Replace(altSeparator, separator) : path;

        static string NormalizeSeparators(string path) =>
            NormalizeSeparators(path, System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);

        internal static bool Inside(string path, string root, char separator, char altSeparator, StringComparison comparison)
        {
            if (string.IsNullOrEmpty(root)) return false;
            string normPath = NormalizeSeparators(path, separator, altSeparator);
            string normRoot = NormalizeSeparators(root, separator, altSeparator);
            return normPath.StartsWith(normRoot.TrimEnd(separator) + separator, comparison);
        }

        static bool Inside(string path, string root) =>
            Inside(path, root, System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar, PathComparison);

        internal static string[] SplitPathSegments(string remainder, char separator, char altSeparator)
        {
            if (separator == System.IO.Path.DirectorySeparatorChar && altSeparator == System.IO.Path.AltDirectorySeparatorChar)
                return remainder.Split(s_DirectorySeparators, StringSplitOptions.RemoveEmptyEntries);
            return altSeparator == separator
                ? remainder.Split(separator, StringSplitOptions.RemoveEmptyEntries)
                : remainder.Split(new[] { separator, altSeparator }, StringSplitOptions.RemoveEmptyEntries);
        }

        /// <summary>Qualifies a relative, root-relative (<c>\foo</c>), or Windows drive-relative
        /// (<c>C:foo</c>) path against <paramref name="baseDir"/> without calling
        /// <see cref="Path.GetFullPath"/> on its segments (preserving <c>link/..</c>).</summary>
        internal static string QualifyRelativePath(
            string path,
            string baseDir,
            bool isWindows,
            Func<string, string> resolveDriveCurrentDir)
        {
            char sep = isWindows ? '\\' : '/';
            char alt = '/';
            string norm = NormalizeSeparators(path, sep, alt);
            string normBase = NormalizeSeparators(baseDir, sep, alt);
            if (isWindows)
            {
                // Fully qualified: `C:\...` or UNC `\\server\share`.
                if ((norm.Length >= 3 && char.IsAsciiLetter(norm[0]) && norm[1] == ':' && norm[2] == '\\')
                    || norm.StartsWith(@"\\", StringComparison.Ordinal))
                    return norm;
                // Root-relative: `\foo` -> `<current-drive>:\foo`.
                if (norm.Length >= 1 && norm[0] == '\\')
                {
                    string driveRoot = normBase.Length >= 2 && char.IsAsciiLetter(normBase[0]) && normBase[1] == ':'
                        ? normBase.Substring(0, 2)
                        : "";
                    return driveRoot + norm;
                }
                // Drive-relative: `C:foo` -> `<drive-cwd>\foo`.
                if (norm.Length >= 2 && char.IsAsciiLetter(norm[0]) && norm[1] == ':')
                {
                    string driveBase = NormalizeSeparators(resolveDriveCurrentDir(norm.Substring(0, 2)), sep, alt).TrimEnd('\\');
                    string rest = norm.Substring(2);
                    return rest.Length == 0 ? driveBase + "\\" : driveBase + "\\" + rest;
                }
                return normBase.TrimEnd('\\') + "\\" + norm;
            }
            if (norm.Length >= 1 && norm[0] == '/') return norm;
            return normBase.TrimEnd('/') + "/" + norm;
        }

        static string QualifyRelativePath(string path, string baseDir) =>
            QualifyRelativePath(path, baseDir, OperatingSystem.IsWindows(), static drive => System.IO.Path.GetFullPath(drive));

        // Preserve membership before resolution discards a spelling. LinkTarget sees dangling
        // links, and targets are walked again so aliases in their ancestors are checked too.
        internal static string Resolve(string path, Action<string> check = null)
        {
            int followed = 0;
            return ResolveSegments(path, check, ref followed);
        }

        static string ResolveSegments(string path, Action<string> check, ref int followed)
        {
            // GetFullPath would fold link/.. before the link's physical target is known.
            path = QualifyRelativePath(path, Environment.CurrentDirectory);
            check?.Invoke(path);
            string rawRoot = System.IO.Path.GetPathRoot(path);
            string current = NormalizeSeparators(rawRoot);
            foreach (string part in SplitPathSegments(path.Substring(rawRoot.Length), System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar))
            {
                if (part == ".") continue;
                if (part == "..")
                    current = System.IO.Path.GetDirectoryName(current) ?? current;
                else
                {
                    current = System.IO.Path.Combine(current, part);
                    check?.Invoke(current);
                    Attributes(current); // Access errors must not silently discard a branch.
                    string target = new FileInfo(current).LinkTarget;
                    if (target != null)
                    {
                        // This counter is shared by every branch of this one resolution.
                        if (++followed > 40) throw new IOException("too many log path symlinks");
                        string next = QualifyRelativePath(target, System.IO.Path.GetDirectoryName(current) ?? Environment.CurrentDirectory);
                        current = ResolveSegments(next, check, ref followed);
                    }
                }
                check?.Invoke(current);
            }
            return current;
        }
    }
}

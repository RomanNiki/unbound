using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Unbound.ApiTools;

/// <summary>
/// A located Unity installation's reference assemblies for stub generation.
/// </summary>
public sealed class UnityReferenceLocation
{
    public string DataDir { get; }
    public string ManagedEngineDir { get; }
    public IReadOnlyList<string> PlatformModules { get; }
    public bool IsApiReference { get; }

    public UnityReferenceLocation(string dataDir, string managedEngineDir, IReadOnlyList<string> platformModules, bool isApiReference)
    {
        DataDir = dataDir;
        ManagedEngineDir = managedEngineDir;
        PlatformModules = platformModules;
        IsApiReference = isApiReference;
    }
}

/// <summary>
/// Locates Unity reference assemblies using the same discovery rules as Unbound's Rust project
/// loader (<c>crates/unbound-project/src/install.rs</c> and <c>editor_archive.rs</c>):
/// <c>UNBOUND_UNITY</c>, Unity Hub installations (including Hub's <c>secondaryInstallPath.json</c>
/// on Linux and macOS), and unpacked archives under <c>&lt;cache&gt;/editors/v*/</c>.
/// </summary>
public static class UnityInstallationLocator
{
    public static readonly string[] ApiReferencePlatforms =
    {
        "AndroidPlayer",
        "LinuxStandaloneSupport",
        "iOSSupport",
    };

    /// <summary>Default release family for build-time API tooling when none is specified.</summary>
    public const string DefaultFamily = "6000.0";

    static readonly Dictionary<string, string> MeasuredReleases = new(StringComparer.Ordinal)
    {
        [DefaultFamily] = "6000.0.71f1",
    };

    static readonly Regex CacheVersionDirPattern = new(@"^v(\d+)$", RegexOptions.Compiled);
    static readonly Regex UnityVersionPattern = new(@"^(\d+)\.(\d+)\.(\d+)([abfp])(\d+)$", RegexOptions.Compiled);

    /// <summary>The measured release version for a family (e.g. <c>6000.0</c> -> <c>6000.0.71f1</c>),
    /// or null for an unmeasured family.</summary>
    public static string? MeasuredReleaseFor(string family) =>
        MeasuredReleases.TryGetValue(family, out var release) ? release : null;

    /// <summary>Locates Unity reference assemblies for <paramref name="family"/>. Fails loudly with
    /// an actionable diagnostic when no valid installation is found.</summary>
    public static UnityReferenceLocation Locate(
        string family,
        string? explicitUnityPath = null,
        bool requireApiReference = false,
        Func<string, string?>? getEnv = null,
        string? homeDir = null,
        bool? isMacOs = null,
        bool? isWindows = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        var macOs = isMacOs ?? OperatingSystem.IsMacOS();
        var windows = isWindows ?? OperatingSystem.IsWindows();
        var home = !string.IsNullOrEmpty(homeDir)
            ? homeDir
            : (getEnv("HOME") is { Length: > 0 } h
                ? h
                : getEnv("USERPROFILE") is { Length: > 0 } u
                    ? u
                    : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

        var explicitPath = !string.IsNullOrWhiteSpace(explicitUnityPath)
            ? explicitUnityPath
            : getEnv("UNBOUND_UNITY");
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            var resolved = ResolveDataDir(explicitPath);
            if (resolved == null)
            {
                throw new InvalidOperationException(
                    $"UNBOUND_UNITY ('{explicitPath}') is not a Unity installation " +
                    "(expected a directory containing Managed/UnityEngine and Resources, or an Editor/Unity.app root).");
            }
            var isApiRef = HasApiReferencePlatforms(resolved);
            if (requireApiReference && !isApiRef)
            {
                throw new InvalidOperationException(
                    $"Unity installation at '{resolved}' is not a Linux API reference with " +
                    $"PlaybackEngines {{{string.Join(", ", ApiReferencePlatforms)}}}, which is required when UNBOUND_REQUIRE_API_REFERENCE=1.");
            }
            return BuildLocation(resolved, apiReferenceOnly: isApiRef);
        }

        var measuredRelease = MeasuredReleaseFor(family);
        var hubDirs = HubDirs(home, macOs, windows, getEnv);
        var cacheRoot = CacheRoot(home, getEnv, windows);
        var editorsCache = Path.Combine(cacheRoot, "editors");
        var cacheVersionDirs = CachedEditorVersionDirs(editorsCache);
        var searched = new List<string>();

        // Tier 1: exact measured release with canonical Linux API reference platforms.
        if (measuredRelease != null)
        {
            foreach (var candidate in ExactCandidates(measuredRelease, hubDirs, cacheVersionDirs, searched))
            {
                if (HasApiReferencePlatforms(candidate))
                    return BuildLocation(candidate, apiReferenceOnly: true);
            }

            // Tier 2: exact measured release (any valid install, e.g. macOS Unity.app or Linux without optional modules).
            if (!requireApiReference)
            {
                foreach (var candidate in ExactCandidates(measuredRelease, hubDirs, cacheVersionDirs, searched: null))
                    return BuildLocation(candidate, apiReferenceOnly: false);
            }
        }

        // Tier 3: any installation in the same release family (e.g. 6000.0.*), preferring API reference platforms and newest version.
        if (!requireApiReference && !string.IsNullOrWhiteSpace(family))
        {
            var familyPrefix = family + ".";
            var matches = new List<(string DataDir, bool IsApiRef, (int Major, int Minor, int Patch, int Stage, int Rev) SortKey, string VersionName)>();
            foreach (var hub in hubDirs)
            {
                if (!Directory.Exists(hub))
                    continue;
                if (measuredRelease == null)
                    searched.Add(Path.Combine(hub, family + ".*"));
                foreach (var entry in Directory.GetDirectories(hub))
                {
                    var name = Path.GetFileName(entry);
                    if (!name.StartsWith(familyPrefix, StringComparison.Ordinal))
                        continue;
                    var data = ResolveDataDir(entry);
                    if (data != null)
                        matches.Add((data, HasApiReferencePlatforms(data), ParseVersionSortKey(name), name));
                }
            }
            foreach (var versionDir in cacheVersionDirs)
            {
                if (measuredRelease == null)
                    searched.Add(Path.Combine(versionDir, family + ".*"));
                foreach (var entry in Directory.GetDirectories(versionDir))
                {
                    var name = Path.GetFileName(entry);
                    if (!name.StartsWith(familyPrefix, StringComparison.Ordinal))
                        continue;
                    if (!File.Exists(Path.Combine(entry, ".complete")))
                        continue;
                    var data = ResolveDataDir(entry);
                    if (data != null)
                        matches.Add((data, HasApiReferencePlatforms(data), ParseVersionSortKey(name), name));
                }
            }
            if (matches.Count > 0)
            {
                var best = matches
                    .OrderByDescending(m => m.IsApiRef)
                    .ThenByDescending(m => m.SortKey)
                    .ThenBy(m => m.VersionName, StringComparer.Ordinal)
                    .First();
                return BuildLocation(best.DataDir, apiReferenceOnly: best.IsApiRef);
            }
        }

        var releaseLabel = measuredRelease ?? $"{family}.*";
        var searchedText = searched.Count > 0 ? string.Join("\n  - ", searched.Distinct(StringComparer.Ordinal)) : "(none)";
        var requirement = requireApiReference
            ? $" (Linux API reference with PlaybackEngines {{{string.Join(", ", ApiReferencePlatforms)}}} required)"
            : "";
        throw new InvalidOperationException(
            $"Cannot generate Unity {family} compatibility stubs: no Unity {releaseLabel} reference assemblies found{requirement}.\n" +
            $"Searched:\n  - {searchedText}\n" +
            "Provide Unity's reference assemblies in one of these ways:\n" +
            $"  1. Install Unity {releaseLabel} with Unity Hub (Linux: ~/Unity/Hub/Editor/{releaseLabel}; macOS: /Applications/Unity/Hub/Editor/{releaseLabel}),\n" +
            "  2. Set UNBOUND_UNITY to a Unity installation directory, or\n" +
            $"  3. Fetch the Linux Editor API reference into the Unbound cache:\n" +
            $"     UNBOUND_ACCEPT_UNITY_DOWNLOAD=1 cargo run --release --locked -p unbound-project --bin fetch-unity-reference -- {family}");
    }

    static IEnumerable<string> ExactCandidates(
        string release,
        IReadOnlyList<string> hubDirs,
        IReadOnlyList<string> cacheVersionDirs,
        List<string>? searched)
    {
        foreach (var hub in hubDirs)
        {
            var root = Path.Combine(hub, release);
            searched?.Add(root);
            var data = ResolveDataDir(root);
            if (data != null)
                yield return data;
        }
        foreach (var versionDir in cacheVersionDirs)
        {
            var root = Path.Combine(versionDir, release);
            searched?.Add(root);
            if (!File.Exists(Path.Combine(root, ".complete")))
                continue;
            var data = ResolveDataDir(root);
            if (data != null)
                yield return data;
        }
    }

    static UnityReferenceLocation BuildLocation(string dataDir, bool apiReferenceOnly)
    {
        var managedEngineDir = Path.Combine(dataDir, "Managed", "UnityEngine");
        var platformModules = PlatformModules(dataDir, apiReferenceOnly);
        return new UnityReferenceLocation(dataDir, managedEngineDir, platformModules, apiReferenceOnly);
    }

    /// <summary>Resolves the data directory (<c>Editor/Data</c> or <c>Unity.app/Contents</c>) from an
    /// installation root, data dir, or Unity executable path.</summary>
    public static string? ResolveDataDir(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        var full = Path.GetFullPath(path.Trim());
        var trimmed = TrimTrailingSeparators(full);
        var fileName = Path.GetFileName(trimmed);
        if ((fileName == "Unity" || string.Equals(fileName, "Unity.exe", StringComparison.OrdinalIgnoreCase))
            && File.Exists(trimmed))
            trimmed = Path.GetDirectoryName(trimmed) ?? trimmed;

        string[] suffixes =
        {
            "",
            "Data",
            Path.Combine("Editor", "Data"),
            "Contents",
            Path.Combine("Unity.app", "Contents"),
        };
        foreach (var suffix in suffixes)
        {
            var candidate = suffix.Length == 0 ? trimmed : Path.Combine(trimmed, suffix);
            if (Directory.Exists(Path.Combine(candidate, "Managed", "UnityEngine"))
                && Directory.Exists(Path.Combine(candidate, "Resources")))
            {
                return Path.GetFullPath(candidate);
            }
        }
        return null;
    }

    /// <summary>Whether <paramref name="dataDir"/> is a Linux Editor <c>Editor/Data</c> directory
    /// containing all canonical API reference platform folders.</summary>
    public static bool HasApiReferencePlatforms(string dataDir)
    {
        var trimmed = TrimTrailingSeparators(Path.GetFullPath(dataDir));
        if (!string.Equals(Path.GetFileName(trimmed), "Data", StringComparison.Ordinal))
            return false;
        var parent = Path.GetDirectoryName(trimmed);
        if (parent == null || !string.Equals(Path.GetFileName(parent), "Editor", StringComparison.Ordinal))
            return false;
        var engines = Path.Combine(trimmed, "PlaybackEngines");
        return ApiReferencePlatforms.All(p => Directory.Exists(Path.Combine(engines, p)));
    }

    /// <summary>Platform modules matching <c>UnityInstall::platform_modules</c> (and optionally
    /// restricted to <see cref="ApiReferencePlatforms"/> like <c>UnityInstall::api_reference</c>).</summary>
    public static List<string> PlatformModules(string dataDir, bool apiReferenceOnly)
    {
        var trimmed = TrimTrailingSeparators(Path.GetFullPath(dataDir));
        var result = new List<string>();
        var graphs = Path.Combine(trimmed, "Managed", "UnityEditor.Graphs.dll");
        if (File.Exists(graphs))
            result.Add(graphs);

        var playbackDirs = new List<string> { Path.Combine(trimmed, "PlaybackEngines") };
        if (!apiReferenceOnly && string.Equals(Path.GetFileName(trimmed), "Contents", StringComparison.Ordinal))
            playbackDirs.Add(Path.GetFullPath(Path.Combine(trimmed, "..", "..", "PlaybackEngines")));

        var platforms = new List<string>();
        foreach (var dir in playbackDirs)
        {
            if (!Directory.Exists(dir))
                continue;
            foreach (var entry in Directory.GetDirectories(dir))
            {
                if (apiReferenceOnly)
                {
                    var name = Path.GetFileName(entry);
                    if (!ApiReferencePlatforms.Contains(name, StringComparer.Ordinal))
                        continue;
                }
                platforms.Add(Path.GetFullPath(entry));
            }
        }
        platforms.Sort(StringComparer.Ordinal);
        foreach (var platform in platforms)
        {
            result.AddRange(GlobDlls(platform, "UnityEditor."));
            result.AddRange(GlobDlls(platform, "Unity.Android."));
        }
        return result;
    }

    static IEnumerable<string> GlobDlls(string dir, string prefix)
    {
        if (!Directory.Exists(dir))
            return Enumerable.Empty<string>();
        return Directory.GetFiles(dir, "*.dll", SearchOption.TopDirectoryOnly)
            .Where(f => Path.GetFileName(f).StartsWith(prefix, StringComparison.Ordinal))
            .OrderBy(f => f, StringComparer.Ordinal);
    }

    public static List<string> HubDirs(string home, bool isMacOs, bool isWindows = false, Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        var dirs = new List<string>();
        if (isWindows)
        {
            var programFiles = getEnv("ProgramFiles") is { Length: > 0 } pf
                ? pf
                : getEnv("ProgramW6432") is { Length: > 0 } pf64
                    ? pf64
                    : @"C:\Program Files";
            dirs.Add(Path.Combine(programFiles, "Unity", "Hub", "Editor"));
            var programFilesX86 = getEnv("ProgramFiles(x86)") is { Length: > 0 } pf86
                ? pf86
                : @"C:\Program Files (x86)";
            dirs.Add(Path.Combine(programFilesX86, "Unity", "Hub", "Editor"));
        }
        dirs.Add(Path.Combine(home, "Unity", "Hub", "Editor"));
        if (isMacOs)
            dirs.Add("/Applications/Unity/Hub/Editor");

        var config = isMacOs
            ? Path.Combine(home, "Library", "Application Support", "UnityHub")
            : isWindows
                ? Path.Combine(
                    getEnv("APPDATA") is { Length: > 0 } appData ? appData : Path.Combine(home, "AppData", "Roaming"),
                    "UnityHub")
                : Path.Combine(home, ".config", "UnityHub");
        var secondaryFile = Path.Combine(config, "secondaryInstallPath.json");
        if (File.Exists(secondaryFile))
        {
            try
            {
                var path = JsonSerializer.Deserialize<string>(File.ReadAllText(secondaryFile));
                if (!string.IsNullOrWhiteSpace(path))
                    dirs.Insert(0, path);
            }
            catch (Exception)
            {
                // Ignore malformed Hub config just like install.rs.
            }
        }
        return dirs.Distinct(StringComparer.Ordinal).ToList();
    }

    public static string CacheRoot(string home, Func<string, string?> getEnv, bool? isWindows = null)
    {
        var explicitCache = getEnv("UNBOUND_CACHE");
        if (!string.IsNullOrWhiteSpace(explicitCache))
            return explicitCache;
        var cacheDir = getEnv("UNBOUND_CACHE_DIR");
        if (!string.IsNullOrWhiteSpace(cacheDir))
            return cacheDir;
        var xdg = getEnv("XDG_CACHE_HOME");
        if (!string.IsNullOrWhiteSpace(xdg))
            return Path.Combine(xdg, "unbound");
        if ((isWindows ?? OperatingSystem.IsWindows())
            && getEnv("LOCALAPPDATA") is { Length: > 0 } localAppData)
        {
            return Path.Combine(localAppData, "unbound");
        }
        return Path.Combine(home, ".cache", "unbound");
    }

    static List<string> CachedEditorVersionDirs(string editorsCache)
    {
        if (!Directory.Exists(editorsCache))
            return new List<string>();
        var list = new List<(int Version, string Path)>();
        foreach (var dir in Directory.GetDirectories(editorsCache))
        {
            var m = CacheVersionDirPattern.Match(Path.GetFileName(dir));
            if (m.Success && int.TryParse(m.Groups[1].Value, out var version))
                list.Add((version, dir));
        }
        return list.OrderByDescending(x => x.Version).Select(x => x.Path).ToList();
    }

    static (int Major, int Minor, int Patch, int Stage, int Rev) ParseVersionSortKey(string name)
    {
        var m = UnityVersionPattern.Match(name);
        if (!m.Success)
            return (0, 0, 0, 0, 0);
        int stage = m.Groups[4].Value switch
        {
            "a" => 1,
            "b" => 2,
            "f" => 3,
            "p" => 4,
            _ => 0,
        };
        return (
            int.Parse(m.Groups[1].Value),
            int.Parse(m.Groups[2].Value),
            int.Parse(m.Groups[3].Value),
            stage,
            int.Parse(m.Groups[5].Value));
    }

    static string TrimTrailingSeparators(string path)
    {
        var root = Path.GetPathRoot(path);
        while (path.Length > (root?.Length ?? 0)
            && (path[^1] == Path.DirectorySeparatorChar || path[^1] == Path.AltDirectorySeparatorChar))
        {
            path = path[..^1];
        }
        return path;
    }
}

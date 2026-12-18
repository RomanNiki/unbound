using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using UnityEngine;

namespace Unbound.Runtime
{
    /// <summary>One compiled script assembly or precompiled plugin of the game.</summary>
    internal sealed class GameAssembly
    {
        internal string Name;
        internal string Dll;
        internal string Pdb;
        /// <summary>The asset GUID of the plugin DLL; scripts of a plugin are `{fileID: hash, guid: this}`.</summary>
        internal string PluginGuid;
        /// <summary>Script files: (the class the file stands for, its asset guid, the namespace it
        /// declares that class in, the file name without extension). A file stands for the class
        /// named like it, else for the first type it declares.</summary>
        internal List<(string ClassName, string Guid, string Namespace, string FileName)> Scripts = new List<(string, string, string, string)>();
        /// <summary>One of the assembly's source files (or the plugin DLL): where it lives.</summary>
        internal string SourcePath;
        // As CompilationPipeline reports them (script assemblies only).
        internal bool Editor;
        /// <summary>`Assets/...` and `Packages/<name>/...` paths.</summary>
        internal string[] Sources = Array.Empty<string>();
        internal string[] Defines = Array.Empty<string>();
        /// <summary>Script assemblies referenced, by name.</summary>
        internal string[] References = Array.Empty<string>();
        /// <summary>Precompiled DLLs referenced.</summary>
        internal string[] CompiledReferences = Array.Empty<string>();
        /// <summary>A script assembly Unbound compiled from the project's sources (not a
        /// precompiled plugin, with or without a .meta).</summary>
        internal bool IsCompiledScripts => PluginGuid == null && Sources.Length > 0;
        /// <summary>The asmdef's Unity path, "" for a predefined assembly.</summary>
        internal string Asmdef = "";
        internal string RootNamespace = "";
        internal bool AllowUnsafe;
        /// <summary>The response file it compiled with, as a project path ("Assets/csc.rsp"), or null.</summary>
        internal string ResponseFile;
        /// <summary>The defines of the response file, for an assembly definition's assembly (null without one).</summary>
        internal string[] ResponseFileDefines;
        /// <summary>Pre-baked assembly identity and plugin script table populated by mobile builds
        /// so cold boot skips PE re-reads and eager <c>Assembly.GetTypes()</c> reflection scans.</summary>
        internal bool HasPrebakedIdentity;
        internal string IdentityName;
        internal string IdentityVersion;
        internal bool PrebakedIsReferenceAssembly;
        internal bool HasPrebakedPluginScripts;
        internal List<(long FileId, string TypeFullName, bool IsScriptClass, bool IsPluginAsset, bool IsNested)> PrebakedPluginScripts;
    }

    /// <summary>
    /// The game's code: script assemblies and plugins, loaded into a load context of their own that
    /// binds Unity's module names to the facades and those to Unbound's engine. A reload creates a new
    /// context (the old one is kept alive while its objects are).
    /// </summary>
    internal static class GameDomain
    {
        /// <summary>The release's .NET Framework directory (Mono's lib/mono/4.5).</summary>
        internal static string FrameworkDir;

        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Assembly, string> s_ShownFiles = new();
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Assembly, string> s_LoadedFiles = new();
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Assembly, WeakReference<AssemblyLoadContext>> s_DynamicAssemblyOwners = new();

        /// <summary>The file a game assembly names as its own (Assembly.Location), as in the Editor
        /// (tests/projects/compilesetup location.*): a precompiled plugin's file in the project
        /// (through the project view), a script assembly's `Library/ScriptAssemblies/<name>.dll`
        /// under the project, a link to the image Unbound loaded; null for other assemblies and
        /// where the loaded file is already the one shown.</summary>
        internal static string ShownFile(Assembly assembly) => s_ShownFiles.TryGetValue(assembly, out var file) ? file : null;

        internal static void Show(Assembly assembly, string file) => s_ShownFiles.AddOrUpdate(assembly, file);

        /// <summary>The backing file on disk an assembly was loaded from: recorded by
        /// <see cref="LoadFromFile"/> (which loads from a stream so CoreCLR holds no OS file
        /// descriptors open per loaded DLL) and falling back to <see cref="Assembly.Location"/>
        /// for assemblies loaded by path.</summary>
        internal static string LoadedFile(Assembly assembly)
        {
            if (assembly == null) return null;
            if (s_LoadedFiles.TryGetValue(assembly, out var file)) return file;
            if (assembly.IsDynamic) return null;
            var location = assembly.Location;
            return string.IsNullOrEmpty(location) ? null : location;
        }

        /// <summary>The file path of <paramref name="module"/> for diagnostics and shims: the
        /// shown or loaded backing file when the module was stream-loaded without an OS path.</summary>
        internal static string ModulePath(Module module)
        {
            if (module == null) return null;
            var assembly = module.Assembly;
            if (assembly != null && module == assembly.ManifestModule)
            {
                var path = ShownFile(assembly) ?? LoadedFile(assembly);
                if (!string.IsNullOrEmpty(path)) return path;
            }
            return module.FullyQualifiedName;
        }

        /// <summary>Finds an already-loaded game assembly whose shown or backing path matches
        /// <paramref name="path"/> (including across <c>ProjectView</c> / symlink paths), so
        /// <see cref="Unbound.AssemblyFiles.LoadFile"/> and <see cref="Unbound.AssemblyFiles.LoadFrom"/>
        /// reuse the active domain's assembly instead of loading a duplicate into CoreCLR's isolated
        /// <c>IndividualAssemblyLoadContext</c> (which cannot resolve game-domain dependencies such as
        /// <c>UnityEngine.UI</c> and cannot be unloaded).</summary>
        internal static Assembly TryFindLoadedAssemblyByPath(string path)
        {
            if (string.IsNullOrEmpty(path) || s_Assemblies.Count == 0) return null;
            string full;
            try { full = Path.GetFullPath(path); }
            catch { return null; }
            if (!File.Exists(full)) return null;

            string resolvedFull = TryResolveFinalPath(full);
            var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            for (int i = 0; i < s_Assemblies.Count; i++)
            {
                var asm = s_Assemblies[i];
                if (asm == null) continue;
                if (PathsMatch(ShownFile(asm), full, resolvedFull, comparison)
                    || PathsMatch(LoadedFile(asm), full, resolvedFull, comparison))
                    return asm;
            }

            // Match `<root>/Library/ScriptAssemblies/<name>.dll` regardless of whether `<root>` is
            // ProjectInfo.ProjectPath or the ProjectView directory derived from Application.dataPath.
            var parent = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(parent)
                && string.Equals(Path.GetFileName(parent), "ScriptAssemblies", StringComparison.OrdinalIgnoreCase)
                && string.Equals(Path.GetFileName(Path.GetDirectoryName(parent)), "Library", StringComparison.OrdinalIgnoreCase))
            {
                var fileStem = Path.GetFileNameWithoutExtension(full);
                if (!string.IsNullOrEmpty(fileStem))
                {
                    for (int i = 0; i < s_Assemblies.Count; i++)
                    {
                        var asm = s_Assemblies[i];
                        if (asm == null) continue;
                        var shown = ShownFile(asm);
                        if (!string.IsNullOrEmpty(shown)
                            && string.Equals(Path.GetFileNameWithoutExtension(shown), fileStem, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(Path.GetFileName(Path.GetDirectoryName(shown)), "ScriptAssemblies", StringComparison.OrdinalIgnoreCase))
                            return asm;
                        if (string.Equals(asm.GetName().Name, fileStem, StringComparison.OrdinalIgnoreCase))
                            return asm;
                    }
                }
            }

            // Match precompiled plugins accessed via ProjectView/Assets/... vs ProjectPath/Assets/...
            // where the directory itself is symlinked (File.ResolveLinkTarget only resolves the leaf).
            var assetsPath = ProjectInfo.AssetsPath;
            var projectPath = ProjectInfo.ProjectPath;
            if (!string.IsNullOrEmpty(assetsPath) && !string.IsNullOrEmpty(projectPath))
            {
                var projectAssets = Path.GetFullPath(Path.Combine(projectPath, "Assets"));
                var viewAssets = Path.GetFullPath(assetsPath);
                if (!string.Equals(projectAssets, viewAssets, comparison))
                {
                    string remapped = TryRemapRoot(full, viewAssets, projectAssets, comparison)
                        ?? TryRemapRoot(full, projectAssets, viewAssets, comparison);
                    if (remapped != null)
                    {
                        string remappedResolved = TryResolveFinalPath(remapped);
                        for (int i = 0; i < s_Assemblies.Count; i++)
                        {
                            var asm = s_Assemblies[i];
                            if (asm == null) continue;
                            if (PathsMatch(ShownFile(asm), remapped, remappedResolved, comparison)
                                || PathsMatch(LoadedFile(asm), remapped, remappedResolved, comparison))
                                return asm;
                        }
                    }
                }
            }
            return null;
        }

        static string TryRemapRoot(string fullPath, string fromRoot, string toRoot, StringComparison comparison)
        {
            string prefix = fromRoot.EndsWith(Path.DirectorySeparatorChar)
                ? fromRoot
                : fromRoot + Path.DirectorySeparatorChar;
            if (!fullPath.StartsWith(prefix, comparison)) return null;
            return Path.Combine(toRoot, fullPath.Substring(prefix.Length));
        }

        static bool PathsMatch(string candidate, string full, string resolvedFull, StringComparison comparison)
        {
            if (string.IsNullOrEmpty(candidate)) return false;
            string candidateFull;
            try { candidateFull = Path.GetFullPath(candidate); }
            catch { return false; }
            if (string.Equals(candidateFull, full, comparison)) return true;
            var candidateResolved = TryResolveFinalPath(candidateFull);
            if (candidateResolved != null && resolvedFull != null
                && string.Equals(candidateResolved, resolvedFull, comparison))
                return true;
            if (candidateResolved != null && string.Equals(candidateResolved, full, comparison))
                return true;
            if (resolvedFull != null && string.Equals(candidateFull, resolvedFull, comparison))
                return true;
            return false;
        }

        static string TryResolveFinalPath(string fullPath)
        {
            try
            {
                var target = File.ResolveLinkTarget(fullPath, returnFinalTarget: true);
                return target?.FullName;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Loads an assembly (and its associated Portable PDB, if present) from disk
        /// through closed <see cref="FileStream"/>s so CoreCLR does not retain persistent OS file
        /// descriptors per assembly. On Linux CoreCLR's <c>LoadFromAssemblyPath</c> keeps two FDs
        /// open per DLL for the context's lifetime, which across hundreds of module facades and
        /// project assemblies pushes new native plugin sockets past <c>FD_SETSIZE</c> (1024) and
        /// overflows fixed <c>fd_set</c> buffers in plugins calling <c>select()</c>.</summary>
        internal static Assembly LoadFromFile(AssemblyLoadContext context, string path, string pdbPath = null) =>
            LoadFromFile(context, path, pdbPath, pdbPreResolved: false, out _);

        internal static Assembly LoadFromFile(AssemblyLoadContext context, string path, string pdbPath,
            bool pdbPreResolved, out string foundPdbPath)
        {
            var fullPath = Path.GetFullPath(path);
            using var pe = File.OpenRead(fullPath);
            return LoadFromStreamWithPdb(context, pe, fullPath, pdbPath, pdbPreResolved, out foundPdbPath);
        }

        static Assembly LoadFromStreamWithPdb(AssemblyLoadContext context, Stream pe, string fullPath,
            string pdbPath, bool pdbPreResolved, out string foundPdbPath)
        {
            var resolvedPdb = pdbPreResolved
                ? (!string.IsNullOrEmpty(pdbPath) && File.Exists(pdbPath) ? pdbPath : null)
                : FindPortablePdb(pe, fullPath, pdbPath);
            foundPdbPath = resolvedPdb;
            if (!pdbPreResolved) pe.Position = 0;
            Assembly loaded;
            if (resolvedPdb != null)
            {
                try
                {
                    using var pdbStream = File.OpenRead(resolvedPdb);
                    loaded = context.LoadFromStream(pe, pdbStream);
                }
                catch (BadImageFormatException)
                {
                    // Non-portable or mismatched PDB: load the assembly itself without debug info.
                    pe.Position = 0;
                    loaded = context.LoadFromStream(pe);
                }
            }
            else
            {
                loaded = context.LoadFromStream(pe);
            }
            s_LoadedFiles.AddOrUpdate(loaded, fullPath);
            return loaded;
        }

        static string FindPortablePdb(Stream peStream, string assemblyPath, string explicitPdb)
        {
            if (!string.IsNullOrEmpty(explicitPdb) && IsPortablePdb(explicitPdb))
                return explicitPdb;
            var sibling = Path.ChangeExtension(assemblyPath, ".pdb");
            if (!string.Equals(sibling, explicitPdb, StringComparison.Ordinal) && IsPortablePdb(sibling))
                return sibling;
            var dir = Path.GetDirectoryName(assemblyPath);
            if (!string.IsNullOrEmpty(dir))
            {
                var pdbName = PeImage.PdbName(peStream);
                if (!string.IsNullOrEmpty(pdbName))
                {
                    var fromCodeView = Path.Combine(dir, pdbName);
                    if (!string.Equals(fromCodeView, sibling, StringComparison.Ordinal)
                        && !string.Equals(fromCodeView, explicitPdb, StringComparison.Ordinal)
                        && IsPortablePdb(fromCodeView))
                        return fromCodeView;
                }
            }
            return null;
        }

        /// <summary>Portable PDBs begin with the 4-byte BSJB metadata signature; Windows PDBs do not.</summary>
        static bool IsPortablePdb(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            try
            {
                using var stream = File.OpenRead(path);
                Span<byte> header = stackalloc byte[4];
                return stream.Read(header) == 4
                    && header[0] == (byte)'B' && header[1] == (byte)'S'
                    && header[2] == (byte)'J' && header[3] == (byte)'B';
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return false;
            }
        }

        /// <summary>The file <paramref name="game"/> loaded from <paramref name="loadedFrom"/> names as
        /// its own: a precompiled plugin (with or without a .meta) its project file when Unbound
        /// loaded an adapted image (null when it loaded the file itself), a script assembly its
        /// <see cref="ShowScriptAssembly"/> link.</summary>
        internal static string ShownFileOf(GameAssembly game, string loadedFrom) =>
            !game.IsCompiledScripts ? (PathsEqual(loadedFrom, game.Dll) ? null : game.Dll) : ShowScriptAssembly(game.Name, loadedFrom);

        static bool PathsEqual(string a, string b) => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.Ordinal);

        /// <summary>Links a script assembly's `Library/ScriptAssemblies/<name>.dll` of the project the
        /// game sees to the image loaded, and returns it. Only in the project view, whose
        /// `Library/` is a link into Unbound's own directory: never under a project's own root,
        /// whose `Library/` is Unity's (a doctor run loads the game's code there); null then, and
        /// the assembly names the file it was loaded from. Null (with a warning) when the link
        /// cannot be made.</summary>
        internal static string ShowScriptAssembly(string name, string loadedFrom) =>
            ShowScriptAssembly(name, loadedFrom, null);

        internal static string ShowScriptAssembly(string name, string loadedFrom, Action<string, string> createSymlink)
        {
            if (string.IsNullOrEmpty(ProjectInfo.ProjectPath)) return null;
            var library = Path.Combine(ProjectInfo.ProjectPath, "Library");
            var own = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ProjectInfo.UnboundDirectory(ProjectInfo.ProjectPath))) + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            string linked;
            try { linked = new DirectoryInfo(library).LinkTarget; }
            catch (IOException) { linked = null; }
            bool inOwnDirectory = linked != null
                ? Path.GetFullPath(linked, ProjectInfo.ProjectPath).StartsWith(own, comparison)
                : Directory.Exists(library) && Path.GetFullPath(library).StartsWith(own, comparison);
            if (!inOwnDirectory) return null;
            var shown = Path.Combine(library, "ScriptAssemblies", name + ".dll");
            createSymlink ??= static (dst, src) => File.CreateSymbolicLink(dst, src);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(shown));
                var existing = new FileInfo(shown);
                if (existing.LinkTarget != null && string.Equals(existing.LinkTarget, loadedFrom, comparison) && File.Exists(shown))
                    return shown;
                if (existing.Exists || existing.LinkTarget != null) existing.Delete();
                createSymlink(shown, loadedFrom);
                if (!File.Exists(shown))
                {
                    RemoveUnusableLink(shown);
                    // Some environments return success from symlink creation without creating a
                    // file; fall back to copying when on Windows, otherwise report failure.
                    if (OperatingSystem.IsWindows() && File.Exists(loadedFrom))
                    {
                        File.Copy(loadedFrom, shown, overwrite: true);
                        if (File.Exists(shown)) return shown;
                    }
                    Debug.LogWarning($"Unbound: {name}.dll names its file in Unbound's own directory: {shown} was not created after linking.");
                    return null;
                }
                return shown;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                if (OperatingSystem.IsWindows() && File.Exists(loadedFrom))
                {
                    try
                    {
                        RemoveUnusableLink(shown);
                        File.Copy(loadedFrom, shown, overwrite: true);
                        if (File.Exists(shown)) return shown;
                    }
                    catch (Exception copyError) when (copyError is IOException || copyError is UnauthorizedAccessException)
                    {
                    }
                }
                Debug.LogWarning($"Unbound: {name}.dll names its file in Unbound's own directory: {shown} cannot be linked ({e.Message}).");
                return null;
            }
        }

        static void RemoveUnusableLink(string path)
        {
            try
            {
                var info = new FileInfo(path);
                if (info.LinkTarget != null || info.Exists) info.Delete();
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        /// <summary>The project's native libraries the Editor would load here.</summary>
        internal static IReadOnlyList<string> NativePlugins = Array.Empty<string>();
        /// <summary>The native plugins whose importer loads them on startup.</summary>
        internal static IReadOnlyList<string> PreloadedNativePlugins = Array.Empty<string>();

        /// <summary>The name a plugin answers [DllImport] by: its file's, or for the executable of a
        /// macOS bundle (`Foo.bundle/Contents/MacOS/<CFBundleExecutable>`) the bundle's, whatever
        /// its executable is called (tests/projects/pluginbundle).</summary>
        internal static string NativePluginName(string path)
        {
            var macOS = Path.GetDirectoryName(path);
            var contents = Path.GetDirectoryName(macOS);
            var bundle = Path.GetDirectoryName(contents);
            if (Path.GetFileName(macOS) == "MacOS" && Path.GetFileName(contents) == "Contents"
                && bundle != null && bundle.EndsWith(".bundle", StringComparison.Ordinal))
                return Path.GetFileName(bundle);
            return Path.GetFileName(path);
        }

        /// <summary>Applied to every game assembly's image, with its portable PDB when it has one,
        /// before it loads (set by the host): the image and the PDB that goes with it.</summary>
        internal static Func<byte[], byte[], (byte[] Image, byte[] Symbols)> ImageFilter;
        /// <summary>Identifies what <see cref="ImageFilter"/> does: adapted images are cached under
        /// their input's hash plus this (set by the host with the filter).</summary>
        internal static string ImageFilterVersion = "";
        /// <summary>Whether <see cref="ImageFilter"/> is adapting a precompiled plugin (per thread): its
        /// outcome for a plugin also depends on the other game assemblies the plugin references, so a
        /// plugin's cached image is keyed by theirs too.</summary>
        [ThreadStatic] internal static bool AdaptingPlugin;

        /// <summary>Sets <see cref="AdaptingPlugin"/> for a scope, cleared when it ends.</summary>
        readonly struct PluginScope : IDisposable
        {
            internal PluginScope(bool plugin) => AdaptingPlugin = plugin;
            public void Dispose() => AdaptingPlugin = false;
        }
        /// <summary>Assemblies Unbound generates for adapted game assemblies to reference, by name, with
        /// what builds each image (set by the host with <see cref="ImageFilter"/>). An image is
        /// built once per <see cref="ImageFilterVersion"/> and cached as adapted images are.</summary>
        internal static readonly Dictionary<string, Func<byte[]>> GeneratedAssemblies = new Dictionary<string, Func<byte[]>>(StringComparer.Ordinal);
        static FacadeLoadContext s_FacadeContext;
        static GameLoadContext s_Context;
        static IReadOnlyList<GameAssembly> s_LastAssemblies;
        static string s_LastFacadeDir;
        static Dictionary<string, int> s_ExecutionOrders;
        static bool s_DefaultResolvingHooked;
        static readonly List<Assembly> s_Assemblies = new List<Assembly>();
        static readonly Dictionary<string, Type> s_ScriptsByGuid = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<(string Guid, long FileId), Type> s_PluginScripts = new Dictionary<(string, long), Type>();
        static readonly Dictionary<Type, string> s_GuidByScript = new Dictionary<Type, string>();
        /// <summary>The classes a plugin DLL has script sub-assets for, by the DLL's GUID.</summary>
        static readonly Dictionary<string, List<(long FileId, Type Class)>> s_PluginScriptAssets = new Dictionary<string, List<(long, Type)>>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<Type, (string Guid, long FileId)> s_PluginScriptLocations = new Dictionary<Type, (string, long)>();
        static readonly Dictionary<string, (Assembly Assembly, GameAssembly Info, string ClassName, string Namespace, string FileName)> s_PendingSourceScriptsByGuid = new Dictionary<string, (Assembly, GameAssembly, string, string, string)>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<Assembly, GameAssembly> s_PendingSourceAssemblies = new Dictionary<Assembly, GameAssembly>();
        static readonly Dictionary<string, (Assembly Assembly, GameAssembly Info)> s_PendingPluginByGuid = new Dictionary<string, (Assembly, GameAssembly)>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<Assembly, List<(string Guid, GameAssembly Info)>> s_PendingPluginByAssembly = new Dictionary<Assembly, List<(string, GameAssembly)>>();
        static readonly Dictionary<(string Guid, long FileId), (Assembly Assembly, string TypeFullName, bool IsNested)> s_PrebakedPluginTypes = new Dictionary<(string, long), (Assembly, string, bool)>();
        static int s_Generation;
        static string s_AllAssembliesContentHash = "";
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Assembly, string> s_AssemblyContentHashes = new();
        static Dictionary<string, ResolvedAssemblyCache> s_LastLoadResolved;
        static string s_LastLoadFilterVersion;
        static string s_LastLoadUnboundDir;
        static string s_LastLoadLayoutHash;

        internal sealed class ResolvedAssemblyCache
        {
            internal string FullPath;
            internal long Length;
            internal long LastWriteTicks;
            internal bool IsPlugin;
            internal string ExplicitPdbPath;
            internal string AdaptedPath;
            internal string ContentHash;
            internal AssemblyName Identity;
            internal bool IsReference;
            internal bool PdbResolved;
            internal string ResolvedPdbPath;
            internal List<(string FullPath, long Length, long LastWriteTicks)> DependencyStamps;
        }

        const int AdaptedManifestVersion = 2;
        const long AdaptedManifestRacyMarginTicks = TimeSpan.TicksPerSecond * 2;
        const string AdaptedManifestFileName = "manifest-v2.bin";

        internal sealed class AdaptedManifestEntry
        {
            internal long Length;
            internal long LastWriteTicks;
            internal string IdentityName;
            internal string IdentityVersion;
            internal bool IsReference;
            internal bool HasAdaptedInfo;
            internal bool IsPlugin;
            internal string ContentHash;
            internal string AdaptedPath;
            internal bool PdbResolved;
            internal string ResolvedPdbPath;
            internal long ResolvedPdbLength;
            internal long ResolvedPdbTicks;
            internal string ExplicitPdbPath;
            internal long ExplicitPdbLength;
            internal long ExplicitPdbTicks;
            internal List<(string FullPath, long Length, long LastWriteTicks)> DependencyStamps;
        }

        internal sealed class AdaptedManifest
        {
            internal long RecordedAtTicks;
            internal string FilterKey = "";
            internal string PeVersion = "";
            internal string FrameworkDir = "";
            internal string FacadeDir = "";
            internal string LayoutHash = "";
            internal readonly Dictionary<string, AdaptedManifestEntry> Entries = new Dictionary<string, AdaptedManifestEntry>(StringComparer.Ordinal);
            internal bool Dirty;

            internal bool IsStampSafe(long fileTicks) =>
                RecordedAtTicks > fileTicks && (RecordedAtTicks - fileTicks) >= AdaptedManifestRacyMarginTicks;

            internal static string EffectiveFilterKey()
            {
                if (ImageFilter == null) return "none";
                var method = ImageFilter.Method;
                return (ImageFilterVersion ?? "") + "|" + (method?.DeclaringType?.FullName ?? "") + "." + (method?.Name ?? "");
            }

            internal static AdaptedManifest Load(string adaptedDir, string filterKey, string peVersion, string frameworkDir, string facadeDir)
            {
                var empty = new AdaptedManifest
                {
                    FilterKey = filterKey,
                    PeVersion = peVersion,
                    FrameworkDir = frameworkDir ?? "",
                    FacadeDir = facadeDir ?? "",
                };
                if (string.IsNullOrEmpty(adaptedDir)) return empty;
                var path = Path.Combine(adaptedDir, AdaptedManifestFileName);
                if (!File.Exists(path)) return empty;
                try
                {
                    using var stream = File.OpenRead(path);
                    using var reader = new BinaryReader(stream, Encoding.UTF8);
                    if (reader.ReadByte() != (byte)'U' || reader.ReadByte() != (byte)'A'
                        || reader.ReadByte() != (byte)'M' || reader.ReadByte() != (byte)'1')
                        return empty;
                    if (reader.ReadInt32() != AdaptedManifestVersion) return empty;
                    var recordedAt = reader.ReadInt64();
                    var savedFilter = reader.ReadString();
                    var savedPe = reader.ReadString();
                    var savedFramework = reader.ReadString();
                    var savedFacade = reader.ReadString();
                    var savedLayout = reader.ReadString();
                    if (!string.Equals(savedFilter, filterKey, StringComparison.Ordinal)
                        || !string.Equals(savedPe, peVersion, StringComparison.Ordinal)
                        || !string.Equals(savedFramework, frameworkDir ?? "", StringComparison.Ordinal)
                        || !string.Equals(savedFacade, facadeDir ?? "", StringComparison.Ordinal))
                        return empty;
                    int count = reader.ReadInt32();
                    if (count < 0 || count > 100_000) return empty;
                    var manifest = new AdaptedManifest
                    {
                        RecordedAtTicks = recordedAt,
                        FilterKey = savedFilter,
                        PeVersion = savedPe,
                        FrameworkDir = savedFramework,
                        FacadeDir = savedFacade,
                        LayoutHash = savedLayout,
                    };
                    for (int i = 0; i < count; i++)
                    {
                        var key = reader.ReadString();
                        var entry = new AdaptedManifestEntry
                        {
                            Length = reader.ReadInt64(),
                            LastWriteTicks = reader.ReadInt64(),
                            IdentityName = reader.ReadString(),
                            IdentityVersion = reader.ReadString(),
                            IsReference = reader.ReadBoolean(),
                            HasAdaptedInfo = reader.ReadBoolean(),
                            IsPlugin = reader.ReadBoolean(),
                            ContentHash = reader.ReadString(),
                            AdaptedPath = reader.ReadString(),
                            PdbResolved = reader.ReadBoolean(),
                            ResolvedPdbPath = reader.ReadString(),
                            ResolvedPdbLength = reader.ReadInt64(),
                            ResolvedPdbTicks = reader.ReadInt64(),
                            ExplicitPdbPath = reader.ReadString(),
                            ExplicitPdbLength = reader.ReadInt64(),
                            ExplicitPdbTicks = reader.ReadInt64(),
                        };
                        int depCount = reader.ReadInt32();
                        if (depCount < 0 || depCount > 10_000) return empty;
                        if (depCount > 0)
                        {
                            entry.DependencyStamps = new List<(string, long, long)>(depCount);
                            for (int d = 0; d < depCount; d++)
                                entry.DependencyStamps.Add((reader.ReadString(), reader.ReadInt64(), reader.ReadInt64()));
                        }
                        manifest.Entries[key] = entry;
                    }
                    if (stream.Position != stream.Length) return empty;
                    return manifest;
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is EndOfStreamException || e is FormatException)
                {
                    return empty;
                }
            }

            internal void Save(string adaptedDir)
            {
                if (!Dirty || string.IsNullOrEmpty(adaptedDir)) return;
                try
                {
                    var recordedAt = DateTime.UtcNow.Ticks;
                    using var ms = new MemoryStream(Math.Max(256, Entries.Count * 160));
                    using (var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                    {
                        writer.Write((byte)'U');
                        writer.Write((byte)'A');
                        writer.Write((byte)'M');
                        writer.Write((byte)'1');
                        writer.Write(AdaptedManifestVersion);
                        writer.Write(recordedAt);
                        writer.Write(FilterKey ?? "");
                        writer.Write(PeVersion ?? "");
                        writer.Write(FrameworkDir ?? "");
                        writer.Write(FacadeDir ?? "");
                        writer.Write(LayoutHash ?? "");
                        writer.Write(Entries.Count);
                        foreach (var pair in Entries)
                        {
                            var e = pair.Value;
                            writer.Write(pair.Key);
                            writer.Write(e.Length);
                            writer.Write(e.LastWriteTicks);
                            writer.Write(e.IdentityName ?? "");
                            writer.Write(e.IdentityVersion ?? "");
                            writer.Write(e.IsReference);
                            writer.Write(e.HasAdaptedInfo);
                            writer.Write(e.IsPlugin);
                            writer.Write(e.ContentHash ?? "");
                            writer.Write(e.AdaptedPath ?? "");
                            writer.Write(e.PdbResolved);
                            writer.Write(e.ResolvedPdbPath ?? "");
                            writer.Write(e.ResolvedPdbLength);
                            writer.Write(e.ResolvedPdbTicks);
                            writer.Write(e.ExplicitPdbPath ?? "");
                            writer.Write(e.ExplicitPdbLength);
                            writer.Write(e.ExplicitPdbTicks);
                            var deps = e.DependencyStamps;
                            writer.Write(deps?.Count ?? 0);
                            if (deps != null)
                            {
                                foreach (var dep in deps)
                                {
                                    writer.Write(dep.FullPath ?? "");
                                    writer.Write(dep.Length);
                                    writer.Write(dep.LastWriteTicks);
                                }
                            }
                        }
                    }
                    GameLoadContext.WriteAtomically(Path.Combine(adaptedDir, AdaptedManifestFileName), ms.ToArray());
                    RecordedAtTicks = recordedAt;
                    Dirty = false;
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                }
            }
        }

        /// <summary>Combined SHA-256 content hash of all loaded game assemblies, the active image
        /// filter version, and the engine assembly identity. Changes whenever any C# script, package
        /// assembly, plugin DLL, or engine build changes.</summary>
        internal static string AllAssembliesContentHash => s_AllAssembliesContentHash;

        /// <summary>Content hash of <paramref name="assembly"/> (original DLL SHA-256 for game
        /// assemblies, ModuleVersionId for engine/runtime assemblies).</summary>
        internal static string AssemblyContentHash(Assembly assembly)
        {
            if (assembly == null) return "";
            if (s_AssemblyContentHashes.TryGetValue(assembly, out var hash)) return hash;
            return assembly.ManifestModule.ModuleVersionId.ToString("N");
        }

        internal static IReadOnlyList<Assembly> Assemblies() => s_Assemblies;

        internal static AssemblyLoadContext CurrentContext => s_Context;

        internal static bool CanReloadCollectible => s_Context != null && s_Context.IsCollectible && s_LastAssemblies != null;

        static IReadOnlyList<GameAssembly> s_Descriptions = Array.Empty<GameAssembly>();

        /// <summary>The script assemblies and plugins as they were compiled and loaded.</summary>
        internal static IReadOnlyList<GameAssembly> Descriptions => s_Descriptions;

        static readonly Dictionary<Assembly, string> s_SourcePaths = new Dictionary<Assembly, string>();

        /// <summary>Where a game assembly's code lives: one of its source files, or its plugin DLL.</summary>
        internal static string SourcePathOf(Assembly assembly) => s_SourcePaths.TryGetValue(assembly, out var p) ? p : null;

        internal static int Generation => s_Generation;

        internal static int CurrentCollectibleGeneration => s_Context != null && s_Context.IsCollectible ? s_Generation : 0;

        /// <summary>Remembers the project's script execution orders (script GUID to order) and
        /// applies them whenever the game domain loads or reloads.</summary>
        internal static void SetExecutionOrders(IReadOnlyDictionary<string, int> orders)
        {
            if (orders == null) s_ExecutionOrders = null;
            else
            {
                s_ExecutionOrders = new Dictionary<string, int>(orders.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var (guid, order) in orders)
                    s_ExecutionOrders[guid] = unchecked((short)order);
            }
            ApplyExecutionOrders();
        }

        internal static void SetExecutionOrder(string guid, int order)
        {
            if (string.IsNullOrEmpty(guid)) return;
            int stored = unchecked((short)order);
            s_ExecutionOrders ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            s_ExecutionOrders[guid] = stored;
            var type = ResolveScript(guid, 11500000);
            if (type != null) ScriptMessages.SetExecutionOrder(type, stored);
        }

        internal static bool TryGetExecutionOrder(string guid, out int order)
        {
            if (!string.IsNullOrEmpty(guid) && s_ExecutionOrders != null && s_ExecutionOrders.TryGetValue(guid, out order))
                return true;
            order = 0;
            return false;
        }

        static void ApplyExecutionOrders()
        {
            if (s_ExecutionOrders == null || s_Assemblies.Count == 0) return;
            foreach (var (guid, order) in s_ExecutionOrders)
            {
                var type = ResolveScript(guid, 11500000);
                if (type != null) ScriptMessages.SetExecutionOrder(type, order);
            }
        }

        /// <summary>Whether <paramref name="type"/> (or any of its element or generic type
        /// arguments) was loaded into <paramref name="context"/>.</summary>
        internal static bool BelongsTo(Type type, AssemblyLoadContext context)
        {
            if (type == null || context == null) return false;
            if (AssemblyLoadContext.GetLoadContext(type.Assembly) == context) return true;
            if (type.HasElementType && BelongsTo(type.GetElementType(), context)) return true;
            if (type.IsGenericType)
            {
                foreach (var arg in type.GetGenericArguments())
                    if (BelongsTo(arg, context)) return true;
            }
            return false;
        }

        /// <summary>Records the collectible <see cref="GameLoadContext"/> that created a dynamic
        /// assembly so <see cref="IsStaleCollectible"/> hides it once that domain reloads. Registers
        /// both the <see cref="System.Reflection.Emit.AssemblyBuilder"/> handle and its underlying
        /// runtime <see cref="Assembly"/> (<c>ManifestModule.Assembly</c>, which CoreCLR returns
        /// from <see cref="AppDomain.GetAssemblies"/>), holding both keys and owner weakly.</summary>
        internal static void RegisterDynamicAssembly(Assembly assembly, AssemblyLoadContext owner)
        {
            if (assembly == null || owner is not GameLoadContext { IsCollectible: true }) return;
            var ownerRef = new WeakReference<AssemblyLoadContext>(owner);
            s_DynamicAssemblyOwners.AddOrUpdate(assembly, ownerRef);
            var runtimeAssembly = assembly.ManifestModule?.Assembly;
            if (runtimeAssembly != null && !ReferenceEquals(runtimeAssembly, assembly))
                s_DynamicAssemblyOwners.AddOrUpdate(runtimeAssembly, ownerRef);
        }

        /// <summary>Whether <paramref name="assembly"/> lives in (or was dynamically emitted by) a
        /// collectible game load context that is no longer the active game domain, or in an
        /// internal compiler IL post-processing load context (<c>ILPP context ...</c>).</summary>
        internal static bool IsStaleCollectible(Assembly assembly)
        {
            if (assembly == null) return false;
            var alc = AssemblyLoadContext.GetLoadContext(assembly);
            if (alc is { IsCollectible: true })
            {
                if (alc is GameLoadContext)
                    return alc != s_Context;
                if (alc.Name != null && alc.Name.StartsWith("ILPP context", StringComparison.Ordinal))
                    return true;
            }
            if (s_DynamicAssemblyOwners.TryGetValue(assembly, out var ownerWeak))
                return !ownerWeak.TryGetTarget(out var owner) || owner != s_Context;
            return false;
        }

        /// <summary>Whether <paramref name="d"/> (or any entry in its invocation list) references a
        /// method, generic argument or target from <paramref name="context"/>.</summary>
        internal static bool BelongsTo(Delegate d, AssemblyLoadContext context)
        {
            if (d == null || context == null) return false;
            if (BelongsTo(d.GetType(), context)) return true;
            foreach (var single in d.GetInvocationList())
            {
                var method = single.Method;
                if (method != null)
                {
                    if (BelongsTo(method.DeclaringType, context)) return true;
                    if (method.IsGenericMethod)
                    {
                        foreach (var arg in method.GetGenericArguments())
                            if (BelongsTo(arg, context)) return true;
                    }
                }
                if (single.Target != null && BelongsTo(single.Target.GetType(), context)) return true;
            }
            return false;
        }

        static IReadOnlyList<string> s_AndroidApkFacadeNames;
        static Func<string, byte[]> s_AndroidApkFacadeLoader;

        /// <summary>Configures on-demand APK byte loading for Unity module facades on Android so
        /// cold boot skips extracting ~65 facade DLLs to flash and loads only referenced modules.</summary>
        internal static void ConfigureAndroidFacadeLoader(IReadOnlyList<string> facadeNames, Func<string, byte[]> loader)
        {
            s_AndroidApkFacadeNames = facadeNames;
            s_AndroidApkFacadeLoader = loader;
            s_FacadeContext?.SetAndroidApkFacadeLoader(facadeNames, loader);
        }

        internal static void Load(IReadOnlyList<GameAssembly> assemblies, string facadeDir, bool collectible = false)
        {
            var swLoad = ProjectInfo.IsAndroidPlayer ? System.Diagnostics.Stopwatch.StartNew() : null;
            var adaptedDir = ProjectInfo.UnboundPath("AdaptedAssemblies");
            var effectiveFilterKey = AdaptedManifest.EffectiveFilterKey();
            bool canReusePool = s_LastLoadResolved != null
                && string.Equals(facadeDir, s_LastFacadeDir, StringComparison.Ordinal)
                && string.Equals(s_LastLoadFilterVersion, effectiveFilterKey, StringComparison.Ordinal)
                && string.Equals(s_LastLoadUnboundDir, adaptedDir, StringComparison.Ordinal);
            var previousResolvedByPath = canReusePool ? s_LastLoadResolved : null;
            var currentResolved = new Dictionary<GameAssembly, ResolvedAssemblyCache>(assemblies.Count, ReferenceEqualityComparer.Instance);
            var reusedFromMemory = new Dictionary<GameAssembly, ResolvedAssemblyCache>(assemblies.Count, ReferenceEqualityComparer.Instance);

            s_Generation++;
            s_LastAssemblies = assemblies;
            s_LastFacadeDir = facadeDir;
            if (s_Generation > 1) Unbound.Runtime.Playables.PlayableGraphData.ForgetAll();
            if (s_FacadeContext == null)
            {
                s_FacadeContext = new FacadeLoadContext(facadeDir, s_AndroidApkFacadeNames, s_AndroidApkFacadeLoader);
                if (!ProjectInfo.IsAndroidPlayer)
                    LoadModuleFacades(facadeDir);
            }
            else
            {
                if (s_AndroidApkFacadeLoader != null)
                    s_FacadeContext.SetAndroidApkFacadeLoader(s_AndroidApkFacadeNames, s_AndroidApkFacadeLoader);
                if (!string.IsNullOrEmpty(facadeDir))
                    s_FacadeContext.SetFacadeDir(facadeDir);
            }
            s_Context = null;
            long msFacades = swLoad?.ElapsedMilliseconds ?? 0;

            bool useManifest = !ProjectInfo.IsAndroidPlayer && !string.IsNullOrEmpty(adaptedDir);
            var manifest = useManifest
                ? AdaptedManifest.Load(adaptedDir, effectiveFilterKey, PeImage.Version, FrameworkDir, facadeDir)
                : null;
            var manifestCandidates = new Dictionary<GameAssembly, AdaptedManifestEntry>(assemblies.Count, ReferenceEqualityComparer.Instance);

            var identityByAssembly = new Dictionary<GameAssembly, AssemblyName>(assemblies.Count, ReferenceEqualityComparer.Instance);
            var skippedReferences = new HashSet<GameAssembly>();
            var loadable = new List<GameAssembly>(assemblies.Count);
            foreach (var a in assemblies)
            {
                bool isPlugin = a.PluginGuid != null;
                bool hasStat = TryStatFile(a.Dll, out var fullPath, out var length, out var ticks);
                ResolvedAssemblyCache memHit = null;
                if (hasStat && previousResolvedByPath != null
                    && previousResolvedByPath.TryGetValue(fullPath, out var prev)
                    && prev.Length == length && prev.LastWriteTicks == ticks
                    && prev.IsPlugin == isPlugin)
                {
                    memHit = prev;
                }
                AdaptedManifestEntry diskEntry = null;
                if (memHit == null && hasStat && manifest != null
                    && manifest.Entries.TryGetValue(fullPath, out var candidate)
                    && candidate.Length == length && candidate.LastWriteTicks == ticks
                    && manifest.IsStampSafe(ticks))
                {
                    diskEntry = candidate;
                }

                AssemblyName identity;
                bool isReference;
                if (memHit != null)
                {
                    identity = memHit.Identity;
                    isReference = memHit.IsReference;
                }
                else if (diskEntry != null)
                {
                    identity = ParseManifestIdentity(diskEntry);
                    isReference = diskEntry.IsReference;
                }
                else if (a.HasPrebakedIdentity)
                {
                    identity = ParsePrebakedIdentity(a);
                    isReference = a.PrebakedIsReferenceAssembly
                        && IsRuntimeProvidedReferenceAssemblyByName(identity?.Name ?? a.Name, s_FacadeContext);
                    if (manifest != null && hasStat) manifest.Dirty = true;
                }
                else
                {
                    identity = GameLoadContext.ReadIdentity(a);
                    isReference = IsRuntimeProvidedReferenceAssembly(a, s_FacadeContext, identity);
                    if (manifest != null && hasStat) manifest.Dirty = true;
                }

                identityByAssembly[a] = identity;
                if (isReference)
                    skippedReferences.Add(a);
                else
                    loadable.Add(a);

                if (hasStat)
                {
                    currentResolved[a] = new ResolvedAssemblyCache
                    {
                        FullPath = fullPath,
                        Length = length,
                        LastWriteTicks = ticks,
                        IsPlugin = isPlugin,
                        ExplicitPdbPath = a.Pdb ?? "",
                        Identity = identity,
                        IsReference = isReference,
                    };
                    if (memHit != null) reusedFromMemory[a] = memHit;
                    else if (diskEntry != null) manifestCandidates[a] = diskEntry;
                }
            }

            bool needLayoutHash = canReusePool || manifest != null || !ProjectInfo.IsAndroidPlayer;
            string layoutHash = needLayoutHash ? ComputeLayoutHash(loadable, identityByAssembly, currentResolved) : "";
            HashSet<string> activeLoadablePaths = null;
            if (canReusePool || manifest != null)
            {
                activeLoadablePaths = new HashSet<string>(loadable.Count, StringComparer.Ordinal);
                foreach (var a in loadable)
                    if (currentResolved.TryGetValue(a, out var activeRes) && !string.IsNullOrEmpty(activeRes.FullPath))
                        activeLoadablePaths.Add(activeRes.FullPath);
            }
            bool memoryLayoutMatches = canReusePool && string.Equals(s_LastLoadLayoutHash, layoutHash, StringComparison.Ordinal);
            if (manifest != null && !string.Equals(manifest.LayoutHash, layoutHash, StringComparison.Ordinal))
            {
                manifest.Dirty = true;
            }
            bool diskLayoutMatches = manifest != null && string.Equals(manifest.LayoutHash, layoutHash, StringComparison.Ordinal);
            if (activeLoadablePaths != null)
            {
                foreach (var a in loadable)
                {
                    if (!currentResolved.TryGetValue(a, out var res)) continue;
                    if (reusedFromMemory.TryGetValue(a, out var mem)
                        && TryApplyMemoryResolvedEntry(a, mem, memoryLayoutMatches, activeLoadablePaths, res))
                        continue;
                    if (manifest != null && manifestCandidates.TryGetValue(a, out var entry) && entry.HasAdaptedInfo)
                    {
                        if (TryApplyManifestAdaptedEntry(a, entry, manifest, diskLayoutMatches, activeLoadablePaths, res)) continue;
                        manifest.Dirty = true;
                    }
                    else if (manifest != null && reusedFromMemory.ContainsKey(a)
                        && manifest.Entries.TryGetValue(res.FullPath, out var fallbackEntry) && fallbackEntry.HasAdaptedInfo
                        && fallbackEntry.Length == res.Length && fallbackEntry.LastWriteTicks == res.LastWriteTicks
                        && manifest.IsStampSafe(res.LastWriteTicks))
                    {
                        if (TryApplyManifestAdaptedEntry(a, fallbackEntry, manifest, diskLayoutMatches, activeLoadablePaths, res)) continue;
                        manifest.Dirty = true;
                    }
                }
            }

            s_Context = new GameLoadContext($"Unbound.Game.{s_Generation}", s_FacadeContext, loadable, collectible, identityByAssembly, currentResolved);
            if (!ProjectInfo.IsAndroidPlayer)
            {
                s_Context.PrewarmAdaptedAssemblies(loadable);
            }
            if (!s_DefaultResolvingHooked)
            {
                s_DefaultResolvingHooked = true;
                AssemblyLoadContext.Default.Resolving += ResolveFromDefault;
            }
            s_Assemblies.Clear();
            s_Descriptions = assemblies;
            s_SourcePaths.Clear();
            s_ScriptsByGuid.Clear();
            s_PluginScripts.Clear();
            s_PluginScriptAssets.Clear();
            s_PluginScriptLocations.Clear();
            s_PendingSourceScriptsByGuid.Clear();
            s_PendingSourceAssemblies.Clear();
            s_PendingPluginByGuid.Clear();
            s_PendingPluginByAssembly.Clear();
            s_PrebakedPluginTypes.Clear();
            s_LegacyScripts.Clear();
            s_GuidByScript.Clear();
            // Skip triggering static constructors for empty runtime caches on first boot.
            if (s_Generation > 1)
            {
                TypeResolver.ClearCache();
                SerializationRules.ClearCache();
                ScriptMessages.ClearCache();
                Physics2DWorld.ClearCaches();
            }
            long msIdentity = swLoad?.ElapsedMilliseconds ?? 0;
            var contentEntries = new SortedDictionary<string, string>(StringComparer.Ordinal);
            bool lazyScriptIndexing = ProjectInfo.IsAndroidPlayer;
            foreach (var a in assemblies)
            {
                if (skippedReferences.Contains(a)) continue;
                Assembly assembly;
                var identityName = identityByAssembly.TryGetValue(a, out var id) && id?.Name != null ? id.Name : a.Name;
                try
                {
                    assembly = s_Context.LoadFromAssemblyName(new AssemblyName(identityName));
                }
                catch (Exception e)
                {
                    Debug.LogError($"Unbound: could not load assembly {a.Name}: {e.Message}");
                    continue;
                }
                // Copies of one plugin assembly load as one (the highest version): each copy's
                // scripts are indexed under its own GUID.
                if (s_Context.Binds(a))
                {
                    s_Assemblies.Add(assembly);
                    s_SourcePaths[assembly] = a.SourcePath ?? a.Dll;
                    if (currentResolved.TryGetValue(a, out var res) && !string.IsNullOrEmpty(res.ContentHash))
                    {
                        s_AssemblyContentHashes.AddOrUpdate(assembly, res.ContentHash);
                        contentEntries[identityName] = res.ContentHash;
                    }
                    else
                    {
                        var fallback = assembly.ManifestModule.ModuleVersionId.ToString("N");
                        s_AssemblyContentHashes.AddOrUpdate(assembly, fallback);
                        contentEntries[identityName] = fallback;
                    }
                }
                if (lazyScriptIndexing)
                    RegisterLazyScripts(assembly, a);
                else
                    IndexScripts(assembly, a);
            }
            long msAssemblies = swLoad?.ElapsedMilliseconds ?? 0;
            var resolvedByPath = new Dictionary<string, ResolvedAssemblyCache>(currentResolved.Count, StringComparer.Ordinal);
            foreach (var res in currentResolved.Values)
                if (!string.IsNullOrEmpty(res.FullPath)) resolvedByPath[res.FullPath] = res;
            s_LastLoadResolved = resolvedByPath;
            s_LastLoadFilterVersion = effectiveFilterKey;
            s_LastLoadUnboundDir = adaptedDir;
            s_LastLoadLayoutHash = layoutHash;
            s_AllAssembliesContentHash = ProjectInfo.IsAndroidPlayer ? "" : ComputeAllAssembliesHash(contentEntries);
            if (manifest != null)
            {
                UpdateAndSaveManifest(manifest, adaptedDir, layoutHash, assemblies, currentResolved);
            }
            ApplyExecutionOrders();
            if (swLoad != null)
            {
                long msDone = swLoad.ElapsedMilliseconds;
                Native.Log(0, $"Unbound: GameDomain.Load count={s_Assemblies.Count} facades={msFacades}ms id={msIdentity - msFacades}ms load={msAssemblies - msIdentity}ms orders={msDone - msAssemblies}ms total={msDone}ms");
            }
        }

        static AssemblyName ParsePrebakedIdentity(GameAssembly a)
        {
            if (string.IsNullOrEmpty(a.IdentityName)) return null;
            var name = new AssemblyName(a.IdentityName);
            if (!string.IsNullOrEmpty(a.IdentityVersion) && Version.TryParse(a.IdentityVersion, out var v))
                name.Version = v;
            return name;
        }

        static AssemblyName ParseManifestIdentity(AdaptedManifestEntry entry)
        {
            if (string.IsNullOrEmpty(entry.IdentityName)) return null;
            var name = new AssemblyName(entry.IdentityName);
            if (!string.IsNullOrEmpty(entry.IdentityVersion) && Version.TryParse(entry.IdentityVersion, out var v))
                name.Version = v;
            return name;
        }

        static string ComputeLayoutHash(List<GameAssembly> loadable,
            Dictionary<GameAssembly, AssemblyName> identities,
            Dictionary<GameAssembly, ResolvedAssemblyCache> resolved)
        {
            var lines = new List<string>(loadable.Count);
            foreach (var a in loadable)
            {
                var name = identities.TryGetValue(a, out var id) && id?.Name != null ? id.Name : (a.Name ?? "");
                // Compiled script assemblies receive fresh content-hashed output paths on every
                // incremental edit. Hash their identity name with a stable "<script>" tag so
                // unrelated precompiled plugin caches stay warm; any plugin that actually depends
                // on a script assembly tracks its exact (FullPath, Length, LastWriteTicks) in
                // DependencyStamps and invalidates when that script assembly changes.
                var path = a.PluginGuid != null
                    ? (resolved.TryGetValue(a, out var res) ? res.FullPath : (a.Dll ?? ""))
                    : "<script>";
                lines.Add(name + "|" + path);
            }
            lines.Sort(StringComparer.Ordinal);
            return GameLoadContext.Hash(Encoding.UTF8.GetBytes(string.Join("\n", lines)), "layout");
        }

        static bool TryApplyMemoryResolvedEntry(GameAssembly game, ResolvedAssemblyCache prev,
            bool layoutMatches, HashSet<string> activeLoadablePaths, ResolvedAssemblyCache target)
        {
            if (prev.AdaptedPath == null || string.IsNullOrEmpty(prev.ContentHash)) return false;
            if (prev.AdaptedPath.Length > 0 && !File.Exists(prev.AdaptedPath)) return false;
            bool isPlugin = game.PluginGuid != null;
            if (isPlugin)
            {
                if (!layoutMatches) return false;
                if (prev.DependencyStamps != null)
                {
                    for (int i = 0; i < prev.DependencyStamps.Count; i++)
                    {
                        var dep = prev.DependencyStamps[i];
                        if (!activeLoadablePaths.Contains(dep.FullPath)
                            || !FileStampMatches(dep.FullPath, dep.Length, dep.LastWriteTicks))
                            return false;
                    }
                }
            }
            bool pdbValid = false;
            if (prev.PdbResolved)
            {
                if (prev.AdaptedPath.Length > 0)
                {
                    pdbValid = string.IsNullOrEmpty(prev.ResolvedPdbPath) || File.Exists(prev.ResolvedPdbPath);
                }
                else if (string.Equals(prev.ExplicitPdbPath ?? "", game.Pdb ?? "", StringComparison.Ordinal))
                {
                    pdbValid = string.IsNullOrEmpty(prev.ResolvedPdbPath)
                        ? !File.Exists(Path.ChangeExtension(target.FullPath, ".pdb"))
                        : File.Exists(prev.ResolvedPdbPath);
                }
            }
            target.AdaptedPath = prev.AdaptedPath;
            target.ContentHash = prev.ContentHash;
            target.DependencyStamps = prev.DependencyStamps;
            if (pdbValid)
            {
                target.PdbResolved = true;
                target.ResolvedPdbPath = prev.ResolvedPdbPath;
            }
            return pdbValid;
        }

        static bool TryApplyManifestAdaptedEntry(GameAssembly game, AdaptedManifestEntry entry,
            AdaptedManifest manifest, bool layoutMatches, HashSet<string> activeLoadablePaths, ResolvedAssemblyCache target)
        {
            bool isPlugin = game.PluginGuid != null;
            if (entry.IsPlugin != isPlugin) return false;
            if (string.IsNullOrEmpty(entry.ContentHash)) return false;
            if (entry.AdaptedPath.Length > 0 && !File.Exists(entry.AdaptedPath)) return false;
            if (isPlugin)
            {
                if (!layoutMatches) return false;
                if (entry.DependencyStamps != null)
                {
                    foreach (var dep in entry.DependencyStamps)
                    {
                        if (!activeLoadablePaths.Contains(dep.FullPath)
                            || !manifest.IsStampSafe(dep.LastWriteTicks)
                            || !FileStampMatches(dep.FullPath, dep.Length, dep.LastWriteTicks))
                            return false;
                    }
                }
            }
            bool pdbValid = false;
            if (entry.PdbResolved)
            {
                if (entry.AdaptedPath.Length > 0)
                {
                    // Content-addressed adapted outputs are written atomically beside their PDB.
                    pdbValid = entry.ResolvedPdbPath.Length == 0 || File.Exists(entry.ResolvedPdbPath);
                }
                else
                {
                    var explicitPdb = game.Pdb ?? "";
                    bool explicitOk = string.Equals(entry.ExplicitPdbPath, explicitPdb, StringComparison.Ordinal)
                        && (explicitPdb.Length == 0
                            || (manifest.IsStampSafe(entry.ExplicitPdbTicks)
                                && FileStampMatches(explicitPdb, entry.ExplicitPdbLength, entry.ExplicitPdbTicks)));
                    if (explicitOk)
                    {
                        if (entry.ResolvedPdbPath.Length > 0)
                        {
                            pdbValid = manifest.IsStampSafe(entry.ResolvedPdbTicks)
                                && FileStampMatches(entry.ResolvedPdbPath, entry.ResolvedPdbLength, entry.ResolvedPdbTicks);
                        }
                        else
                        {
                            var sibling = Path.ChangeExtension(target.FullPath, ".pdb");
                            pdbValid = !File.Exists(sibling);
                        }
                    }
                }
            }
            target.AdaptedPath = entry.AdaptedPath;
            target.ContentHash = entry.ContentHash;
            target.DependencyStamps = entry.DependencyStamps;
            if (pdbValid)
            {
                target.PdbResolved = true;
                target.ResolvedPdbPath = entry.ResolvedPdbPath.Length > 0 ? entry.ResolvedPdbPath : null;
            }
            return pdbValid;
        }

        static void UpdateAndSaveManifest(AdaptedManifest manifest, string adaptedDir, string layoutHash,
            IReadOnlyList<GameAssembly> assemblies, Dictionary<GameAssembly, ResolvedAssemblyCache> currentResolved)
        {
            manifest.LayoutHash = layoutHash;
            foreach (var a in assemblies)
            {
                if (!currentResolved.TryGetValue(a, out var res) || string.IsNullOrEmpty(res.FullPath)) continue;
                bool hasAdapted = !res.IsReference && res.AdaptedPath != null && !string.IsNullOrEmpty(res.ContentHash);
                long resolvedPdbLen = 0, resolvedPdbTicks = 0;
                if (res.PdbResolved && !string.IsNullOrEmpty(res.ResolvedPdbPath))
                    TryStatFile(res.ResolvedPdbPath, out _, out resolvedPdbLen, out resolvedPdbTicks);
                var explicitPdb = a.Pdb ?? "";
                long explicitPdbLen = 0, explicitPdbTicks = 0;
                if (explicitPdb.Length > 0)
                    TryStatFile(explicitPdb, out _, out explicitPdbLen, out explicitPdbTicks);

                var next = new AdaptedManifestEntry
                {
                    Length = res.Length,
                    LastWriteTicks = res.LastWriteTicks,
                    IdentityName = res.Identity?.Name ?? "",
                    IdentityVersion = res.Identity?.Version?.ToString() ?? "",
                    IsReference = res.IsReference,
                    HasAdaptedInfo = hasAdapted,
                    IsPlugin = a.PluginGuid != null,
                    ContentHash = res.ContentHash ?? "",
                    AdaptedPath = res.AdaptedPath ?? "",
                    PdbResolved = res.PdbResolved,
                    ResolvedPdbPath = res.ResolvedPdbPath ?? "",
                    ResolvedPdbLength = resolvedPdbLen,
                    ResolvedPdbTicks = resolvedPdbTicks,
                    ExplicitPdbPath = explicitPdb,
                    ExplicitPdbLength = explicitPdbLen,
                    ExplicitPdbTicks = explicitPdbTicks,
                    DependencyStamps = res.DependencyStamps,
                };
                if (!manifest.Entries.TryGetValue(res.FullPath, out var existing) || !ManifestEntryEquals(existing, next))
                {
                    manifest.Entries[res.FullPath] = next;
                    manifest.Dirty = true;
                }
            }
            manifest.Save(adaptedDir);
        }

        static bool ManifestEntryEquals(AdaptedManifestEntry a, AdaptedManifestEntry b)
        {
            if (a.Length != b.Length || a.LastWriteTicks != b.LastWriteTicks
                || a.IsReference != b.IsReference || a.HasAdaptedInfo != b.HasAdaptedInfo
                || a.IsPlugin != b.IsPlugin || a.PdbResolved != b.PdbResolved
                || a.ResolvedPdbLength != b.ResolvedPdbLength || a.ResolvedPdbTicks != b.ResolvedPdbTicks
                || a.ExplicitPdbLength != b.ExplicitPdbLength || a.ExplicitPdbTicks != b.ExplicitPdbTicks
                || !string.Equals(a.IdentityName, b.IdentityName, StringComparison.Ordinal)
                || !string.Equals(a.IdentityVersion, b.IdentityVersion, StringComparison.Ordinal)
                || !string.Equals(a.ContentHash, b.ContentHash, StringComparison.Ordinal)
                || !string.Equals(a.AdaptedPath, b.AdaptedPath, StringComparison.Ordinal)
                || !string.Equals(a.ResolvedPdbPath, b.ResolvedPdbPath, StringComparison.Ordinal)
                || !string.Equals(a.ExplicitPdbPath, b.ExplicitPdbPath, StringComparison.Ordinal))
                return false;
            var da = a.DependencyStamps;
            var db = b.DependencyStamps;
            int countA = da?.Count ?? 0;
            int countB = db?.Count ?? 0;
            if (countA != countB) return false;
            for (int i = 0; i < countA; i++)
                if (da[i] != db[i]) return false;
            return true;
        }

        static string ComputeAllAssembliesHash(SortedDictionary<string, string> entries)
        {
            var sb = new StringBuilder();
            sb.Append(typeof(UnityEngine.Object).Assembly.ManifestModule.ModuleVersionId.ToString("N"));
            if (EditorHooks.Current.EditorAssembly is Assembly editorAsm)
                sb.Append('|').Append(editorAsm.ManifestModule.ModuleVersionId.ToString("N"));
            sb.Append('|').Append(AdaptedManifest.EffectiveFilterKey()).Append('\n');
            foreach (var pair in entries)
                sb.Append(pair.Key).Append('=').Append(pair.Value).Append('\n');
            return GameLoadContext.Hash(Encoding.UTF8.GetBytes(sb.ToString()), "all-assemblies");
        }

        static FileInfo ResolveTargetFileInfo(string fullPath)
        {
            var info = new FileInfo(fullPath);
            if (info.LinkTarget != null)
            {
                try
                {
                    if (info.ResolveLinkTarget(returnFinalTarget: true) is FileInfo target)
                        info = target;
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                }
            }
            return info;
        }

        static bool TryStatFile(string path, out string fullPath, out long length, out long lastWriteTicks)
        {
            fullPath = null;
            length = 0;
            lastWriteTicks = 0;
            if (string.IsNullOrEmpty(path)) return false;
            try
            {
                fullPath = Path.GetFullPath(path);
                var info = ResolveTargetFileInfo(fullPath);
                if (!info.Exists) return false;
                length = info.Length;
                lastWriteTicks = info.LastWriteTimeUtc.Ticks;
                return true;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return false;
            }
        }

        static bool FileStampMatches(string fullPath, long length, long lastWriteTicks)
        {
            if (string.IsNullOrEmpty(fullPath)) return false;
            try
            {
                var info = ResolveTargetFileInfo(fullPath);
                return info.Exists && info.Length == length && info.LastWriteTimeUtc.Ticks == lastWriteTicks;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return false;
            }
        }

        /// <summary>Whether <paramref name="a"/> is a reference-only assembly (carries
        /// <see cref="System.Runtime.CompilerServices.ReferenceAssemblyAttribute"/>) whose identity
        /// is already provided by the runtime, framework directory, or module facades. CoreCLR
        /// refuses to load reference assemblies for execution (0x80131058), so skipping them lets
        /// the runtime's executable implementation bind cleanly.</summary>
        internal static bool IsRuntimeProvidedReferenceAssembly(GameAssembly a, FacadeLoadContext facades = null) =>
            IsRuntimeProvidedReferenceAssembly(a, facades, null);

        static bool IsRuntimeProvidedReferenceAssembly(GameAssembly a, FacadeLoadContext facades, AssemblyName knownIdentity)
        {
            if (a == null || !PeImage.IsReferenceAssembly(a.Dll)) return false;
            var identityName = knownIdentity?.Name ?? GameLoadContext.IdentityName(a);
            return IsRuntimeProvidedReferenceAssemblyByName(identityName, facades);
        }

        static bool IsRuntimeProvidedReferenceAssemblyByName(string identityName, FacadeLoadContext facades)
        {
            if (string.IsNullOrEmpty(identityName)) return false;
            if (facades != null && facades.Handles(identityName)) return true;
            if (!string.IsNullOrEmpty(FrameworkDir))
            {
                var framework = Path.Combine(FrameworkDir, identityName + ".dll");
                if (File.Exists(framework) && !PeImage.IsReferenceAssembly(framework)) return true;
            }
            try
            {
                return AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName(identityName)) != null;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>Drops every engine reference to the current collectible game domain and begins
        /// unloading its <see cref="AssemblyLoadContext"/>; returns a weak reference to verify
        /// collection before loading the next domain.</summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static WeakReference UnloadCurrent()
        {
            foreach (var asm in s_Assemblies)
            {
                s_ShownFiles.Remove(asm);
                s_LoadedFiles.Remove(asm);
                s_AssemblyContentHashes.Remove(asm);
            }
            s_Assemblies.Clear();
            s_SourcePaths.Clear();
            s_ScriptsByGuid.Clear();
            s_PluginScripts.Clear();
            s_PluginScriptAssets.Clear();
            s_PluginScriptLocations.Clear();
            s_PendingSourceScriptsByGuid.Clear();
            s_PendingSourceAssemblies.Clear();
            s_PendingPluginByGuid.Clear();
            s_PendingPluginByAssembly.Clear();
            s_PrebakedPluginTypes.Clear();
            s_LegacyScripts.Clear();
            s_GuidByScript.Clear();
            TypeResolver.ClearCache();
            SerializationRules.ClearCache();
            ScriptMessages.ClearCache();
            ScriptMessages.ExecutionOrders.Clear();
            Messaging.ClearCaches();
            Physics2DWorld.ClearCaches();
            Unbound.Runtime.Playables.PlayableGraphData.ForgetAll();
            var old = s_Context;
            s_Context = null;
            if (old == null) return null;
            var weak = new WeakReference(old, trackResurrection: true);
            if (old.IsCollectible) old.BeginUnload();
            return weak;
        }

        /// <summary>Loads the project's assemblies again into a fresh load context after
        /// <see cref="UnloadCurrent"/>. When <paramref name="updatedAssemblies"/> is provided,
        /// replaces the remembered assembly list (used by in-process script recompilation in
        /// interactive Edit mode).</summary>
        internal static void ReloadAfterUnload(bool collectible = false, List<GameAssembly> updatedAssemblies = null)
        {
            if (updatedAssemblies != null) s_LastAssemblies = updatedAssemblies;
            if (s_LastAssemblies == null) return;
            Load(s_LastAssemblies, s_LastFacadeDir, collectible);
        }

        /// <summary>Every module assembly of the release is loaded in the Editor's domain: code that
        /// looks a module up among the loaded assemblies by name (AppDomain.GetAssemblies) finds its
        /// facade, whose types resolve to Unbound's. Loaded once into the permanent non-collectible
        /// facade context so reloading a collectible game domain neither unloads nor duplicates them.</summary>
        static void LoadModuleFacades(string facadeDir)
        {
            if (string.IsNullOrEmpty(facadeDir) || !Directory.Exists(facadeDir)) return;
            foreach (var file in Directory.GetFiles(facadeDir, "*.dll"))
            {
                try { s_FacadeContext.LoadFromAssemblyName(new AssemblyName(Path.GetFileNameWithoutExtension(file))); }
                catch (Exception e) when (e is IOException || e is BadImageFormatException)
                {
                    Debug.LogError($"Unbound: could not load the module facade {Path.GetFileName(file)}: {e.Message}");
                }
            }
        }

        /// <summary>Unity runs everything in one domain: the class library finds the game's
        /// assemblies by name too (BinaryFormatter reading `Assembly-CSharp` types, Type.GetType
        /// from engine or framework code), so the default context falls back to the game's.
        /// A non-collectible context cannot resolve a collectible assembly, so while the temporary
        /// collectible Edit-startup domain is active this returns null and engine callers resolve
        /// through <see cref="ResolveType"/> instead.</summary>
        static Assembly ResolveFromDefault(AssemblyLoadContext context, AssemblyName name)
        {
            var game = s_Context;
            if (game == null || game.IsCollectible || !game.Has(name.Name)) return null;
            try
            {
                return game.LoadFromAssemblyName(new AssemblyName(name.Name));
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>Returns <paramref name="name"/> without a trailing <c>.dll</c> suffix when one
        /// is present (Mono's <c>Type.GetType</c> accepts <c>"Type, UnityEditor.dll"</c>).</summary>
        internal static AssemblyName StripDllSuffix(AssemblyName name)
        {
            if (name == null || string.IsNullOrEmpty(name.Name)) return name;
            if (name.Name.Length > 4 && name.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                var copy = (AssemblyName)name.Clone();
                copy.Name = name.Name.Substring(0, name.Name.Length - 4);
                return copy;
            }
            return name;
        }

        internal static Assembly ResolveGameAssembly(string simpleName)
        {
            if (string.IsNullOrEmpty(simpleName)) return null;
            for (int i = 0; i < s_Assemblies.Count; i++)
            {
                var asm = s_Assemblies[i];
                if (string.Equals(asm.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase))
                    return asm;
            }
            var ctx = s_Context;
            if (ctx != null)
            {
                foreach (var asm in ctx.Assemblies)
                {
                    if (string.Equals(asm.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase))
                        return asm;
                }
                if (ctx.Has(simpleName))
                {
                    try { return ctx.LoadFromAssemblyName(new AssemblyName(simpleName)); }
                    catch (Exception) { }
                }
            }
            return null;
        }

        /// <summary>Resolves an assembly name for <see cref="ResolveType"/> and <see cref="Unbound.MonoType"/>
        /// without triggering duplicate <see cref="AppDomain.AssemblyResolve"/> invocations.</summary>
        internal static Assembly ResolveAssemblyForType(AssemblyName name, AssemblyLoadContext callerAlc = null)
        {
            if (name == null || string.IsNullOrEmpty(name.Name)) return null;
            var target = StripDllSuffix(name);
            var simple = target.Name;
            if (Find(simple) is { } loaded) return loaded;
            if (s_Context != null && s_Context.Has(simple))
            {
                try { return s_Context.LoadFromAssemblyName(new AssemblyName(simple)); }
                catch (Exception) { }
            }
            if (s_FacadeContext?.TryResolveForGame(target) is { } facade) return facade;
            if (string.Equals(simple, "UnityEditor", StringComparison.OrdinalIgnoreCase) && EditorHooks.Current.EditorAssembly is { } editorAsm)
                return editorAsm;
            if (string.Equals(simple, "UnityEngine", StringComparison.OrdinalIgnoreCase))
                return typeof(UnityEngine.Object).Assembly;
            if (callerAlc != null && callerAlc != AssemblyLoadContext.Default)
            {
                try { return callerAlc.LoadFromAssemblyName(target); }
                catch (Exception) { return null; }
            }
            try { return Assembly.Load(target); }
            catch (Exception) { return null; }
        }

        /// <summary>Resolves a type name (including assembly-qualified names) across the active
        /// game domain's assemblies first (safe while the domain is collectible) and falls back
        /// to <see cref="Type.GetType(string, bool)"/>.</summary>
        /// <summary>Resolves <paramref name="typeName"/> inside <paramref name="asm"/>, falling
        /// back to the unified <c>UnityEditor</c> / <c>UnityEngine</c> core assemblies when
        /// <paramref name="asm"/> is a split Unity module facade assembly.</summary>
        internal static Type ResolveTypeInAssembly(Assembly asm, string typeName, bool ignoreCase)
        {
            if (asm == null) return null;
            var direct = asm.GetType(typeName, throwOnError: false, ignoreCase: ignoreCase);
            if (direct != null) return direct;
            var asmName = asm.GetName().Name;
            if (!string.IsNullOrEmpty(asmName))
            {
                if (asmName.StartsWith("UnityEditor", StringComparison.OrdinalIgnoreCase)
                    && EditorHooks.Current.EditorAssembly is { } editorAsm
                    && !ReferenceEquals(asm, editorAsm))
                {
                    var ed = editorAsm.GetType(typeName, throwOnError: false, ignoreCase: ignoreCase);
                    if (ed != null) return ed;
                }
                if (asmName.StartsWith("UnityEngine", StringComparison.OrdinalIgnoreCase)
                    && !ReferenceEquals(asm, typeof(UnityEngine.Object).Assembly))
                {
                    var eng = typeof(UnityEngine.Object).Assembly.GetType(typeName, throwOnError: false, ignoreCase: ignoreCase);
                    if (eng != null) return eng;
                }
            }
            return null;
        }

        internal static Type ResolveType(string qualifiedName)
        {
            if (string.IsNullOrEmpty(qualifiedName)) return null;
            var resolved = Type.GetType(
                qualifiedName,
                assemblyResolver: name => ResolveAssemblyForType(name),
                typeResolver: (asm, typeName, ignoreCase) =>
                    asm != null
                        ? ResolveTypeInAssembly(asm, typeName, ignoreCase)
                        : Type.GetType(typeName, throwOnError: false, ignoreCase: ignoreCase),
                throwOnError: false);
            return resolved ?? Type.GetType(qualifiedName, throwOnError: false);
        }

        internal static Type[] SafeTypes(Assembly assembly)
        {
            try
            {
                return assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException e)
            {
                foreach (var loaderException in e.LoaderExceptions)
                {
                    if (loaderException != null)
                        Debug.LogWarning($"Unbound: {assembly.GetName().Name}: {loaderException.Message}");
                }
                var types = new List<Type>();
                foreach (var t in e.Types) if (t != null) types.Add(t);
                return types.ToArray();
            }
            catch (Exception e) when (e is TypeLoadException or System.IO.FileNotFoundException or System.IO.FileLoadException or BadImageFormatException)
            {
                Debug.LogWarning($"Unbound: {assembly.GetName().Name}: {e.Message}");
                return Array.Empty<Type>();
            }
        }

        static void RegisterLazyScripts(Assembly assembly, GameAssembly info)
        {
            if (info.PluginGuid != null)
            {
                var guid = info.PluginGuid.ToLowerInvariant();
                s_PendingPluginByGuid[guid] = (assembly, info);
                if (!s_PendingPluginByAssembly.TryGetValue(assembly, out var list))
                    s_PendingPluginByAssembly[assembly] = list = new List<(string, GameAssembly)>(1);
                list.Add((guid, info));
                if (info.HasPrebakedPluginScripts && info.PrebakedPluginScripts != null)
                {
                    for (int i = 0; i < info.PrebakedPluginScripts.Count; i++)
                    {
                        var ps = info.PrebakedPluginScripts[i];
                        if (!ps.IsScriptClass || string.IsNullOrEmpty(ps.TypeFullName)) continue;
                        var key = (guid, ps.FileId);
                        if (ps.IsNested && s_PrebakedPluginTypes.TryGetValue(key, out var existing) && !existing.IsNested)
                            continue;
                        s_PrebakedPluginTypes[key] = (assembly, ps.TypeFullName, ps.IsNested);
                    }
                }
                return;
            }
            if (info.Scripts == null || info.Scripts.Count == 0)
                return;
            s_PendingSourceAssemblies[assembly] = info;
            for (int i = 0; i < info.Scripts.Count; i++)
            {
                var (className, guid, ns, fileName) = info.Scripts[i];
                if (!string.IsNullOrEmpty(guid))
                    s_PendingSourceScriptsByGuid[guid] = (assembly, info, className, ns, fileName);
            }
        }

        static void MaterializePendingSourceAssembly(Assembly assembly)
        {
            if (assembly == null || !s_PendingSourceAssemblies.Remove(assembly, out var info))
                return;
            IndexScripts(assembly, info);
        }

        static void MaterializePendingPluginAssembly(string normalizedGuid)
        {
            if (string.IsNullOrEmpty(normalizedGuid) || !s_PendingPluginByGuid.Remove(normalizedGuid, out var entry))
                return;
            IndexScripts(entry.Assembly, entry.Info);
        }

        static void MaterializePendingPluginAssembliesFor(Assembly assembly)
        {
            if (assembly == null || !s_PendingPluginByAssembly.Remove(assembly, out var entries))
                return;
            for (int i = 0; i < entries.Count; i++)
                MaterializePendingPluginAssembly(entries[i].Guid);
        }

        static Type ResolvePendingSourceScript(string guid)
        {
            if (!s_PendingSourceScriptsByGuid.TryGetValue(guid, out var pending))
                return null;
            if (!string.IsNullOrEmpty(pending.ClassName))
            {
                string fullName = string.IsNullOrEmpty(pending.Namespace)
                    ? pending.ClassName
                    : pending.Namespace + "." + pending.ClassName;
                try
                {
                    var direct = pending.Assembly.GetType(fullName, throwOnError: false, ignoreCase: false);
                    if (direct != null && !direct.IsNested && !direct.IsGenericTypeDefinition
                        && (pending.Namespace != null || IsScriptClass(direct)))
                    {
                        s_ScriptsByGuid[guid] = direct;
                        if (string.Equals(pending.FileName, direct.Name, StringComparison.Ordinal))
                            s_GuidByScript[direct] = guid;
                        return direct;
                    }
                }
                catch (Exception)
                {
                    // Fall through to full assembly script indexing.
                }
            }
            MaterializePendingSourceAssembly(pending.Assembly);
            return s_ScriptsByGuid.TryGetValue(guid, out var resolved) ? resolved : null;
        }

        static void IndexScripts(Assembly assembly, GameAssembly info)
        {
            if (info.PluginGuid == null && (info.Scripts == null || info.Scripts.Count == 0))
                return;
            var types = SafeTypes(assembly);
            if (info.PluginGuid != null)
            {
                var guid = info.PluginGuid.ToLowerInvariant();
                var assets = new List<(long, Type)>();
                foreach (var type in types)
                {
                    try
                    {
                        if (IsPluginScriptAsset(type))
                        {
                            var fileId = PluginScriptFileId(type);
                            assets.Add((fileId, type));
                            s_PluginScriptLocations[type] = (guid, fileId);
                        }
                        if (!IsScriptClass(type)) continue;
                        AddPluginScript(s_PluginScripts, (guid, PluginScriptFileId(type)), type);
                    }
                    catch (Exception)
                    {
                        // Its base type is not available yet.
                    }
                }
                s_PluginScriptAssets[guid] = assets;
                return;
            }
            var byName = new Dictionary<string, List<Type>>();
            foreach (var type in types)
            {
                try
                {
                    if (type.IsNested || type.IsGenericTypeDefinition) continue;
                    if (!byName.TryGetValue(type.Name, out var list)) byName[type.Name] = list = new List<Type>();
                    list.Add(type);
                }
                catch (Exception e)
                {
                    // A type whose base or interfaces are not available yet: it cannot be a script here.
                    Debug.LogWarning($"Unbound: {info.Name}: skipping a type: {e.Message}");
                }
            }
            IndexSourceScripts(byName, info.Scripts, s_ScriptsByGuid, s_GuidByScript);
        }

        /// <summary>
        /// Indexes script files by the class each stands for (<paramref name="byName"/>: the
        /// assembly's top-level types by name): every file's GUID resolves to its class; the class's
        /// own script (what an object of it names as m_Script, MonoScript.FromMonoBehaviour,
        /// a ScriptedImporter's .meta section) is the file named like it. A partial class whose
        /// other files declare it first (com.unity.2d.psdimporter: PSDImporterAPI.cs,
        /// PSDSpriteEditorDataProvider.cs beside PSDImporter.cs) keeps PSDImporter.cs: the Editor
        /// imports with the settings of a .meta naming that file and keeps naming it when it writes
        /// the .meta again (tests/projects/importerpick Own.part). A class no file is named like keeps the
        /// last file that stands for it (several such files: which one the Editor takes is not
        /// measured).
        /// </summary>
        internal static void IndexSourceScripts(Dictionary<string, List<Type>> byName,
            List<(string ClassName, string Guid, string Namespace, string FileName)> scripts,
            Dictionary<string, Type> byGuid, Dictionary<Type, string> guidByType)
        {
            var own = new HashSet<Type>();
            foreach (var (className, guid, ns, fileName) in scripts)
            {
                if (!byName.TryGetValue(className, out var candidates)) continue;
                // The class the file declares (by namespace) wins over others of the same name.
                Type chosen = null;
                if (ns != null)
                    foreach (var candidate in candidates)
                        if ((candidate.Namespace ?? "") == ns) { chosen = candidate; break; }
                if (chosen == null)
                {
                    foreach (var candidate in candidates)
                    {
                        bool isScript;
                        try { isScript = IsScriptClass(candidate); }
                        catch (Exception) { isScript = false; }
                        if (isScript) { chosen = candidate; break; }
                    }
                }
                chosen ??= candidates[0];
                byGuid[guid] = chosen;
                bool named = string.Equals(fileName, chosen.Name, StringComparison.Ordinal);
                if (named) own.Add(chosen);
                else if (own.Contains(chosen)) continue;
                guidByType[chosen] = guid;
            }
        }

        /// <summary>A class a script file can stand for: any concrete UnityEngine.Object class
        /// (behaviours, scriptable objects, importers, editors).</summary>
        static bool IsScriptClass(Type type) =>
            !type.IsAbstract && !type.ContainsGenericParameters && typeof(UnityEngine.Object).IsAssignableFrom(type);

        /// <summary>Lists a plug-in class under the file ID a serialized reference names it by. A
        /// nested class is hashed without its namespace, so its file ID can be a top-level class's
        /// of the same name: the top-level class keeps it.</summary>
        internal static void AddPluginScript<TKey>(Dictionary<TKey, Type> map, TKey key, Type type)
        {
            if (type.IsNested && map.TryGetValue(key, out var listed) && !listed.IsNested) return;
            map[key] = type;
        }

        /// <summary>A class a plugin DLL has a script sub-asset for: every behaviour and scriptable
        /// object class, abstract, generic and nested ones too, but not other UnityEngine.Object
        /// classes (matches the Unity 6000.0.71f1 Editor, tests/projects/defaultasset dllScripts).</summary>
        static bool IsPluginScriptAsset(Type type) =>
            typeof(MonoBehaviour).IsAssignableFrom(type) || typeof(ScriptableObject).IsAssignableFrom(type);

        /// <summary>The classes a loaded plugin DLL has script sub-assets for, with their file IDs;
        /// null for a DLL the game domain did not load.</summary>
        internal static IReadOnlyList<(long FileId, Type Class)> PluginScriptAssets(string pluginGuid)
        {
            if (pluginGuid == null) return null;
            if (s_PluginScriptAssets.TryGetValue(pluginGuid, out var assets)) return assets;
            var norm = pluginGuid.ToLowerInvariant();
            if (s_PendingPluginByGuid.ContainsKey(norm))
            {
                MaterializePendingPluginAssembly(norm);
                return s_PluginScriptAssets.TryGetValue(norm, out assets) ? assets : null;
            }
            return null;
        }

        /// <summary>The plugin DLL and file ID of a class's script sub-asset, when a plugin declares it.</summary>
        internal static bool TryGetPluginScriptLocation(Type type, out string guid, out long fileId)
        {
            if (type != null)
            {
                if (s_PluginScriptLocations.TryGetValue(type, out var location))
                {
                    (guid, fileId) = location;
                    return true;
                }
                if (s_PendingPluginByAssembly.ContainsKey(type.Assembly))
                {
                    MaterializePendingPluginAssembliesFor(type.Assembly);
                    if (s_PluginScriptLocations.TryGetValue(type, out location))
                    {
                        (guid, fileId) = location;
                        return true;
                    }
                }
            }
            guid = null;
            fileId = 0;
            return false;
        }

        /// <summary>The script `(guid, file id)` that holds <paramref name="type"/>: its own C# file's
        /// (file id 11500000) or a plug-in DLL's class; null for a type of neither.</summary>
        internal static (string Guid, long FileId)? ScriptOf(Type type)
        {
            if (type == null) return null;
            if (GuidOfScript(type) is { } guid) return (guid.ToLowerInvariant(), 11500000);
            if (TryGetPluginScriptLocation(type, out var plugin, out var fileId)) return (plugin.ToLowerInvariant(), fileId);
            return null;
        }

        /// <summary>Registers a statically linked assembly with GameDomain so legacy GUID remapping
        /// (such as UnityEngine.UI) and assembly lookups find it on standalone mobile hosts.</summary>
        internal static void RegisterStandaloneAssembly(Assembly assembly)
        {
            if (assembly != null && !s_Assemblies.Contains(assembly))
                s_Assemblies.Add(assembly);
        }

        /// <summary>Registers a statically linked script GUID -> Type mapping on standalone mobile
        /// hosts (such as iOS NativeAOT) directly into GameDomain's script table.</summary>
        internal static void RegisterStandaloneScript(string guid, Type type)
        {
            if (string.IsNullOrEmpty(guid) || type == null) return;
            RegisterStandaloneAssembly(type.Assembly);
            s_ScriptsByGuid[guid] = type;
            s_GuidByScript[type] = guid;
        }

        /// <summary>Indexes all MonoBehaviour/ScriptableObject types of a statically linked plugin
        /// assembly by their Unity MD4 plugin script fileID for standalone mobile hosts.</summary>
        internal static void RegisterStandalonePluginAssembly(string dllGuid, Assembly assembly)
        {
            if (string.IsNullOrEmpty(dllGuid) || assembly == null) return;
            RegisterStandaloneAssembly(assembly);
            string normalizedGuid = dllGuid.ToLowerInvariant();
            Type[] types;
            try { types = assembly.GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = Array.FindAll(e.Types, t => t != null); }
            for (int i = 0; i < types.Length; i++)
            {
                var t = types[i];
                if (t == null || t.IsAbstract || t.IsGenericTypeDefinition) continue;
                if (!typeof(MonoBehaviour).IsAssignableFrom(t) && !typeof(ScriptableObject).IsAssignableFrom(t))
                    continue;
                long fid = PluginScriptFileId(t);
                s_PluginScripts[(normalizedGuid, fid)] = t;
            }
        }

        /// <summary>Temporarily registers plugin DLL script classes for unit tests and restores
        /// the previous entries on dispose.</summary>
        internal static IDisposable RegisterPluginScriptsForTests(string dllGuid, params Type[] types)
        {
            string normalizedGuid = dllGuid.ToLowerInvariant();
            bool hadAssets = s_PluginScriptAssets.TryGetValue(normalizedGuid, out var prevAssets);
            var prevScripts = new List<((string, long) Key, bool Had, Type Prev)>();
            var prevLocations = new List<(Type Key, bool Had, (string, long) Prev)>();
            var assets = new List<(long, Type)>();
            foreach (var type in types)
            {
                if (type == null) continue;
                long fid = PluginScriptFileId(type);
                if (IsPluginScriptAsset(type))
                {
                    assets.Add((fid, type));
                    bool hadLoc = s_PluginScriptLocations.TryGetValue(type, out var prevLoc);
                    prevLocations.Add((type, hadLoc, prevLoc));
                    s_PluginScriptLocations[type] = (normalizedGuid, fid);
                }
                if (IsScriptClass(type))
                {
                    var key = (normalizedGuid, fid);
                    bool hadScript = s_PluginScripts.TryGetValue(key, out var prevScript);
                    prevScripts.Add((key, hadScript, prevScript));
                    AddPluginScript(s_PluginScripts, key, type);
                }
            }
            s_PluginScriptAssets[normalizedGuid] = assets;
            return new PluginScriptTestScope(normalizedGuid, hadAssets, prevAssets, prevScripts, prevLocations);
        }

        sealed class PluginScriptTestScope : IDisposable
        {
            readonly string m_Guid;
            readonly bool m_HadAssets;
            readonly List<(long, Type)> m_PrevAssets;
            readonly List<((string, long) Key, bool Had, Type Prev)> m_PrevScripts;
            readonly List<(Type Key, bool Had, (string, long) Prev)> m_PrevLocations;

            internal PluginScriptTestScope(
                string guid,
                bool hadAssets,
                List<(long, Type)> prevAssets,
                List<((string, long) Key, bool Had, Type Prev)> prevScripts,
                List<(Type Key, bool Had, (string, long) Prev)> prevLocations)
            {
                m_Guid = guid;
                m_HadAssets = hadAssets;
                m_PrevAssets = prevAssets;
                m_PrevScripts = prevScripts;
                m_PrevLocations = prevLocations;
            }

            public void Dispose()
            {
                if (m_HadAssets) s_PluginScriptAssets[m_Guid] = m_PrevAssets;
                else s_PluginScriptAssets.Remove(m_Guid);
                for (int i = m_PrevScripts.Count - 1; i >= 0; i--)
                {
                    var (key, had, prev) = m_PrevScripts[i];
                    if (had) s_PluginScripts[key] = prev;
                    else s_PluginScripts.Remove(key);
                }
                for (int i = m_PrevLocations.Count - 1; i >= 0; i--)
                {
                    var (key, had, prev) = m_PrevLocations[i];
                    if (had) s_PluginScriptLocations[key] = prev;
                    else s_PluginScriptLocations.Remove(key);
                }
            }
        }

        /// <summary>The class a serialized `m_Script` reference names.</summary>
        internal static Type ResolveScript(string guid, long fileId)
        {
            if (guid == null) return null;
            if (fileId == 11500000)
            {
                if (s_ScriptsByGuid.TryGetValue(guid, out var srcType)) return srcType;
                if (ResolvePendingSourceScript(guid) is { } lazySrc) return lazySrc;
            }
            var normGuid = guid.ToLowerInvariant();
            if (s_PluginScripts.TryGetValue((normGuid, fileId), out var type)) return type;
            if (s_PrebakedPluginTypes.TryGetValue((normGuid, fileId), out var prebaked))
            {
                try
                {
                    var direct = prebaked.Assembly.GetType(prebaked.TypeFullName, throwOnError: false, ignoreCase: false);
                    if (direct != null && IsScriptClass(direct))
                    {
                        s_PluginScripts[(normGuid, fileId)] = direct;
                        return direct;
                    }
                }
                catch (Exception)
                {
                    // Base type unavailable; leave uncached.
                }
            }
            if (s_PendingPluginByGuid.TryGetValue(normGuid, out var pendingPlugin)
                && !pendingPlugin.Info.HasPrebakedPluginScripts)
            {
                MaterializePendingPluginAssembly(normGuid);
                if (s_PluginScripts.TryGetValue((normGuid, fileId), out type)) return type;
            }
            if (s_ScriptsByGuid.TryGetValue(guid, out type)) return type;
            if (fileId != 11500000 && ResolvePendingSourceScript(guid) is { } lazyAny) return lazyAny;
            return ResolveLegacy(guid, fileId) ?? EngineScripts.Resolve(guid, fileId);
        }

        /// <summary>Script DLLs Unity replaced by packages, with the release feature that made the
        /// change: references into them (`{fileID: class hash, guid: the DLL's}`) resolve to the same
        /// class in the package's assembly, as the Editor remaps them.</summary>
        static readonly (string Guid, string Assembly, string Feature)[] s_LegacyScriptDlls =
        {
            // UnityEngine.UI.dll of the Editor's UnityExtensions, before uGUI became a package.
            ("f70555f144d8491a825f0804e09c671c", "UnityEngine.UI", "ImplicitUguiReferences"),
            // The same DLL under the GUID it had in the first uGUI releases (4.6, 5.0), which old
            // prefabs still carry.
            ("f5f67c52d1564df4a8936ccd202a3bd8", "UnityEngine.UI", "ImplicitUguiReferences"),
        };

        static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Dictionary<long, Type>> s_LegacyScripts =
            new System.Collections.Concurrent.ConcurrentDictionary<string, Dictionary<long, Type>>(StringComparer.OrdinalIgnoreCase);

        static Type ResolveLegacy(string guid, long fileId)
        {
            foreach (var (legacyGuid, assemblyName, feature) in s_LegacyScriptDlls)
            {
                if (!string.Equals(guid, legacyGuid, StringComparison.OrdinalIgnoreCase)) continue;
                if (!ProjectInfo.Features.Contains(feature)) return null;
                var byFileId = s_LegacyScripts.GetOrAdd(legacyGuid, _ =>
                {
                    var map = new Dictionary<long, Type>();
                    var assembly = Find(assemblyName);
                    if (assembly != null)
                        foreach (var type in SafeTypes(assembly))
                            if (IsScriptClass(type)) AddPluginScript(map, PluginScriptFileId(type), type);
                    return map;
                });
                return byFileId.TryGetValue(fileId, out var found) ? found : null;
            }
            return null;
        }

        internal static Assembly Find(string name)
        {
            foreach (var assembly in s_Assemblies)
                if (assembly.GetName().Name == name) return assembly;
            return null;
        }

        /// <summary>Code of loaded assemblies changed in place (Edit and Continue): reflection-based
        /// caches are rebuilt and behaviours re-register their messages (an added Update runs).</summary>
        internal static void AfterCodeUpdate()
        {
            TypeResolver.ClearCache();
            SerializationRules.ClearCache();
            ScriptMessages.ClearCache();
            Messaging.ClearCaches();
            Physics2DWorld.ClearCaches();
            RuntimeInitializers.ClearDomainCaches();
            EditorHooks.Current.ClearEditorDomainCaches();
            Lifecycle.RefreshRegistrations();
        }

        internal static string GuidOfScript(Type type)
        {
            if (type == null) return null;
            if (s_GuidByScript.TryGetValue(type, out var guid)) return guid;
            if (s_PendingSourceAssemblies.ContainsKey(type.Assembly))
            {
                MaterializePendingSourceAssembly(type.Assembly);
                return s_GuidByScript.TryGetValue(type, out guid) ? guid : null;
            }
            return null;
        }

        /// <summary>Every script file standing for <paramref name="type"/> (a class of several
        /// files of its name has one each), lowercase GUIDs.</summary>
        internal static List<string> ScriptGuidsOf(Type type)
        {
            if (type != null && s_PendingSourceAssemblies.ContainsKey(type.Assembly))
                MaterializePendingSourceAssembly(type.Assembly);
            var guids = new List<string>();
            foreach (var (guid, scripted) in s_ScriptsByGuid)
                if (scripted == type) guids.Add(guid.ToLowerInvariant());
            guids.Sort(StringComparer.Ordinal);
            return guids;
        }

        internal static Type FindTypeByName(string className)
        {
            foreach (var assembly in s_Assemblies)
                foreach (var type in SafeTypes(assembly))
                    if (type.Name == className || type.FullName == className) return type;
            return null;
        }

        /// <summary>Unity's file id of a class in a DLL: the first four bytes of
        /// MD4("s\0\0\0" + namespace + name), little endian. A nested class counts as one without a namespace (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/defaultasset dllScripts.objects).</summary>
        internal static long PluginScriptFileId(Type type) => PluginScriptFileId(type.IsNested ? "" : type.Namespace, type.Name);

        internal static long PluginScriptFileId(string ns, string name)
        {
            string nsPart = ns ?? "";
            string namePart = name ?? "";
            int maxBytes = 4 + Encoding.UTF8.GetMaxByteCount(nsPart.Length + namePart.Length);
            byte[] rented = null;
            Span<byte> buf = maxBytes <= 256 ? stackalloc byte[maxBytes] : (rented = new byte[maxBytes]);
            buf[0] = (byte)'s';
            buf[1] = 0;
            buf[2] = 0;
            buf[3] = 0;
            int n1 = Encoding.UTF8.GetBytes(nsPart, buf.Slice(4));
            int n2 = Encoding.UTF8.GetBytes(namePart, buf.Slice(4 + n1));
            Span<byte> hash = stackalloc byte[16];
            Md4.HashInto(buf.Slice(0, 4 + n1 + n2), hash);
            _ = rented;
            return System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(hash);
        }

        /// <summary>Permanent non-collectible context holding Unity's module facades, generated
        /// helper assemblies and Mono-only framework assemblies, shared across game domain reloads.</summary>
        internal sealed class FacadeLoadContext : AssemblyLoadContext
        {
            string m_FacadeDir;
            HashSet<string> m_FacadeNames;
            Func<string, byte[]> m_ApkFacadeLoader;
            static readonly Assembly s_Engine = typeof(UnityEngine.Object).Assembly;
            /// <summary>Framework assemblies .NET ships only as a thin compatibility facade: the game
            /// gets Mono's full one, which is what it was compiled against.</summary>
            static readonly HashSet<string> s_MonoOnly = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "System.Web" };

            internal FacadeLoadContext(
                string facadeDir,
                IReadOnlyList<string> apkFacadeNames = null,
                Func<string, byte[]> apkFacadeLoader = null) : base("Unbound.Facades", isCollectible: false)
            {
                if (apkFacadeLoader != null)
                    SetAndroidApkFacadeLoader(apkFacadeNames, apkFacadeLoader);
                SetFacadeDir(facadeDir);
                Resolving += ResolveFrameworkAssembly;
            }

            internal void SetFacadeDir(string facadeDir)
            {
                m_FacadeDir = facadeDir;
                if (m_ApkFacadeLoader != null)
                    return;
                if (!string.IsNullOrEmpty(facadeDir) && Directory.Exists(facadeDir))
                {
                    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var file in Directory.EnumerateFiles(facadeDir, "*.dll"))
                        names.Add(Path.GetFileNameWithoutExtension(file));
                    m_FacadeNames = names;
                }
                else
                {
                    m_FacadeNames = null;
                }
            }

            internal void SetAndroidApkFacadeLoader(IReadOnlyList<string> facadeNames, Func<string, byte[]> loader)
            {
                m_ApkFacadeLoader = loader;
                if (loader != null)
                {
                    var names = new HashSet<string>(facadeNames?.Count ?? 0, StringComparer.OrdinalIgnoreCase);
                    if (facadeNames != null)
                    {
                        for (int i = 0; i < facadeNames.Count; i++)
                        {
                            var n = facadeNames[i];
                            if (!string.IsNullOrEmpty(n)) names.Add(n);
                        }
                    }
                    m_FacadeNames = names;
                }
                else
                {
                    m_FacadeNames = null;
                }
            }

            internal bool Handles(string name)
            {
                if (string.IsNullOrEmpty(name)) return false;
                if (GeneratedAssemblies.ContainsKey(name)) return true;
                if (m_FacadeNames != null && m_FacadeNames.Contains(name)) return true;
                if (m_FacadeDir != null && m_FacadeNames == null && File.Exists(Path.Combine(m_FacadeDir, name + ".dll"))) return true;
                if (s_MonoOnly.Contains(name) && !string.IsNullOrEmpty(FrameworkDir)
                    && File.Exists(Path.Combine(FrameworkDir, name + ".dll"))) return true;
                return false;
            }

            internal Assembly TryResolveForGame(AssemblyName assemblyName) =>
                Handles(assemblyName.Name) ? LoadFromAssemblyName(assemblyName) : null;

            internal Assembly ResolveFrameworkFallback(AssemblyName assemblyName)
            {
                if (string.IsNullOrEmpty(FrameworkDir)) return null;
                var path = Path.Combine(FrameworkDir, assemblyName.Name + ".dll");
                return File.Exists(path) ? LoadFromFile(this, path) : null;
            }

            static Assembly ResolveFrameworkAssembly(AssemblyLoadContext context, AssemblyName assemblyName)
            {
                if (string.IsNullOrEmpty(FrameworkDir)) return null;
                var path = Path.Combine(FrameworkDir, assemblyName.Name + ".dll");
                return File.Exists(path) ? LoadFromFile(context, path) : null;
            }

            protected override Assembly Load(AssemblyName assemblyName)
            {
                var name = assemblyName.Name;
                if (name == s_Engine.GetName().Name) return s_Engine;
                if (EditorHooks.Current.EditorAssembly is { } editorAsm && name == editorAsm.GetName().Name) return editorAsm;
                if (GeneratedAssemblies.TryGetValue(name, out var generate))
                    return LoadGeneratedAssembly(name, generate);
                if (m_ApkFacadeLoader != null)
                {
                    if (m_FacadeNames != null && m_FacadeNames.Contains(name))
                    {
                        var apkBytes = m_ApkFacadeLoader(name);
                        if (apkBytes != null && apkBytes.Length > 0)
                        {
                            using var ms = new MemoryStream(apkBytes, writable: false);
                            return LoadFromStream(ms);
                        }
                    }
                }
                else if (m_FacadeDir != null && (m_FacadeNames == null || m_FacadeNames.Contains(name)))
                {
                    var facade = Path.Combine(m_FacadeDir, name + ".dll");
                    if (File.Exists(facade)) return LoadFromFile(this, facade, pdbPath: null, pdbPreResolved: true, out _);
                }
                if (s_MonoOnly.Contains(name) && !string.IsNullOrEmpty(FrameworkDir))
                {
                    var framework = Path.Combine(FrameworkDir, name + ".dll");
                    if (File.Exists(framework)) return LoadFromFile(this, framework);
                }
                return null;
            }

            /// <summary>A generated assembly, from Library/Unbound/AdaptedAssemblies like adapted ones.</summary>
            Assembly LoadGeneratedAssembly(string name, Func<byte[]> generate)
            {
                var adapted = ProjectInfo.UnboundPath("AdaptedAssemblies");
                var record = Path.Combine(adapted, "inputs", GameLoadContext.Hash(System.Text.Encoding.UTF8.GetBytes(name), "generated|" + ImageFilterVersion + "|" + PeImage.Version));
                string path = File.Exists(record) ? File.ReadAllText(record) : null;
                if (path == null || !File.Exists(path))
                {
                    var image = generate();
                    path = Path.Combine(adapted, GameLoadContext.Hash(image, ""), name + ".dll");
                    if (!File.Exists(path)) GameLoadContext.WriteAtomically(path, image);
                    GameLoadContext.WriteAtomically(record, System.Text.Encoding.UTF8.GetBytes(path));
                }
                return LoadFromFile(this, path);
            }
        }

        internal sealed class GameLoadContext : AssemblyLoadContext
        {
            readonly FacadeLoadContext m_Facades;
            readonly Dictionary<string, GameAssembly> m_ByName = new Dictionary<string, GameAssembly>(StringComparer.OrdinalIgnoreCase);
            readonly Dictionary<GameAssembly, AssemblyName> m_Identities;
            readonly Dictionary<GameAssembly, ResolvedAssemblyCache> m_Resolved;
            volatile bool m_Unloading;
            static readonly Assembly s_Engine = typeof(UnityEngine.Object).Assembly;

            internal GameLoadContext(string name, FacadeLoadContext facades, IReadOnlyList<GameAssembly> assemblies, bool isCollectible,
                Dictionary<GameAssembly, AssemblyName> identities = null,
                Dictionary<GameAssembly, ResolvedAssemblyCache> resolved = null)
                : base(name, isCollectible: isCollectible)
            {
                m_Facades = facades;
                m_Identities = identities;
                m_Resolved = resolved;
                foreach (var pair in BoundByName(assemblies, identities)) m_ByName[pair.Key] = pair.Value;
                Resolving += (_, assemblyName) => m_Facades?.ResolveFrameworkFallback(assemblyName);
            }

            /// <summary>The assembly each name binds to: of plugin copies that declare one name
            /// the highest version, also for assemblies that compiled against another copy
            /// (Unity 6000.0.71f1, tests/projects/compilesetup <c>plugins.alias.*</c>); of the
            /// same version the first listed (unmeasured).</summary>
            internal static Dictionary<string, GameAssembly> BoundByName(IReadOnlyList<GameAssembly> assemblies) =>
                BoundByName(assemblies, null);

            static Dictionary<string, GameAssembly> BoundByName(IReadOnlyList<GameAssembly> assemblies, Dictionary<GameAssembly, AssemblyName> identities)
            {
                var bound = new Dictionary<string, GameAssembly>(StringComparer.OrdinalIgnoreCase);
                var versions = new Dictionary<string, Version>(StringComparer.OrdinalIgnoreCase);
                foreach (var a in assemblies)
                {
                    var identity = identities != null && identities.TryGetValue(a, out var cached) ? cached : ReadIdentity(a);
                    var name = identity?.Name ?? a.Name;
                    var version = identity?.Version ?? new Version();
                    // Among plugin copies the highest version (the first of equal ones); otherwise
                    // (a script assembly) the last listed, as before plugins had versions here.
                    if (bound.TryGetValue(name, out var have) && have.PluginGuid != null && a.PluginGuid != null
                        && version <= versions[name]) continue;
                    bound[name] = a;
                    versions[name] = version;
                }
                return bound;
            }

            /// <summary>Whether <paramref name="a"/> is the copy its name binds to.</summary>
            internal bool Binds(GameAssembly a)
            {
                var name = m_Identities != null && m_Identities.TryGetValue(a, out var id) && id?.Name != null
                    ? id.Name
                    : IdentityName(a);
                return m_ByName.TryGetValue(name, out var bound) && ReferenceEquals(bound, a);
            }

            /// <summary>The name an assembly is bound by: its own (a plugin DLL's file can be named
            /// otherwise, `log4netPlastic.dll` holding `log4net`), as Unity binds plugins.</summary>
            internal static string IdentityName(GameAssembly a) => ReadIdentity(a)?.Name ?? a.Name;

            internal static AssemblyName ReadIdentity(GameAssembly a)
            {
                if (a.Dll == null || !File.Exists(a.Dll)) return null;
                try
                {
                    return AssemblyName.GetAssemblyName(a.Dll);
                }
                catch (Exception)
                {
                    return null;
                }
            }

            internal bool Has(string name) => name != null && m_ByName.ContainsKey(name);

            internal void BeginUnload()
            {
                lock (m_LoadLock) m_Unloading = true;
                Unload();
            }

            protected override Assembly Load(AssemblyName assemblyName)
            {
                if (m_Unloading) return null;
                var name = assemblyName.Name;
                if (name == s_Engine.GetName().Name) return s_Engine;
                if (EditorHooks.Current.EditorAssembly is { } editorAsm && name == editorAsm.GetName().Name) return editorAsm;
                if (m_ByName.TryGetValue(name, out var game))
                    return LoadGameAssembly(game);
                if (m_Facades?.TryResolveForGame(assemblyName) is { } shared)
                    return shared;
                return null; // the default context: the class library and Unbound's own assemblies
            }

            /// <summary>P/Invokes bind to the project's native plugins the Editor loads on this
            /// machine (see the PluginImporter's Editor OS/CPU settings); others fail when called,
            /// with DllNotFoundException, as in the Editor.</summary>
            /// <summary>
            /// Loads from a file, as Unity does, so <c>Assembly.Location</c> names one (code
            /// compares it with asset paths): the assembly's own file when Unbound keeps its image
            /// as it is, otherwise the adapted image saved under Library/Unbound/AdaptedAssemblies.
            /// </summary>
            readonly object m_LoadLock = new object();

            Assembly LoadGameAssembly(GameAssembly game)
            {
                lock (m_LoadLock)
                {
                    if (m_Unloading) return null;
                    return LoadGameAssemblyLocked(game);
                }
            }

            internal void PrewarmAdaptedAssemblies(IReadOnlyList<GameAssembly> loadable)
            {
                var pending = new List<GameAssembly>();
                foreach (var a in loadable)
                {
                    if (!Binds(a)) continue;
                    if (string.IsNullOrEmpty(a.Dll) || !File.Exists(a.Dll)) continue;
                    if (m_Resolved != null && m_Resolved.TryGetValue(a, out var res)
                        && res.AdaptedPath != null
                        && (res.AdaptedPath.Length == 0 || File.Exists(res.AdaptedPath)))
                        continue;
                    pending.Add(a);
                }
                if (pending.Count < 2) return;
                var options = new System.Threading.Tasks.ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount),
                };
                System.Threading.Tasks.Parallel.ForEach(pending, options, game =>
                {
                    try { EnsureAdapted(game); }
                    catch (Exception)
                    {
                        // Deferred to the normal sequential LoadGameAssemblyLocked path so any
                        // load error is reported identically per assembly.
                    }
                });
            }

            string EnsureAdapted(GameAssembly game)
            {
                ResolvedAssemblyCache resolved = null;
                m_Resolved?.TryGetValue(game, out resolved);
                if (resolved != null && resolved.AdaptedPath != null
                    && (resolved.AdaptedPath.Length == 0 || File.Exists(resolved.AdaptedPath)))
                {
                    return resolved.AdaptedPath;
                }
                var original = File.ReadAllBytes(game.Dll);
                var contentHash = Hash(original, "");
                // Adapting is slow (most assemblies are read and rewritten): the outcome is cached
                // under the input's hash plus the filters' version.
                var adapted = ProjectInfo.UnboundPath("AdaptedAssemblies");
                List<(string FullPath, long Length, long LastWriteTicks)> depStamps = null;
                string depSalt = "";
                if (game.PluginGuid != null)
                {
                    depSalt = "|" + Dependencies(original, out depStamps);
                }
                var key = Hash(original, Path.GetFileName(game.Dll) + "|" + AdaptedManifest.EffectiveFilterKey() + "|" + PeImage.Version + depSalt);
                var record = Path.Combine(adapted, "inputs", key);
                var path = File.Exists(record) ? File.ReadAllText(record) : null;
                if (path == null || (path.Length > 0 && !File.Exists(path)))
                {
                    var image = PeImage.MakePortable(original);
                    var pdbBytes = game.Pdb != null && File.Exists(game.Pdb) ? File.ReadAllBytes(game.Pdb) : null;
                    using var adapting = new PluginScope(game.PluginGuid != null);
                    if (ImageFilter != null) (image, pdbBytes) = ImageFilter(image, pdbBytes);
                    // Script assemblies load from a file named as Unity names it (the Test Framework
                    // matches Assembly.Location's file name with the compiled assemblies').
                    var fileName = game.PluginGuid == null ? game.Name + ".dll" : Path.GetFileName(game.Dll);
                    path = ReferenceEquals(image, original) && fileName == Path.GetFileName(game.Dll)
                        ? "" : Path.Combine(adapted, Hash(image, ""), fileName);
                    if (path.Length > 0 && !File.Exists(path))
                    {
                        // The PDB goes under the name the image's debug directory gives, where
                        // the runtime looks for it: stack traces then show the game's lines.
                        var pdbName = pdbBytes == null ? null : PeImage.PdbName(image);
                        if (pdbName != null) WriteAtomically(Path.Combine(Path.GetDirectoryName(path), pdbName), pdbBytes);
                        WriteAtomically(path, image);
                    }
                    WriteAtomically(record, System.Text.Encoding.UTF8.GetBytes(path));
                }
                if (resolved != null)
                {
                    resolved.AdaptedPath = path;
                    resolved.ContentHash = contentHash;
                    resolved.DependencyStamps = depStamps;
                }
                return path;
            }

            Assembly LoadGameAssemblyLocked(GameAssembly game)
            {
                if (ProjectInfo.IsAndroidPlayer && ImageFilter == null)
                {
                    Assembly direct;
                    bool noPdb = string.IsNullOrEmpty(game.Pdb);
                    try
                    {
                        direct = LoadFromFile(this, game.Dll, pdbPath: game.Pdb, pdbPreResolved: noPdb, out _);
                    }
                    catch (Exception ex) when (ex is BadImageFormatException or FileLoadException)
                    {
                        var raw = File.ReadAllBytes(game.Dll);
                        var portable = PeImage.MakePortable(raw);
                        if (ReferenceEquals(portable, raw)) throw;
                        using var ms = new MemoryStream(portable, writable: false);
                        direct = LoadFromStreamWithPdb(this, ms, Path.GetFullPath(game.Dll), game.Pdb,
                            pdbPreResolved: noPdb, out _);
                    }
                    if (ShownFileOf(game, game.Dll) is string shownDirect) Show(direct, shownDirect);
                    return direct;
                }
                ResolvedAssemblyCache resolved = null;
                m_Resolved?.TryGetValue(game, out resolved);
                var path = EnsureAdapted(game);
                var file = path.Length == 0 ? game.Dll : path;
                Assembly loaded;
                if (resolved != null && resolved.PdbResolved)
                {
                    loaded = LoadFromFile(this, file, pdbPath: resolved.ResolvedPdbPath, pdbPreResolved: true, out _);
                }
                else
                {
                    string explicitPdb = path.Length == 0 ? game.Pdb : null;
                    loaded = LoadFromFile(this, file, pdbPath: explicitPdb, pdbPreResolved: false, out var foundPdb);
                    if (resolved != null)
                    {
                        resolved.ResolvedPdbPath = foundPdb;
                        resolved.PdbResolved = true;
                    }
                }
                // The image loaded is Unbound's: the game sees a plugin's own file, a script
                // assembly's file where the Editor compiles it.
                if (ShownFileOf(game, file) is string shown) Show(loaded, shown);
                return loaded;
            }

            readonly System.Collections.Concurrent.ConcurrentDictionary<string, (List<string> Referenced, string Hash, string FullPath, long Length, long LastWriteTicks)> m_DependencyInfo =
                new System.Collections.Concurrent.ConcurrentDictionary<string, (List<string>, string, string, long, long)>(StringComparer.OrdinalIgnoreCase);

            /// <summary>The game assemblies an image references, directly or not, with their contents'
            /// hashes: what a plugin's adapted image also depends on.</summary>
            string Dependencies(byte[] image, out List<(string FullPath, long Length, long LastWriteTicks)> stamps)
            {
                var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                var pending = new Stack<IEnumerable<string>>();
                pending.Push(ReferencedNames(image));
                while (pending.Count > 0)
                    foreach (var name in pending.Pop())
                        if (m_ByName.TryGetValue(name, out var dependency) && dependency.Dll != null && File.Exists(dependency.Dll) && names.Add(name))
                        {
                            // Each dependency's references and content hash are read once per load.
                            var info = m_DependencyInfo.GetOrAdd(name, _ =>
                            {
                                TryStatFile(dependency.Dll, out var depFullPath, out var depLen, out var depTicks);
                                var bytes = File.ReadAllBytes(dependency.Dll);
                                return (ReferencedNames(bytes).ToList(), Hash(bytes, ""), depFullPath ?? dependency.Dll, depLen, depTicks);
                            });
                            pending.Push(info.Referenced);
                        }
                var text = new StringBuilder();
                stamps = names.Count > 0 ? new List<(string, long, long)>(names.Count) : null;
                foreach (var name in names)
                {
                    var info = m_DependencyInfo[name];
                    text.Append(name).Append('=').Append(info.Hash).Append(';');
                    stamps.Add((info.FullPath, info.Length, info.LastWriteTicks));
                }
                return text.ToString();
            }

            static IEnumerable<string> ReferencedNames(byte[] image)
            {
                try
                {
                    using var pe = new System.Reflection.PortableExecutable.PEReader(new MemoryStream(image));
                    if (!pe.HasMetadata) return Array.Empty<string>();
                    var reader = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
                    return reader.AssemblyReferences.Select(h => reader.GetString(reader.GetAssemblyReference(h).Name)).ToList();
                }
                catch (BadImageFormatException)
                {
                    return Array.Empty<string>();
                }
            }

            internal static string Hash(byte[] data, string salt)
            {
                if (ProjectInfo.IsAndroidPlayer)
                {
                    // Android ships BoringSSL rather than desktop OpenSSL; compute a deterministic
                    // 128-bit FNV-1a digest in managed code without invoking native libssl.
                    ulong h1 = 14695981039346656037UL;
                    ulong h2 = 1099511628211UL ^ 0x9e3779b97f4a7c15UL;
                    for (int i = 0; i < data.Length; i++)
                    {
                        byte b = data[i];
                        h1 = (h1 ^ b) * 1099511628211UL;
                        h2 = (h2 ^ (ulong)(b + i)) * 0x100000001b3UL;
                    }
                    if (!string.IsNullOrEmpty(salt))
                    {
                        foreach (char ch in salt)
                        {
                            h1 = (h1 ^ ch) * 1099511628211UL;
                            h2 = (h2 ^ (ulong)(ch * 31)) * 0x100000001b3UL;
                        }
                    }
                    return h1.ToString("X16") + h2.ToString("X16");
                }
                using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
                hash.AppendData(data);
                hash.AppendData(System.Text.Encoding.UTF8.GetBytes(salt));
                return Convert.ToHexString(hash.GetHashAndReset()).Substring(0, 32);
            }

            internal static void WriteAtomically(string path, byte[] data)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                var temp = path + "." + Environment.ProcessId + "." + Environment.CurrentManagedThreadId + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllBytes(temp, data);
                File.Move(temp, path, overwrite: true);
            }

            protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
            {
                var wanted = NativeName(unmanagedDllName);
                foreach (var path in NativePlugins)
                    if (NativeName(NativePluginName(path)) == wanted)
                    {
                        var library = LoadUnmanagedDllFromPath(path);
                        Unbound.Runtime.NativePlugins.Loaded(library);
                        return library;
                    }
                if (ProjectInfo.IsAndroidPlayer)
                {
                    if (System.Runtime.InteropServices.NativeLibrary.TryLoad(unmanagedDllName, out var direct)) return direct;
                    if (System.Runtime.InteropServices.NativeLibrary.TryLoad("lib" + wanted + ".so", out var prefixed)) return prefixed;
                }
                return IntPtr.Zero;
            }

            /// <summary>"libfoo.so", "foo.so", "foo.bundle", "libfoo.dylib", "foo" and "libfoo" name
            /// the same library.</summary>
            static string NativeName(string name)
            {
                if (name.EndsWith(".so", StringComparison.Ordinal)) name = name.Substring(0, name.Length - 3);
                else if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4);
                else if (name.EndsWith(".dylib", StringComparison.Ordinal)) name = name.Substring(0, name.Length - 6);
                else if (name.EndsWith(".bundle", StringComparison.Ordinal)) name = name.Substring(0, name.Length - 7);
                if (name.StartsWith("lib", StringComparison.Ordinal)) name = name.Substring(3);
                return name;
            }
        }
    }

    /// <summary>
    /// Mono ignores the 32-bit flags of IL-only assemblies; CoreCLR refuses them in a 64-bit process.
    /// Plugins built for 32-bit-preferred .NET Framework (Firebase's) are pure IL, so the flags are
    /// cleared in the image before it is loaded.
    /// Mono also ignores the machine of an IL-only PE32+ image, so a plugin built with
    /// PlatformTarget x64 loads in the Editor on Apple silicon; CoreCLR loads such an image only on
    /// the CPU it names, so its machine becomes this process's.
    /// </summary>
    internal static class PeImage
    {
        /// <summary>Part of the adapted-image cache key: what <see cref="MakePortable"/> does here
        /// (it depends on the process's CPU).</summary>
        internal static readonly string Version = "2-" + System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture;
        const ushort MachineAmd64 = 0x8664;
        const ushort MachineArm64 = 0xAA64;
        const int ComImageFlagsILOnly = 0x1;
        const int ComImageFlags32BitRequired = 0x2;
        const int ComImageFlags32BitPreferred = 0x20000;

        /// <summary>Whether the PE image at <paramref name="path"/> carries
        /// <c>System.Runtime.CompilerServices.ReferenceAssemblyAttribute</c> (metadata-only
        /// reference assembly).</summary>
        internal static bool IsReferenceAssembly(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            try
            {
                using var stream = File.OpenRead(path);
                using var pe = new System.Reflection.PortableExecutable.PEReader(stream);
                if (!pe.HasMetadata) return false;
                var reader = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
                if (!reader.IsAssembly) return false;
                foreach (var handle in reader.GetAssemblyDefinition().GetCustomAttributes())
                {
                    var attr = reader.GetCustomAttribute(handle);
                    string attrNs = null, attrName = null;
                    if (attr.Constructor.Kind == System.Reflection.Metadata.HandleKind.MemberReference)
                    {
                        var mr = reader.GetMemberReference((System.Reflection.Metadata.MemberReferenceHandle)attr.Constructor);
                        if (mr.Parent.Kind == System.Reflection.Metadata.HandleKind.TypeReference)
                        {
                            var tr = reader.GetTypeReference((System.Reflection.Metadata.TypeReferenceHandle)mr.Parent);
                            attrNs = reader.GetString(tr.Namespace);
                            attrName = reader.GetString(tr.Name);
                        }
                        else if (mr.Parent.Kind == System.Reflection.Metadata.HandleKind.TypeDefinition)
                        {
                            var td = reader.GetTypeDefinition((System.Reflection.Metadata.TypeDefinitionHandle)mr.Parent);
                            attrNs = reader.GetString(td.Namespace);
                            attrName = reader.GetString(td.Name);
                        }
                    }
                    else if (attr.Constructor.Kind == System.Reflection.Metadata.HandleKind.MethodDefinition)
                    {
                        var md = reader.GetMethodDefinition((System.Reflection.Metadata.MethodDefinitionHandle)attr.Constructor);
                        var td = reader.GetTypeDefinition(md.GetDeclaringType());
                        attrNs = reader.GetString(td.Namespace);
                        attrName = reader.GetString(td.Name);
                    }
                    if (attrNs == "System.Runtime.CompilerServices" && attrName == "ReferenceAssemblyAttribute")
                        return true;
                }
            }
            catch (Exception) { }
            return false;
        }

        /// <summary>The file name of the PDB the image's CodeView debug entry names; null when it
        /// names none.</summary>
        internal static string PdbName(byte[] image)
        {
            using var stream = new MemoryStream(image);
            return PdbName(stream);
        }

        /// <summary>The file name of the PDB the stream's CodeView debug entry names; null when it
        /// names none. Leaves <paramref name="stream"/> open.</summary>
        internal static string PdbName(Stream stream)
        {
            try
            {
                using var pe = new System.Reflection.PortableExecutable.PEReader(stream, System.Reflection.PortableExecutable.PEStreamOptions.LeaveOpen);
                foreach (var entry in pe.ReadDebugDirectory())
                {
                    if (entry.Type != System.Reflection.PortableExecutable.DebugDirectoryEntryType.CodeView) continue;
                    var name = Path.GetFileName(pe.ReadCodeViewDebugDirectoryData(entry).Path);
                    return string.IsNullOrEmpty(name) ? null : name;
                }
            }
            catch (Exception) { }
            return null;
        }

        internal static byte[] MakePortable(byte[] image)
        {
            try
            {
                int pe = BitConverter.ToInt32(image, 0x3c);
                if (image.Length < pe + 24 || image[pe] != 'P' || image[pe + 1] != 'E') return image;
                int optional = pe + 24;
                ushort magic = BitConverter.ToUInt16(image, optional);
                int dataDirectories = optional + (magic == 0x20b ? 112 : 96);
                int cliRva = BitConverter.ToInt32(image, dataDirectories + 14 * 8);
                if (cliRva == 0) return image;
                int cliOffset = RvaToOffset(image, pe, cliRva);
                if (cliOffset < 0) return image;
                int flagsOffset = cliOffset + 16;
                int flags = BitConverter.ToInt32(image, flagsOffset);
                if ((flags & ComImageFlagsILOnly) == 0) return image;
                int cleared = flags & ~(ComImageFlags32BitRequired | ComImageFlags32BitPreferred);
                ushort machine = BitConverter.ToUInt16(image, pe + 4);
                ushort wanted = machine;
                // ReadyToRun code (a ManagedNativeHeader) is for the CPU it names: such images keep it.
                bool readyToRun = BitConverter.ToInt32(image, cliOffset + 64) != 0;
                if (magic == 0x20b && !readyToRun && (machine == MachineAmd64 || machine == MachineArm64))
                    wanted = NativeMachine() ?? machine;
                if (cleared == flags && wanted == machine) return image;
                var copy = (byte[])image.Clone();
                BitConverter.GetBytes(cleared).CopyTo(copy, flagsOffset);
                BitConverter.GetBytes(wanted).CopyTo(copy, pe + 4);
                return copy;
            }
            catch (Exception)
            {
                return image;
            }
        }

        static ushort? NativeMachine() => System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture switch
        {
            System.Runtime.InteropServices.Architecture.X64 => MachineAmd64,
            System.Runtime.InteropServices.Architecture.Arm64 => MachineArm64,
            _ => null,
        };

        static int RvaToOffset(byte[] image, int pe, int rva)
        {
            int sections = BitConverter.ToUInt16(image, pe + 6);
            int optionalSize = BitConverter.ToUInt16(image, pe + 20);
            int table = pe + 24 + optionalSize;
            for (int i = 0; i < sections; i++)
            {
                int s = table + i * 40;
                int virtualSize = BitConverter.ToInt32(image, s + 8);
                int virtualAddress = BitConverter.ToInt32(image, s + 12);
                int rawSize = BitConverter.ToInt32(image, s + 16);
                int rawPointer = BitConverter.ToInt32(image, s + 20);
                if (rva >= virtualAddress && rva < virtualAddress + Math.Max(virtualSize, rawSize))
                    return rva - virtualAddress + rawPointer;
            }
            return -1;
        }
    }

    /// <summary>Script classes Unbound implements itself (engine-side MonoBehaviours of packages are
    /// compiled from source and resolve like any script).</summary>
    internal static class EngineScripts
    {
        /// <summary>The MonoScripts of `unity default resources` (`{fileID, guid 0000...e000}`) that
        /// name engine classes, as Unity 6000.0's resources list them.</summary>
        static readonly Dictionary<long, string> s_DefaultResources = new Dictionary<long, string>
        {
            [11993] = "UnityEngine.UIElements.TemplateAsset",
            [11995] = "UnityEngine.UIElements.VisualTreeAsset",
            [11998] = "UnityEngine.UIElements.StyleSheet",
            [12001] = "UnityEngine.GUISkin",
            [13312] = "UnityEngine.Tilemaps.Tile",
            [13313] = "UnityEngine.Tilemaps.TileBase",
            [19000] = "UnityEngine.TextCore.Text.TextSettings",
            [19001] = "UnityEngine.TextCore.Text.FontAsset",
            [19002] = "UnityEngine.TextCore.Text.SpriteAsset",
            [19003] = "UnityEngine.TextCore.Text.TextColorGradient",
            [19004] = "UnityEngine.TextCore.Text.TextStyleSheet",
            [19100] = "UnityEngine.UIElements.VectorImage",
            [19101] = "UnityEngine.UIElements.PanelSettings",
            [19102] = "UnityEngine.UIElements.UIDocument",
            [19103] = "UnityEngine.UIElements.PanelTextSettings",
            [19104] = "UnityEngine.UIElements.UIRenderer",
            [19105] = "UnityEngine.UIElements.InputSystem.InputSystemEventSystem",
            [19202] = "UnityEngine.UIElements.ThemeStyleSheet",
            // The Editor's own built-in ScriptableObject assets and scripted importers.
            [12323] = "UnityEditor.ColorPresetLibrary",
            [12385] = "UnityEditor.UIElements.StyleSheets.StyleSheetImporter",
            [12388] = "UnityEditor.UIElements.StyleSheets.ThemeStyleSheetImporter",
            [12405] = "UnityEditor.SpeedTree.Importer.SpeedTree9Importer",
            [13804] = "UnityEditor.UIElements.UIElementsViewImporter",
            [13966] = "UnityEditor.SceneTemplate.SceneTemplateAsset",
        };

        /// <summary>MonoScripts of `unity default resources` that name Editor classes Unbound does
        /// not load, by the class they name.</summary>
        static readonly Dictionary<long, string> s_EditorOnly = new Dictionary<long, string>
        {
            // The Tree Creator's tree data, a sub-asset of every Tree Creator prefab.
            [12106] = "TreeEditor.TreeData",
        };

        const string DefaultResourcesGuid = BuiltinShaders.DefaultGuid;

        /// <summary>The Editor class a default-resources script names that Unbound does not load,
        /// or null.</summary>
        internal static string EditorOnlyClass(string guid, long fileId) =>
            string.Equals(guid, DefaultResourcesGuid, StringComparison.OrdinalIgnoreCase) && s_EditorOnly.TryGetValue(fileId, out var name) ? name : null;

        static bool IsBuiltinUiToolkitFileId(long fileId) => fileId is 12385 or 12388 or 13804;

        internal static Type Resolve(string guid, long fileId)
        {
            if (!string.Equals(guid, DefaultResourcesGuid, StringComparison.OrdinalIgnoreCase)) return null;
            if (IsBuiltinUiToolkitFileId(fileId) && !Compat.UiToolkitScriptedImportersMeasured) return null;
            if (!s_DefaultResources.TryGetValue(fileId, out var name)) return null;
            return typeof(EngineScripts).Assembly.GetType(name) ?? EditorHooks.Current.EditorAssembly?.GetType(name);
        }

        /// <summary>The built-in default-resources script reference for an engine class, or null.</summary>
        internal static (string Guid, long FileId)? ScriptOf(Type type)
        {
            if (type == null || (type.Assembly != typeof(EngineScripts).Assembly && type.Assembly != EditorHooks.Current.EditorAssembly)) return null;
            var fullName = type.FullName;
            foreach (var pair in s_DefaultResources)
                if (pair.Value == fullName)
                {
                    if (IsBuiltinUiToolkitFileId(pair.Key) && !Compat.UiToolkitScriptedImportersMeasured) return null;
                    return (DefaultResourcesGuid, pair.Key);
                }
            return null;
        }
    }

    /// <summary>MD4 (RFC 1320), which Unity uses for script file ids of DLL classes.</summary>
    internal static class Md4
    {
        static readonly int[] s_Shift1 = { 3, 7, 11, 19 };
        static readonly int[] s_Shift2 = { 3, 5, 9, 13 };
        static readonly int[] s_Order2 = { 0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15 };
        static readonly int[] s_Shift3 = { 3, 9, 11, 15 };
        static readonly int[] s_Order3 = { 0, 8, 4, 12, 2, 10, 6, 14, 1, 9, 5, 13, 3, 11, 7, 15 };

        internal static byte[] Hash(byte[] input)
        {
            var result = new byte[16];
            HashInto(input, result);
            return result;
        }

        internal static void HashInto(ReadOnlySpan<byte> input, Span<byte> output)
        {
            uint a = 0x67452301, b = 0xefcdab89, c = 0x98badcfe, d = 0x10325476;
            long bitLength = (long)input.Length * 8;
            int paddedLength = ((input.Length + 8) / 64 + 1) * 64;
            byte[] rented = null;
            Span<byte> message = paddedLength <= 512
                ? stackalloc byte[paddedLength]
                : (rented = new byte[paddedLength]);
            message.Clear();
            input.CopyTo(message);
            message[input.Length] = 0x80;
            for (int i = 0; i < 8; i++) message[paddedLength - 8 + i] = (byte)(bitLength >> (8 * i));
            Span<uint> x = stackalloc uint[16];
            for (int block = 0; block < paddedLength; block += 64)
            {
                for (int i = 0; i < 16; i++)
                    x[i] = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(message.Slice(block + i * 4, 4));
                uint aa = a, bb = b, cc = c, dd = d;
                static uint F(uint x1, uint y, uint z) => (x1 & y) | (~x1 & z);
                static uint G(uint x1, uint y, uint z) => (x1 & y) | (x1 & z) | (y & z);
                static uint H(uint x1, uint y, uint z) => x1 ^ y ^ z;
                static uint Rot(uint v, int s) => (v << s) | (v >> (32 - s));
                for (int i = 0; i < 16; i++)
                {
                    uint t = a + F(b, c, d) + x[i];
                    a = d; d = c; c = b; b = Rot(t, s_Shift1[i & 3]);
                }
                for (int i = 0; i < 16; i++)
                {
                    uint t = a + G(b, c, d) + x[s_Order2[i]] + 0x5a827999;
                    a = d; d = c; c = b; b = Rot(t, s_Shift2[i & 3]);
                }
                for (int i = 0; i < 16; i++)
                {
                    uint t = a + H(b, c, d) + x[s_Order3[i]] + 0x6ed9eba1;
                    a = d; d = c; c = b; b = Rot(t, s_Shift3[i & 3]);
                }
                a += aa; b += bb; c += cc; d += dd;
            }
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(0, 4), a);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(4, 4), b);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(8, 4), c);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(12, 4), d);
            _ = rented;
        }
    }
}

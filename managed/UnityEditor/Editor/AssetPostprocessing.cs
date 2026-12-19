using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.Json;
using Unbound.Runtime;
using UnityEditor.AssetImporters;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityEditor
{
    /// <summary>
    /// The Editor's import pass for <see cref="AssetPostprocessor"/>s (matches the Unity
    /// 6000.0.71f1 Editor, tests/projects/assetpostprocessors). Unbound has no import of the opened
    /// project: the textures, models and audio clips it imports get their preprocessors
    /// (OnPreprocessAsset, then OnPreprocessTexture, OnPreprocessModel and OnPreprocessAnimation,
    /// or OnPreprocessAudio) once per session before their import (models as the editor domain
    /// loads, the others as they first load), and the settings they set are what the asset imports
    /// with (the Editor writes them into the .meta; Unbound writes no authored file and keeps them in
    /// memory, part of the import cache's key). Prefabs are imported when postprocessors change
    /// prefab imports (OnPostprocessPrefab): each gets OnPreprocessAsset then. A text asset (the
    /// TextScriptImporter's) gets OnPreprocessAsset as it first loads, and again before each import
    /// of it (tests/projects/refreshchanged). Assets of other kinds (native-format assets, fonts,
    /// shaders, package manifests: unmeasured) get no OnPreprocessAsset. The postprocessors of a
    /// texture, its sprites, a cubemap and an audio clip run when the asset loads, on its objects;
    /// a model's and a prefab's as it loads or a scene first expands it
    /// (<see cref="HierarchyPostprocessing"/>). Every callback of an asset's import is called on
    /// one postprocessor per class (<see cref="ImportSession"/>). Postprocessors run by increasing
    /// <see cref="AssetPostprocessor.GetPostprocessOrder"/>, then class name;
    /// OnPostprocessAllAssets runs in its own order (<see cref="Ordered"/>). The domain load at a
    /// session's start calls it with what the project's import found
    /// (<see cref="ProjectImports"/>: every asset at a project's first open), every other load of
    /// the editor domain with no assets, both with <c>didDomainReload</c> true.
    /// </summary>
    internal static class AssetPostprocessing
    {
        const string AllAssets = "OnPostprocessAllAssets";

        /// <summary>The callbacks Unbound does not run yet (<see cref="ScriptMessages.NotSent"/>,
        /// which <c>unbound doctor</c> lists too): asset bundle name changes. Each postprocessor
        /// declaring one is reported once as the editor domain loads. SpeedTree 7 (<c>.spm</c>)
        /// and 8 (<c>.st</c>) imports send <c>OnPreprocessSpeedTree</c> and
        /// <c>OnPostprocessSpeedTree</c>.</summary>
        internal static readonly string[] Unsupported =
        {
            "OnPostprocessAssetbundleNameChanged",
        };

        static void ReportUnsupported() => ReportUnsupported(PostprocessorTypes());

        /// <summary>Reports, once each, the not-sent callbacks the postprocessors declare.</summary>
        internal static void ReportUnsupported(IEnumerable<Type> postprocessors)
        {
            foreach (var type in postprocessors) ScriptMessages.WarnNotSent(type);
        }

        static int s_PostprocessorTypesGeneration = -1;
        static int s_PostprocessorTypesAssemblyCount = -1;
        static List<Type> s_PostprocessorTypes;

        internal static void ClearDomainCaches()
        {
            s_PostprocessorTypes = null;
            s_PostprocessorTypesGeneration = -1;
            s_PostprocessorTypesAssemblyCount = -1;
        }

        /// <summary>Seeds both the concrete <see cref="AssetPostprocessor"/> type list and per-assembly
        /// <c>OnPostprocessAllAssets</c> callbacks from the unified domain reflection pass.</summary>
        internal static void SeedFromDomainScan(
            int generation,
            int assemblyCount,
            List<Type> postprocessorTypes,
            (Assembly Assembly, MethodInfo[] Callbacks)[] callbacksByAssembly)
        {
            s_PostprocessorTypes = postprocessorTypes;
            s_PostprocessorTypesGeneration = generation;
            s_PostprocessorTypesAssemblyCount = assemblyCount;
            if (callbacksByAssembly != null)
            {
                for (int i = 0; i < callbacksByAssembly.Length; i++)
                    s_Callbacks.AddOrUpdate(callbacksByAssembly[i].Assembly, callbacksByAssembly[i].Callbacks);
            }
        }

        internal static List<Type> CachedPostprocessorTypes()
        {
            var assemblies = GameDomain.Assemblies();
            int gen = GameDomain.Generation;
            int count = assemblies.Count;
            if (s_PostprocessorTypes != null
                && s_PostprocessorTypesGeneration == gen
                && s_PostprocessorTypesAssemblyCount == count)
            {
                return s_PostprocessorTypes;
            }
            var found = new List<Type>();
            foreach (var assembly in assemblies)
            {
                Type[] types;
                try { types = assembly.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = e.Types; }
                foreach (var type in types)
                    if (type != null && !type.IsAbstract && typeof(AssetPostprocessor).IsAssignableFrom(type) && !type.IsDefined(typeof(Unbound.StubAttribute), false))
                        found.Add(type);
            }
            s_PostprocessorTypes = found;
            s_PostprocessorTypesGeneration = gen;
            s_PostprocessorTypesAssemblyCount = count;
            return found;
        }

        static IEnumerable<Type> PostprocessorTypes() => CachedPostprocessorTypes();

        static readonly Dictionary<string, List<(int Order, Type Type, MethodInfo Method)>> s_Hooks =
            new Dictionary<string, List<(int, Type, MethodInfo)>>(StringComparer.Ordinal);

        /// <summary>Makes <paramref name="hooks"/> the postprocessors of <paramref name="name"/>
        /// until the scope ends (tests: the domain's own stay unseen).</summary>
        internal static IDisposable HooksForTests(string name, List<(int Order, Type Type, MethodInfo Method)> hooks)
        {
            s_Hooks.TryGetValue(name, out var previous);
            s_Hooks[name] = hooks;
            return new Restore(() => { if (previous == null) s_Hooks.Remove(name); else s_Hooks[name] = previous; });
        }

        sealed class Restore : IDisposable
        {
            readonly Action m_Action;
            internal Restore(Action action) => m_Action = action;
            public void Dispose() => m_Action();
        }

        /// <summary>The instance callback <paramref name="name"/> of every loaded postprocessor, in
        /// calling order (found once per session). For <c>OnPreprocessAsset</c>, Unity's built-in
        /// <see cref="UnityEditor.Presets.PresetManagerPostProcessor"/> (order -1000) is included.</summary>
        internal static List<(int Order, Type Type, MethodInfo Method)> Hooks(string name, params Type[] parameters)
        {
            if (!s_Hooks.TryGetValue(name, out var hooks))
            {
                hooks = !Application.isEditor
                    ? new List<(int Order, Type Type, MethodInfo Method)>()
                    : name == "OnPreprocessAsset" && parameters.Length == 0
                        ? AssetPostprocessorHooks.Find(name, parameters, typeof(UnityEditor.Presets.PresetManagerPostProcessor))
                        : AssetPostprocessorHooks.Find(name, parameters);
                s_Hooks[name] = hooks;
            }
            return hooks;
        }

        internal static bool HasUserOnPreprocessAsset()
        {
            foreach (var (_, type, _) in Hooks("OnPreprocessAsset"))
                if (type != typeof(UnityEditor.Presets.PresetManagerPostProcessor)) return true;
            return false;
        }

        // ------------------------------------------------------------------ OnPostprocessAllAssets

        /// <summary>Per assembly: its postprocessors' OnPostprocessAllAssets, found once and
        /// forgotten with the assembly (a reloaded game domain's assemblies are new ones).</summary>
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Assembly, MethodInfo[]> s_Callbacks =
            new System.Runtime.CompilerServices.ConditionalWeakTable<Assembly, MethodInfo[]>();

        static readonly string[] s_None = Array.Empty<string>();

        /// <summary>Calls <c>OnPostprocessAllAssets</c> of the postprocessor classes of an
        /// assembly with <paramref name="imported"/> as the imported assets (nothing deleted or
        /// moved, no domain reload).</summary>
        internal static void ImportedAssets(Assembly assembly, string[] imported) =>
            PostprocessAll(new List<MethodInfo>(s_Callbacks.GetValue(assembly, Callbacks)), imported, s_None, s_None, s_None, false);

        /// <summary>A session write's call (<see cref="SessionImports"/>): <c>didDomainReload</c> false.</summary>
        internal static void SessionImported(string[] imported, string[] deleted, string[] moved, string[] movedFrom) =>
            PostprocessAll(AllCallbacks(), imported, deleted, moved, movedFrom, false);

        /// <summary>The call every editor domain load makes, with <c>didDomainReload</c> true and the
        /// assets imports asked for during the load imported (none usually: then the four-argument
        /// callbacks are not called; tests/projects/assetpostprocessors allAssets.*,
        /// tests/projects/initializeorder).</summary>
        internal static void DomainLoaded(string[] imported = null) =>
            PostprocessAll(AllCallbacks(), imported ?? s_None, s_None, s_None, s_None, true);

        /// <summary>The call of the domain load at a session's start: what the project's import
        /// found (<see cref="ProjectImports"/>), with <c>didDomainReload</c> true (matches the Unity
        /// 6000.0.71f1 Editor, tests/projects/firstimport), and the assets imports asked for during
        /// the load.</summary>
        internal static void ProjectOpened(ProjectImports.Changes changes, string[] alsoImported = null) =>
            Dispatch(AllCallbacks(), changes, alsoImported);

        /// <summary>Whether <see cref="ProjectOpened"/> would invoke at least one
        /// <c>OnPostprocessAllAssets</c> callback for <paramref name="changes"/>.</summary>
        internal static bool HasProjectOpenedCallbacks(ProjectImports.Changes changes) =>
            HasCallbacksFor(AllCallbacks(), changes);

        /// <summary><see cref="HasProjectOpenedCallbacks"/> over an explicit callback list (tests).</summary>
        internal static bool HasCallbacksFor(List<MethodInfo> callbacks, ProjectImports.Changes changes)
        {
            if (callbacks == null || callbacks.Count == 0 || changes == null) return false;
            bool hasAssets = changes.Imported.Length > 0 || changes.Deleted.Length > 0
                || changes.Moved.Length > 0 || changes.MovedFrom.Length > 0;
            if (hasAssets) return true;
            foreach (var method in callbacks)
                if (method.GetParameters().Length == 5) return true;
            return false;
        }

        /// <summary><see cref="ProjectOpened"/> over the given callbacks (tests).</summary>
        internal static void Dispatch(List<MethodInfo> callbacks, ProjectImports.Changes changes, string[] alsoImported)
        {
            var imported = changes.Imported;
            if (alsoImported != null && alsoImported.Length > 0)
            {
                var all = new List<string>(imported);
                var seen = new HashSet<string>(imported, StringComparer.Ordinal);
                foreach (var path in alsoImported)
                    if (seen.Add(path)) all.Add(path);
                imported = all.ToArray();
            }
            PostprocessAll(callbacks, imported, changes.Deleted, changes.Moved, changes.MovedFrom, true);
        }

        static List<MethodInfo> AllCallbacks()
        {
            var methods = new List<MethodInfo>();
            foreach (var assembly in GameDomain.Assemblies()) methods.AddRange(s_Callbacks.GetValue(assembly, Callbacks));
            return methods;
        }

        static int s_Rounds;

        /// <summary>Whether an OnPostprocessAllAssets round is running: what its callbacks write is
        /// reported once it has ended (<see cref="SessionImports.RoundEnded"/>).</summary>
        internal static bool InRound => s_Rounds > 0;

        static void PostprocessAll(List<MethodInfo> callbacks, string[] imported, string[] deleted, string[] moved, string[] movedFrom, bool didDomainReload)
        {
            s_Rounds++;
            try { PostprocessRound(callbacks, imported, deleted, moved, movedFrom, didDomainReload); }
            finally
            {
                if (--s_Rounds == 0) SessionImports.RoundEnded();
            }
        }

        /// <summary>Dispatches one import's OnPostprocessAllAssets callbacks matching Unity 6000.0.71f1
        /// (<c>tests/projects/firstimport</c>): the callbacks in calling order,
        /// those with <c>didDomainReload</c> always, the four-argument ones only when some list
        /// holds an asset; an exception is logged and the next callback runs.</summary>
        static void PostprocessRound(List<MethodInfo> callbacks, string[] imported, string[] deleted, string[] moved, string[] movedFrom, bool didDomainReload)
        {
            bool containsNoAssets = imported.Length == 0 && deleted.Length == 0 && moved.Length == 0 && movedFrom.Length == 0;
            object[] arguments = { imported, deleted, moved, movedFrom };
            object[] withReload = { imported, deleted, moved, movedFrom, didDomainReload };
            bool tracePerf = Trace.PerfOn;
            foreach (var method in Ordered(callbacks))
            {
                bool reloadForm = method.GetParameters().Length == 5;
                if (!reloadForm && containsNoAssets) continue;
                long start = tracePerf ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                try { method.Invoke(null, reloadForm ? withReload : arguments); }
                catch (TargetInvocationException e) { Debug.LogException(e.InnerException ?? e); }
                catch (Exception e) { Debug.LogException(e); }
                if (tracePerf) Trace.Perf("OnPostprocessAllAssets " + method.DeclaringType?.FullName + "." + method.Name, start);
            }
        }

        static readonly Type[] s_FourArguments = { typeof(string[]), typeof(string[]), typeof(string[]), typeof(string[]) };
        static readonly Type[] s_FiveArguments = { typeof(string[]), typeof(string[]), typeof(string[]), typeof(string[]), typeof(bool) };

        /// <summary>Finds a postprocessor type's static <c>OnPostprocessAllAssets</c> callback
        /// (four-argument form first, else five-argument form).</summary>
        internal static MethodInfo FindOnPostprocessAllAssetsMethod(Type type)
        {
            if (type == null || type == typeof(AssetPostprocessor) || !typeof(AssetPostprocessor).IsAssignableFrom(type)) return null;
            if (type.IsDefined(typeof(Unbound.StubAttribute), false)) return null;
            const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            return type.GetMethod(AllAssets, flags, null, s_FourArguments, null)
                ?? type.GetMethod(AllAssets, flags, null, s_FiveArguments, null);
        }

        /// <summary>Discovers OnPostprocessAllAssets methods on postprocessor classes in an assembly
        /// (Unity 6000.0.71f1, <c>tests/projects/firstimport</c>): every class derived from AssetPostprocessor,
        /// its static four-argument method, else its five-argument one.</summary>
        static MethodInfo[] Callbacks(Assembly assembly)
        {
            var callbacks = new List<MethodInfo>();
            Type[] types;
            try { types = assembly.GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = e.Types; }
            foreach (var type in types)
            {
                var method = FindOnPostprocessAllAssetsMethod(type);
                if (method != null) callbacks.Add(method);
            }
            return callbacks.ToArray();
        }

        /// <summary>Orders OnPostprocessAllAssets callbacks matching Unity 6000.0.71f1
        /// (<c>tests/projects/firstimport</c>): GetPostprocessOrder does not order
        /// them (Scripting API 6000.0); the callbacks sorted by their class's full name are the
        /// nodes of a graph whose edges their RunAfterClass, RunBeforeClass, RunAfterPackage,
        /// RunBeforePackage, RunAfterAssembly and RunBeforeAssembly attributes ask for, taken
        /// breadth first (Kahn's algorithm): first every callback that follows none, in name
        /// order, then each as the last it follows has run. Callbacks in a cycle are not called,
        /// with Unity's error (the order matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/firstimport and tests/projects/assetpostprocessors allAssets.*).</summary>
        internal static List<MethodInfo> Ordered(List<MethodInfo> callbacks)
        {
            // Ordered once per domain and set of callbacks, as Unity's collection sorts once per
            // domain (a cycle is reported once per domain).
            if (s_OrderedFor != null && s_OrderedFor.Length == callbacks.Count && System.Linq.Enumerable.SequenceEqual(s_OrderedFor, callbacks))
                return new List<MethodInfo>(s_OrderedResult);
            var key = callbacks.ToArray();
            var result = OrderedUncached(callbacks);
            s_OrderedFor = key;
            s_OrderedResult = result.ToArray();
            return result;
        }

        static MethodInfo[] s_OrderedFor;
        static MethodInfo[] s_OrderedResult;

        /// <summary>Forgets the order (a new editor domain).</summary>
        internal static void ForgetOrder()
        {
            s_OrderedFor = s_OrderedResult = null;
            UnityEditor.Presets.Preset.ResetDefaultsCache();
        }

        /// <summary>Clears reflection and session caches bound to a departing game domain while
        /// keeping <see cref="s_Preprocessed"/> intact for completed imports (any open session
        /// whose postprocessing has not finished yet is removed from <see cref="s_Preprocessed"/>
        /// so its preprocess and postprocess are not split across domains).</summary>
        internal static void ClearDomainCaches(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            foreach (var open in s_Sessions.Keys) s_Preprocessed.Remove(open);
            s_Hooks.Clear();
            s_PostprocessorTypes = null;
            s_PostprocessorTypesGeneration = -1;
            s_PostprocessorTypesAssemblyCount = -1;
            s_Sessions.Clear();
            ForgetOrder();
            if (oldContext != null)
            {
                foreach (var asm in GameDomain.Assemblies())
                    if (System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(asm) == oldContext)
                        s_Callbacks.Remove(asm);
            }
        }

        static List<MethodInfo> OrderedUncached(List<MethodInfo> callbacks)
        {
            callbacks.Sort((a, b) => string.Compare(a.DeclaringType.FullName, b.DeclaringType.FullName, StringComparison.CurrentCulture));
            int n = callbacks.Count;
            var incoming = new List<int>[n];
            var outgoing = new List<int>[n];
            for (int i = 0; i < n; i++)
            {
                incoming[i] = new List<int>();
                outgoing[i] = new List<int>();
            }
            void Edge(int from, int to)
            {
                if (!outgoing[from].Contains(to)) outgoing[from].Add(to);
                if (!incoming[to].Contains(from)) incoming[to].Add(from);
            }
            for (int i = 0; i < n; i++)
            {
                var attributes = new List<(string Relation, object Target)>(OrderAttributes(callbacks[i]));
                foreach (var relation in s_Relations)
                    foreach (var (kind, target) in attributes)
                    {
                        if (kind != relation) continue;
                        for (int j = 0; j < n; j++)
                        {
                            if (!Matches(callbacks[j], relation, target)) continue;
                            if (relation.StartsWith("RunAfter", StringComparison.Ordinal)) Edge(j, i);
                            else Edge(i, j);
                        }
                    }
            }
            var waiting = new int[n];
            for (int i = 0; i < n; i++)
                waiting[i] = incoming[i].Count;
            return UnityEditor.Callbacks.OrderedCallbackCollection.SortDependencyGraph(
                callbacks,
                AllAssets,
                static m => m.DeclaringType.FullName,
                i => outgoing[i],
                waiting);
        }

        /// <summary>The kinds of ordering attribute in the order Unity's C# adds their edges.</summary>
        static readonly string[] s_Relations =
            { "RunAfterClass", "RunBeforeClass", "RunAfterPackage", "RunBeforePackage", "RunAfterAssembly", "RunBeforeAssembly" };

        /// <summary>A callback's ordering attributes (read via metadata without instantiating them,
        /// so unmeasured releases and reflection-only inspection still work), as (attribute name, its class, assembly or package).</summary>
        static IEnumerable<(string Relation, object Target)> OrderAttributes(MethodInfo method)
        {
            IList<CustomAttributeData> attributes;
            try { attributes = method.GetCustomAttributesData(); }
            catch (Exception) { yield break; }
            foreach (var attribute in attributes)
            {
                var type = attribute.AttributeType;
                if (type.Namespace != "UnityEditor.Callbacks" || attribute.ConstructorArguments.Count != 1) continue;
                var name = type.Name.EndsWith("Attribute", StringComparison.Ordinal) ? type.Name.Substring(0, type.Name.Length - "Attribute".Length) : type.Name;
                if (!name.StartsWith("RunAfter", StringComparison.Ordinal) && !name.StartsWith("RunBefore", StringComparison.Ordinal)) continue;
                var value = attribute.ConstructorArguments[0].Value;
                if (name.EndsWith("Class", StringComparison.Ordinal) && value is string qualified) value = GameDomain.ResolveType(qualified);
                if (value != null) yield return (name, value);
            }
        }

        static bool Matches(MethodInfo method, string relation, object target)
        {
            var type = method.DeclaringType;
            if (relation.EndsWith("Class", StringComparison.Ordinal)) return target is Type t && t == type;
            if (relation.EndsWith("Assembly", StringComparison.Ordinal)) return target is string a && a == type.Assembly.GetName().Name;
            return target is string package && PackageOf(type.Assembly) == package;
        }

        /// <summary>The package a script assembly's sources are in (null for the project's).</summary>
        static string PackageOf(Assembly assembly)
        {
            var name = assembly.GetName().Name;
            foreach (var description in GameDomain.Descriptions)
            {
                if (description.Name != name) continue;
                foreach (var source in description.Sources)
                    if (source.StartsWith("Packages/", StringComparison.Ordinal))
                    {
                        int slash = source.IndexOf('/', "Packages/".Length);
                        return slash < 0 ? null : source.Substring("Packages/".Length, slash - "Packages/".Length);
                    }
                return null;
            }
            return null;
        }

        // ------------------------------------------------------------------ the import pass

        static readonly HashSet<string> s_Preprocessed = new HashSet<string>(StringComparer.Ordinal);
        static readonly Dictionary<string, ImportSession> s_Sessions = new Dictionary<string, ImportSession>(StringComparer.Ordinal);

        /// <summary>The asset's import in progress (its preprocessors ran, its postprocessors have
        /// not finished), else a new one.</summary>
        internal static ImportSession Session(string path)
        {
            if (!s_Sessions.TryGetValue(path, out var session))
                s_Sessions[path] = session = new ImportSession(path, new AssetImportContext(path), AssetImporter.GetAtPath(path));
            return session;
        }

        /// <summary>The asset's import in progress, if any.</summary>
        internal static ImportSession ExistingSession(string path) => s_Sessions.TryGetValue(path, out var session) ? session : null;

        /// <summary>The asset's import is done: a later one makes new postprocessors.</summary>
        internal static void EndSession(string path) => s_Sessions.Remove(path);

        static readonly List<string> s_StartupNewMetas = new List<string>();

        /// <summary>Records an asset whose .meta was created at project open once ScriptedImporters
        /// registered, so <see cref="PrepareImports"/> preprocesses it with
        /// <see cref="AssetImporter.importSettingsMissing"/> true.</summary>
        internal static void NoteStartupNewMeta(string path)
        {
            if (!string.IsNullOrEmpty(path) && !s_StartupNewMetas.Contains(path))
                s_StartupNewMetas.Add(path);
        }

        /// <summary>As the editor domain loads: the preprocessors of every model, whose prefab the
        /// native side expands in scenes before any script asks for it (textures and audio clips
        /// are preprocessed when they first load, <see cref="EnsurePreprocessed"/>), the
        /// preprocessors (and PresetManager default presets) of any assets whose .meta was created
        /// as the project opened, and the kinds of imports the postprocessors change, for the
        /// native expansion.</summary>
        internal static void PrepareImports()
        {
            ReportUnsupported();
            HierarchyPostprocessing.Announce();
            PreprocessStartupNewMetas();
            if (!HasUserOnPreprocessAsset() && Hooks("OnPreprocessModel").Count == 0 && Hooks("OnPreprocessAnimation").Count == 0)
                return;
            var models = AssetDatabase.GetModelAssetPaths();
            for (int i = 0; i < models.Count; i++)
            {
                var path = models[i];
                if (!s_Preprocessed.Contains(path))
                    EnsurePreprocessed(path, "model");
            }
        }

        static void PreprocessStartupNewMetas()
        {
            var paths = new List<string>();
            if (Native.IsReady)
            {
                try
                {
                    var native = JsonSerializer.Deserialize<string[]>(Native.Call("startup-new-metas", "{}"));
                    if (native != null) paths.AddRange(native);
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"Unbound: startup-new-metas failed ({e.Message})");
                }
            }
            if (s_StartupNewMetas.Count > 0)
            {
                foreach (var p in s_StartupNewMetas)
                    if (!paths.Contains(p)) paths.Add(p);
                s_StartupNewMetas.Clear();
            }
            if (paths.Count == 0 || ProjectInfo.ReadOnly) return;
            foreach (var path in paths)
            {
                var kind = AssetDatabase.Kind(path);
                if (kind == null || kind == "folder" || IsStartupScriptAsset(path, kind))
                    continue;
                PreprocessNewAsset(path, kind);
            }
        }

        /// <summary>Scripts and assembly definitions are imported before editor assemblies compile,
        /// so the project's own AssetPostprocessors never run on their startup import
        /// (tests/projects/assetpostprocessors).</summary>
        internal static bool IsStartupScriptAsset(string path, string kind) =>
            kind == "script"
            || path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".asmref", StringComparison.OrdinalIgnoreCase);

        /// <summary>The asset is imported again: its preprocessors run again before that import.</summary>
        internal static void ForgetPreprocessed(string path)
        {
            s_Preprocessed.Remove(path);
            if (path != null) EndSession(path);
        }

        /// <summary>Whether the asset's preprocessors ran for its import this session (tests).</summary>
        internal static bool Preprocessed(string path) => s_Preprocessed.Contains(path);

        /// <summary>Runs the preprocessors (including PresetManagerPostProcessor) for a newly
        /// imported asset whose .meta was just created, with
        /// <see cref="AssetImporter.importSettingsMissing"/> set to true.</summary>
        internal static void PreprocessNewAsset(string path, string kind, string guid = null)
        {
            if (string.IsNullOrEmpty(path) || kind == "folder") return;
            string own = kind switch { "texture" => "OnPreprocessTexture", "model" => "OnPreprocessModel", "audio" => "OnPreprocessAudio", _ => null };
            bool hasPresets = UnityEditor.Presets.Preset.HasConfiguredDefaults();
            bool hasUserHooks = HasUserOnPreprocessAsset() || (own != null && Hooks(own).Count > 0)
                || (kind == "model" && Hooks("OnPreprocessAnimation").Count > 0);
            if (!hasPresets && !hasUserHooks) return;
            if (!s_Preprocessed.Add(path)) return;
            Preprocess(path, kind, guid, importSettingsMissing: true);
            if (own == null && (kind != "prefab" || !HierarchyPostprocessing.Prefabs)) EndSession(path);
        }

        /// <summary>Whether any postprocessor runs after the native import of an asset of
        /// <paramref name="kind"/> (so a freshly imported asset should also load and postprocess
        /// during <see cref="AssetDatabase.ImportAsset"/>).</summary>
        internal static bool HasPostprocessorsFor(string kind) => kind switch
        {
            "texture" => Hooks("OnPostprocessTexture", typeof(Texture2D)).Count > 0
                || Hooks("OnPostprocessSprites", typeof(Texture2D), typeof(Sprite[])).Count > 0
                || Hooks("OnPostprocessCubemap", typeof(Cubemap)).Count > 0
                || Hooks("OnPostprocessTexture2DArray", typeof(Texture2DArray)).Count > 0
                || Hooks("OnPostprocessTexture3D", typeof(Texture3D)).Count > 0,
            "audio" => Hooks("OnPostprocessAudio", typeof(AudioClip)).Count > 0,
            "model" => HierarchyPostprocessing.Models,
            "prefab" => HierarchyPostprocessing.Prefabs,
            _ => false,
        };

        /// <summary>Runs <c>OnPreprocessAsset</c> on an asset that has no dedicated type-specific
        /// preprocessor (folders, native-format assets, fonts, shaders, compute shaders, shader
        /// includes, package manifests, text assets; matches Unity 6000.0.71f1,
        /// <c>tests/projects/assetpostprocessors2</c>).</summary>
        internal static void PreprocessOnImport(string path, string guid = null)
        {
            if (!Compat.AssetPostprocessorParityMeasured || string.IsNullOrEmpty(path)) return;
            if (!HasUserOnPreprocessAsset()) return;
            EndSession(path);
            s_Preprocessed.Add(path);
            Preprocess(path, AssetDatabase.Kind(path) ?? "", guid);
            EndSession(path);
        }

        /// <summary>Runs an asset's preprocessors once per session, before its import. When an asset
        /// whose kind has active postprocessors is reloaded after a previous session ended (for
        /// example following a Play Mode domain reload that cleared <see cref="s_Sessions"/> and
        /// user postprocessor static state), preprocessors run again in the new session so
        /// preprocess/postprocess pairs always execute in the same domain and session.</summary>
        internal static void EnsurePreprocessed(string path, string kind, string guid = null)
        {
            if (path == null) return;
            if (s_Preprocessed.Contains(path) && !(ExistingSession(path) == null && HasPostprocessorsFor(kind))) return;
            // A prefab and a text asset have no preprocessor of their own: OnPreprocessAsset alone
            // (a TextScriptImporter's, measured: tests/projects/refreshchanged refresh/events,
            // import/txt/events; on 6000.0.71f1 also shader includes, package manifests, fonts,
            // shaders and compute shaders: tests/projects/assetpostprocessors2).
            string own = kind switch { "texture" => "OnPreprocessTexture", "model" => "OnPreprocessModel", "audio" => "OnPreprocessAudio", _ => null };
            bool extraPreprocessKind = Compat.AssetPostprocessorParityMeasured && kind is "font" or "shader" or "compute";
            if (own == null && kind != "prefab" && kind != "text" && !extraPreprocessKind) return;
            if (kind == "text" && !Compat.AssetPostprocessorParityMeasured && Unbound.Runtime.Native.IsReady && AssetDatabase.ImporterOf(path) != "TextScriptImporter") return;
            s_Preprocessed.Add(path);
            bool modelExtra = kind == "model" && !Compat.AssetPostprocessorParityMeasured && Hooks("OnPreprocessAnimation").Count > 0;
            if (!HasUserOnPreprocessAsset() && (own == null || Hooks(own).Count == 0) && !modelExtra)
                return;
            Preprocess(path, kind, guid);
            // An asset with no postprocessor callback ends its session here so the next import
            // creates fresh postprocessor instances.
            if (kind == "text" || extraPreprocessKind) EndSession(path);
        }

        /// <summary>Ensures an asset entering postprocessing has an active session whose
        /// preprocessors ran in the current domain.</summary>
        internal static void EnsurePreprocessedForPostprocess(string path, string kind, string guid = null)
        {
            if (string.IsNullOrEmpty(path) || ExistingSession(path) != null) return;
            s_Preprocessed.Add(path);
            string own = kind switch { "texture" => "OnPreprocessTexture", "model" => "OnPreprocessModel", "audio" => "OnPreprocessAudio", _ => null };
            bool modelExtra = kind == "model" && !Compat.AssetPostprocessorParityMeasured && Hooks("OnPreprocessAnimation").Count > 0;
            if (!HasUserOnPreprocessAsset() && (own == null || Hooks(own).Count == 0) && !modelExtra)
                return;
            Preprocess(path, kind, guid);
        }

        /// <summary>An asset's preprocessors: OnPreprocessAsset, then its type's (a model's
        /// OnPreprocessModel; OnPreprocessAnimation runs in <see cref="HierarchyPostprocessing"/>
        /// on measured releases after hierarchy callbacks, or here on unmeasured families), on the
        /// asset's importer, which <see cref="AssetImporter.GetAtPath"/> also gives. Settings they
        /// changed are persisted to <c>.meta</c> and handed to the native import for this session.</summary>
        internal static void Preprocess(string path, string kind, string guid = null, bool importSettingsMissing = false)
        {
            var session = Session(path);
            var importer = session.Importer;
            string scriptedBefore = importer is ScriptedImporter scriptedImporter ? scriptedImporter.SnapshotCustomFields() : null;
            if (importer != null && importSettingsMissing) importer.m_ImportSettingsMissing = true;
            try
            {
                using var callbacks = AssetDatabaseRuntime.ImportCallbacks(guid ?? (Native.IsReady ? AssetDatabase.AssetPathToGUID(path) : null));
                AssetPostprocessorHooks.Run(Hooks("OnPreprocessAsset"), session, Array.Empty<object>());
                switch (kind)
                {
                    case "texture":
                        AssetPostprocessorHooks.Run(Hooks("OnPreprocessTexture"), session, Array.Empty<object>());
                        break;
                    case "model":
                        AssetPostprocessorHooks.Run(Hooks("OnPreprocessModel"), session, Array.Empty<object>());
                        if (!Compat.AssetPostprocessorParityMeasured)
                            AssetPostprocessorHooks.Run(Hooks("OnPreprocessAnimation"), session, Array.Empty<object>());
                        break;
                    case "audio":
                        AssetPostprocessorHooks.Run(Hooks("OnPreprocessAudio"), session, Array.Empty<object>());
                        break;
                }
            }
            finally
            {
                if (importer != null && importSettingsMissing) importer.m_ImportSettingsMissing = false;
            }
            PersistImporterEdits(path, guid, importer, scriptedBefore);
        }

        /// <summary>Writes any settings or common fields (including <c>userData</c>) modified on
        /// <paramref name="importer"/> during a preprocessor into its <c>.meta</c> and pushes
        /// changed native settings via <c>import-settings</c>. Returns true when the importer's
        /// serialized settings JSON changed.</summary>
        internal static bool PersistImporterEdits(string path, string guid, AssetImporter importer, string scriptedBefore = null, bool warnIfLoaded = true)
        {
            if (importer == null) return false;
            if (importer.UsesDirtyFlagForWrite)
            {
                bool fieldsChanged = importer is ScriptedImporter afterScripted && afterScripted.SnapshotCustomFields() != scriptedBefore;
                if (EditorUtility.IsDirty(importer) || importer.m_SettingsChanged || importer.m_UserDataChanged || fieldsChanged)
                    ImporterMeta.Write(importer, forceCustomWrite: fieldsChanged);
                return false;
            }
            bool anyChange = importer.m_SettingsChanged || importer.m_UserDataChanged || importer.m_BundleFieldsChanged;
            if (!anyChange || importer.m_Settings == null) return false;
            // Settings set to the values they had are the .meta's: the import stays the file's.
            var settings = MetaSettings.ToJson(importer.m_Settings);
            bool settingsChanged = settings != importer.m_ImportedSettings;
            if (!settingsChanged && !importer.m_BundleFieldsChanged && !importer.m_UserDataChanged) return false;
            // The Editor saves the settings the preprocessors changed into the .meta
            // (tests/projects/assetpostprocessors meta.*, tests/projects/assetpostprocessors2 meta.*,
            // tests/projects/projectwrites 10.preprocessor).
            // A save in the release's layout gives the importer the settings as written.
            if (ImporterMeta.Write(importer)) settings = MetaSettings.ToJson(importer.m_Settings);
            importer.m_ImportedSettings = settings;
            if (!settingsChanged) return false;
            guid ??= AssetDatabase.AssetPathToGUID(path);
            if (warnIfLoaded && AssetDatabaseRuntime.IsMainLoaded(guid))
                Debug.LogWarning($"Unbound: {path} loaded before its preprocessors ran; it keeps the import of its .meta's settings for this session");
            EditorSession.InvalidatePlayModeRamCache();
            try
            {
                Native.Call("import-settings", "{\"guid\":" + JsonSerializer.Serialize(guid) + ",\"importer\":" + JsonSerializer.Serialize(importer.m_SettingsType)
                    + ",\"settings\":" + settings + "}");
                TextureImporter.InvalidateSourceCache(guid);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: {path} imports with its .meta's settings: the settings its preprocessors set were refused ({e.Message})");
            }
            return true;
        }

        // ------------------------------------------------------------------ postprocessing at load
        // An asset loaded while the editor domain loads is postprocessed once the load has ended
        // (EditorInitialization.DeferPostprocess; for an object destroyed by then only its import session ends); its
        // preprocessors still run as it loads, and a model's or prefab's hierarchy postprocessing
        // stays with its load, since it shapes what the load returns.

        /// <summary>A texture's postprocessors as it loads: OnPostprocessTexture with the texture
        /// readable (pixels it sets are uploaded), then OnPostprocessSprites with its sprites.</summary>
        internal static void PostprocessTexture(string path, Texture2D texture, Sprite[] sprites)
        {
            if (EditorInitialization.DeferPostprocess(() => { if (texture != null) PostprocessTexture(path, texture, sprites); else EndSession(path); })) return;
            using var callbacks = AssetDatabaseRuntime.ImportCallbacks(AssetDatabase.AssetPathToGUID(path));
            var hooks = Hooks("OnPostprocessTexture", typeof(Texture2D));
            var spriteHooks = Hooks("OnPostprocessSprites", typeof(Texture2D), typeof(Sprite[]));
            if (hooks.Count == 0 && (spriteHooks.Count == 0 || sprites.Length == 0))
            {
                EndSession(path);
                return;
            }
            EnsurePreprocessedForPostprocess(path, "texture");
            var session = Session(path);
            if (hooks.Count > 0 && PostprocessBeforeCompression(session, hooks, texture)) { }
            else if (hooks.Count > 0)
            {
                bool readable = texture.m_IsReadable;
                texture.m_IsReadable = true;
                try { AssetPostprocessorHooks.Run(hooks, session, new object[] { texture }); }
                finally
                {
                    // The pixels a postprocessor read or set are the import's: uploaded, then kept
                    // on the CPU only for a readable texture.
                    if (texture.m_Pixels != null || texture.m_Hdr != null)
                    {
                        try { texture.ApplyQuietly(false, !readable); }
                        catch (Exception e) { Debug.LogException(e, texture); }
                    }
                    texture.m_IsReadable = readable;
                }
            }
            if (sprites.Length > 0)
                AssetPostprocessorHooks.Run(spriteHooks, session, new object[] { texture, sprites });
            EndSession(path);
        }

        /// <summary>OnPostprocessTexture of a block-compressed import: the Editor gives the texture
        /// before its compression (readable RGB24 without alpha, else RGBA32, with its mips:
        /// tests/projects/assetpostprocessors Plain.png and Sprite.png), then compresses what the
        /// postprocessors left. Unbound's import is compressed already: the postprocessors get a
        /// texture of the pixels before compression, and pixels they change are compressed into
        /// the import's format. Returns false, having done nothing, for an import that is not of an
        /// 8-bit block format Unbound compresses (a crunched or HDR one: those get the import as it
        /// is, unmeasured).</summary>
        static bool PostprocessBeforeCompression(ImportSession session, List<(int, Type, MethodInfo)> hooks, Texture2D texture)
        {
            if (!BeforeCompressionApplies(texture.format)) return false;
            var levels = new List<Color32[]>();
            bool alpha = true;
            try
            {
                for (int mip = 0; mip < texture.mipmapCount; mip++)
                {
                    using var json = JsonDocument.Parse(Native.Call("texture-pixels",
                        JsonSerializer.Serialize(new { guid = texture.m_AssetGuid, mip, beforeCompression = true })));
                    var root = json.RootElement;
                    // Float pixels (an HDR source of an 8-bit block format) are not given so.
                    if (root.GetProperty("format").GetInt32() != 0) return false;
                    alpha = root.GetProperty("hasAlpha").GetBoolean();
                    var rgba = Convert.FromBase64String(root.GetProperty("rgba").GetString());
                    var level = new Color32[rgba.Length / 4];
                    for (int i = 0; i < level.Length; i++) level[i] = new Color32(rgba[4 * i], rgba[4 * i + 1], rgba[4 * i + 2], rgba[4 * i + 3]);
                    levels.Add(level);
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: {session.Path}: its OnPostprocessTexture gets the compressed import ({e.Message})");
                return false;
            }
            var subject = new Texture2D(texture.width, texture.height, alpha ? TextureFormat.RGBA32 : TextureFormat.RGB24, levels.Count, !texture.isDataSRGB)
            {
                name = texture.name,
                filterMode = texture.filterMode,
                wrapModeU = texture.wrapModeU,
                wrapModeV = texture.wrapModeV,
                wrapModeW = texture.wrapModeW,
                anisoLevel = texture.anisoLevel,
                mipMapBias = texture.mipMapBias,
            };
            try
            {
                for (int mip = 0; mip < levels.Count; mip++) subject.SetPixels32(levels[mip], mip);
                AssetPostprocessorHooks.Run(hooks, session, new object[] { subject });
                // The sampler settings a postprocessor set are the import's.
                texture.filterMode = subject.filterMode;
                texture.wrapModeU = subject.wrapModeU;
                texture.wrapModeV = subject.wrapModeV;
                texture.wrapModeW = subject.wrapModeW;
                texture.anisoLevel = subject.anisoLevel;
                texture.mipMapBias = subject.mipMapBias;
                if (subject.width != texture.width || subject.height != texture.height || subject.mipmapCount != levels.Count)
                {
                    Debug.LogWarning($"Unbound: {session.Path}: a size or mip map count its OnPostprocessTexture gave the texture is not kept (unsupported); the import keeps its own");
                    return true;
                }
                if (Changed(subject, levels)) Recompress(session.Path, texture, subject);
            }
            catch (Exception e)
            {
                Debug.LogException(e, texture);
            }
            finally
            {
                Object.DestroyImmediate(subject);
            }
            return true;
        }

        /// <summary>Whether a texture of this imported format gets its pixels before compression:
        /// an 8-bit block format Unbound compresses (not crunched, not HDR).</summary>
        internal static bool BeforeCompressionApplies(TextureFormat format) =>
            BlockFormats.BlockBytes(format) > 0 && !BlockFormats.IsCrunch(format) && format != TextureFormat.BC6H && !BlockFormats.IsAstcHdr(format);

        static bool Changed(Texture2D subject, List<Color32[]> levels)
        {
            for (int mip = 0; mip < levels.Count; mip++)
            {
                var now = subject.GetPixels32(mip);
                if (now.Length != levels[mip].Length) return true;
                for (int i = 0; i < now.Length; i++)
                    if (!now[i].Equals(levels[mip][i])) return true;
            }
            return false;
        }

        /// <summary>The pixels a postprocessor changed, compressed into the import's format; a
        /// failure leaves the import as it was, with a warning.</summary>
        static void Recompress(string path, Texture2D texture, Texture2D pixels)
        {
            var blocks = new List<byte>();
            try
            {
                for (int mip = 0; mip < texture.mipmapCount; mip++)
                {
                    var level = pixels.GetPixels32(mip);
                    var rgba = new byte[level.Length * 4];
                    for (int i = 0; i < level.Length; i++)
                    {
                        rgba[4 * i] = level[i].r;
                        rgba[4 * i + 1] = level[i].g;
                        rgba[4 * i + 2] = level[i].b;
                        rgba[4 * i + 3] = level[i].a;
                    }
                    blocks.AddRange(Native.CompressBlockTexture(
                        (int)texture.format,
                        Math.Max(1, texture.width >> mip),
                        Math.Max(1, texture.height >> mip),
                        rgba,
                        import: true));
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: {path}: the pixels its OnPostprocessTexture set are not kept: compressing them to {texture.format} failed ({e.Message})");
                return;
            }
            bool readable = texture.m_IsReadable;
            texture.m_IsReadable = true;
            try
            {
                texture.LoadRawTextureData(blocks.ToArray());
                texture.ApplyQuietly(false, !readable);
            }
            catch (Exception e)
            {
                Debug.LogException(e, texture);
            }
            finally
            {
                texture.m_IsReadable = readable;
            }
        }

        /// <summary>A 2D texture array's postprocessors as it loads: OnPostprocessTexture2DArray
        /// with the texture readable (pixel and sampler edits are uploaded and kept, then
        /// readability is restored; matches Unity 6000.0.71f1,
        /// <c>tests/projects/assetpostprocessors2</c>).</summary>
        internal static void PostprocessTexture2DArray(string path, Texture2DArray texture) =>
            PostprocessLayeredTexture(path, texture, "OnPostprocessTexture2DArray",
                t => t.m_Readable, (t, r) => t.m_Readable = r, t => t.m_Pixels != null,
                (t, makeUnreadable) => t.ApplyQuietly(false, makeUnreadable));

        /// <summary>A 3D texture's postprocessors as it loads: OnPostprocessTexture3D with the
        /// texture readable (pixel and sampler edits are uploaded and kept, then readability is
        /// restored; matches Unity 6000.0.71f1, <c>tests/projects/assetpostprocessors2</c>).</summary>
        internal static void PostprocessTexture3D(string path, Texture3D texture) =>
            PostprocessLayeredTexture(path, texture, "OnPostprocessTexture3D",
                t => t.m_Readable, (t, r) => t.m_Readable = r, t => t.m_Pixels != null,
                (t, makeUnreadable) => t.ApplyQuietly(false, makeUnreadable));

        static void PostprocessLayeredTexture<T>(string path, T texture, string hookName,
            Func<T, bool> getReadable, Action<T, bool> setReadable, Func<T, bool> hasPixels,
            Action<T, bool> applyQuietly) where T : Texture
        {
            if (!Compat.AssetPostprocessorParityMeasured)
            {
                EndSession(path);
                return;
            }
            if (EditorInitialization.DeferPostprocess(() =>
            {
                if (texture != null) PostprocessLayeredTexture(path, texture, hookName, getReadable, setReadable, hasPixels, applyQuietly);
                else EndSession(path);
            })) return;
            using var callbacks = AssetDatabaseRuntime.ImportCallbacks(Native.IsReady ? AssetDatabase.AssetPathToGUID(path) : null);
            var hooks = Hooks(hookName, typeof(T));
            if (hooks.Count == 0)
            {
                EndSession(path);
                return;
            }
            EnsurePreprocessedForPostprocess(path, "texture");
            var session = Session(path);
            bool readable = getReadable(texture);
            setReadable(texture, true);
            try { AssetPostprocessorHooks.Run(hooks, session, new object[] { texture }); }
            finally
            {
                if (hasPixels(texture))
                {
                    try { applyQuietly(texture, !readable); }
                    catch (Exception e) { Debug.LogException(e, texture); }
                }
                setReadable(texture, readable);
                EndSession(path);
            }
        }

        /// <summary>A cubemap's postprocessors as it loads: OnPostprocessCubemap with the cubemap
        /// (pixels it sets are not uploaded: unmeasured).</summary>
        internal static void PostprocessCubemap(string path, Cubemap cubemap)
        {
            if (EditorInitialization.DeferPostprocess(() => { if (cubemap != null) PostprocessCubemap(path, cubemap); else EndSession(path); })) return;
            using var callbacks = AssetDatabaseRuntime.ImportCallbacks(AssetDatabase.AssetPathToGUID(path));
            var hooks = Hooks("OnPostprocessCubemap", typeof(Cubemap));
            if (hooks.Count > 0)
            {
                EnsurePreprocessedForPostprocess(path, "texture");
                AssetPostprocessorHooks.Run(hooks, Session(path), new object[] { cubemap });
            }
            EndSession(path);
        }

        /// <summary>An audio clip's postprocessors as it loads: OnPostprocessAudio with the clip, which
        /// has no name yet (the Editor names it after the callback).</summary>
        internal static void PostprocessAudio(string path, AudioClip clip)
        {
            if (EditorInitialization.DeferPostprocess(() => { if (clip != null) PostprocessAudio(path, clip); else EndSession(path); })) return;
            using var callbacks = AssetDatabaseRuntime.ImportCallbacks(AssetDatabase.AssetPathToGUID(path));
            var hooks = Hooks("OnPostprocessAudio", typeof(AudioClip));
            if (hooks.Count == 0)
            {
                EndSession(path);
                return;
            }
            EnsurePreprocessedForPostprocess(path, "audio");
            var name = clip.name;
            clip.name = "";
            try { AssetPostprocessorHooks.Run(hooks, Session(path), new object[] { clip }); }
            finally
            {
                clip.name = name;
                EndSession(path);
            }
        }
    }
}

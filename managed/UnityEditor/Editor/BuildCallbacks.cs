using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Xml;
using UnityEditor.Build.Reporting;
using UnityEditor.Callbacks;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityEditor.Build
{
    /// <summary>An editor callback with an order: lower orders are called first.</summary>
    public partial interface IOrderedCallback
    {
        int callbackOrder { get; }
    }

    /// <summary>Processes each scene loaded in Play mode (honoured by
    /// <c>EditorInitialization.ProcessScene</c>; the report is null there, as in the Editor).</summary>
    public partial interface IProcessSceneWithReport : IOrderedCallback
    {
        void OnProcessScene(Scene scene, Reporting.BuildReport report);
    }

    /// <summary>The obsolete form of <see cref="IProcessSceneWithReport"/>, called alike.</summary>
    [Obsolete("Use IProcessSceneWithReport instead")]
    public partial interface IProcessScene : IOrderedCallback
    {
        void OnProcessScene(Scene scene);
    }

    /// <summary>Runs before a player build starts (ordered by <see cref="IOrderedCallback.callbackOrder"/>).</summary>
    public partial interface IPreprocessBuildWithReport : IOrderedCallback
    {
        void OnPreprocessBuild(Reporting.BuildReport report);
    }

    /// <summary>The obsolete form of <see cref="IPreprocessBuildWithReport"/>, called alike.</summary>
    [Obsolete("Use IPreprocessBuildWithReport instead")]
    public partial interface IPreprocessBuild : IOrderedCallback
    {
        void OnPreprocessBuild(BuildTarget target, string path);
    }

    /// <summary>Runs after a player build completes (ordered by <see cref="IOrderedCallback.callbackOrder"/>).</summary>
    public partial interface IPostprocessBuildWithReport : IOrderedCallback
    {
        void OnPostprocessBuild(Reporting.BuildReport report);
    }

    /// <summary>The obsolete form of <see cref="IPostprocessBuildWithReport"/>, called alike.</summary>
    [Obsolete("Use IPostprocessBuildWithReport instead")]
    public partial interface IPostprocessBuild : IOrderedCallback
    {
        void OnPostprocessBuild(BuildTarget target, string path);
    }
}

namespace UnityEditor.Android
{
    /// <summary>Runs after the Android Gradle project has been generated and before Gradle
    /// assembles the APK/AAB, receiving the generated module directory path.</summary>
    public partial interface IPostGenerateGradleAndroidProject : UnityEditor.Build.IOrderedCallback
    {
        void OnPostGenerateGradleAndroidProject(string path);
    }
}

namespace UnityEditor.Callbacks
{
    /// <summary>Marks a static <c>(BuildTarget, string)</c> method to run after a player build completes.</summary>
    public sealed partial class PostProcessBuildAttribute : CallbackOrderAttribute
    {
        public PostProcessBuildAttribute() { m_CallbackOrder = 1; }

        public PostProcessBuildAttribute(int callbackOrder) { m_CallbackOrder = callbackOrder; }
    }
}

namespace UnityEditor.Build.Reporting
{
    public enum BuildResult
    {
        Unknown = 0,
        Succeeded = 1,
        Failed = 2,
        Cancelled = 3,
    }

    [Flags]
    public enum BuildType
    {
        Player = 1,
        AssetBundle = 2,
    }

    public partial struct BuildFile
    {
        uint m_Id;
        string m_Path;
        string m_Role;
        ulong m_Size;

        internal BuildFile(uint id, string path, string role, ulong size)
        {
            m_Id = id;
            m_Path = path ?? string.Empty;
            m_Role = role ?? string.Empty;
            m_Size = size;
        }

        public readonly uint id => m_Id;
        public readonly string path => m_Path;
        public readonly string role => m_Role;
        public readonly ulong size => m_Size;

        public override string ToString() => $"{m_Path} ({m_Role}, {m_Size} bytes)";
    }

    public partial struct BuildSummary
    {
        internal long buildStartTimeTicks;
        internal ulong totalTimeTicks;
        GUID m_Guid;
        BuildTarget m_Platform;
        BuildTargetGroup m_PlatformGroup;
        int m_Subtarget;
        BuildOptions m_Options;
        string m_OutputPath;
        uint m_Crc;
        ulong m_TotalSize;
        int m_TotalErrors;
        int m_TotalWarnings;
        BuildResult m_Result;
        BuildType m_BuildType;
        bool m_MultiProcessEnabled;

        internal static BuildSummary Create(
            BuildTarget platform,
            BuildTargetGroup platformGroup,
            string outputPath,
            BuildOptions options,
            BuildResult result,
            ulong totalSize,
            TimeSpan totalTime,
            DateTime startedAt,
            int totalErrors = 0,
            int totalWarnings = 0,
            BuildType buildType = BuildType.Player)
        {
            return new BuildSummary
            {
                buildStartTimeTicks = startedAt.Ticks,
                totalTimeTicks = (ulong)Math.Max(0L, totalTime.Ticks),
                m_Guid = GUID.Generate(),
                m_Platform = platform,
                m_PlatformGroup = platformGroup,
                m_Options = options,
                m_OutputPath = outputPath ?? string.Empty,
                m_TotalSize = totalSize,
                m_TotalErrors = totalErrors,
                m_TotalWarnings = totalWarnings,
                m_Result = result,
                m_BuildType = buildType,
            };
        }

        public T GetSubtarget<T>() where T : Enum => (T)Enum.ToObject(typeof(T), m_Subtarget);
        public DateTime buildStartedAt => new DateTime(buildStartTimeTicks);
        public readonly GUID guid => m_Guid;
        public readonly BuildTarget platform => m_Platform;
        public readonly BuildTargetGroup platformGroup => m_PlatformGroup;
        internal readonly int subtarget => m_Subtarget;
        public readonly BuildOptions options => m_Options;
        public readonly string outputPath => m_OutputPath;
        internal readonly uint crc => m_Crc;
        public readonly ulong totalSize => m_TotalSize;
        public TimeSpan totalTime => TimeSpan.FromTicks((long)totalTimeTicks);
        public DateTime buildEndedAt => new DateTime(buildStartTimeTicks + (long)totalTimeTicks);
        public readonly int totalErrors => m_TotalErrors;
        public readonly int totalWarnings => m_TotalWarnings;
        public readonly BuildResult result => m_Result;
        public readonly BuildType buildType => m_BuildType;
        public readonly bool multiProcessEnabled => m_MultiProcessEnabled;
    }

    /// <summary>A player build's report; Play mode builds none.</summary>
    public sealed partial class BuildReport : UnityEngine.Object
    {
        static BuildReport s_LatestReport;

        BuildSummary m_Summary;
        BuildFile[] m_Files = Array.Empty<BuildFile>();
        string m_ErrorSummary = string.Empty;

        BuildReport() { }

        internal static BuildReport Create(BuildSummary summary, BuildFile[] files = null, string errorSummary = null)
        {
            var report = new BuildReport
            {
                m_Summary = summary,
                m_Files = files ?? Array.Empty<BuildFile>(),
                m_ErrorSummary = errorSummary ?? string.Empty,
            };
            s_LatestReport = report;
            return report;
        }

        public BuildSummary summary => m_Summary;

        public BuildFile[] GetFiles() => m_Files ?? Array.Empty<BuildFile>();

        [Obsolete("Use GetFiles() method instead (UnityUpgradable) -> GetFiles()", true)]
        public BuildFile[] files => GetFiles();

        public string SummarizeErrors() => m_ErrorSummary ?? string.Empty;

        public static BuildReport GetLatestReport() => s_LatestReport;
    }
}

namespace UnityEditor.Build
{
    /// <summary>Context passed to <see cref="BuildPlayerProcessor.PrepareForBuild"/> during player builds.</summary>
    public sealed partial class BuildPlayerContext
    {
        static BuildPlayerContext s_ActiveInstance;
        readonly BuildPlayerOptions m_BuildPlayerOptions;
        readonly List<(string SourcePath, string TargetRelativePath)> m_AdditionalStreamingAssets = new List<(string, string)>();

        internal BuildPlayerContext(BuildPlayerOptions buildPlayerOptions)
        {
            m_BuildPlayerOptions = buildPlayerOptions;
        }

        internal static BuildPlayerContext ActiveInstance { get => s_ActiveInstance; private set => s_ActiveInstance = value; }
        internal static void SetActiveInstance(BuildPlayerContext context) => ActiveInstance = context;

        public BuildPlayerOptions BuildPlayerOptions => m_BuildPlayerOptions;

        internal IReadOnlyList<(string SourcePath, string TargetRelativePath)> AdditionalStreamingAssetPaths => m_AdditionalStreamingAssets;

        public void AddAdditionalPathToStreamingAssets(string directoryOrFile, string pathInStreamingAssets = null)
        {
            if (string.IsNullOrEmpty(directoryOrFile))
                throw new ArgumentException("directoryOrFile cannot be null or empty.", nameof(directoryOrFile));

            string resolved = System.IO.Path.IsPathRooted(directoryOrFile)
                ? directoryOrFile
                : System.IO.Path.GetFullPath(directoryOrFile);

            string rel = string.IsNullOrEmpty(pathInStreamingAssets)
                ? string.Empty
                : pathInStreamingAssets.Replace('\\', '/').Trim('/');

            m_AdditionalStreamingAssets.Add((resolved, rel));
        }
    }

    /// <summary>Base class for player build processors that prepare content (such as Addressables)
    /// and register additional StreamingAssets directories before a player build.</summary>
    public abstract partial class BuildPlayerProcessor : IOrderedCallback
    {
        protected BuildPlayerProcessor() { }

        [Unbound.EditorFaithful("Unity's base BuildPlayerProcessor.callbackOrder returns 0")]
        public virtual int callbackOrder => 0;

        public abstract void PrepareForBuild(BuildPlayerContext buildPlayerContext);
    }

    /// <summary>Discovers and executes Unity build pipeline callbacks
    /// (<see cref="BuildPlayerProcessor"/>, <see cref="IPreprocessBuildWithReport"/>,
    /// <see cref="IPreprocessBuild"/>, <see cref="UnityEditor.Android.IPostGenerateGradleAndroidProject"/>,
    /// <see cref="IPostprocessBuildWithReport"/>, <see cref="IPostprocessBuild"/>, and
    /// <see cref="PostProcessBuildAttribute"/>) sorted by ascending <c>callbackOrder</c>.</summary>
    internal static class BuildCallbackPipeline
    {
        internal sealed class DiscoverySummary
        {
            public int InitializeOnLoadCount;
            public int PreprocessCount;
            public int PostGenerateGradleCount;
            public int PostprocessCount;
        }

        const string InitializeOnLoadAttr = "UnityEditor.InitializeOnLoadAttribute";
        const string InitializeOnLoadMethodAttr = "UnityEditor.InitializeOnLoadMethodAttribute";

        static bool HasAttributeByName(MemberInfo member, string fullName)
        {
            if (member == null) return false;
            try
            {
                var attrs = member.GetCustomAttributesData();
                for (int i = 0; i < attrs.Count; i++)
                {
                    try
                    {
                        if (attrs[i].AttributeType.FullName == fullName)
                            return true;
                    }
                    catch { }
                }
            }
            catch { }
            return false;
        }

        static List<MethodInfo> FindInitializeOnLoadMethods(Type type)
        {
            var found = new List<MethodInfo>();
            if (type == null) return found;
            try
            {
                if (type.IsEnum || type.ContainsGenericParameters) return found;
            }
            catch { return found; }
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly;
            MethodInfo[] methods;
            try { methods = type.GetMethods(flags); }
            catch { return found; }
            foreach (var m in methods)
            {
                try
                {
                    if (m.ContainsGenericParameters) continue;
                    if (!HasAttributeByName(m, InitializeOnLoadMethodAttr)) continue;
                    if (m.GetParameters().Length != 0) continue;
                    found.Add(m);
                }
                catch { continue; }
            }
            return found;
        }

        /// <summary>Executes <c>[InitializeOnLoad]</c> static constructors followed by
        /// <c>[InitializeOnLoadMethod]</c> parameterless static methods across
        /// <paramref name="assemblies"/> in assembly dependency order (matching Unity Editor
        /// domain load semantics). Exceptions from individual initializers are logged as warnings
        /// and never abort remaining initializers or subsequent build callbacks.</summary>
        internal static List<string> RunInitializeOnLoad(IEnumerable<Assembly> assemblies)
        {
            var invoked = new List<string>();
            if (assemblies == null) return invoked;
            var list = new List<Assembly>();
            foreach (var asm in assemblies)
                if (asm != null) list.Add(asm);
            if (list.Count == 0) return invoked;

            var ordered = EditorInitialization.InDependencyOrder(list);
            var initMethods = new List<MethodInfo>();

            foreach (var asm in ordered)
            {
                foreach (var type in SafeTypes(asm))
                {
                    if (type == null) continue;
                    bool hasGenericParams;
                    try { hasGenericParams = type.ContainsGenericParameters; }
                    catch { continue; }
                    if (hasGenericParams) continue;

                    if (HasAttributeByName(type, InitializeOnLoadAttr))
                    {
                        string label = type.FullName ?? type.Name;
                        try
                        {
                            RuntimeHelpers.RunClassConstructor(type.TypeHandle);
                            invoked.Add(label);
                        }
                        catch (Exception ex)
                        {
                            var root = ex is TypeInitializationException tie && tie.InnerException != null ? tie.InnerException : ex;
                            Console.Error.WriteLine($"Warning: [InitializeOnLoad] '{label}' threw {root.GetType().Name}: {root.Message}");
                            Debug.LogWarning($"[InitializeOnLoad] '{label}' threw {root.GetType().Name}: {root.Message}");
                        }
                    }

                    foreach (var m in FindInitializeOnLoadMethods(type))
                        initMethods.Add(m);
                }
            }

            foreach (var method in initMethods)
            {
                string label = $"{method.DeclaringType?.FullName ?? method.DeclaringType?.Name}.{method.Name}";
                try
                {
                    method.Invoke(null, null);
                    invoked.Add(label);
                }
                catch (Exception ex)
                {
                    var root = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                    Console.Error.WriteLine($"Warning: [InitializeOnLoadMethod] '{label}' threw {root.GetType().Name}: {root.Message}");
                    Debug.LogWarning($"[InitializeOnLoadMethod] '{label}' threw {root.GetType().Name}: {root.Message}");
                }
            }

            return invoked;
        }

        readonly struct OrderedEntry
        {
            public readonly int Order;
            public readonly string Name;
            public readonly Action Invoke;

            public OrderedEntry(int order, string name, Action invoke)
            {
                Order = order;
                Name = name;
                Invoke = invoke;
            }
        }

        static IEnumerable<Type> SafeTypes(Assembly assembly)
        {
            try { return assembly.GetTypes(); }
            catch (ReflectionTypeLoadException e)
            {
                var loaded = new List<Type>();
                foreach (var t in e.Types)
                    if (t != null) loaded.Add(t);
                return loaded;
            }
            catch { return Array.Empty<Type>(); }
        }

        static bool IsConcreteClass(Type type)
        {
            if (type == null) return false;
            try { return type.IsClass && !type.IsAbstract && !type.ContainsGenericParameters; }
            catch { return false; }
        }

        static bool SafeIsAssignableFrom(Type target, Type candidate)
        {
            try { return target.IsAssignableFrom(candidate); }
            catch { return false; }
        }

        static bool TryCreateCallback<T>(Type type, out T instance, out int order) where T : class, IOrderedCallback
        {
            try
            {
                instance = (T)Activator.CreateInstance(type, nonPublic: true);
                order = instance.callbackOrder;
                return true;
            }
            catch (Exception ex)
            {
                var root = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                if (root.GetType().FullName == "UnityEditor.Build.BuildFailedException")
                    throw root;
                Console.Error.WriteLine($"Warning: build callback '{type.FullName ?? type.Name}' could not be created ({root.GetType().Name}: {root.Message})");
                instance = null;
                order = 0;
                return false;
            }
        }

        static int CompareEntries(OrderedEntry a, OrderedEntry b)
        {
            int cmp = a.Order.CompareTo(b.Order);
            return cmp != 0 ? cmp : string.Compare(a.Name, b.Name, StringComparison.Ordinal);
        }

        internal static DiscoverySummary Discover(IEnumerable<Assembly> assemblies)
        {
            var summary = new DiscoverySummary();
            if (assemblies == null) return summary;
            foreach (var asm in assemblies)
            {
                foreach (var type in SafeTypes(asm))
                {
                    if (type != null)
                    {
                        bool hasGenericParams = false;
                        try { hasGenericParams = type.ContainsGenericParameters; }
                        catch { hasGenericParams = true; }
                        if (!hasGenericParams)
                        {
                            if (HasAttributeByName(type, InitializeOnLoadAttr))
                                summary.InitializeOnLoadCount++;
                            summary.InitializeOnLoadCount += FindInitializeOnLoadMethods(type).Count;
                        }
                    }
                    if (IsConcreteClass(type))
                    {
                        if (SafeIsAssignableFrom(typeof(BuildPlayerProcessor), type))
                            summary.PreprocessCount++;

                        if (SafeIsAssignableFrom(typeof(IPreprocessBuildWithReport), type))
                            summary.PreprocessCount++;
#pragma warning disable CS0618
                        else if (SafeIsAssignableFrom(typeof(IPreprocessBuild), type))
                            summary.PreprocessCount++;
#pragma warning restore CS0618

                        if (SafeIsAssignableFrom(typeof(UnityEditor.Android.IPostGenerateGradleAndroidProject), type))
                            summary.PostGenerateGradleCount++;

                        if (SafeIsAssignableFrom(typeof(UnityEditor.Android.AndroidProjectFilesModifier), type))
                            summary.PostGenerateGradleCount++;

                        if (SafeIsAssignableFrom(typeof(IPostprocessBuildWithReport), type))
                            summary.PostprocessCount++;
#pragma warning disable CS0618
                        else if (SafeIsAssignableFrom(typeof(IPostprocessBuild), type))
                            summary.PostprocessCount++;
#pragma warning restore CS0618
                    }
                    foreach (var m in FindPostProcessBuildMethods(type))
                    {
                        _ = m;
                        summary.PostprocessCount++;
                    }
                }
            }
            return summary;
        }

        internal static List<string> RunBuildPlayerProcessors(
            IEnumerable<Assembly> assemblies,
            BuildPlayerOptions buildOptions,
            out List<(string SourcePath, string TargetRelativePath)> additionalStreamingAssets)
        {
            var context = new BuildPlayerContext(buildOptions);
            var entries = new List<OrderedEntry>();
            if (assemblies != null)
            {
                foreach (var asm in assemblies)
                {
                    foreach (var type in SafeTypes(asm))
                    {
                        if (!IsConcreteClass(type)) continue;
                        if (SafeIsAssignableFrom(typeof(BuildPlayerProcessor), type))
                        {
                            if (TryCreateCallback<BuildPlayerProcessor>(type, out var inst, out int order))
                                entries.Add(new OrderedEntry(order, type.FullName ?? type.Name, () => inst.PrepareForBuild(context)));
                        }
                    }
                }
            }
            var prev = BuildPlayerContext.ActiveInstance;
            bool prevBuilding = BuildPipeline.s_IsBuildingPlayer;
            bool prevInCall = BuildPipeline.s_InBuildPlayerCall;
            BuildPlayerContext.SetActiveInstance(context);
            // BuildPlayerProcessor.PrepareForBuild runs before the player build flag is set
            // so processors such as AddressablesPlayerBuildProcessor can invoke
            // ContentPipeline.BuildAssetBundles (which rejects BuildPipeline.isBuildingPlayer == true),
            // while still preventing recursive BuildPipeline.BuildPlayer calls.
            BuildPipeline.s_InBuildPlayerCall = true;
            BuildPipeline.s_IsBuildingPlayer = false;
            try
            {
                var invoked = ExecuteOrdered(entries);
                additionalStreamingAssets = new List<(string, string)>(context.AdditionalStreamingAssetPaths);
                return invoked;
            }
            finally
            {
                BuildPipeline.s_IsBuildingPlayer = prevBuilding;
                BuildPipeline.s_InBuildPlayerCall = prevInCall;
                BuildPlayerContext.SetActiveInstance(prev);
            }
        }

        internal static List<string> RunPreprocessBuild(IEnumerable<Assembly> assemblies, BuildReport report)
        {
            var entries = new List<OrderedEntry>();
            if (assemblies != null)
            {
                foreach (var asm in assemblies)
                {
                    foreach (var type in SafeTypes(asm))
                    {
                        if (!IsConcreteClass(type)) continue;
                        if (SafeIsAssignableFrom(typeof(IPreprocessBuildWithReport), type))
                        {
                            if (TryCreateCallback<IPreprocessBuildWithReport>(type, out var inst, out int order))
                                entries.Add(new OrderedEntry(order, type.FullName ?? type.Name, () => inst.OnPreprocessBuild(report)));
                        }
#pragma warning disable CS0618
                        else if (SafeIsAssignableFrom(typeof(IPreprocessBuild), type))
                        {
                            if (TryCreateCallback<IPreprocessBuild>(type, out var inst, out int order))
                                entries.Add(new OrderedEntry(order, type.FullName ?? type.Name, () => inst.OnPreprocessBuild(report.summary.platform, report.summary.outputPath)));
                        }
#pragma warning restore CS0618
                    }
                }
            }
            return ExecuteOrderedWhileBuildingPlayer(entries);
        }

        internal static List<string> RunPostGenerateGradleAndroidProject(IEnumerable<Assembly> assemblies, string gradlePath)
        {
            var entries = new List<OrderedEntry>();
            if (assemblies != null)
            {
                foreach (var asm in assemblies)
                {
                    foreach (var type in SafeTypes(asm))
                    {
                        if (!IsConcreteClass(type)) continue;
                        if (SafeIsAssignableFrom(typeof(UnityEditor.Android.IPostGenerateGradleAndroidProject), type))
                        {
                            if (TryCreateCallback<UnityEditor.Android.IPostGenerateGradleAndroidProject>(type, out var inst, out int order))
                                entries.Add(new OrderedEntry(order, type.FullName ?? type.Name, () => inst.OnPostGenerateGradleAndroidProject(gradlePath)));
                        }
                        if (SafeIsAssignableFrom(typeof(UnityEditor.Android.AndroidProjectFilesModifier), type))
                        {
                            if (TryCreateCallback<UnityEditor.Android.AndroidProjectFilesModifier>(type, out var modifier, out int order))
                                entries.Add(new OrderedEntry(order, type.FullName ?? type.Name, () => RunAndroidProjectFilesModifier(modifier, gradlePath)));
                        }
                    }
                }
            }
            return ExecuteOrderedWhileBuildingPlayer(entries);
        }

        static void RunAndroidProjectFilesModifier(UnityEditor.Android.AndroidProjectFilesModifier modifier, string gradlePath)
        {
            var context = modifier.Setup() ?? new UnityEditor.Android.AndroidProjectFilesModifierContext();
            var projectFiles = new UnityEditor.Android.AndroidProjectFiles();
            projectFiles.CopyDataFrom(context);
            modifier.OnModifyAndroidProjectFiles(projectFiles);
            ApplyAndroidProjectFilesModifierOutputs(gradlePath, context, projectFiles);
        }

        static void ApplyAndroidProjectFilesModifierOutputs(
            string gradlePath,
            UnityEditor.Android.AndroidProjectFilesModifierContext context,
            UnityEditor.Android.AndroidProjectFiles projectFiles)
        {
            if (string.IsNullOrEmpty(gradlePath)) return;
            string gradleRoot = Path.GetDirectoryName(gradlePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? gradlePath;

            foreach (var (source, destination) in context.m_FilesToCopy)
            {
                string resolvedSource = source;
                if (!File.Exists(resolvedSource) && !Path.IsPathRooted(resolvedSource) && !string.IsNullOrEmpty(ProjectInfo.ProjectPath))
                {
                    string candidate = Path.Combine(ProjectInfo.ProjectPath, resolvedSource);
                    if (File.Exists(candidate)) resolvedSource = candidate;
                }
                if (!File.Exists(resolvedSource)) continue;
                string dst = ResolveAndroidGradleOutputPath(gradlePath, gradleRoot, destination);
                string parent = Path.GetDirectoryName(dst);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                File.Copy(resolvedSource, dst, overwrite: true);
            }

            foreach (var kv in projectFiles.AdditionalFilesWithContentsDictionary)
            {
                string dst = ResolveAndroidGradleOutputPath(gradlePath, gradleRoot, kv.Key);
                string parent = Path.GetDirectoryName(dst);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                File.WriteAllBytes(dst, kv.Value ?? Array.Empty<byte>());
            }

            foreach (var kv in projectFiles.AdditionalManifestsDictionary)
            {
                string xml = global::Unity.Android.Gradle.Manifest.AndroidManifestUtils.GetXmlString(kv.Value);
                if (string.IsNullOrEmpty(xml)) continue;
                string dst = ResolveAndroidGradleOutputPath(gradlePath, gradleRoot, kv.Key);
                string parent = Path.GetDirectoryName(dst);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                string mainAppManifest = Path.GetFullPath(Path.Combine(gradlePath, "src", "main", "AndroidManifest.xml"));
                if (File.Exists(dst) && string.Equals(Path.GetFullPath(dst), mainAppManifest, StringComparison.OrdinalIgnoreCase))
                {
                    MergeAndroidManifestXml(dst, xml);
                }
                else
                {
                    xml = StripManifestPackageAttrForAgp8(xml);
                    File.WriteAllText(dst, xml, new UTF8Encoding(false));
                }
            }
        }

        internal static string ResolveAndroidGradleOutputPath(string gradlePath, string gradleRoot, string rawRelativePath)
        {
            string rel = (rawRelativePath ?? string.Empty).Replace('\\', '/').TrimStart('/');
            while (rel.StartsWith("./", StringComparison.Ordinal))
                rel = rel.Substring(2);

            if (rel.StartsWith("unityLibrary/", StringComparison.Ordinal))
                rel = rel.Substring("unityLibrary/".Length);
            else if (rel.StartsWith("launcher/", StringComparison.Ordinal))
                rel = rel.Substring("launcher/".Length);

            int slash = rel.IndexOf('/');
            if (slash > 0)
            {
                string firstSeg = rel.Substring(0, slash);
                if (firstSeg.EndsWith(".androidlib", StringComparison.OrdinalIgnoreCase))
                {
                    string stem = firstSeg.Substring(0, firstSeg.Length - ".androidlib".Length);
                    string rest = rel.Substring(slash + 1);
                    string matchedSubproject = FindAndroidlibSubprojectDir(gradleRoot, firstSeg, stem);
                    if (matchedSubproject != null)
                        return Path.Combine(matchedSubproject, rest.Replace('/', Path.DirectorySeparatorChar));
                }
            }

            return Path.Combine(gradlePath, rel.Replace('/', Path.DirectorySeparatorChar));
        }

        static string SanitizeAndroidlibStem(string stem)
        {
            if (string.IsNullOrEmpty(stem)) return string.Empty;
            var chars = new char[stem.Length];
            for (int i = 0; i < stem.Length; i++)
            {
                char c = stem[i];
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_';
                chars[i] = ok ? c : '_';
            }
            return new string(chars);
        }

        static string FindAndroidlibSubprojectDir(string gradleRoot, string androidlibName, string stem)
        {
            if (string.IsNullOrEmpty(gradleRoot) || !Directory.Exists(gradleRoot))
                return null;
            string direct = Path.Combine(gradleRoot, androidlibName);
            if (Directory.Exists(direct)) return direct;
            string byStem = Path.Combine(gradleRoot, stem);
            if (Directory.Exists(byStem)) return byStem;

            const string prefix = "androidlib_";
            string sanitized = SanitizeAndroidlibStem(stem);
            foreach (string dir in Directory.GetDirectories(gradleRoot))
            {
                string name = Path.GetFileName(dir);
                if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                int sep = name.IndexOf('_', prefix.Length);
                if (sep <= prefix.Length)
                    continue;
                bool allDigits = true;
                for (int i = prefix.Length; i < sep; i++)
                {
                    char c = name[i];
                    if (c < '0' || c > '9') { allDigits = false; break; }
                }
                if (!allDigits)
                    continue;
                string dirStem = name.Substring(sep + 1);
                if (string.Equals(dirStem, sanitized, StringComparison.OrdinalIgnoreCase))
                    return dir;
            }
            return null;
        }

        static string StripManifestPackageAttrForAgp8(string xml)
        {
            var doc = new XmlDocument();
            doc.LoadXml(xml);
            var manifest = doc.DocumentElement;
            if (manifest != null && manifest.HasAttribute("package"))
            {
                manifest.RemoveAttribute("package");
                var sb = new StringBuilder();
                var settings = new XmlWriterSettings
                {
                    Indent = true,
                    IndentChars = "  ",
                    OmitXmlDeclaration = false,
                    Encoding = new UTF8Encoding(false),
                };
                using (var writer = XmlWriter.Create(sb, settings))
                {
                    doc.Save(writer);
                }
                return sb.ToString().Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"");
            }
            return xml;
        }

        static void MergeAndroidManifestXml(string existingPath, string fragmentXml)
        {
            var existingDoc = new XmlDocument();
            existingDoc.Load(existingPath);
            var fragDoc = new XmlDocument();
            fragDoc.LoadXml(fragmentXml);

            var existingManifest = existingDoc.DocumentElement;
            var fragManifest = fragDoc.DocumentElement;
            if (existingManifest == null || fragManifest == null) return;

            foreach (XmlAttribute attr in fragManifest.Attributes)
            {
                if (attr.Prefix == "xmlns" && !existingManifest.HasAttribute(attr.Name))
                {
                    var nsAttr = existingDoc.CreateAttribute("xmlns", attr.LocalName, "http://www.w3.org/2000/xmlns/");
                    nsAttr.Value = attr.Value;
                    existingManifest.Attributes.Append(nsAttr);
                }
            }

            var existingApp = existingManifest.SelectSingleNode("application") as XmlElement;
            var fragApp = fragManifest.SelectSingleNode("application") as XmlElement;
            if (fragApp != null)
            {
                if (existingApp == null)
                {
                    existingManifest.AppendChild(existingDoc.ImportNode(fragApp, true));
                }
                else
                {
                    foreach (XmlAttribute attr in fragApp.Attributes)
                    {
                        if (string.IsNullOrEmpty(attr.NamespaceURI))
                            existingApp.SetAttribute(attr.LocalName, attr.Value);
                        else
                        {
                            var imported = existingDoc.CreateAttribute(attr.Prefix, attr.LocalName, attr.NamespaceURI);
                            imported.Value = attr.Value;
                            existingApp.Attributes.Append(imported);
                        }
                    }
                    foreach (XmlNode child in fragApp.ChildNodes)
                    {
                        if (child is XmlElement)
                            existingApp.AppendChild(existingDoc.ImportNode(child, true));
                    }
                }
            }
            foreach (XmlNode child in fragManifest.ChildNodes)
            {
                if (child is XmlElement el && !string.Equals(el.LocalName, "application", StringComparison.Ordinal))
                    existingManifest.AppendChild(existingDoc.ImportNode(el, true));
            }
            existingDoc.Save(existingPath);
        }

        internal static List<string> RunPostprocessBuild(IEnumerable<Assembly> assemblies, BuildReport report)
        {
            var entries = new List<OrderedEntry>();
            if (assemblies != null)
            {
                foreach (var asm in assemblies)
                {
                    foreach (var type in SafeTypes(asm))
                    {
                        if (IsConcreteClass(type))
                        {
                            if (SafeIsAssignableFrom(typeof(IPostprocessBuildWithReport), type))
                            {
                                if (TryCreateCallback<IPostprocessBuildWithReport>(type, out var inst, out int order))
                                    entries.Add(new OrderedEntry(order, type.FullName ?? type.Name, () => inst.OnPostprocessBuild(report)));
                            }
#pragma warning disable CS0618
                            else if (SafeIsAssignableFrom(typeof(IPostprocessBuild), type))
                            {
                                if (TryCreateCallback<IPostprocessBuild>(type, out var inst, out int order))
                                    entries.Add(new OrderedEntry(order, type.FullName ?? type.Name, () => inst.OnPostprocessBuild(report.summary.platform, report.summary.outputPath)));
                            }
#pragma warning restore CS0618
                        }

                        foreach (var (method, order) in FindPostProcessBuildMethods(type))
                        {
                            var captured = method;
                            string label = $"{type.FullName}.{captured.Name}";
                            entries.Add(new OrderedEntry(order, label, () =>
                                captured.Invoke(null, new object[] { report.summary.platform, report.summary.outputPath })));
                        }
                    }
                }
            }
            return ExecuteOrderedWhileBuildingPlayer(entries);
        }

        static List<string> ExecuteOrderedWhileBuildingPlayer(List<OrderedEntry> entries)
        {
            bool prevBuilding = BuildPipeline.s_IsBuildingPlayer;
            BuildPipeline.s_IsBuildingPlayer = true;
            try
            {
                return ExecuteOrdered(entries);
            }
            finally
            {
                BuildPipeline.s_IsBuildingPlayer = prevBuilding;
            }
        }

        static List<(MethodInfo Method, int Order)> FindPostProcessBuildMethods(Type type)
        {
            var found = new List<(MethodInfo, int)>();
            if (type == null) return found;
            try
            {
                if (type.ContainsGenericParameters) return found;
            }
            catch { return found; }
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly;
            MethodInfo[] methods;
            try { methods = type.GetMethods(flags); }
            catch { return found; }
            foreach (var m in methods)
            {
                try
                {
                    if (m.ContainsGenericParameters) continue;
                    var attr = m.GetCustomAttribute<PostProcessBuildAttribute>(inherit: true);
                    if (attr == null) continue;
                    var ps = m.GetParameters();
                    if (ps.Length != 2 || ps[0].ParameterType != typeof(BuildTarget) || ps[1].ParameterType != typeof(string))
                        continue;
                    found.Add((m, attr.callbackOrder));
                }
                catch { continue; }
            }
            return found;
        }

        static List<string> ExecuteOrdered(List<OrderedEntry> entries)
        {
            entries.Sort(CompareEntries);
            var invoked = new List<string>(entries.Count);
            foreach (var entry in entries)
            {
                try
                {
                    entry.Invoke();
                    invoked.Add(entry.Name);
                }
                catch (Exception ex)
                {
                    var root = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                    if (root.GetType().FullName == "UnityEditor.Build.BuildFailedException")
                    {
                        throw root;
                    }
                    Console.Error.WriteLine($"Warning: build callback '{entry.Name}' threw {root.GetType().Name}: {root.Message}");
                }
            }
            return invoked;
        }
    }
}

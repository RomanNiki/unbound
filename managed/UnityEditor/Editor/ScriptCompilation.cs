using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Unbound.Runtime;
using UnityEditor.Compilation;
using UnityEditor.Utils;
using UnityEngine;

namespace UnityEditor.Scripting.ScriptCompilation
{
    /// <summary>Mono/.NET Standard system reference directory lookup matching Unity 6000.0.71f1
    /// (<c>tests/projects/scriptcompilation</c>).</summary>
    internal static partial class MonoLibraryHelpers
    {
        static string GetUnityReferenceProfileDirectory() =>
            Path.Combine(MonoInstallationFinder.GetFrameWorksFolder(), "UnityReferenceAssemblies", "unity-4.8-api");

        static string GetSystemReference(ApiCompatibilityLevel apiCompatibilityLevel)
        {
            if (apiCompatibilityLevel == ApiCompatibilityLevel.NET_Unity_4_8)
                return GetUnityReferenceProfileDirectory();
            if (apiCompatibilityLevel == ApiCompatibilityLevel.NET_2_0)
                return MonoInstallationFinder.GetProfileDirectory("2.0-api", MonoInstallationFinder.MonoBleedingEdgeInstallation);
            return MonoInstallationFinder.GetProfileDirectory(
                BuildPipeline.CompatibilityProfileToClassLibFolder(apiCompatibilityLevel),
                MonoInstallationFinder.MonoBleedingEdgeInstallation);
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static string[] GetSystemReferenceDirectories(ApiCompatibilityLevel apiCompatibilityLevel)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.MonoLibraryHelpers.GetSystemReferenceDirectories");
                return Array.Empty<string>();
            }
            if (apiCompatibilityLevel == ApiCompatibilityLevel.NET_Standard)
            {
                return new[]
                {
                    NetStandardFinder.GetReferenceDirectory(),
                    NetStandardFinder.GetNetStandardCompatShimsDirectory(),
                    NetStandardFinder.GetNetStandardExtensionsDirectory(),
                    NetStandardFinder.GetNetStandardEditorExtensionsDirectory(),
                    NetStandardFinder.GetDotNetFrameworkCompatShimsDirectory(),
                };
            }
            if (apiCompatibilityLevel == ApiCompatibilityLevel.NET_Unity_4_8)
            {
                var frameworkDirectory = GetSystemReference(apiCompatibilityLevel);
                return new[]
                {
                    frameworkDirectory,
                    Path.Combine(frameworkDirectory, "Facades"),
                };
            }
            return new[] { GetSystemReference(apiCompatibilityLevel) };
        }
    }

    /// <summary>The Editor's script compilation state, as tools inside the Editor read it (the Test
    /// Framework finds test assemblies here, Burst its assemblies): Unbound's compiled assemblies.</summary>
    internal static partial class EditorCompilationInterface
    {
        static EditorCompilation s_Instance;

        internal static void ClearDomainDelegates(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            s_Instance?.StripDomainDelegates(oldContext);
        }

        internal static void ClearDomainState()
        {
            s_Instance?.ClearDomainState();
        }

        public static EditorCompilation Instance => s_Instance ??= new EditorCompilation();

        public static EditorScriptCompilationOptions GetAdditionalEditorScriptCompilationOptions()
        {
            if (!Compat.ScriptCompilationMeasured)
                return EditorScriptCompilationOptions.BuildingIncludingTestAssemblies;
            var options = EditorScriptCompilationOptions.BuildingEmpty;
            if (PlayerSettings.allowUnsafeCode)
                options |= EditorScriptCompilationOptions.BuildingPredefinedAssembliesAllowUnsafeCode;
            if (PlayerSettings.UseDeterministicCompilation)
                options |= EditorScriptCompilationOptions.BuildingUseDeterministicCompilation;
            return options;
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static EditorScriptCompilationOptions GetAdditionalEditorScriptCompilationOptions(AssembliesType assembliesType)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.EditorCompilationInterface.GetAdditionalEditorScriptCompilationOptions");
                return default;
            }
            var options = GetAdditionalEditorScriptCompilationOptions();
            if (EditorUserBuildSettings.development && (assembliesType == AssembliesType.Player || assembliesType == AssembliesType.PlayerWithoutTestAssemblies))
                options |= EditorScriptCompilationOptions.BuildingDevelopmentBuild;

            switch (assembliesType)
            {
                case AssembliesType.Editor:
                    options |= EditorScriptCompilationOptions.BuildingIncludingTestAssemblies;
                    options |= EditorScriptCompilationOptions.BuildingForEditor;
                    break;
                case AssembliesType.Player:
                    options |= EditorScriptCompilationOptions.BuildingIncludingTestAssemblies;
                    options &= ~EditorScriptCompilationOptions.BuildingForEditor;
                    break;
                case AssembliesType.PlayerWithoutTestAssemblies:
                    options &= ~EditorScriptCompilationOptions.BuildingIncludingTestAssemblies;
                    options &= ~EditorScriptCompilationOptions.BuildingForEditor;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(assembliesType));
            }
            return options;
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static void SetCompileScriptsOutputDirectory(string directory)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.EditorCompilationInterface.SetCompileScriptsOutputDirectory");
                return;
            }
            Instance.SetCompileScriptsOutputDirectory(directory);
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static string GetCompileScriptsOutputDirectory()
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.EditorCompilationInterface.GetCompileScriptsOutputDirectory");
                return default;
            }
            try
            {
                return Instance.GetCompileScriptsOutputDirectory();
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                return string.Empty;
            }
        }

        [Unbound.EditorFaithful("nothing compiles while playing: Unbound compiles the scripts before Play")]
        public static bool IsCompilationPending() => false;

        [Unbound.EditorFaithful("nothing compiles while playing: Unbound compiles the scripts before Play")]
        public static bool IsCompilationInProgress() => false;
    }

    internal partial class EditorCompilation : IEditorCompilation
    {
        const string DefaultOutputDirectory = "Library/ScriptAssemblies";

        string m_OutputDirectory = DefaultOutputDirectory;
        int m_CustomAssembliesGeneration = -1;
        List<CustomScriptAssembly> m_CustomAssemblies;
        List<(string Prefix, CustomScriptAssembly Assembly)> m_AsmRefPrefixes;
        CustomScriptAssembly m_PredefGlobal;
        CustomScriptAssembly m_PredefEditor;
        CustomScriptAssembly m_PredefFirstpass;
        CustomScriptAssembly m_PredefEditorFirstpass;

        /// <summary>Each compiled assembly of a recompilation, right after CompilationPipeline's
        /// assemblyCompilationFinished of it, with the same messages; its HasCompileErrors tells
        /// whether the compilation failed (package editor code, Burst's loader, reads it; matches
        /// the Unity 6000.0.71f1 Editor, tests/projects/compileevents).</summary>
        public event Action<ScriptAssembly, UnityEditor.Compilation.CompilerMessage[]> assemblyCompilationFinished;

        internal void StripDomainDelegates(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (assemblyCompilationFinished == null || oldContext == null) return;
            Action<ScriptAssembly, UnityEditor.Compilation.CompilerMessage[]> kept = null;
            foreach (Action<ScriptAssembly, UnityEditor.Compilation.CompilerMessage[]> handler in assemblyCompilationFinished.GetInvocationList())
                if (!GameDomain.BelongsTo(handler, oldContext)) kept += handler;
            assemblyCompilationFinished = kept;
        }

        internal void ClearDomainState()
        {
            m_OutputDirectory = DefaultOutputDirectory;
            m_CustomAssembliesGeneration = -1;
            m_CustomAssemblies = null;
            m_AsmRefPrefixes = null;
            m_PredefGlobal = null;
            m_PredefEditor = null;
            m_PredefFirstpass = null;
            m_PredefEditorFirstpass = null;
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public void SetCompileScriptsOutputDirectory(string directory)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.EditorCompilation.SetCompileScriptsOutputDirectory");
                return;
            }
            m_OutputDirectory = directory;
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public string GetCompileScriptsOutputDirectory()
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.EditorCompilation.GetCompileScriptsOutputDirectory");
                return default;
            }
            if (string.IsNullOrEmpty(m_OutputDirectory))
                throw new Exception("Must set an output directory through SetCompileScriptsOutputDirectory before compiling");
            return m_OutputDirectory;
        }

        void EnsureCustomAssemblies()
        {
            if (m_CustomAssemblies != null && m_CustomAssembliesGeneration == GameDomain.Generation)
                return;

            m_CustomAssembliesGeneration = GameDomain.Generation;
            var list = new List<CustomScriptAssembly>();
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void TryAddAsmdef(string assetPath, GameAssembly compiled)
            {
                if (string.IsNullOrEmpty(assetPath)) return;
                string norm = AssetPath.ReplaceSeparators(assetPath);
                if (!seenPaths.Add(norm)) return;

                string full = FileUtil.PathToAbsolutePath(norm);
                string guid = Native.IsReady ? AssetDatabase.AssetPathToGUID(norm) : "";
                if (string.IsNullOrEmpty(guid)) guid = Guid.NewGuid().ToString("N");

                CustomScriptAssembly csa = null;
                if (!string.IsNullOrEmpty(full) && File.Exists(full))
                {
                    try
                    {
                        var data = CustomScriptAssemblyData.FromJsonNoFieldValidation(File.ReadAllText(full));
                        if (!string.IsNullOrEmpty(data.name))
                            csa = CustomScriptAssembly.FromCustomScriptAssemblyData(norm, guid, data);
                    }
                    catch { }
                }

                if (csa == null && compiled != null)
                {
                    string prefix = norm.Substring(0, norm.Length - AssetPath.GetFileName(norm).Length);
                    csa = new CustomScriptAssembly
                    {
                        Name = compiled.Name,
                        RootNamespace = compiled.RootNamespace ?? "",
                        GUID = guid,
                        References = compiled.References ?? Array.Empty<string>(),
                        FilePath = norm,
                        PathPrefix = prefix,
                        AutoReferenced = true,
                        PrecompiledReferences = Array.Empty<string>(),
                        DefineConstraints = Array.Empty<string>(),
                        VersionDefines = Array.Empty<VersionDefine>(),
                        CompilerOptions = new ScriptCompilerOptions { AllowUnsafeCode = compiled.AllowUnsafe },
                        IncludePlatforms = compiled.Editor ? new[] { CustomScriptAssembly.GetPlatformFromName("Editor") } : null,
                    };
                }

                if (csa != null)
                {
                    if (compiled?.ResponseFileDefines != null)
                        csa.ResponseFileDefines = compiled.ResponseFileDefines;
                    list.Add(csa);
                }
            }

            foreach (var d in GameDomain.Descriptions)
                if (d.PluginGuid == null && !string.IsNullOrEmpty(d.Asmdef))
                    TryAddAsmdef(d.Asmdef, d);

            var asmRefFiles = new List<string>();
            var seenAsmRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void AddAsmRef(string assetPath)
            {
                string norm = AssetPath.ReplaceSeparators(assetPath);
                if (seenAsmRefs.Add(norm))
                    asmRefFiles.Add(norm);
            }

            if (Native.IsReady)
            {
                foreach (var path in AssetDatabase.GetAllAssetPaths())
                {
                    if (path.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase))
                        TryAddAsmdef(path, null);
                    else if (path.EndsWith(".asmref", StringComparison.OrdinalIgnoreCase))
                        AddAsmRef(path);
                }
            }

            // Also scan Assets/ and registered packages on disk (skipping Unity's hidden folders/files)
            // so .asmdef/.asmref files without AssetDatabase entries match unbound-project's discovery.
            static bool IsHiddenName(string name) =>
                string.IsNullOrEmpty(name)
                || name[0] == '.'
                || name[name.Length - 1] == '~'
                || name.Equals("cvs", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);

            void ScanRoot(string physicalDir, string assetPrefix)
            {
                if (string.IsNullOrEmpty(physicalDir) || !Directory.Exists(physicalDir)) return;
                string rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(physicalDir));
                string rootNorm = rootFull.Replace('\\', '/');
                var stack = new Stack<string>();
                stack.Push(rootFull);
                while (stack.Count > 0)
                {
                    string dir = stack.Pop();
                    try
                    {
                        foreach (var sub in Directory.EnumerateDirectories(dir))
                        {
                            if (!IsHiddenName(Path.GetFileName(sub)))
                                stack.Push(sub);
                        }
                        foreach (var file in Directory.EnumerateFiles(dir))
                        {
                            string fname = Path.GetFileName(file);
                            if (IsHiddenName(fname)) continue;
                            bool isAsmdef = fname.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase);
                            bool isAsmref = !isAsmdef && fname.EndsWith(".asmref", StringComparison.OrdinalIgnoreCase);
                            if (!isAsmdef && !isAsmref) continue;
                            string rel = file.Replace('\\', '/');
                            if (rel.StartsWith(rootNorm + "/", StringComparison.OrdinalIgnoreCase))
                            {
                                string assetPath = assetPrefix + "/" + rel.Substring(rootNorm.Length + 1);
                                if (isAsmdef) TryAddAsmdef(assetPath, null);
                                else AddAsmRef(assetPath);
                            }
                        }
                    }
                    catch { }
                }
            }

            string projectRoot = UnityEngine.ProjectInfo.ProjectPath;
            if (!string.IsNullOrEmpty(projectRoot))
                ScanRoot(Path.Combine(projectRoot, "Assets"), "Assets");
            foreach (var pkg in PackageManager.PackageInfo.GetAllRegisteredPackages())
                if (!string.IsNullOrEmpty(pkg.name) && !string.IsNullOrEmpty(pkg.resolvedPath))
                    ScanRoot(pkg.resolvedPath, "Packages/" + pkg.name);

            var byName = new Dictionary<string, CustomScriptAssembly>(StringComparer.Ordinal);
            var byGuid = new Dictionary<string, CustomScriptAssembly>(StringComparer.OrdinalIgnoreCase);
            foreach (var csa in list)
            {
                if (!string.IsNullOrEmpty(csa.Name) && !byName.ContainsKey(csa.Name)) byName[csa.Name] = csa;
                if (!string.IsNullOrEmpty(csa.GUID) && !byGuid.ContainsKey(csa.GUID)) byGuid[csa.GUID] = csa;
            }

            var asmRefPrefixes = new List<(string Prefix, CustomScriptAssembly Assembly)>();
            var additionalByTarget = new Dictionary<CustomScriptAssembly, List<string>>();
            foreach (var refPath in asmRefFiles)
            {
                string full = FileUtil.PathToAbsolutePath(refPath);
                if (string.IsNullOrEmpty(full) || !File.Exists(full)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(full));
                    if (!doc.RootElement.TryGetProperty("reference", out var prop) || prop.ValueKind != JsonValueKind.String)
                        continue;
                    string reference = prop.GetString();
                    if (string.IsNullOrEmpty(reference)) continue;
                    CustomScriptAssembly target = null;
                    if (CompilationPipeline.GetAssemblyDefinitionReferenceType(reference) == AssemblyDefinitionReferenceType.Guid)
                        byGuid.TryGetValue(CompilationPipeline.AssemblyDefinitionReferenceGUIDToGUID(reference), out target);
                    else
                        byName.TryGetValue(reference, out target);
                    if (target != null)
                    {
                        string prefix = refPath.Substring(0, refPath.Length - AssetPath.GetFileName(refPath).Length);
                        asmRefPrefixes.Add((prefix, target));
                        if (!additionalByTarget.TryGetValue(target, out var prefList))
                        {
                            prefList = new List<string>();
                            additionalByTarget[target] = prefList;
                        }
                        if (!prefList.Contains(prefix, StringComparer.OrdinalIgnoreCase))
                            prefList.Add(prefix);
                    }
                }
                catch { }
            }
            foreach (var kv in additionalByTarget)
            {
                kv.Value.Sort(StringComparer.Ordinal);
                kv.Key.AdditionalPrefixes = kv.Value.ToArray();
            }

            m_PredefGlobal = new CustomScriptAssembly
            {
                Name = "Assembly-CSharp",
                PathPrefix = "Assets",
                FilePath = "Assets/main.asmdef",
                GUID = Guid.NewGuid().ToString("N"),
                IsPredefined = true,
            };
            m_PredefEditor = new CustomScriptAssembly
            {
                Name = "Assembly-CSharp-Editor",
                PathPrefix = "Assets/Editor",
                FilePath = "Assets/Editor/main-editor.asmdef",
                GUID = Guid.NewGuid().ToString("N"),
                IsPredefined = true,
            };
            m_PredefFirstpass = new CustomScriptAssembly
            {
                Name = "Assembly-CSharp-firstpass",
                PathPrefix = "Assets/Plugins",
                FilePath = "Assets/Plugins/firstpass.asmdef",
                GUID = Guid.NewGuid().ToString("N"),
                IsPredefined = true,
            };
            m_PredefEditorFirstpass = new CustomScriptAssembly
            {
                Name = "Assembly-CSharp-Editor-firstpass",
                PathPrefix = "Assets/Plugins/Editor",
                FilePath = "Assets/Plugins/Editor/firstpass-editor.asmdef",
                GUID = Guid.NewGuid().ToString("N"),
                IsPredefined = true,
            };

            m_CustomAssemblies = list;
            m_AsmRefPrefixes = asmRefPrefixes;
        }

        static bool PathStartsWithPrefix(string path, string prefix, out int matchedLen)
        {
            string normPrefix = prefix.TrimEnd('/');
            if (normPrefix.Length == 0) { matchedLen = 0; return false; }
            if (path.Equals(normPrefix, StringComparison.OrdinalIgnoreCase))
            {
                matchedLen = normPrefix.Length;
                return true;
            }
            if (path.Length > normPrefix.Length
                && path.StartsWith(normPrefix, StringComparison.OrdinalIgnoreCase)
                && path[normPrefix.Length] == '/')
            {
                matchedLen = normPrefix.Length + 1;
                return true;
            }
            matchedLen = 0;
            return false;
        }

        static bool HasEditorSpecialFolder(ReadOnlySpan<char> remainingPath)
        {
            const string editorLower = "editor";
            const string editorUpper = "EDITOR";
            if (remainingPath.Length < editorLower.Length)
                return false;

            int matchOffset = 0;
            for (int i = 0; i < remainingPath.Length; i++)
            {
                if (editorLower[matchOffset] == remainingPath[i] || editorUpper[matchOffset] == remainingPath[i])
                {
                    matchOffset++;
                    if (matchOffset < editorLower.Length)
                        continue;
                    if (i + 1 >= remainingPath.Length || remainingPath[i + 1] == '/' || remainingPath[i + 1] == '\\')
                        return true;
                }
                for (; i < remainingPath.Length; i++)
                    if (remainingPath[i] == '/' || remainingPath[i] == '\\')
                        break;
                matchOffset = 0;
                if (remainingPath.Length - i < editorLower.Length)
                    return false;
            }
            return matchOffset == editorLower.Length;
        }

        CustomScriptAssembly MatchScriptPath(string scriptPath)
        {
            string fullPath = AssetPath.IsPathRooted(scriptPath)
                ? AssetPath.GetFullPath(scriptPath)
                : AssetPath.ReplaceSeparators(scriptPath);
            if (fullPath.Length == 0) return null;
            EnsureCustomAssemblies();

            CustomScriptAssembly best = null;
            int bestLen = -1;

            void Consider(string prefix, CustomScriptAssembly candidate)
            {
                if (PathStartsWithPrefix(fullPath, prefix, out int matchedLen) && matchedLen >= bestLen)
                {
                    bestLen = matchedLen;
                    best = candidate;
                }
            }

            bool rootOverridden = m_CustomAssemblies.Any(x => AssetPath.ComparePaths(x.PathPrefix, "Assets"));
            if (!rootOverridden)
            {
                Consider("Assets", m_PredefGlobal);
                Consider("Assets/Editor", m_PredefEditor);
                Consider("Assets/Plugins", m_PredefFirstpass);
                Consider("Assets/Plugins/Editor", m_PredefEditorFirstpass);
                Consider("Assets/Standard Assets", m_PredefFirstpass);
                Consider("Assets/Pro Standard Assets", m_PredefFirstpass);
                Consider("Assets/iPhone Standard Assets", m_PredefFirstpass);
            }

            foreach (var csa in m_CustomAssemblies)
                Consider(csa.PathPrefix, csa);
            foreach (var pair in m_AsmRefPrefixes)
                Consider(pair.Prefix, pair.Assembly);

            var remaining = best == null ? fullPath.AsSpan() : fullPath.AsSpan(Math.Min(bestLen, fullPath.Length));
            if (HasEditorSpecialFolder(remaining))
            {
                if (best == null || ReferenceEquals(best, m_PredefGlobal))
                    best = m_PredefEditor;
                else if (ReferenceEquals(best, m_PredefFirstpass))
                    best = m_PredefEditorFirstpass;
            }

            return best;
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public CustomScriptAssembly FindCustomScriptAssemblyFromScriptPath(string scriptPath)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.EditorCompilation.FindCustomScriptAssemblyFromScriptPath");
                return default;
            }
            return MatchScriptPath(scriptPath);
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public bool TryFindCustomScriptAssemblyFromScriptPath(string scriptPath, out CustomScriptAssembly customScriptAssembly)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                customScriptAssembly = default;
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.EditorCompilation.TryFindCustomScriptAssemblyFromScriptPath");
                return default;
            }
            customScriptAssembly = MatchScriptPath(scriptPath);
            if (customScriptAssembly is { IsPredefined: true })
                customScriptAssembly = null;
            return customScriptAssembly != null;
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public bool TryFindCustomScriptAssemblyFromAssemblyName(string assemblyName, out CustomScriptAssembly customScriptAssembly)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                customScriptAssembly = default;
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.EditorCompilation.TryFindCustomScriptAssemblyFromAssemblyName");
                return default;
            }
            EnsureCustomAssemblies();
            string cleanName = AssetPath.GetAssemblyNameWithoutExtension(assemblyName);
            foreach (var assembly in m_CustomAssemblies)
            {
                if (assembly.Name == cleanName)
                {
                    customScriptAssembly = assembly;
                    return true;
                }
            }
            customScriptAssembly = null;
            return false;
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public CustomScriptAssembly FindCustomScriptAssemblyFromAssemblyName(string assemblyName)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.EditorCompilation.FindCustomScriptAssemblyFromAssemblyName");
                return default;
            }
            if (TryFindCustomScriptAssemblyFromAssemblyName(assemblyName, out var csa))
                return csa;
            string cleanName = AssetPath.GetAssemblyNameWithoutExtension(assemblyName);
            string names = m_CustomAssemblies == null ? "" : string.Join(", ", m_CustomAssemblies.Select(a => a.Name));
            throw new InvalidOperationException($"Cannot find CustomScriptAssembly with name '{cleanName}'. Assembly names: {names}");
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public bool TryFindCustomScriptAssemblyFromAssemblyReference(string reference, out CustomScriptAssembly customScriptAssembly)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                customScriptAssembly = default;
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.EditorCompilation.TryFindCustomScriptAssemblyFromAssemblyReference");
                return default;
            }
            if (CompilationPipeline.GetAssemblyDefinitionReferenceType(reference) != AssemblyDefinitionReferenceType.Guid)
                return TryFindCustomScriptAssemblyFromAssemblyName(reference, out customScriptAssembly);

            EnsureCustomAssemblies();
            string guid = CompilationPipeline.AssemblyDefinitionReferenceGUIDToGUID(reference);
            foreach (var assembly in m_CustomAssemblies)
            {
                if (string.Equals(assembly.GUID, guid, StringComparison.OrdinalIgnoreCase))
                {
                    customScriptAssembly = assembly;
                    return true;
                }
            }
            customScriptAssembly = null;
            return false;
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public CustomScriptAssembly FindCustomScriptAssemblyFromAssemblyReference(string reference)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.EditorCompilation.FindCustomScriptAssemblyFromAssemblyReference");
                return default;
            }
            if (TryFindCustomScriptAssemblyFromAssemblyReference(reference, out var csa))
                return csa;
            throw new InvalidOperationException($"Cannot find CustomScriptAssembly with reference '{reference}'");
        }

        /// <summary>Raises <see cref="assemblyCompilationFinished"/> for a compiled assembly of a
        /// recompilation: the assembly as compiled, with the round's defines when the compilation
        /// gives them. A handler that throws is logged and the others still run, as for the
        /// pipeline's events (Unbound's choice: the Editor's own call stops at the first throw).</summary>
        internal void RaiseAssemblyCompilationFinished(string name, string[] defines, bool compilationFailed, UnityEditor.Compilation.CompilerMessage[] messages)
        {
            var handlers = assemblyCompilationFinished;
            if (handlers == null) return;
            var description = GameDomain.Descriptions.FirstOrDefault(a => a.Name == name && a.PluginGuid == null);
            ScriptAssembly assembly;
            if (description != null)
            {
                if (Compat.ScriptCompilationMeasured)
                {
                    EnsureCustomAssemblies();
                    var csa = m_CustomAssemblies.FirstOrDefault(c => c.Name == description.Name);
                    var opts = EditorCompilationInterface.GetAdditionalEditorScriptCompilationOptions(AssembliesType.Editor);
                    assembly = ToScriptAssembly(description, csa, Array.Empty<ScriptAssembly>(), m_OutputDirectory, opts);
                }
                else
                {
                    assembly = ToScriptAssemblyLegacy(description);
                }
            }
            else
            {
                assembly = new ScriptAssembly
                {
                    Filename = name + ".dll",
                    OutputDirectory = Compat.ScriptCompilationMeasured ? m_OutputDirectory : DefaultOutputDirectory,
                    ScriptAssemblyReferences = Array.Empty<ScriptAssembly>(),
                    References = Array.Empty<string>(),
                    Defines = Array.Empty<string>(),
                    Files = Array.Empty<string>(),
                };
            }
            if (defines != null) assembly.Defines = defines;
            assembly.HasCompileErrors = compilationFailed;
            foreach (Action<ScriptAssembly, UnityEditor.Compilation.CompilerMessage[]> handler in handlers.GetInvocationList())
            {
                try { handler(assembly, messages); }
                catch (Exception e) { Debug.LogException(e); }
            }
        }

        internal ScriptAssembly[] BuildScriptAssemblies(EditorScriptCompilationOptions options, string[] extraScriptingDefines)
        {
            bool buildingForEditor = (options & EditorScriptCompilationOptions.BuildingForEditor) != 0;
            bool includeTests = (options & EditorScriptCompilationOptions.BuildingIncludingTestAssemblies) != 0;
            bool devBuild = (options & EditorScriptCompilationOptions.BuildingDevelopmentBuild) != 0;
            var optimization = buildingForEditor
                ? CompilationPipeline.codeOptimization
                : (devBuild ? CodeOptimization.Debug : CodeOptimization.Release);
            string outDir = GetCompileScriptsOutputDirectory();

            EnsureCustomAssemblies();
            var csaByName = new Dictionary<string, CustomScriptAssembly>(StringComparer.Ordinal);
            foreach (var csa in m_CustomAssemblies)
                if (!string.IsNullOrEmpty(csa.Name) && !csaByName.ContainsKey(csa.Name))
                    csaByName[csa.Name] = csa;

            var descriptions = GameDomain.Descriptions.Where(a => a.PluginGuid == null).ToList();
            if (!buildingForEditor)
            {
                descriptions = descriptions.Where(d => !d.Editor).ToList();
                if (!includeTests)
                    descriptions = descriptions.Where(d => !IsTestGameAssembly(d)).ToList();
            }

            if (extraScriptingDefines != null && extraScriptingDefines.Length > 0)
            {
                descriptions = descriptions.Where(d =>
                {
                    if (d.Asmdef.Length == 0 || !csaByName.TryGetValue(d.Name, out var csa))
                        return true;
                    var constraints = csa.DefineConstraints;
                    if (constraints == null || constraints.Length == 0)
                        return true;
                    var combined = CompilationPipeline.WithDelegateDefines(d.Defines)
                        .Concat(extraScriptingDefines)
                        .Distinct(StringComparer.Ordinal)
                        .ToArray();
                    return DefineConstraintsHelper.IsDefineConstraintsCompatible(combined, constraints);
                }).ToList();
            }

            var pending = new Dictionary<string, GameAssembly>(StringComparer.Ordinal);
            foreach (var d in descriptions) pending[d.Name] = d;
            var byName = new Dictionary<string, ScriptAssembly>(StringComparer.Ordinal);

            ScriptAssembly Build(GameAssembly d, HashSet<string> visiting)
            {
                if (byName.TryGetValue(d.Name, out var done)) return done;
                visiting.Add(d.Name);
                var refs = new List<ScriptAssembly>();
                foreach (var r in d.References)
                    if (!visiting.Contains(r) && pending.TryGetValue(r, out var target))
                        refs.Add(Build(target, visiting));
                visiting.Remove(d.Name);

                csaByName.TryGetValue(d.Name, out var csa);
                var sa = ToScriptAssembly(d, csa, refs.ToArray(), outDir, options, optimization, extraScriptingDefines);
                byName[d.Name] = sa;
                return sa;
            }

            foreach (var d in descriptions) Build(d, new HashSet<string>(StringComparer.Ordinal));
            return descriptions.Select(d => byName[d.Name]).ToArray();
        }

        static bool IsTestGameAssembly(GameAssembly d) =>
            (d.Defines != null && d.Defines.Contains("UNITY_INCLUDE_TESTS")
                && d.CompiledReferences != null && d.CompiledReferences.Any(r => r.EndsWith("nunit.framework.dll", StringComparison.OrdinalIgnoreCase)))
            || (d.References != null && d.References.Contains("UnityEngine.TestRunner"));

        /// <summary>The script assemblies Unbound compiled for the Editor (all of them: Editor Play
        /// mode compiles editor and runtime assemblies).</summary>
        public ScriptAssembly[] GetAllEditorScriptAssemblies(EditorScriptCompilationOptions additionalOptions) =>
            Compat.ScriptCompilationMeasured
                ? BuildScriptAssemblies(EditorScriptCompilationOptions.BuildingForEditor | EditorScriptCompilationOptions.BuildingIncludingTestAssemblies | additionalOptions, null)
                : GameDomain.Descriptions.Where(a => a.PluginGuid == null).Select(ToScriptAssemblyLegacy).ToArray();

        public ScriptAssembly[] GetAllEditorScriptAssemblies(EditorScriptCompilationOptions additionalOptions, string[] defines) =>
            Compat.ScriptCompilationMeasured
                ? BuildScriptAssemblies(EditorScriptCompilationOptions.BuildingForEditor | EditorScriptCompilationOptions.BuildingIncludingTestAssemblies | additionalOptions, defines)
                : GameDomain.Descriptions.Where(a => a.PluginGuid == null).Select(ToScriptAssemblyLegacy).ToArray();

        public PrecompiledAssembly[] GetAllPrecompiledAssemblies() =>
            GameDomain.Descriptions.Where(a => a.PluginGuid != null).Select(a => new PrecompiledAssembly
            {
                Path = a.SourcePath ?? a.Dll,
                Flags = a.Editor ? AssemblyFlags.EditorOnly : AssemblyFlags.None,
            }).ToArray();

        static ScriptAssembly ToScriptAssemblyLegacy(GameAssembly a)
        {
            var flags = AssemblyFlags.None;
            if (a.Editor) flags |= AssemblyFlags.EditorOnly;
            if (a.Asmdef.Length == 0) flags |= AssemblyFlags.UserAssembly;
            if (a.Name.EndsWith("-firstpass", StringComparison.Ordinal) || a.Name.EndsWith("-firstpass-Editor", StringComparison.Ordinal)) flags |= AssemblyFlags.FirstPass;
            return new ScriptAssembly
            {
                Filename = a.Name + ".dll",
                OriginPath = a.Asmdef.Length > 0 ? Path.GetDirectoryName(a.Asmdef)?.Replace('\\', '/') + "/" : "Assets/",
                Flags = flags,
                OutputDirectory = DefaultOutputDirectory,
                References = a.CompiledReferences,
                Defines = a.Defines,
                Files = a.Sources,
                RootNamespace = a.RootNamespace,
                AsmDefPath = a.Asmdef,
                ScriptAssemblyReferences = Array.Empty<ScriptAssembly>(),
            };
        }

        static ScriptAssembly ToScriptAssembly(
            GameAssembly a,
            CustomScriptAssembly csa,
            ScriptAssembly[] scriptRefs,
            string outputDirectory,
            EditorScriptCompilationOptions options,
            CodeOptimization optimization = CodeOptimization.Debug,
            string[] extraScriptingDefines = null)
        {
            AssemblyFlags flags;
            if (a.Asmdef.Length > 0 && csa != null)
            {
                flags = csa.AssemblyFlags;
            }
            else
            {
                flags = AssemblyFlags.UserAssembly;
                if (a.Editor) flags |= AssemblyFlags.EditorOnly;
                if (a.Name.EndsWith("-firstpass", StringComparison.Ordinal) || a.Name.EndsWith("-firstpass-Editor", StringComparison.Ordinal))
                    flags |= AssemblyFlags.FirstPass;
            }

            var definesList = new List<string>(CompilationPipeline.WithDelegateDefines(a.Defines));
            if (extraScriptingDefines != null && extraScriptingDefines.Length > 0)
            {
                foreach (var d in extraScriptingDefines)
                    if (!string.IsNullOrEmpty(d) && !definesList.Contains(d))
                        definesList.Add(d);
            }
            if ((flags & AssemblyFlags.EditorOnly) == AssemblyFlags.EditorOnly && !definesList.Contains("UNITY_EDITOR_ONLY_COMPILATION"))
                definesList.Add("UNITY_EDITOR_ONLY_COMPILATION");

            var compilerOptions = CompilationPipeline.OptionsOf(a, optimization);
            compilerOptions.UseDeterministicCompilation =
                (options & EditorScriptCompilationOptions.BuildingUseDeterministicCompilation) != 0;
            if (a.Asmdef.Length == 0)
                compilerOptions.AllowUnsafeCode =
                    (options & EditorScriptCompilationOptions.BuildingPredefinedAssembliesAllowUnsafeCode) != 0;
            return new ScriptAssembly
            {
                Filename = a.Name + ".dll",
                OriginPath = a.Asmdef.Length > 0 ? Path.GetDirectoryName(a.Asmdef)?.Replace('\\', '/') + "/" : null,
                Flags = flags,
                OutputDirectory = outputDirectory,
                References = a.CompiledReferences,
                Defines = definesList.ToArray(),
                Files = a.Sources,
                RootNamespace = a.RootNamespace ?? "",
                AsmDefPath = a.Asmdef.Length > 0 ? a.Asmdef : null,
                ScriptAssemblyReferences = scriptRefs,
                BuildTarget = EditorUserBuildSettings.activeBuildTarget,
                CompilerOptions = compilerOptions,
            };
        }
    }

    internal partial class ScriptAssembly
    {
        BuildTarget m_BuildTarget;
        ScriptCompilerOptions m_CompilerOptions;
        string m_GeneratedResponseFile;
        bool m_SkipCodeGen;

        public ScriptAssembly()
        {
            if (Compat.ScriptCompilationMeasured)
                m_CompilerOptions = new ScriptCompilerOptions();
        }

        public string OriginPath { get; set; }
        public AssemblyFlags Flags { get; set; }

        public BuildTarget BuildTarget
        {
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            get
            {
                if (!Compat.ScriptCompilationMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.ScriptAssembly.BuildTarget");
                    return default;
                }
                return m_BuildTarget;
            }
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            set
            {
                if (!Compat.ScriptCompilationMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.ScriptAssembly.BuildTarget");
                    return;
                }
                m_BuildTarget = value;
            }
        }

        public string Filename { get; set; }
        public string OutputDirectory { get; set; }
        public ScriptAssembly[] ScriptAssemblyReferences { get; set; }
        public string[] References { get; set; }
        public string[] Defines { get; set; }
        public string[] Files { get; set; }
        public string RootNamespace { get; set; }

        public ScriptCompilerOptions CompilerOptions
        {
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            get
            {
                if (!Compat.ScriptCompilationMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.ScriptAssembly.CompilerOptions");
                    return default;
                }
                return m_CompilerOptions;
            }
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            set
            {
                if (!Compat.ScriptCompilationMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.ScriptAssembly.CompilerOptions");
                    return;
                }
                m_CompilerOptions = value;
            }
        }

        public string GeneratedResponseFile
        {
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            get
            {
                if (!Compat.ScriptCompilationMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.ScriptAssembly.GeneratedResponseFile");
                    return default;
                }
                return m_GeneratedResponseFile;
            }
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            set
            {
                if (!Compat.ScriptCompilationMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.ScriptAssembly.GeneratedResponseFile");
                    return;
                }
                m_GeneratedResponseFile = value;
            }
        }

        public bool SkipCodeGen
        {
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            get
            {
                if (!Compat.ScriptCompilationMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.ScriptAssembly.SkipCodeGen");
                    return default;
                }
                return m_SkipCodeGen;
            }
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            set
            {
                if (!Compat.ScriptCompilationMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.ScriptAssembly.SkipCodeGen");
                    return;
                }
                m_SkipCodeGen = value;
            }
        }

        public string AsmDefPath { get; set; }
        /// <summary>Whether the compilation that compiled it failed.</summary>
        public bool HasCompileErrors { get; set; }
        public string FullPath => Compat.ScriptCompilationMeasured
            ? AssetPath.Combine(OutputDirectory, Filename)
            : OutputDirectory + "/" + Filename;

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public string[] GetAllReferences()
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.ScriptAssembly.GetAllReferences");
                return Array.Empty<string>();
            }
            return (References ?? Array.Empty<string>())
                .Concat((ScriptAssemblyReferences ?? Array.Empty<ScriptAssembly>()).Select(a => a.FullPath))
                .ToArray();
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public IEnumerable<ScriptAssembly> AllRecursiveScripAssemblyReferencesIncludingSelf()
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.ScriptAssembly.AllRecursiveScripAssemblyReferencesIncludingSelf");
                return Array.Empty<ScriptAssembly>();
            }
            return (ScriptAssemblyReferences ?? Array.Empty<ScriptAssembly>())
                .SelectMany(a => a.AllRecursiveScripAssemblyReferencesIncludingSelf())
                .Concat(new[] { this });
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public string[] GetResponseFiles()
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.ScriptAssembly.GetResponseFiles");
                return Array.Empty<string>();
            }
            string projectPath = !string.IsNullOrEmpty(Application.dataPath)
                ? Path.GetDirectoryName(Application.dataPath)
                : UnityEngine.ProjectInfo.ProjectPath;
            if (projectPath != null)
                projectPath = AssetPath.ReplaceSeparators(projectPath);

            if (!string.IsNullOrEmpty(OriginPath))
            {
                string folder = Path.IsPathRooted(OriginPath)
                    ? AssetPath.ReplaceSeparators(OriginPath)
                    : !string.IsNullOrEmpty(projectPath)
                        ? AssetPath.Combine(projectPath, OriginPath)
                        : FileUtil.PathToAbsolutePath(OriginPath);
                if (!string.IsNullOrEmpty(folder))
                {
                    string folderCsc = AssetPath.Combine(folder, "csc.rsp");
                    if (File.Exists(folderCsc))
                        return new[] { folderCsc };
                }
            }

            if (!string.IsNullOrEmpty(projectPath))
            {
                string rootCsc = AssetPath.Combine(projectPath, "Assets", "csc.rsp");
                if (File.Exists(rootCsc))
                    return new[] { rootCsc };
                string rootMcs = AssetPath.Combine(projectPath, "Assets", "mcs.rsp");
                if (File.Exists(rootMcs))
                    return new[] { rootMcs };
            }

            return Array.Empty<string>();
        }
    }

    internal partial struct PrecompiledAssembly
    {
        public string Path;
        public AssemblyFlags Flags;
        public bool Redirected;
    }

    [Flags]
    internal enum AssemblyFlags
    {
        None = 0,
        EditorOnly = 1,
        UseForMono = 2,
        UseForDotNet = 4,
        FirstPass = 8,
        ExcludedForRuntimeCode = 0x10,
        UserAssembly = 0x20,
        ExplicitlyReferenced = 0x40,
        ExplicitReferences = 0x80,
        UnityModule = 0x100,
        NoEngineReferences = 0x200,
        SuppressCompilerWarnings = 0x400,
        ValidateAssembly = 0x2000,
    }

    [Flags]
    internal enum EditorScriptCompilationOptions
    {
        BuildingEmpty = 0,
        BuildingDevelopmentBuild = 1,
        BuildingForEditor = 2,
        BuildingEditorOnlyAssembly = 4,
        BuildingForIl2Cpp = 8,
        BuildingWithAsserts = 0x10,
        BuildingIncludingTestAssemblies = 0x20,
        BuildingPredefinedAssembliesAllowUnsafeCode = 0x40,
        BuildingForHeadlessPlayer = 0x80,
        BuildingUseDeterministicCompilation = 0x200,
        BuildingWithoutScriptUpdater = 0x800,
        BuildingExtractTypeDB = 0x1000,
        BuildingSkipCompile = 0x2000,
        BuildingCleanCompilation = 0x4000,
    }

    internal partial interface IEditorCompilation
    {
    }
}

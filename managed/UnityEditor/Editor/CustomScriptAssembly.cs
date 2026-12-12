using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Unbound.Runtime;
using UnityEditor.Compilation;
using UnityEditor.Utils;
using UnityEngine;

namespace UnityEditor.Scripting.ScriptCompilation
{
    internal partial class SymbolNameRestrictions
    {
        const int k_MaxLength = 247;

        public SymbolNameRestrictions()
        {
            if (!Compat.ScriptCompilationMeasured)
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.SymbolNameRestrictions.ctor");
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static bool IsValid(string name)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.SymbolNameRestrictions.IsValid");
                return default;
            }
            if (string.IsNullOrEmpty(name) || name.Length > k_MaxLength)
                return false;
            if (char.IsNumber(name[0]))
                return false;
            foreach (var chr in name)
            {
                if (char.IsLetter(chr) || char.IsNumber(chr) || chr == '_')
                    continue;
                return false;
            }
            return true;
        }
    }

    /// <summary>Script compilation path helper matching Unity 6000.0.71f1
    /// (<c>tests/projects/scriptcompilation</c>).</summary>
    internal static partial class AssetPath
    {
        public static readonly char Separator = '/';

        static char FastToLower(char c) => c >= 'A' && c <= 'Z' ? (char)(c + ('a' - 'A')) : c;
        static bool IsPathSeparator(char c) => c == '/' || c == '\\';

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static bool ComparePaths(string left, string right)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.AssetPath.ComparePaths");
                return default;
            }
            var lengthDiff = left.Length - right.Length;
            if (lengthDiff > 1 || lengthDiff < -1)
                return false;

            for (int i = 0; i < left.Length || i < right.Length; i++)
            {
                char leftCharLower = ' ';
                char rightCharLower = ' ';
                if (i < left.Length)
                {
                    leftCharLower = FastToLower(left[i]);
                    leftCharLower = IsPathSeparator(leftCharLower) ? ' ' : leftCharLower;
                }
                if (i < right.Length)
                {
                    rightCharLower = FastToLower(right[i]);
                    rightCharLower = IsPathSeparator(rightCharLower) ? ' ' : rightCharLower;
                }
                if (leftCharLower != rightCharLower)
                    return false;
            }
            return true;
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static string GetFullPath(string path)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.AssetPath.GetFullPath");
                return default;
            }
            return ReplaceSeparators(Path.GetFullPath(path.NormalizePath()));
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static string Combine(params string[] paths)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.AssetPath.Combine");
                return default;
            }
            return ReplaceSeparators(Paths.Combine(paths));
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static string Combine(string path1, string path2)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.AssetPath.Combine");
                return default;
            }
            return ReplaceSeparators(Path.Combine(path1, path2));
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static bool IsPathRooted(string path)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.AssetPath.IsPathRooted");
                return default;
            }
            return Path.IsPathRooted(path.NormalizePath());
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static string GetFileName(string path)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.AssetPath.GetFileName");
                return default;
            }
            return Path.GetFileName(path.NormalizePath());
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static string GetExtension(string path)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.AssetPath.GetExtension");
                return default;
            }
            return Path.GetExtension(path.NormalizePath());
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static string GetDirectoryName(string path)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.AssetPath.GetDirectoryName");
                return default;
            }
            return ReplaceSeparators(Path.GetDirectoryName(path.NormalizePath()));
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static string ReplaceSeparators(string path)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.AssetPath.ReplaceSeparators");
                return default;
            }
            if (path == null) return null;
            int length = path.Length;
            var chars = new char[length];
            for (int i = 0; i < length; ++i)
                chars[i] = path[i] == '\\' ? Separator : path[i];
            return new string(chars);
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static bool Exists(string path)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.AssetPath.Exists");
                return default;
            }
            return File.Exists(path);
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static string GetAssemblyNameWithoutExtension(string assemblyName)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.AssetPath.GetAssemblyNameWithoutExtension");
                return default;
            }
            if (GetExtension(assemblyName) == ".dll")
                return Path.GetFileNameWithoutExtension(assemblyName.NormalizePath());
            return Path.GetFileName(assemblyName.NormalizePath());
        }
    }

    internal static partial class UnityCodeGenHelpers
    {
        const string k_CompilerSuffix = ".Compiler";
        const string k_CodeGenSuffix = ".CodeGen";
        const string k_CompilerTestsSuffix = ".Compiler.Tests";
        const string k_CodeGenTestsSuffix = ".CodeGen.Tests";
        const string k_CodeGenPrefix = "Unity.";

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static bool IsCodeGen(string assemblyName)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.UnityCodeGenHelpers.IsCodeGen");
                return default;
            }
            var name = AssetPath.GetAssemblyNameWithoutExtension(assemblyName);
            if (name.StartsWith(k_CodeGenPrefix, StringComparison.OrdinalIgnoreCase) && name.EndsWith(k_CompilerSuffix, StringComparison.OrdinalIgnoreCase))
                return true;
            if (name.StartsWith(k_CodeGenPrefix, StringComparison.OrdinalIgnoreCase) && name.EndsWith(k_CodeGenSuffix, StringComparison.OrdinalIgnoreCase))
                return true;
            return false;
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static bool IsCodeGenTest(string assemblyName)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.UnityCodeGenHelpers.IsCodeGenTest");
                return default;
            }
            var name = AssetPath.GetAssemblyNameWithoutExtension(assemblyName);
            if (name.StartsWith(k_CodeGenPrefix, StringComparison.OrdinalIgnoreCase) && name.EndsWith(k_CompilerTestsSuffix, StringComparison.OrdinalIgnoreCase))
                return true;
            if (name.StartsWith(k_CodeGenPrefix, StringComparison.OrdinalIgnoreCase) && name.EndsWith(k_CodeGenTestsSuffix, StringComparison.OrdinalIgnoreCase))
                return true;
            return false;
        }
    }

    internal static partial class DefineConstraintsHelper
    {
        public const string Not = "!";
        public const string Or = "||";
        public static readonly char[] k_ValidWhitespaces = { ' ', '\t' };

        static Regex s_SplitAndKeep;

        public enum DefineConstraintStatus
        {
            Compatible = 0,
            Incompatible = 1,
            Invalid = 2,
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static bool IsDefineConstraintsCompatible(string[] defines, string[] defineConstraints)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.DefineConstraintsHelper.IsDefineConstraintsCompatible");
                return default;
            }
            return IsDefineConstraintsCompatible_Enumerable(defines, defineConstraints);
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static bool IsDefineConstraintsCompatible_Enumerable(IEnumerable<string> defines, IEnumerable<string> defineConstraints)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.DefineConstraintsHelper.IsDefineConstraintsCompatible_Enumerable");
                return default;
            }
            if ((defines == null && defineConstraints == null) || defineConstraints == null || !defineConstraints.Any())
                return true;

            foreach (var constraint in defineConstraints)
            {
                if (GetDefineConstraintCompatibility(defines, constraint) != DefineConstraintStatus.Compatible)
                    return false;
            }
            return true;
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        internal static DefineConstraintStatus GetDefineConstraintCompatibility(IEnumerable<string> defines, string defineConstraints)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.DefineConstraintsHelper.GetDefineConstraintCompatibility");
                return default;
            }
            if (string.IsNullOrEmpty(defineConstraints))
                return DefineConstraintStatus.Invalid;

            s_SplitAndKeep ??= new Regex("(\\|\\|)", RegexOptions.Compiled);
            var splitDefineConstraints = s_SplitAndKeep.Split(defineConstraints);
            for (var i = 0; i < splitDefineConstraints.Length; ++i)
                splitDefineConstraints[i] = splitDefineConstraints[i].Trim(k_ValidWhitespaces);

            for (var i = 0; i < splitDefineConstraints.Length; ++i)
            {
                if (splitDefineConstraints[i] == Or && i < splitDefineConstraints.Length - 1 && splitDefineConstraints[i + 1] == Or)
                    return DefineConstraintStatus.Invalid;
            }

            var notExpectedDefines = new HashSet<string>(splitDefineConstraints.Where(x => x.StartsWith(Not, StringComparison.Ordinal) && x != Or).Select(x => x.Substring(1)));
            var expectedDefines = new HashSet<string>(splitDefineConstraints.Where(x => !x.StartsWith(Not, StringComparison.Ordinal) && x != Or));

            if (defines == null || !defines.Any())
                return expectedDefines.Count > 0 ? DefineConstraintStatus.Incompatible : DefineConstraintStatus.Compatible;

            foreach (var define in expectedDefines)
                if (!SymbolNameRestrictions.IsValid(define))
                    return DefineConstraintStatus.Invalid;

            foreach (var define in notExpectedDefines)
                if (!SymbolNameRestrictions.IsValid(define))
                    return DefineConstraintStatus.Invalid;

            if (expectedDefines.Overlaps(notExpectedDefines))
            {
                var complement = new HashSet<string>(expectedDefines);
                expectedDefines.ExceptWith(notExpectedDefines);
                notExpectedDefines.ExceptWith(complement);
            }

            if (expectedDefines.Count == 0 && notExpectedDefines.Count == 0)
                return DefineConstraintStatus.Invalid;

            var expectedDefinesResult = DefineConstraintStatus.Incompatible;
            foreach (var define in expectedDefines)
            {
                if (defines.Contains(define))
                {
                    expectedDefinesResult = DefineConstraintStatus.Compatible;
                    break;
                }
            }

            if (expectedDefines.Count > 0 && notExpectedDefines.Count == 0)
                return expectedDefinesResult;

            var notExpectedDefinesResult = DefineConstraintStatus.Compatible;
            foreach (var define in notExpectedDefines)
            {
                if (defines.Contains(define))
                {
                    notExpectedDefinesResult = DefineConstraintStatus.Incompatible;
                    break;
                }
            }

            if (notExpectedDefines.Count > 0 && expectedDefines.Count == 0)
                return notExpectedDefinesResult;

            if (expectedDefinesResult == DefineConstraintStatus.Compatible || notExpectedDefinesResult == DefineConstraintStatus.Compatible)
                return DefineConstraintStatus.Compatible;

            return DefineConstraintStatus.Incompatible;
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        internal static bool IsDefineConstraintValid(string define)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.DefineConstraintsHelper.IsDefineConstraintValid");
                return default;
            }
            if (define == null)
                return false;

            var splitDefines = define.Split(new[] { Or }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var d in splitDefines)
            {
                var finalDefine = d.Trim(k_ValidWhitespaces);
                finalDefine = finalDefine.StartsWith(Not, StringComparison.Ordinal) ? finalDefine.Substring(1) : finalDefine;
                if (!SymbolNameRestrictions.IsValid(finalDefine))
                    return false;
            }
            return true;
        }
    }

    [Serializable]
    internal partial class VersionDefine
    {
        public string name;
        public string expression;
        public string define;

        public VersionDefine()
        {
            if (!Compat.ScriptCompilationMeasured)
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.VersionDefine.ctor");
        }
    }

    [Serializable]
    internal partial class CustomScriptAssemblyData
    {
        public string name;
        public string rootNamespace;
        public string[] references;
        public string[] includePlatforms;
        public string[] excludePlatforms;
        public bool allowUnsafeCode;
        public bool overrideReferences;
        public string[] precompiledReferences;
        public bool autoReferenced;
        public string[] defineConstraints;
        public VersionDefine[] versionDefines;
        public bool noEngineReferences;

        static readonly Dictionary<string, string> s_RenamedReferences = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Unity.RenderPipelines.Lightweight.Editor"] = "Unity.RenderPipelines.Universal.Editor",
            ["Unity.RenderPipelines.Lightweight.Runtime"] = "Unity.RenderPipelines.Universal.Runtime",
        };

        public CustomScriptAssemblyData()
        {
            if (!Compat.ScriptCompilationMeasured)
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssemblyData.ctor");
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static CustomScriptAssemblyData FromJson(string json)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssemblyData.FromJson");
                return default;
            }
            var assemblyData = FromJsonNoFieldValidation(json);
            assemblyData.ValidateFields();
            return assemblyData;
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static CustomScriptAssemblyData FromJsonNoFieldValidation(string json)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssemblyData.FromJsonNoFieldValidation");
                return default;
            }
            var assemblyData = new CustomScriptAssemblyWithLegacyData { autoReferenced = true };
            JsonUtility.FromJsonOverwrite(json, assemblyData);
            UpdateRenamedReferences(assemblyData);
            assemblyData.UpdateLegacyData();
            return assemblyData;
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public void ValidateFields()
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssemblyData.ValidateFields");
                return;
            }
            if (string.IsNullOrEmpty(name))
                throw new Exception("Required property 'name' not set");
            if (excludePlatforms != null && excludePlatforms.Length > 0 && includePlatforms != null && includePlatforms.Length > 0)
                throw new Exception("Both 'excludePlatforms' and 'includePlatforms' are set.");
            if (autoReferenced && UnityCodeGenHelpers.IsCodeGen(name))
                throw new Exception($"Assembly '{name}' is a CodeGen assembly and cannot be Auto Referenced");
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static string ToJson(CustomScriptAssemblyData data)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssemblyData.ToJson");
                return default;
            }
            return JsonUtility.ToJson(data, true);
        }

        static void UpdateRenamedReferences(CustomScriptAssemblyData data)
        {
            if (data.references == null || data.references.Length == 0)
                return;

            HashSet<string> additionalReferences = null;
            for (int i = 0; i < data.references.Length; ++i)
            {
                if (!s_RenamedReferences.TryGetValue(data.references[i], out var newReference))
                    continue;
                additionalReferences ??= new HashSet<string>();
                additionalReferences.Add(newReference);
            }

            if (additionalReferences != null && additionalReferences.Count > 0)
            {
                for (int i = 0; i < data.references.Length; ++i)
                    additionalReferences.Remove(data.references[i]);
                if (additionalReferences.Count > 0)
                    data.references = data.references.Concat(additionalReferences).ToArray();
            }
        }

        [Serializable]
        sealed class CustomScriptAssemblyWithLegacyData : CustomScriptAssemblyData
        {
            public string[] optionalUnityReferences;

            public void UpdateLegacyData()
            {
                if (optionalUnityReferences != null && optionalUnityReferences.Any())
                {
                    autoReferenced = false;
                    overrideReferences = true;
                    references ??= Array.Empty<string>();
                    precompiledReferences ??= Array.Empty<string>();
                    defineConstraints ??= Array.Empty<string>();
                    AddTo(ref references, "UnityEngine.TestRunner", "UnityEditor.TestRunner");
                    AddTo(ref precompiledReferences, "nunit.framework.dll");
                    AddTo(ref defineConstraints, "UNITY_INCLUDE_TESTS");
                }
            }

            static void AddTo(ref string[] array, params string[] additionalValues)
            {
                var z = new string[array.Length + additionalValues.Length];
                array.CopyTo(z, 0);
                additionalValues.CopyTo(z, array.Length);
                array = z;
            }
        }
    }

    internal partial struct CustomScriptAssemblyPlatform
    {
        string m_Name;
        string m_DisplayName;
        BuildTarget m_BuildTarget;
        bool m_HasSubTarget;
        int m_SubTarget;

        public string Name
        {
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            readonly get
            {
                if (!Compat.ScriptCompilationMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssemblyPlatform.Name");
                    return default;
                }
                return m_Name;
            }
            private set => m_Name = value;
        }

        public string DisplayName
        {
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            readonly get
            {
                if (!Compat.ScriptCompilationMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssemblyPlatform.DisplayName");
                    return default;
                }
                return m_DisplayName;
            }
            private set => m_DisplayName = value;
        }

        public BuildTarget BuildTarget
        {
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            readonly get
            {
                if (!Compat.ScriptCompilationMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssemblyPlatform.BuildTarget");
                    return default;
                }
                return m_BuildTarget;
            }
            private set => m_BuildTarget = value;
        }

        public bool HasSubTarget
        {
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            readonly get
            {
                if (!Compat.ScriptCompilationMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssemblyPlatform.HasSubTarget");
                    return default;
                }
                return m_HasSubTarget;
            }
            private set => m_HasSubTarget = value;
        }

        public int SubTarget
        {
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            readonly get
            {
                if (!Compat.ScriptCompilationMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssemblyPlatform.SubTarget");
                    return default;
                }
                return m_SubTarget;
            }
            private set => m_SubTarget = value;
        }

        public CustomScriptAssemblyPlatform(string name, string displayName, BuildTarget buildTarget, bool hasSubTarget = false, int subTarget = 0) : this()
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssemblyPlatform.ctor");
                return;
            }
            Name = name;
            DisplayName = displayName;
            BuildTarget = buildTarget;
            HasSubTarget = hasSubTarget;
            SubTarget = subTarget;
        }

        public CustomScriptAssemblyPlatform(string name, BuildTarget buildTarget, bool hasSubTarget = false, int subTarget = 0)
            : this(name, name, buildTarget, hasSubTarget, subTarget)
        {
        }
    }

    /// <summary>Custom script assembly (.asmdef) description matching Unity 6000.0.71f1
    /// (<c>tests/projects/scriptcompilation</c>).</summary>
    internal partial class CustomScriptAssembly
    {
        string m_FilePath;
        string m_PathPrefix;
        string m_Name;
        string m_RootNamespace;
        string m_GUID;
        string[] m_References;
        string[] m_AdditionalPrefixes;
        CustomScriptAssemblyPlatform[] m_IncludePlatforms;
        CustomScriptAssemblyPlatform[] m_ExcludePlatforms;
        ScriptCompilerOptions m_CompilerOptions;
        bool m_OverrideReferences;
        string[] m_PrecompiledReferences;
        bool m_AutoReferenced;
        string[] m_DefineConstraints;
        VersionDefine[] m_VersionDefines;
        string[] m_ResponseFileDefines;
        bool m_NoEngineReferences;
        AssemblyFlags m_AssemblyFlags = AssemblyFlags.None;
        bool m_IsPredefined;

        static List<CustomScriptAssemblyPlatform> s_Platforms;
        static CustomScriptAssemblyPlatform[] s_DeprecatedPlatforms;
        static string[] s_RenamedPlatforms = { "Bratwurst" };

        public CustomScriptAssembly()
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.ctor");
                return;
            }
            m_CompilerOptions = new ScriptCompilerOptions();
        }

        static List<CustomScriptAssemblyPlatform> EnsurePlatforms()
        {
            if (s_Platforms != null) return s_Platforms;
            var list = new List<CustomScriptAssemblyPlatform>
            {
                new CustomScriptAssemblyPlatform("Editor", "Editor", BuildTarget.NoTarget),
                new CustomScriptAssemblyPlatform("WindowsStandalone64", "Windows 64-bit", BuildTarget.StandaloneWindows64),
                new CustomScriptAssemblyPlatform("WindowsStandalone32", "Windows 32-bit", BuildTarget.StandaloneWindows),
                new CustomScriptAssemblyPlatform("macOSStandalone", "macOS", BuildTarget.StandaloneOSX),
                new CustomScriptAssemblyPlatform("LinuxStandalone64", "Linux", BuildTarget.StandaloneLinux64),
                new CustomScriptAssemblyPlatform("Android", "Android\u2122", BuildTarget.Android),
                new CustomScriptAssemblyPlatform("iOS", "iOS", BuildTarget.iOS),
                new CustomScriptAssemblyPlatform("PS4", "PlayStation\u00AE4", BuildTarget.PS4),
                new CustomScriptAssemblyPlatform("PS5", "PlayStation\u00AE5", BuildTarget.PS5),
                new CustomScriptAssemblyPlatform("XboxOne", "Xbox One (Legacy XDK)", BuildTarget.XboxOne),
                new CustomScriptAssemblyPlatform("GameCoreXboxOne", "Xbox One", BuildTarget.GameCoreXboxOne),
                new CustomScriptAssemblyPlatform("GameCoreScarlett", "Xbox Series X|S", BuildTarget.GameCoreXboxSeries),
                new CustomScriptAssemblyPlatform("Switch", "Nintendo Switch\u2122", BuildTarget.Switch),
                new CustomScriptAssemblyPlatform("WebGL", "WebGL", BuildTarget.WebGL),
                new CustomScriptAssemblyPlatform("WSA", "Universal Windows Platform", BuildTarget.WSAPlayer),
                new CustomScriptAssemblyPlatform("tvOS", "tvOS", BuildTarget.tvOS),
                new CustomScriptAssemblyPlatform("VisionOS", "visionOS", BuildTarget.VisionOS),
                new CustomScriptAssemblyPlatform("CloudRendering", "Linux Headless Simulation", BuildTarget.LinuxHeadlessSimulation),
                new CustomScriptAssemblyPlatform("EmbeddedLinux", "Embedded Linux", BuildTarget.EmbeddedLinux),
                new CustomScriptAssemblyPlatform("QNX", "QNX\u00AE", BuildTarget.QNX),
                new CustomScriptAssemblyPlatform("Kepler", "Kepler", BuildTarget.Kepler),
                new CustomScriptAssemblyPlatform("Switch2", "Nintendo Switch 2", BuildTarget.Switch2),
            };
            if (OperatingSystem.IsWindows())
                list.Insert(2, new CustomScriptAssemblyPlatform("WindowsStandalone64Server", "Windows Dedicated Server", BuildTarget.StandaloneWindows64, true, 1));
            else if (OperatingSystem.IsMacOS())
                list.Insert(4, new CustomScriptAssemblyPlatform("macOSStandaloneServer", "macOS Dedicated Server", BuildTarget.StandaloneOSX, true, 1));
            else if (OperatingSystem.IsLinux())
                list.Insert(5, new CustomScriptAssemblyPlatform("LinuxStandalone64Server", "Linux Dedicated Server", BuildTarget.StandaloneLinux64, true, 1));
            s_Platforms = list;
            return s_Platforms;
        }

        static CustomScriptAssemblyPlatform[] EnsureDeprecatedPlatforms()
        {
            if (s_DeprecatedPlatforms != null) return s_DeprecatedPlatforms;
#pragma warning disable 0618
            s_DeprecatedPlatforms = new[]
            {
                new CustomScriptAssemblyPlatform("PSMobile", BuildTarget.PSM),
                new CustomScriptAssemblyPlatform("Tizen", BuildTarget.Tizen),
                new CustomScriptAssemblyPlatform("WiiU", BuildTarget.WiiU),
                new CustomScriptAssemblyPlatform("Nintendo3DS", BuildTarget.N3DS),
                new CustomScriptAssemblyPlatform("PSVita", BuildTarget.PSP2),
                new CustomScriptAssemblyPlatform("LinuxStandalone32", BuildTarget.StandaloneLinux),
                new CustomScriptAssemblyPlatform("LinuxStandaloneUniversal", BuildTarget.StandaloneLinuxUniversal),
                new CustomScriptAssemblyPlatform("Lumin", BuildTarget.Lumin),
                new CustomScriptAssemblyPlatform("Stadia", BuildTarget.Stadia),
            };
#pragma warning restore 0618
            return s_DeprecatedPlatforms;
        }

        public string FilePath
        {
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            get { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.FilePath"); return default; } return m_FilePath; }
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            set { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.FilePath"); return; } m_FilePath = value; }
        }

        public string PathPrefix
        {
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            get { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.PathPrefix"); return default; } return m_PathPrefix; }
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            set { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.PathPrefix"); return; } m_PathPrefix = value; }
        }

        public string Name
        {
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            get { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.Name"); return default; } return m_Name; }
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            set { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.Name"); return; } m_Name = value; }
        }

        public string RootNamespace
        {
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            get { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.RootNamespace"); return default; } return m_RootNamespace; }
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            set { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.RootNamespace"); return; } m_RootNamespace = value; }
        }

        public string GUID
        {
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            get { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.GUID"); return default; } return m_GUID; }
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            set { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.GUID"); return; } m_GUID = value; }
        }

        public string[] References
        {
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            get { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.References"); return Array.Empty<string>(); } return m_References; }
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            set { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.References"); return; } m_References = value; }
        }

        public string[] AdditionalPrefixes
        {
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            get { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.AdditionalPrefixes"); return Array.Empty<string>(); } return m_AdditionalPrefixes; }
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            set { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.AdditionalPrefixes"); return; } m_AdditionalPrefixes = value; }
        }

        public CustomScriptAssemblyPlatform[] IncludePlatforms
        {
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            get { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.IncludePlatforms"); return Array.Empty<CustomScriptAssemblyPlatform>(); } return m_IncludePlatforms; }
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            set { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.IncludePlatforms"); return; } m_IncludePlatforms = value; }
        }

        public CustomScriptAssemblyPlatform[] ExcludePlatforms
        {
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            get { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.ExcludePlatforms"); return Array.Empty<CustomScriptAssemblyPlatform>(); } return m_ExcludePlatforms; }
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            set { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.ExcludePlatforms"); return; } m_ExcludePlatforms = value; }
        }

        public ScriptCompilerOptions CompilerOptions
        {
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            get { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.CompilerOptions"); return default; } return m_CompilerOptions; }
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            set { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.CompilerOptions"); return; } m_CompilerOptions = value; }
        }

        public bool OverrideReferences
        {
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            get { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.OverrideReferences"); return default; } return m_OverrideReferences; }
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            set { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.OverrideReferences"); return; } m_OverrideReferences = value; }
        }

        public string[] PrecompiledReferences
        {
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            get { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.PrecompiledReferences"); return Array.Empty<string>(); } return m_PrecompiledReferences; }
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            set { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.PrecompiledReferences"); return; } m_PrecompiledReferences = value; }
        }

        public bool AutoReferenced
        {
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            get { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.AutoReferenced"); return default; } return m_AutoReferenced; }
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            set { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.AutoReferenced"); return; } m_AutoReferenced = value; }
        }

        public string[] DefineConstraints
        {
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            get { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.DefineConstraints"); return Array.Empty<string>(); } return m_DefineConstraints; }
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            set { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.DefineConstraints"); return; } m_DefineConstraints = value; }
        }

        public VersionDefine[] VersionDefines
        {
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            get { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.VersionDefines"); return Array.Empty<VersionDefine>(); } return m_VersionDefines; }
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            set { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.VersionDefines"); return; } m_VersionDefines = value; }
        }

        public string[] ResponseFileDefines
        {
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            get { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.ResponseFileDefines"); return Array.Empty<string>(); } return m_ResponseFileDefines; }
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            set { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.ResponseFileDefines"); return; } m_ResponseFileDefines = value; }
        }

        public bool NoEngineReferences
        {
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            get { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.NoEngineReferences"); return default; } return m_NoEngineReferences; }
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            set { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.NoEngineReferences"); return; } m_NoEngineReferences = value; }
        }

        public bool IsPredefined
        {
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            get { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.IsPredefined"); return default; } return m_IsPredefined; }
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            set { if (!Compat.ScriptCompilationMeasured) { Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.IsPredefined"); return; } m_IsPredefined = value; }
        }

        public AssemblyFlags AssemblyFlags
        {
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            get
            {
                if (!Compat.ScriptCompilationMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.AssemblyFlags");
                    return default;
                }
                if (m_AssemblyFlags != AssemblyFlags.None)
                    return m_AssemblyFlags;

                m_AssemblyFlags = AssemblyFlags.UserAssembly;

                if (m_IncludePlatforms != null && m_IncludePlatforms.Length == 1 && m_IncludePlatforms[0].BuildTarget == BuildTarget.NoTarget)
                    m_AssemblyFlags |= AssemblyFlags.EditorOnly;
                if (m_OverrideReferences)
                    m_AssemblyFlags |= AssemblyFlags.ExplicitReferences;
                if (!m_AutoReferenced)
                    m_AssemblyFlags |= AssemblyFlags.ExplicitlyReferenced;
                if (m_NoEngineReferences)
                    m_AssemblyFlags |= AssemblyFlags.NoEngineReferences;

                if (!string.IsNullOrEmpty(m_PathPrefix)
                    && AssetDatabase.TryGetAssetFolderInfo(m_PathPrefix, out _, out bool immutable)
                    && immutable)
                {
                    m_AssemblyFlags |= AssemblyFlags.SuppressCompilerWarnings;
                }

                return m_AssemblyFlags;
            }
        }

        public static List<CustomScriptAssemblyPlatform> Platforms
        {
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            get
            {
                if (!Compat.ScriptCompilationMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.Platforms");
                    return new List<CustomScriptAssemblyPlatform>();
                }
                return EnsurePlatforms();
            }
            private set => s_Platforms = value;
        }

        public static CustomScriptAssemblyPlatform[] DeprecatedPlatforms
        {
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            get
            {
                if (!Compat.ScriptCompilationMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.DeprecatedPlatforms");
                    return Array.Empty<CustomScriptAssemblyPlatform>();
                }
                return EnsureDeprecatedPlatforms();
            }
            private set => s_DeprecatedPlatforms = value;
        }

        public static string[] RenamedPlatforms
        {
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            get
            {
                if (!Compat.ScriptCompilationMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.RenamedPlatforms");
                    return Array.Empty<string>();
                }
                return s_RenamedPlatforms;
            }
            private set => s_RenamedPlatforms = value;
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public bool IsCompatibleWithEditor()
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.IsCompatibleWithEditor");
                return default;
            }
            if (m_ExcludePlatforms != null)
                return m_ExcludePlatforms.All(p => p.BuildTarget != BuildTarget.NoTarget);
            if (m_IncludePlatforms != null)
                return m_IncludePlatforms.Any(p => p.BuildTarget == BuildTarget.NoTarget);
            return true;
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static CustomScriptAssembly Create(string name, string directory)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.Create");
                return default;
            }
            var customScriptAssembly = new CustomScriptAssembly();
            var modifiedDirectory = AssetPath.ReplaceSeparators(directory);
            if (modifiedDirectory.Length == 0 || modifiedDirectory[modifiedDirectory.Length - 1] != AssetPath.Separator)
                modifiedDirectory += AssetPath.Separator.ToString();

            customScriptAssembly.Name = name;
            customScriptAssembly.RootNamespace = name ?? string.Empty;
            customScriptAssembly.FilePath = modifiedDirectory;
            customScriptAssembly.PathPrefix = modifiedDirectory;
            customScriptAssembly.References = Array.Empty<string>();
            customScriptAssembly.PrecompiledReferences = Array.Empty<string>();
            customScriptAssembly.CompilerOptions = new ScriptCompilerOptions();
            customScriptAssembly.AutoReferenced = true;
            return customScriptAssembly;
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static CustomScriptAssembly FromCustomScriptAssemblyData(string path, string guid, CustomScriptAssemblyData customScriptAssemblyData)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.FromCustomScriptAssemblyData");
                return default;
            }
            if (customScriptAssemblyData == null)
                return null;

            var pathPrefix = path.Substring(0, path.Length - AssetPath.GetFileName(path).Length);
            var customScriptAssembly = new CustomScriptAssembly
            {
                Name = customScriptAssemblyData.name,
                RootNamespace = customScriptAssemblyData.rootNamespace,
                GUID = guid,
                References = customScriptAssemblyData.references,
                FilePath = path,
                PathPrefix = pathPrefix,
                AutoReferenced = customScriptAssemblyData.autoReferenced,
                OverrideReferences = customScriptAssemblyData.overrideReferences,
                NoEngineReferences = customScriptAssemblyData.noEngineReferences,
                PrecompiledReferences = customScriptAssemblyData.precompiledReferences ?? Array.Empty<string>(),
                DefineConstraints = customScriptAssemblyData.defineConstraints ?? Array.Empty<string>(),
                VersionDefines = customScriptAssemblyData.versionDefines ?? Array.Empty<VersionDefine>(),
            };

            if (customScriptAssemblyData.includePlatforms != null && customScriptAssemblyData.includePlatforms.Length > 0)
                customScriptAssembly.IncludePlatforms = GetPlatformsFromNames(customScriptAssemblyData.includePlatforms);

            if (customScriptAssemblyData.excludePlatforms != null && customScriptAssemblyData.excludePlatforms.Length > 0)
                customScriptAssembly.ExcludePlatforms = GetPlatformsFromNames(customScriptAssemblyData.excludePlatforms);

            customScriptAssembly.CompilerOptions = new ScriptCompilerOptions
            {
                AllowUnsafeCode = customScriptAssemblyData.allowUnsafeCode
            };
            return customScriptAssembly;
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static CustomScriptAssemblyPlatform[] GetPlatformsFromNames(string[] names)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.GetPlatformsFromNames");
                return Array.Empty<CustomScriptAssemblyPlatform>();
            }
            var platforms = new List<CustomScriptAssemblyPlatform>();
            foreach (var name in names)
            {
                if (IsDeprecatedPlatformName(name))
                    continue;
                platforms.Add(GetPlatformFromName(name));
            }
            return platforms.ToArray();
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static bool IsDeprecatedPlatformName(string name)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.IsDeprecatedPlatformName");
                return default;
            }
            foreach (var platform in EnsureDeprecatedPlatforms())
                if (string.Equals(platform.Name, name, StringComparison.OrdinalIgnoreCase))
                    return true;
            foreach (var platformName in s_RenamedPlatforms)
                if (string.Equals(platformName, name, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static CustomScriptAssemblyPlatform GetPlatformFromName(string name)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.GetPlatformFromName");
                return default;
            }
            var platforms = EnsurePlatforms();
            foreach (var platform in platforms)
                if (string.Equals(platform.Name, name, StringComparison.OrdinalIgnoreCase))
                    return platform;

            var platformNames = platforms.Select(p => string.Format("\"{0}\"", p.Name)).ToArray();
            Array.Sort(platformNames);
            var platformsString = string.Join(",\n", platformNames);
            throw new ArgumentException(string.Format("Platform name '{0}' not supported.\nSupported platform names:\n{1}\n", name, platformsString));
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static CustomScriptAssemblyPlatform GetPlatformFromBuildTarget(BuildTarget buildTarget)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.GetPlatformFromBuildTarget");
                return default;
            }
            foreach (var platform in EnsurePlatforms())
                if (platform.BuildTarget == buildTarget)
                    return platform;
            throw new ArgumentException(string.Format("No CustomScriptAssemblyPlatform setup for BuildTarget '{0}'", buildTarget));
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public override bool Equals(object obj)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.Equals");
                return default;
            }
            if (ReferenceEquals(null, obj)) return false;
            if (ReferenceEquals(this, obj)) return true;
            if (obj.GetType() != GetType()) return false;
            return Equals((CustomScriptAssembly)obj);
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public bool Equals(CustomScriptAssembly other)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.Equals");
                return default;
            }
            if (other == null) return false;
            return m_AssemblyFlags == other.m_AssemblyFlags
                && string.Equals(m_FilePath, other.m_FilePath, StringComparison.Ordinal)
                && string.Equals(m_PathPrefix, other.m_PathPrefix, StringComparison.Ordinal)
                && string.Equals(m_Name, other.m_Name, StringComparison.Ordinal)
                && string.Equals(m_RootNamespace, other.m_RootNamespace, StringComparison.Ordinal)
                && m_GUID == other.m_GUID
                && Equals(m_References, other.m_References)
                && Equals(m_AdditionalPrefixes, other.m_AdditionalPrefixes)
                && Equals(m_IncludePlatforms, other.m_IncludePlatforms)
                && Equals(m_ExcludePlatforms, other.m_ExcludePlatforms)
                && Equals(m_CompilerOptions, other.m_CompilerOptions)
                && m_OverrideReferences == other.m_OverrideReferences
                && Equals(m_PrecompiledReferences, other.m_PrecompiledReferences)
                && m_AutoReferenced == other.m_AutoReferenced
                && Equals(m_DefineConstraints, other.m_DefineConstraints)
                && Equals(m_VersionDefines, other.m_VersionDefines)
                && Equals(m_ResponseFileDefines, other.m_ResponseFileDefines)
                && m_NoEngineReferences == other.m_NoEngineReferences
                && m_IsPredefined == other.m_IsPredefined;
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public override int GetHashCode()
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ScriptCompilation.CustomScriptAssembly.GetHashCode");
                return default;
            }
            return m_GUID.GetHashCode();
        }
    }
}

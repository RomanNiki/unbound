using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Unbound.Runtime;
using UnityEditor.Scripting.Compilers;
using UnityEditor.Utils;
using UnityEngine;

namespace UnityEditor.Utils
{
    /// <summary>Mono installation path helper matching Unity 6000.0.71f1
    /// (<c>tests/projects/scriptcompilation</c>).</summary>
    internal partial class MonoInstallationFinder
    {
        public const string MonoInstallation = "Mono";
        public const string MonoBleedingEdgeInstallation = "MonoBleedingEdge";

        public MonoInstallationFinder()
        {
            if (!Compat.ScriptCompilationMeasured)
                Stubs.NotImplemented("UnityEditor.Utils.MonoInstallationFinder.ctor");
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static string GetFrameWorksFolder()
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.MonoInstallationFinder.GetFrameWorksFolder");
                return default;
            }
            var editorAppPath = FileUtil.NiceWinPath(EditorApplication.applicationPath);
            if (Application.platform == RuntimePlatform.WindowsEditor)
                return Path.Combine(Path.GetDirectoryName(editorAppPath), "Data");
            if (Application.platform == RuntimePlatform.OSXEditor)
                return Path.Combine(editorAppPath, "Contents");
            return Path.Combine(Path.GetDirectoryName(editorAppPath), "Data");
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static string GetProfileDirectory(string profile)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.MonoInstallationFinder.GetProfileDirectory");
                return default;
            }
            var monoprefix = GetMonoInstallation();
            return Path.Combine(monoprefix, Path.Combine("lib", Path.Combine("mono", profile)));
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static string GetProfileDirectory(string profile, string monoInstallation)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.MonoInstallationFinder.GetProfileDirectory");
                return default;
            }
            var monoprefix = GetMonoInstallation(monoInstallation);
            return Path.Combine(monoprefix, Path.Combine("lib", Path.Combine("mono", profile)));
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static string GetProfilesDirectory(string monoInstallation)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.MonoInstallationFinder.GetProfilesDirectory");
                return default;
            }
            var monoprefix = GetMonoInstallation(monoInstallation);
            return Path.Combine(monoprefix, Path.Combine("lib", "mono"));
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static string GetEtcDirectory(string monoInstallation)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.MonoInstallationFinder.GetEtcDirectory");
                return default;
            }
            var monoprefix = GetMonoInstallation(monoInstallation);
            return Path.Combine(monoprefix, Path.Combine("etc", "mono"));
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static string GetMonoInstallation()
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.MonoInstallationFinder.GetMonoInstallation");
                return default;
            }
            return GetMonoInstallation(MonoInstallation);
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static string GetMonoBleedingEdgeInstallation()
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.MonoInstallationFinder.GetMonoBleedingEdgeInstallation");
                return default;
            }
            return GetMonoInstallation(MonoBleedingEdgeInstallation);
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static string GetMonoInstallation(string monoName)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.MonoInstallationFinder.GetMonoInstallation");
                return default;
            }
            return Path.Combine(GetFrameWorksFolder(), monoName);
        }
    }

    /// <summary>.NET Standard reference directory helper matching Unity 6000.0.71f1
    /// (<c>tests/projects/scriptcompilation</c>).</summary>
    internal partial class NetStandardFinder
    {
        public const string NetStandardInstallation = "NetStandard";

        public NetStandardFinder()
        {
            if (!Compat.ScriptCompilationMeasured)
                Stubs.NotImplemented("UnityEditor.Utils.NetStandardFinder.ctor");
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static string GetReferenceDirectory()
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.NetStandardFinder.GetReferenceDirectory");
                return default;
            }
            var prefix = GetNetStandardInstallation();
            return Path.Combine(prefix, Path.Combine("ref", "2.1.0"));
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static string GetCompatShimsDirectory()
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.NetStandardFinder.GetCompatShimsDirectory");
                return default;
            }
            return Path.Combine("compat", Path.Combine("2.1.0", "shims"));
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static string GetNetStandardCompatShimsDirectory()
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.NetStandardFinder.GetNetStandardCompatShimsDirectory");
                return default;
            }
            var prefix = GetNetStandardInstallation();
            return Path.Combine(prefix, Path.Combine(GetCompatShimsDirectory(), "netstandard"));
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static string GetNetStandardExtensionsDirectory()
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.NetStandardFinder.GetNetStandardExtensionsDirectory");
                return default;
            }
            var prefix = GetNetStandardInstallation();
            return Path.Combine(prefix, Path.Combine("Extensions", "2.0.0"));
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static string GetNetStandardEditorExtensionsDirectory()
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.NetStandardFinder.GetNetStandardEditorExtensionsDirectory");
                return default;
            }
            var prefix = GetNetStandardInstallation();
            return Path.Combine(prefix, Path.Combine("EditorExtensions"));
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static string GetDotNetFrameworkCompatShimsDirectory()
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.NetStandardFinder.GetDotNetFrameworkCompatShimsDirectory");
                return default;
            }
            var prefix = GetNetStandardInstallation();
            return Path.Combine(prefix, Path.Combine(GetCompatShimsDirectory(), "netfx"));
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static string GetNetStandardInstallation()
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Utils.NetStandardFinder.GetNetStandardInstallation");
                return default;
            }
            return Path.Combine(MonoInstallationFinder.GetFrameWorksFolder(), NetStandardInstallation);
        }
    }
}

namespace UnityEditor.Scripting.Compilers
{
    /// <summary>Command-line quoting helper matching Unity 6000.0.71f1
    /// (<c>tests/projects/scriptcompilation</c>).</summary>
    internal static partial class CommandLineFormatter
    {
        static readonly Regex Quotes = new Regex("\"", RegexOptions.Compiled);

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static string EscapeCharsQuote(string input)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.Compilers.CommandLineFormatter.EscapeCharsQuote");
                return default;
            }
            if (input.IndexOf('"') == -1)
                return "\"" + input + "\"";
            if (input.IndexOf('\'') == -1)
                return "'" + input + "'";
            return null;
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static string PrepareFileName(string input)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.Compilers.CommandLineFormatter.PrepareFileName");
                return default;
            }
            input = FileUtil.GetPhysicalPath(input);
            if (Application.platform == RuntimePlatform.WindowsEditor)
                return EscapeCharsWindows(input);
            return EscapeCharsQuote(input);
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        public static string EscapeCharsWindows(string input)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.Compilers.CommandLineFormatter.EscapeCharsWindows");
                return default;
            }
            if (input.Length == 0)
                return "\"\"";
            foreach (var c in input.ToCharArray())
            {
                if (c >= 0x00
                    && (c <= 0x08 || c >= 0x10)
                    && (c <= 0x1a || c >= 0x1c)
                    && (c <= 0x1f || c == 0x7f || c == 0xff))
                {
                    UnityEngine.Debug.LogWarning("Cannot escape control characters in string");
                    return "\"\"";
                }

                if (!char.IsLetterOrDigit(c)
                    && (c != '_' || c != '-' || c != '.' || c != ':' || c != ',' || c != '/' || c != '@' || c != '\\'))
                {
                    return "\"" + Quotes.Replace(input, "\"\"") + "\"";
                }
            }
            return input;
        }

        [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
        internal static string GenerateResponseFile(IEnumerable<string> arguments)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.Compilers.CommandLineFormatter.GenerateResponseFile");
                return default;
            }
            string tempFile = FileUtil.GetUniqueTempPathInProject();
            string dir = Path.GetDirectoryName(tempFile);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllLines(tempFile, arguments.Where(a => a != null).ToArray());
            return tempFile;
        }
    }
}

namespace UnityEditor.Scripting
{
    /// <summary>Mono-launched external process wrapper matching Unity 6000.0.71f1
    /// (<c>tests/projects/scriptcompilation</c>).</summary>
    internal partial class ManagedProgram : Program
    {
        public ManagedProgram(string monodistribution, string profile, string executable, string arguments, Action<ProcessStartInfo> setupStartInfo)
            : this(monodistribution, profile, executable, arguments, true, setupStartInfo)
        {
        }

        public ManagedProgram(string monodistribution, string profile, string executable, string arguments, bool setMonoEnvironmentVariables, Action<ProcessStartInfo> setupStartInfo)
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Scripting.ManagedProgram.ctor");
                return;
            }

            var monoexe = PathCombine(monodistribution, "bin", "mono");
            if (Application.platform == RuntimePlatform.WindowsEditor)
                monoexe = CommandLineFormatter.PrepareFileName(monoexe + ".exe");

            var startInfo = new ProcessStartInfo
            {
                Arguments = CommandLineFormatter.PrepareFileName(executable) + " " + arguments,
                CreateNoWindow = true,
                FileName = monoexe,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                WorkingDirectory = Application.dataPath + "/..",
                UseShellExecute = false
            };

            if (setMonoEnvironmentVariables)
            {
                var profileAbspath = PathCombine(monodistribution, "lib", "mono", profile);
                startInfo.EnvironmentVariables["MONO_PATH"] = profileAbspath;
                startInfo.EnvironmentVariables["MONO_CFG_DIR"] = PathCombine(monodistribution, "etc");
            }

            setupStartInfo?.Invoke(startInfo);

            _process.StartInfo = startInfo;
        }

        static string PathCombine(params string[] parts)
        {
            var path = parts[0];
            for (var i = 1; i < parts.Length; ++i)
                path = Path.Combine(path, parts[i]);
            return path;
        }
    }
}

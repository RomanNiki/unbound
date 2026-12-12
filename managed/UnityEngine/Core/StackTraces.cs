using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using UnityEngine;

namespace Unbound.Runtime
{
    /// <summary>Stack traces as the Editor's scripting runtime writes them: one frame per line,
    /// <c>Namespace.Type:Method (int,string) (at path:line)</c>, nested types after <c>/</c>,
    /// built-in types by their short runtime names (<c>single</c>, <c>intptr</c>, <c>byte*</c>),
    /// parameters separated by commas without spaces, a source location where the frame has one.
    /// Only the game's frames are listed, and those of engine methods that stand for Unity's managed
    /// ones (<see cref="Unbound.UnityFrameAttribute"/>): the engine's other frames (Unbound's
    /// runtime, the class libraries) stand for the Editor's native code, which writes none.</summary>
    internal static partial class UnityStackTrace
    {
        /// <summary>The game frames above the <paramref name="skipFrames"/> innermost ones (engine frames
        /// are left out anyway), the first line being
        /// <paramref name="firstLine"/> when given (the engine method the trace was asked from).
        /// Paths starting with <paramref name="projectFolder"/> lose that prefix.</summary>
        internal static string Format(int skipFrames, string firstLine, string projectFolder)
        {
            var text = new StringBuilder();
            if (firstLine != null) text.Append(firstLine).Append('\n');
            var trace = new StackTrace(skipFrames, true);
            for (int i = 0; i < trace.FrameCount; i++)
            {
                var frame = trace.GetFrame(i);
                var method = frame?.GetMethod();
                if (method == null) continue;
                string unitySource = UnitySource(method, i > 0 ? trace.GetFrame(i - 1)?.GetMethod() : null, out bool unity);
                if (!unity && !IsGameMethod(method)) continue;
                AppendMethod(text, method);
                if (unity)
                {
                    if (unitySource != null) text.Append(" (at ").Append(unitySource).Append(')');
                }
                else AppendSource(text, frame, projectFolder);
                text.Append('\n');
            }
            return text.ToString();
        }

        // Framework and host assemblies come from the process's trusted load paths. Byte-loaded
        // game assemblies have no location. They can still supply ordinary script call frames.
        static readonly HashSet<string> s_TrustedAssemblyPaths = new(
            (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "").Split(Path.PathSeparator,
                StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);

        sealed class BoolBox { internal bool Value; }
        sealed class UnityFrameBox { internal Unbound.UnityFrameAttribute Value; }

        // ConditionalWeakTable keyed by Assembly/MethodBase ensures collectible AssemblyLoadContexts
        // used by Edit/Play domain reloads are never pinned by stack-trace caches, including closed
        // generic UnityEngine methods instantiated with collectible script types.
        static readonly ConditionalWeakTable<Assembly, BoolBox> s_IsScriptLogAssembly = new();
        static readonly ConditionalWeakTable<Assembly, BoolBox> s_IsGameAssembly = new();
        static readonly ConditionalWeakTable<MethodBase, string> s_MethodSignatures = new();
        static readonly ConditionalWeakTable<MethodBase, UnityFrameBox> s_UnityFrameAttrs = new();

        internal static Unbound.UnityFrameAttribute UnityFrameOf(MethodBase method)
        {
            if (method == null || !EditorHooks.IsEngineOrEditorAssembly(method.Module.Assembly)) return null;
            return s_UnityFrameAttrs.GetValue(method, static m => new UnityFrameBox { Value = m.GetCustomAttribute<Unbound.UnityFrameAttribute>() }).Value;
        }

        static bool IsScriptLogFrame(MethodBase method)
        {
            var type = method.DeclaringType;
            if (type == null || type.Name == Lifetime.CallsType) return false;
            var assembly = type.Assembly;
            if (EditorHooks.IsEngineOrEditorAssembly(assembly) || assembly == s_CoreLib) return false;
            return s_IsScriptLogAssembly.GetValue(assembly, static asm =>
            {
                string path = GameDomain.LoadedFile(asm) ?? "";
                if (string.IsNullOrEmpty(path)) return new BoolBox { Value = true };
                var directory = Path.GetDirectoryName(path.AsSpan());
                bool isScript = !s_TrustedAssemblyPaths.Contains(path)
                    && !directory.Equals(GameDomain.FrameworkDir.AsSpan(), StringComparison.Ordinal)
                    && !directory.Equals(s_EngineDirectory.AsSpan(), StringComparison.Ordinal);
                return new BoolBox { Value = isScript };
            }).Value;
        }

        static int FirstLogCaller(StackTrace trace, out MethodBase entry)
        {
            entry = null;
            int index = 0;
            for (; index < trace.FrameCount; index++)
            {
                var method = trace.GetFrame(index)?.GetMethod();
                var owner = method?.DeclaringType;
                if (owner != typeof(UnityEngine.Debug) && owner != typeof(Logger) && owner != typeof(DebugLogHandler)) break;
                if (method.IsPublic) entry = method;
            }
            return index;
        }

        /// <summary>Full and unmeasured policies expose the managed .NET fallback with script
        /// callers present. Full does not yet include unmanaged frames here.</summary>
        internal static string FormatManagedLogFallback(StackTrace trace)
        {
            int start = FirstLogCaller(trace, out _);
            var frames = trace.GetFrames();
            return new StackTrace(new ArraySegment<StackFrame>(frames, start, frames.Length - start)).ToString();
        }

        static readonly MethodInfo s_MethodBaseInvoke =
            typeof(MethodBase).GetMethod(nameof(MethodBase.Invoke), new[] { typeof(object), typeof(object[]) });

        static bool IsMethodBaseInvokeFrame(MethodBase method) =>
            method.DeclaringType == typeof(MethodBase) && method.IsPublic && method.Name == nameof(MethodBase.Invoke);

        static bool IsRuntimeReflectionInvokeFrame(MethodBase method)
        {
            var type = method.DeclaringType;
            return type != null && type.Assembly == s_CoreLib && type != typeof(MethodBase) && method.IsPublic
                && method.Name == nameof(MethodBase.Invoke) && typeof(MethodInfo).IsAssignableFrom(type);
        }

        static bool IsDirectScriptReflectionCaller(StackTrace trace, int invokeIndex)
        {
            var caller = invokeIndex + 1 < trace.FrameCount ? trace.GetFrame(invokeIndex + 1)?.GetMethod() : null;
            return caller != null && IsScriptLogFrame(caller);
        }

        internal static string FormatScriptLog(StackTrace trace)
        {
            int index = FirstLogCaller(trace, out var entry);
            var text = new StringBuilder();
            if (entry != null)
            {
                AppendMethod(text, entry);
                text.Append('\n');
            }
            bool hiddenCallee = false;
            for (; index < trace.FrameCount; index++)
            {
                var frame = trace.GetFrame(index);
                var method = frame?.GetMethod();
                if (method == null) continue;
                var inner = index > 0 ? trace.GetFrame(index - 1)?.GetMethod() : null;
                string unitySource = UnitySource(method, inner, out bool unity);
                bool script = !unity && IsScriptLogFrame(method);
                bool reflection = false;
                if (!unity && !script)
                {
                    if (IsMethodBaseInvokeFrame(method))
                    {
                        reflection = IsDirectScriptReflectionCaller(trace, index);
                    }
                    else if (IsRuntimeReflectionInvokeFrame(method) && s_MethodBaseInvoke != null)
                    {
                        var outer = index + 1 < trace.FrameCount ? trace.GetFrame(index + 1)?.GetMethod() : null;
                        if (outer != null && IsMethodBaseInvokeFrame(outer)) continue;
                        if (IsDirectScriptReflectionCaller(trace, index))
                        {
                            method = s_MethodBaseInvoke;
                            reflection = true;
                        }
                    }
                }
                if (!unity && !reflection && !script) continue;
                bool omitUnitySource = hiddenCallee;
                hiddenCallee = unity && IsInlined(method);
                if (hiddenCallee) continue;

                AppendMethod(text, method);
                if (!unity && !reflection) AppendSource(text, frame, ProjectFolder);
                else if (unity && unitySource != null && !omitUnitySource)
                    text.Append(" (at ").Append(unitySource).Append(')');
                text.Append('\n');
            }
            return text.ToString();
        }

        static readonly Assembly s_Engine = typeof(UnityStackTrace).Assembly;
        static readonly string s_EngineDirectory = Path.GetDirectoryName(s_Engine.Location);

        /// <summary>Whether the frame stands for a Unity method the Editor's native stacks leave out
        /// (<see cref="Unbound.UnityFrameAttribute.Inlined"/>).</summary>
        internal static bool IsInlined(MethodBase method) => UnityFrameOf(method)?.Inlined == true;
        static readonly Assembly s_CoreLib = typeof(object).Assembly;

        internal static bool IsGameMethod(MethodBase method)
        {
            if (method.DeclaringType == null || method.DeclaringType.Name == Unbound.Runtime.Lifetime.CallsType) return false;
            var assembly = method.DeclaringType?.Assembly ?? method.Module.Assembly;
            if (EditorHooks.IsEngineOrEditorAssembly(assembly) || assembly == s_CoreLib) return false;
            return s_IsGameAssembly.GetValue(assembly, static asm =>
            {
                string name = asm.GetName().Name ?? "";
                bool isGame = !name.StartsWith("Unbound.", StringComparison.Ordinal)
                    && !name.StartsWith("System.", StringComparison.Ordinal)
                    && name != "System" && name != "netstandard" && name != "mscorlib";
                return new BoolBox { Value = isGame };
            }).Value;
        }

        internal static void AppendMethod(StringBuilder text, MethodBase method)
        {
            string formatted = s_MethodSignatures.GetValue(method, static m =>
            {
                var sb = new StringBuilder(64);
                AppendMethodCore(sb, m);
                return sb.ToString();
            });
            text.Append(formatted);
        }

        static void AppendMethodCore(StringBuilder text, MethodBase method)
        {
            if (method.DeclaringType != null) AppendType(text, method.DeclaringType, definition: true);
            text.Append(':').Append(method.Name);
            if (method.IsGenericMethod)
            {
                text.Append('<');
                var arguments = method.GetGenericArguments();
                for (int i = 0; i < arguments.Length; i++)
                {
                    if (i > 0) text.Append(',');
                    AppendType(text, arguments[i], definition: false);
                }
                text.Append('>');
            }
            text.Append(" (");
            var parameters = method.GetParameters();
            for (int i = 0; i < parameters.Length; i++)
            {
                if (i > 0) text.Append(',');
                AppendType(text, parameters[i].ParameterType, definition: false);
            }
            text.Append(')');
        }

        internal static void AppendType(StringBuilder text, Type type, bool definition)
        {
            if (type.IsByRef) { AppendType(text, type.GetElementType(), false); text.Append('&'); return; }
            if (type.IsPointer) { AppendType(text, type.GetElementType(), false); text.Append('*'); return; }
            if (type.IsArray)
            {
                AppendType(text, type.GetElementType(), false);
                text.Append('[').Append(',', type.GetArrayRank() - 1).Append(']');
                return;
            }
            if (!definition && !type.IsGenericParameter)
            {
                string builtin = BuiltinName(type);
                if (builtin != null) { text.Append(builtin); return; }
            }
            if (type.IsGenericParameter) { text.Append(type.Name); return; }
            if (type.IsNested && type.DeclaringType != null)
            {
                AppendType(text, type.DeclaringType, definition: true);
                text.Append('/');
            }
            else if (!string.IsNullOrEmpty(type.Namespace)) text.Append(type.Namespace).Append('.');
            text.Append(type.Name);
            if (type.IsGenericType && !type.IsGenericTypeDefinition)
            {
                text.Append('<');
                var arguments = type.GetGenericArguments();
                for (int i = 0; i < arguments.Length; i++)
                {
                    if (i > 0) text.Append(',');
                    AppendType(text, arguments[i], definition: false);
                }
                text.Append('>');
            }
        }

        static string BuiltinName(Type type)
        {
            if (type == typeof(void)) return "void";
            if (type == typeof(IntPtr)) return "intptr";
            if (type == typeof(UIntPtr)) return "uintptr";
            switch (Type.GetTypeCode(type))
            {
                case TypeCode.Boolean: return type.IsEnum ? null : "bool";
                case TypeCode.Char: return type.IsEnum ? null : "char";
                case TypeCode.SByte: return type.IsEnum ? null : "sbyte";
                case TypeCode.Byte: return type.IsEnum ? null : "byte";
                case TypeCode.Int16: return type.IsEnum ? null : "int16";
                case TypeCode.UInt16: return type.IsEnum ? null : "uint16";
                case TypeCode.Int32: return type.IsEnum ? null : "int";
                case TypeCode.UInt32: return type.IsEnum ? null : "uint";
                case TypeCode.Int64: return type.IsEnum ? null : "long";
                case TypeCode.UInt64: return type.IsEnum ? null : "ulong";
                case TypeCode.Single: return "single";
                case TypeCode.Double: return "double";
                case TypeCode.String: return "string";
                case TypeCode.Object: return type == typeof(object) ? "object" : null;
                default: return null;
            }
        }
    }
}

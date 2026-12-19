using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Unbound.Runtime;
using UnityEditor.AssetImporters;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;

namespace UnityEditor
{
    public sealed partial class ShaderUtil
    {
        /// <summary>Whether a pass of the shader's active SubShader declares procedural instancing
        /// (<c>#pragma instancing_options procedural:...</c>); no shader: ArgumentNullException
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/smallstubs shader.hasProceduralInstancing.*;
        /// unmeasured: a shader with several SubShaders). A shader whose passes Unbound cannot all
        /// read answers false, noticed.</summary>
        public static bool HasProceduralInstancing(Shader s)
        {
            if (s == null) throw new ArgumentNullException(nameof(s));
            return s.HasProceduralInstancingPass("ShaderUtil.HasProceduralInstancing");
        }

        /// <summary>Whether a pass of the shader's active SubShader supports GPU instancing
        /// (<c>#pragma multi_compile_instancing</c>, or a surface shader without <c>noinstancing</c>);
        /// no shader: ArgumentNullException (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/materialeditorfields instancing.*).</summary>
        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        internal static bool HasInstancing(Shader s)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.ShaderUtil.HasInstancing");
                return default;
            }
            if (s == null) throw new ArgumentNullException(nameof(s));
            return s.HasInstancingPass("ShaderUtil.HasInstancing");
        }

        /// <summary>Whether a pass of the shader's active SubShader requires the mesh tangent
        /// vertex channel; no shader: ArgumentNullException (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/terraintoolsstatic su.hasTan.*).</summary>
        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        internal static bool HasTangentChannel(Shader s)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
            {
                Stubs.NotImplemented("UnityEditor.ShaderUtil.HasTangentChannel");
                return default;
            }
            if (s == null) throw new ArgumentNullException(nameof(s));
            return s.HasTangentChannelPass("ShaderUtil.HasTangentChannel");
        }

        /// <summary>True, as the Unity 6000.0.71f1 Editor answers on the measured GPU (tests/projects/smallstubs).</summary>
        [Unbound.EditorFaithful("true on the measured Linux GPU Editor (tests/projects/smallstubs shader.hardwareSupportsRectRenderTexture); the macOS Metal Editor's answer is unmeasured")]
        public static bool hardwareSupportsRectRenderTexture => true;

        [Unbound.EditorFaithful("true on the measured Linux GPU Editor (tests/projects/graphicscore su.npot.val); follows SystemInfo.npotSupport")]
        internal static bool hardwareSupportsFullNPOT => SystemInfo.npotSupport == NPOTSupport.Full;

        /// <summary>The raw graphics viewport rectangle tracked by <see cref="GfxStream"/>
        /// (Unity 6000.0.71f1, tests/projects/spriteeditorutils vp.*, savedRT.*).</summary>
        internal static Rect rawViewportRect
        {
            [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
            get
            {
                if (!Compat.EditorSpriteUtilsMeasured) { Stubs.NotImplemented("UnityEditor.ShaderUtil.rawViewportRect"); return default; }
                return GfxStream.EffectiveViewport();
            }
            [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
            set
            {
                if (!Compat.EditorSpriteUtilsMeasured) { Stubs.NotImplemented("UnityEditor.ShaderUtil.rawViewportRect"); return; }
                if (value.width > 0f && value.height > 0f)
                    GfxStream.Viewport(value);
                else
                    GfxStream.SetViewportStateOnly(value);
            }
        }

        /// <summary>The active raw graphics scissor rectangle tracked by <see cref="GfxStream"/>
        /// (zero when scissor testing is disabled; setting while disabled does not enable scissor;
        /// Unity 6000.0.71f1, tests/projects/spriteeditorutils scissor.*, savedRT.*).</summary>
        internal static Rect rawScissorRect
        {
            [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
            get
            {
                if (!Compat.EditorSpriteUtilsMeasured) { Stubs.NotImplemented("UnityEditor.ShaderUtil.rawScissorRect"); return default; }
                return GfxStream.Current.Scissor ?? default;
            }
            [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
            set
            {
                if (!Compat.EditorSpriteUtilsMeasured) { Stubs.NotImplemented("UnityEditor.ShaderUtil.rawScissorRect"); return; }
                if (GfxStream.Current.Scissor.HasValue && value.width > 0f && value.height > 0f)
                    GfxStream.Scissor(value);
            }
        }

        static bool s_AllowAsyncCompilation;

        /// <summary>Whether the Editor compiles shaders asynchronously. In interactive Editor GUI
        /// sessions this reflects and controls live background shader compilation; in headless/batch
        /// runs it defaults to false and round-trips (matches tests/projects/graphicscore su.async.*).</summary>
        public static bool allowAsyncCompilation
        {
            get => Native.AsyncShaderSessionAllowed() ? Native.GetAsyncShaderCompilation() : s_AllowAsyncCompilation;
            set
            {
                if (Native.AsyncShaderSessionAllowed())
                {
                    Native.SetAsyncShaderCompilation(value);
                }
                else if (value)
                {
                    Stubs.Ignored("UnityEditor.ShaderUtil.allowAsyncCompilation", "async shader compilation is disabled in headless/batch runs");
                }
                s_AllowAsyncCompilation = value;
            }
        }

        /// <summary>True while any graphics shader variant or pipeline is compiling asynchronously
        /// on the background worker pool.</summary>
        public static bool anythingCompiling => Native.PendingAsyncShaderCompiles() > 0;

        /// <summary>Changes nothing Unbound answers: a pass compiled through CompilePass stays
        /// compiled (IsPassCompiled true after it); no shader: ArgumentNullException (matches the
        /// Unity 6000.0.71f1 Editor, tests/projects/smallstubs shader.clearCachedData*).</summary>
        public static void ClearCachedData(Shader s)
        {
            if (s == null) throw new ArgumentNullException(nameof(s));
        }

        /// <summary>The pass variants compiled on request (CompilePass): a shader's pass with a set of
        /// keywords, compiled for every material of the shader with those keywords.</summary>
        static readonly HashSet<(Shader, int, string)> s_CompiledPasses = new HashSet<(Shader, int, string)>();

        /// <summary>The variant of a material's pass: its enabled keywords, sorted.</summary>
        static (Shader, int, string) Variant(Material material, int pass)
        {
            var keywords = (string[])material.shaderKeywords.Clone();
            Array.Sort(keywords, StringComparer.Ordinal);
            return (material.shader, pass, string.Join(" ", keywords));
        }

        /// <summary>Whether CompilePass compiled the material's pass variant (its shader's pass with
        /// the material's keywords, for any material with them); a pass the SubShader does not have
        /// logs Unity's error and answers false; no material: ArgumentNullException (matches the
        /// Unity 6000.0.71f1 Editor, tests/projects/smallstubs shader.isPassCompiled.*). A variant
        /// Unbound compiled for rendering but not on request answers false, noticed (the Editor's
        /// answer there is unmeasured).</summary>
        public static bool IsPassCompiled(Material material, int pass)
        {
            if (material == null) throw new ArgumentNullException(nameof(material));
            if (!ValidPass(material, pass)) return false;
            if (material.shader != null && s_CompiledPasses.Contains(Variant(material, pass))) return true;
            Stubs.Ignored("ShaderUtil.IsPassCompiled of a pass variant not compiled through ShaderUtil.CompilePass",
                "answers false for a variant not compiled on request; one the Editor compiled for rendering may answer true there (unmeasured)");
            return false;
        }

        /// <summary>Compiles the material's shader's pass (Unbound compiles its shaders itself: the
        /// pass then counts as compiled); a pass the SubShader does not have logs Unity's error
        /// (unmeasured for this call).</summary>
        public static void CompilePass(Material material, int pass, bool forceSync = false)
        {
            if (material == null) throw new ArgumentNullException(nameof(material));
            if (!ValidPass(material, pass) || material.shader == null) return;
            s_CompiledPasses.Add(Variant(material, pass));
        }

        static bool ValidPass(Material material, int pass)
        {
            int count = material.passCount;
            if (pass >= 0 && pass < count) return true;
            Debug.LogError($"Trying to access pass {pass}, but material '{material.name}' subshader (0) has only {count} valid passes.");
            return false;
        }

        /// <summary>Makes the shader findable by its name (Shader.Find); Unity's own C# binds it to
        /// the shader name registry, the shader not null.</summary>
        public static void RegisterShader(Shader shader)
        {
            UnityEngine.Object.ThrowIfNullArgument(shader, nameof(shader));
            Shader.Register(shader);
        }

        /// <summary>A shader from ShaderLab source, as a .shader asset would import: its declared
        /// name, render queue and properties (Unbound does not compile ShaderLab).</summary>
        public static Shader CreateShaderAsset(string source) => CreateShaderAsset(source, true);

        // A shader's properties, read as the shader answers them (out of range: its exception);
        // no shader: ArgumentNullException.

        public enum ShaderPropertyType
        {
            Color = 0,
            Vector = 1,
            Float = 2,
            Range = 3,
            TexEnv = 4,
            Int = 5,
        }

        static Shader Given(Shader s) => s ?? throw new ArgumentNullException(nameof(s));

        public static int GetPropertyCount(Shader s) => Given(s).GetPropertyCount();

        public static string GetPropertyDescription(Shader s, int propertyIdx) => Given(s).GetPropertyDescription(propertyIdx);

        public static string GetPropertyName(Shader s, int propertyIdx) => Given(s).GetPropertyName(propertyIdx);

        /// <summary>The runtime type of the property under the Editor's older names (Texture as
        /// TexEnv), value for value.</summary>
        public static ShaderPropertyType GetPropertyType(Shader s, int propertyIdx) => (ShaderPropertyType)Given(s).GetPropertyType(propertyIdx);

        /// <summary>A range property's default (0), minimum (1) or maximum (2).</summary>
        public static float GetRangeLimits(Shader s, int propertyIdx, int defminmax)
        {
            Given(s);
            if (defminmax < 0 || defminmax > 2) throw new ArgumentException("defminmax should be one of 0,1,2.");
            return defminmax > 0 ? s.GetPropertyRangeLimits(propertyIdx)[defminmax - 1] : s.GetPropertyDefaultFloatValue(propertyIdx);
        }

        public static TextureDimension GetTexDim(Shader s, int propertyIdx) => Given(s).GetPropertyTextureDimension(propertyIdx);

        public static bool IsShaderPropertyHidden(Shader s, int propertyIdx) => (Given(s).GetPropertyFlags(propertyIdx) & ShaderPropertyFlags.HideInInspector) != 0;

        public static bool IsShaderPropertyNonModifiableTexureProperty(Shader s, int propertyIdx) => (Given(s).GetPropertyFlags(propertyIdx) & ShaderPropertyFlags.NonModifiableTextureData) != 0;

        static bool HasShaderProgram(string source) =>
            !string.IsNullOrEmpty(source)
            && (source.IndexOf("CGPROGRAM", StringComparison.Ordinal) >= 0
                || source.IndexOf("HLSLPROGRAM", StringComparison.Ordinal) >= 0
                || source.IndexOf("GLSLPROGRAM", StringComparison.Ordinal) >= 0);

        static void RegisterRuntimeShaderSource(Shader shader, string source)
        {
            if (shader == null || !HasShaderProgram(source) || string.IsNullOrEmpty(UnityEngine.ProjectInfo.ProjectPath))
                return;
            try
            {
                var file = GeneratedShaders.Write("", source, ".shader", out _);
                GeneratedShaders.RememberFile(shader, file);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        static Shader CreateShaderAssetCore(string source)
        {
            if (source == null) throw new System.ArgumentNullException(nameof(source));
            var shader = Shader.Create(ShaderLab.Name(source) ?? "", ShaderLab.Queue(source));
            Fill(shader, source);
            return shader;
        }

        public static Shader CreateShaderAsset(string source, bool compileInitialShaderVariants)
        {
            var shader = CreateShaderAssetCore(source);
            RegisterRuntimeShaderSource(shader, source);
            return shader;
        }

        /// <summary>A shader an importer generates (Shader Graph): as from source, and its ShaderLab
        /// kept in <c>Library/Unbound/GeneratedShaders</c> (includes made project paths), where the
        /// renderer finds it by name and compiles it like a <c>.shader</c> asset.</summary>
        public static Shader CreateShaderAsset(AssetImportContext context, string source, bool compileInitialShaderVariants)
        {
            if (source == null) throw new System.ArgumentNullException(nameof(source));
            var file = GeneratedShaders.Write(context?.assetPath ?? "", source, ".shader", out string key);
            var shader = CreateShaderAssetCore(source);
            shader.m_SourceKey = key;
            GeneratedShaders.RememberFile(shader, file);
            return shader;
        }

        public static void UpdateShaderAsset(Shader shader, string source) => UpdateShaderAsset(shader, source, true);

        static void UpdateShaderAssetCore(Shader shader, string source)
        {
            if (shader == null) throw new System.ArgumentNullException(nameof(shader));
            if (source == null) throw new System.ArgumentNullException(nameof(source));
            shader.m_Name = ShaderLab.Name(source) ?? shader.m_Name;
            shader.m_RenderQueue = ShaderLab.Queue(source);
            // Without a generated file the renderer knows the new source by its name only.
            GeneratedShaders.RememberFile(shader, null);
            SetSourceKey(shader, null);
            Fill(shader, source);
        }

        public static void UpdateShaderAsset(Shader shader, string source, bool compileInitialShaderVariants)
        {
            UpdateShaderAssetCore(shader, source);
            RegisterRuntimeShaderSource(shader, source);
        }

        /// <summary>Gives a shader the name the renderer knows it by; materials that sent the
        /// earlier one send the new one.</summary>
        static void SetSourceKey(Shader shader, string key)
        {
            if (shader.m_SourceKey == key) return;
            shader.m_SourceKey = key;
            Shader.SourceKeysChanged();
        }

        public static void UpdateShaderAsset(AssetImportContext context, Shader shader, string source, bool compileInitialShaderVariants)
        {
            string key = null;
            string file = null;
            if (source != null) file = GeneratedShaders.Write(context?.assetPath ?? "", source, ".shader", out key);
            UpdateShaderAssetCore(shader, source);
            GeneratedShaders.RememberFile(shader, file);
            SetSourceKey(shader, key);
        }

        static void Fill(Shader shader, string source)
        {
            shader.m_Properties.Clear();
            shader.m_Properties.AddRange(ShaderLab.Properties(source));
            ShaderLab.Editors(source, shader);
            shader.m_Fallback = ShaderLab.Fallback(source);
            shader.m_FallbackParsed = true;
            shader.m_SourceInstancing = ShaderLab.HasInstancing(source);
            shader.m_SourceTangentChannel = ShaderLab.HasTangentChannel(source);
            shader.PropertiesChanged();
            Shader.Register(shader);
        }

        /// <summary>
        /// A compute shader from source text, as an importer makes one (Shader Graph, the unified
        /// ray tracing shaders): the source is kept in <c>Library/Unbound/GeneratedShaders</c>, its
        /// includes relative to the importing asset made project paths, and its kernels compile from
        /// there like a <c>.compute</c> asset's.
        /// </summary>
        public static ComputeShader CreateComputeShaderAsset(AssetImportContext context, string source)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var assetPath = context?.assetPath ?? "";
            var file = GeneratedShaders.Write(assetPath, source, ".compute");
            var name = assetPath.Length > 0 ? Path.GetFileNameWithoutExtension(assetPath) : "ComputeShader";
            return ComputeShader.FromFile(file, name, File.ReadAllText(file));
        }

        /// <summary>A ray tracing shader from source. The OpenGLCore device has no ray tracing
        /// (<see cref="SystemInfo.supportsRayTracingShaders"/> is false), so it exists to be
        /// referenced and is never dispatched.</summary>
        public static RayTracingShader CreateRayTracingShaderAsset(AssetImportContext context, string source)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            var assetPath = context?.assetPath ?? "";
            GeneratedShaders.Write(assetPath, source, ".raytrace");
            return RayTracingShader.Create(assetPath.Length > 0 ? Path.GetFileNameWithoutExtension(assetPath) : "RayTracingShader");
        }

        const string NoMessages = "is not known: shaders compile when they first draw, so no compiler messages are reported";

        /// <summary>For unit tests without a native host: overrides fetching shader messages by file path.</summary>
        internal static Func<string, ShaderMessage[]> s_FetchShaderMessagesForTests;
        /// <summary>For unit tests without a native host: overrides fetching compute shader messages by file path.</summary>
        internal static Func<string, ShaderMessage[]> s_FetchComputeMessagesForTests;

        static ShaderMessage[] ParseMessagesJson(string json)
        {
            if (string.IsNullOrEmpty(json)) return Array.Empty<ShaderMessage>();
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array) return Array.Empty<ShaderMessage>();
            int count = doc.RootElement.GetArrayLength();
            if (count == 0) return Array.Empty<ShaderMessage>();
            var list = new ShaderMessage[count];
            int i = 0;
            foreach (var elem in doc.RootElement.EnumerateArray())
            {
                string msg = elem.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
                string details = elem.TryGetProperty("messageDetails", out var d) ? d.GetString() ?? "" : "";
                string file = elem.TryGetProperty("file", out var f) ? f.GetString() ?? "" : "";
                int line = elem.TryGetProperty("line", out var l) ? l.GetInt32() : 0;
                var platform = elem.TryGetProperty("platform", out var p) ? (ShaderCompilerPlatform)p.GetInt32() : ShaderCompilerPlatform.None;
                var severity = elem.TryGetProperty("severity", out var s) ? (ShaderCompilerMessageSeverity)s.GetInt32() : ShaderCompilerMessageSeverity.Error;
                list[i++] = new ShaderMessage(msg, details, file, line, platform, severity);
            }
            return list;
        }

        static ShaderMessage[] EnsureShaderMessages(Shader s)
        {
            if (s.m_MessagesCleared) return (s.m_CachedMessages as ShaderMessage[]) ?? Array.Empty<ShaderMessage>();
            if (s.m_MessagesLoaded) return (s.m_CachedMessages as ShaderMessage[]) ?? Array.Empty<ShaderMessage>();
            ShaderMessage[] fetched = Array.Empty<ShaderMessage>();
            if (!string.IsNullOrEmpty(s.m_AssetFile))
            {
                if (s_FetchShaderMessagesForTests != null)
                {
                    fetched = s_FetchShaderMessagesForTests(s.m_AssetFile) ?? Array.Empty<ShaderMessage>();
                }
                else if (Native.IsReady)
                {
                    try
                    {
                        var json = Native.Call("shader-messages", "{\"file\":" + System.Text.Json.JsonSerializer.Serialize(s.m_AssetFile) + "}");
                        fetched = ParseMessagesJson(json);
                    }
                    catch (Exception)
                    {
                        fetched = Array.Empty<ShaderMessage>();
                    }
                }
            }
            s.m_CachedMessages = fetched;
            s.m_MessagesLoaded = true;
            return fetched;
        }

        static ShaderMessage[] EnsureComputeMessages(ComputeShader s)
        {
            if (s.m_MessagesLoaded) return (s.m_CachedMessages as ShaderMessage[]) ?? Array.Empty<ShaderMessage>();
            ShaderMessage[] fetched = Array.Empty<ShaderMessage>();
            if (!string.IsNullOrEmpty(s.m_File))
            {
                if (s_FetchComputeMessagesForTests != null)
                {
                    fetched = s_FetchComputeMessagesForTests(s.m_File) ?? Array.Empty<ShaderMessage>();
                }
                else if (Native.IsReady)
                {
                    try
                    {
                        var json = Native.Call("compute-messages", "{\"file\":" + System.Text.Json.JsonSerializer.Serialize(s.m_File) + "}");
                        fetched = ParseMessagesJson(json);
                    }
                    catch (Exception)
                    {
                        fetched = Array.Empty<ShaderMessage>();
                    }
                }
            }
            s.m_CachedMessages = fetched;
            s.m_MessagesLoaded = true;
            return fetched;
        }

        static Shader RequireShader(Shader s, string paramName, string api)
        {
            if (s == null) throw new ArgumentNullException(paramName);
            if (!MainThreadCheck.Allowed) MainThreadCheck.Throw(api);
            return s;
        }

        static ComputeShader RequireCompute(ComputeShader s, string paramName, string api)
        {
            if (s == null) throw new ArgumentNullException(paramName);
            if (!MainThreadCheck.Allowed) MainThreadCheck.Throw(api);
            return s;
        }

        static RayTracingShader RequireRayTracing(RayTracingShader s, string paramName, string api)
        {
            if (s == null) throw new ArgumentNullException(paramName);
            if (!MainThreadCheck.Allowed) MainThreadCheck.Throw(api);
            return s;
        }

        [Unbound.ImplementedIn(Compat.ImporterReimportFamily)]
        internal static void FetchCachedMessages(Shader s)
        {
            if (!Compat.ImporterReimportMeasured)
            {
                Stubs.NotImplemented("UnityEditor.ShaderUtil.FetchCachedMessages");
                return;
            }
            RequireShader(s, nameof(s), "FetchCachedMessages");
            EnsureShaderMessages(s);
        }

        public static int GetShaderMessageCount(Shader s)
        {
            if (!Compat.ImporterReimportMeasured)
            {
                if (!ScriptedImports.Importing) Stubs.Ignored("ShaderUtil.GetShaderMessageCount", NoMessages);
                return 0;
            }
            RequireShader(s, nameof(s), "GetShaderMessageCount");
            return EnsureShaderMessages(s).Length;
        }

        public static ShaderMessage[] GetShaderMessages(Shader s) =>
            Compat.ImporterReimportMeasured
                ? GetShaderMessages(s, ShaderCompilerPlatform.None)
                : UnmeasuredShaderMessages();

        static ShaderMessage[] UnmeasuredShaderMessages()
        {
            if (!ScriptedImports.Importing) Stubs.Ignored("ShaderUtil.GetShaderMessages", NoMessages);
            return Array.Empty<ShaderMessage>();
        }

        public static ShaderMessage[] GetShaderMessages(Shader s, ShaderCompilerPlatform platform)
        {
            if (!Compat.ImporterReimportMeasured)
            {
                if (!ScriptedImports.Importing) Stubs.Ignored("ShaderUtil.GetShaderMessages", NoMessages);
                return Array.Empty<ShaderMessage>();
            }
            RequireShader(s, nameof(s), "GetShaderMessages");
            var all = EnsureShaderMessages(s);
            if (all.Length == 0) return Array.Empty<ShaderMessage>();
            if (platform == ShaderCompilerPlatform.None)
            {
                var copy = new ShaderMessage[all.Length];
                Array.Copy(all, copy, all.Length);
                return copy;
            }
            int matched = 0;
            for (int i = 0; i < all.Length; i++)
                if (all[i].platform == platform) matched++;
            if (matched == 0) return Array.Empty<ShaderMessage>();
            var filtered = new ShaderMessage[matched];
            int k = 0;
            for (int i = 0; i < all.Length; i++)
                if (all[i].platform == platform) filtered[k++] = all[i];
            return filtered;
        }

        public static void ClearShaderMessages(Shader s)
        {
            if (!Compat.ImporterReimportMeasured) return;
            RequireShader(s, nameof(s), "ClearShaderMessages");
            s.m_CachedMessages = Array.Empty<ShaderMessage>();
            s.m_MessagesLoaded = true;
            s.m_MessagesCleared = true;
        }

        public static int GetComputeShaderMessageCount(ComputeShader s)
        {
            if (!Compat.ImporterReimportMeasured)
            {
                Stubs.Ignored("ShaderUtil.GetComputeShaderMessageCount", NoMessages);
                return 0;
            }
            RequireCompute(s, nameof(s), "GetComputeShaderMessageCount");
            return EnsureComputeMessages(s).Length;
        }

        public static ShaderMessage[] GetComputeShaderMessages(ComputeShader s)
        {
            if (!Compat.ImporterReimportMeasured)
            {
                Stubs.Ignored("ShaderUtil.GetComputeShaderMessages", NoMessages);
                return Array.Empty<ShaderMessage>();
            }
            RequireCompute(s, nameof(s), "GetComputeShaderMessages");
            var all = EnsureComputeMessages(s);
            if (all.Length == 0) return Array.Empty<ShaderMessage>();
            var copy = new ShaderMessage[all.Length];
            Array.Copy(all, copy, all.Length);
            return copy;
        }

        public static int GetRayTracingShaderMessageCount(RayTracingShader s)
        {
            if (!Compat.ImporterReimportMeasured)
            {
                Stubs.Ignored("ShaderUtil.GetRayTracingShaderMessageCount", NoMessages);
                return 0;
            }
            RequireRayTracing(s, nameof(s), "GetRayTracingShaderMessageCount");
            return 0;
        }

        public static ShaderMessage[] GetRayTracingShaderMessages(RayTracingShader s)
        {
            if (!Compat.ImporterReimportMeasured)
            {
                Stubs.Ignored("ShaderUtil.GetRayTracingShaderMessages", NoMessages);
                return Array.Empty<ShaderMessage>();
            }
            RequireRayTracing(s, nameof(s), "GetRayTracingShaderMessages");
            return Array.Empty<ShaderMessage>();
        }

        public static bool ShaderHasError(Shader shader)
        {
            if (!Compat.ImporterReimportMeasured)
            {
                if (!ScriptedImports.Importing) Stubs.Ignored("ShaderUtil.ShaderHasError", NoMessages);
                return false;
            }
            RequireShader(shader, nameof(shader), "ShaderHasError");
            var msgs = EnsureShaderMessages(shader);
            for (int i = 0; i < msgs.Length; i++)
                if (msgs[i].severity == ShaderCompilerMessageSeverity.Error) return true;
            return false;
        }

        public static bool ShaderHasWarnings(Shader shader)
        {
            if (!Compat.ImporterReimportMeasured)
            {
                if (!ScriptedImports.Importing) Stubs.Ignored("ShaderUtil.ShaderHasWarnings", NoMessages);
                return false;
            }
            RequireShader(shader, nameof(shader), "ShaderHasWarnings");
            var msgs = EnsureShaderMessages(shader);
            for (int i = 0; i < msgs.Length; i++)
                if (msgs[i].severity == ShaderCompilerMessageSeverity.Warning) return true;
            return false;
        }

        [global::System.@ObsoleteAttribute("ClearShaderErrors has been deprecated. Use ClearShaderMessages instead (UnityUpgradable) -> ClearShaderMessages(*)")]
        public static void ClearShaderErrors(Shader s) => ClearShaderMessages(s);

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public static string GetCustomEditorForRenderPipeline(Shader shader, string renderPipelineType)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.ShaderUtil.GetCustomEditorForRenderPipeline");
                return default;
            }
            if (shader == null) return null;
            shader.Internal_GetCustomEditorForRenderPipeline(renderPipelineType, out var rpEditor);
            return string.IsNullOrEmpty(rpEditor) ? null : rpEditor;
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public static string GetCustomEditorForRenderPipeline(Shader shader, Type renderPipelineType)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.ShaderUtil.GetCustomEditorForRenderPipeline");
                return default;
            }
            return GetCustomEditorForRenderPipeline(shader, renderPipelineType?.FullName);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public static string GetCurrentCustomEditor(Shader shader)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.ShaderUtil.GetCurrentCustomEditor");
                return default;
            }
            if (shader == null) return null;
            var rpEditor = GetCustomEditorForRenderPipeline(shader, GraphicsSettings.currentRenderPipeline?.GetType());
            return string.IsNullOrEmpty(rpEditor) ? shader.customEditor : rpEditor;
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        internal static string[] GetMaterialPropertyNames(UnityEngine.Object[] mats)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.ShaderUtil.GetMaterialPropertyNames");
                return Array.Empty<string>();
            }
            if (mats == null || mats.Length == 0 || mats[0] is not Material first || first.shader == null)
                return Array.Empty<string>();
            int count = first.shader.GetPropertyCount();
            var names = new string[count];
            for (int i = 0; i < count; i++) names[i] = first.shader.GetPropertyName(i);
            return names;
        }

        public static ShaderData GetShaderData(Shader shader) => new ShaderData(shader);

        public static ShaderInfo GetShaderInfo(Shader shader)
        {
            if (shader == null) throw new ArgumentNullException(nameof(shader));
            return new ShaderInfo
            {
                m_Name = shader.name ?? "",
                m_Supported = shader.isSupported,
                m_HasErrors = ShaderHasError(shader),
                m_HasWarnings = ShaderHasWarnings(shader),
            };
        }

        public static ShaderInfo[] GetAllShaderInfo()
        {
            Stubs.Ignored("ShaderUtil.GetAllShaderInfo", "m_HasErrors and m_HasWarnings are not populated by GetAllShaderInfo; reported as false");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var list = new List<ShaderInfo>();
            foreach (var name in ShaderDeclarations.AllShaderNames())
            {
                if (string.IsNullOrEmpty(name) || !seen.Add(name)) continue;
                list.Add(new ShaderInfo { m_Name = name, m_Supported = true, m_HasErrors = false, m_HasWarnings = false });
            }
            foreach (var shader in Resources.FindObjectsOfTypeAll<Shader>())
            {
                if (shader == null || shader.m_Variant || string.IsNullOrEmpty(shader.name) || !seen.Add(shader.name)) continue;
                // Measured on Unity 6000.0.71f1 (tests/projects/shaderrenderqueue errorShader.allShaderInfo.supported):
                // GetAllShaderInfo reports supported == true for Hidden/InternalErrorShader while
                // Shader.isSupported and GetShaderInfo.supported report false.
                bool supported = (Compat.ShaderSubShaderSelectionMeasured
                    && string.Equals(shader.name, "Hidden/InternalErrorShader", StringComparison.Ordinal))
                    || shader.isSupported;
                list.Add(new ShaderInfo
                {
                    m_Name = shader.name,
                    m_Supported = supported,
                    m_HasErrors = false,
                    m_HasWarnings = false,
                });
            }
            return list.ToArray();
        }

        static void WarnUnknownSubShaders(ShaderDeclarations d, string api, string answer)
        {
            if (!d.SubShadersKnown && !d.ReasonLogged)
                Stubs.Ignored(api, $"shader SubShader declarations are not known; {answer}");
        }

        internal static int GetShaderActiveSubshaderIndex(Shader shader)
        {
            if (shader == null) throw new ArgumentNullException(nameof(shader));
            var d = ShaderDeclarations.Of(shader);
            WarnUnknownSubShaders(d, "ShaderUtil.GetShaderActiveSubshaderIndex", "returns 0");
            int idx = shader.ActiveSubShaderIndex("ShaderUtil.GetShaderActiveSubshaderIndex", "returns 0");
            return idx >= 0 ? idx : 0;
        }

        internal static int GetShaderSubshaderCount(Shader shader)
        {
            if (shader == null) throw new ArgumentNullException(nameof(shader));
            return shader.subshaderCount;
        }

        internal static int GetShaderSerializedSubshaderCount(Shader shader)
        {
            if (shader == null) throw new ArgumentNullException(nameof(shader));
            var d = ShaderDeclarations.Of(shader);
            if (d.SerializedSubShaderCount is int sc) return sc;
            if (d.SubShadersKnown) return d.SerializedSubShaders.Count > 0 ? d.SerializedSubShaders.Count : d.SubShaders.Count;
            Stubs.Ignored("ShaderUtil.GetShaderSerializedSubshaderCount", "returns subshaderCount for a shader whose serialized SubShaders are not known");
            return shader.subshaderCount;
        }

        internal static int GetShaderTotalPassCount(Shader shader, int subShaderIndex)
        {
            if (shader == null) throw new ArgumentNullException(nameof(shader));
            var d = ShaderDeclarations.Of(shader);
            if (!d.SubShadersKnown)
            {
                WarnUnknownSubShaders(d, "ShaderUtil.GetShaderTotalPassCount", "falls back to shader.passCount for subshader 0");
                return subShaderIndex == 0 ? shader.passCount : 0;
            }
            return subShaderIndex >= 0 && subShaderIndex < d.SubShaders.Count ? d.SubShaders[subShaderIndex].Passes.Count : 0;
        }

        internal static int GetSubshaderLOD(Shader shader, int subShaderIndex)
        {
            if (shader == null) throw new ArgumentNullException(nameof(shader));
            var d = ShaderDeclarations.Of(shader);
            if (d.SubShadersKnown)
            {
                if (subShaderIndex < 0 || subShaderIndex >= d.SubShaders.Count) return 0;
                if (d.SubShaders[subShaderIndex].Lod is int lod) return lod;
            }
            Stubs.Ignored("ShaderUtil.GetSubshaderLOD", "returns 0 for a shader whose SubShader LOD is not known");
            return 0;
        }

        internal static bool IsGrabPass(Shader shader, int subShaderIndex, int passId)
        {
            if (shader == null) throw new ArgumentNullException(nameof(shader));
            var d = ShaderDeclarations.Of(shader);
            if (!d.SubShadersKnown)
            {
                WarnUnknownSubShaders(d, "ShaderUtil.IsGrabPass", "returns false");
                return false;
            }
            if (subShaderIndex < 0 || subShaderIndex >= d.SubShaders.Count) return false;
            var grabs = d.SubShaders[subShaderIndex].IsGrabPass;
            return passId >= 0 && passId < grabs.Count && grabs[passId];
        }

        internal static string GetShaderPassName(Shader shader, int subShaderIndex, int passId)
        {
            if (shader == null) throw new ArgumentNullException(nameof(shader));
            var d = ShaderDeclarations.Of(shader);
            if (!d.SubShadersKnown)
            {
                WarnUnknownSubShaders(d, "ShaderUtil.GetShaderPassName", "returns empty string");
                return "";
            }
            if (subShaderIndex < 0 || subShaderIndex >= d.SubShaders.Count) return "";
            var names = d.SubShaders[subShaderIndex].PassNames;
            return passId >= 0 && passId < names.Count ? (names[passId] ?? "") : "";
        }

        internal static string GetShaderPassSourceCode(Shader shader, int subShaderIndex, int passId)
        {
            if (shader == null) throw new ArgumentNullException(nameof(shader));
            var d = ShaderDeclarations.Of(shader);
            if (!d.SubShadersKnown)
            {
                WarnUnknownSubShaders(d, "ShaderUtil.GetShaderPassSourceCode", "returns empty string");
                return "";
            }
            if (subShaderIndex < 0 || subShaderIndex >= d.SubShaders.Count) return "";
            var sub = d.SubShaders[subShaderIndex];
            if (passId < 0 || passId >= sub.SourceCodes.Count) return "";
            var src = sub.SourceCodes[passId];
            if (src != null) return src;
            bool isGrab = passId < sub.IsGrabPass.Count && sub.IsGrabPass[passId];
            if (!isGrab)
                Stubs.Ignored("ShaderUtil.GetShaderPassSourceCode", "source code is not available for this pass (built-in, surface, fixed-function, or GLSL); returns empty string");
            return "";
        }

        internal static int FindSerializedSubShaderTagValue(Shader shader, int subShaderIndex, int tagName)
        {
            if (shader == null) throw new ArgumentNullException(nameof(shader));
            var d = ShaderDeclarations.Of(shader);
            if (!d.SerializedSubShadersKnown)
            {
                if (!d.ReasonLogged)
                    Stubs.Ignored("ShaderUtil.FindSerializedSubShaderTagValue", "serialized SubShader declarations are not known; returns 0");
                return 0;
            }
            var list = d.SerializedSubShaders;
            if (subShaderIndex < 0 || subShaderIndex >= list.Count) return 0;
            var value = ShaderDeclarations.Tag(list[subShaderIndex].Tags, Shader.IDToTag(tagName));
            return value != null ? Shader.TagToID(value) : 0;
        }

        internal static int FindPassTagValue(Shader shader, int subShaderIndex, int passIndex, int tagName)
        {
            if (shader == null) throw new ArgumentNullException(nameof(shader));
            var d = ShaderDeclarations.Of(shader);
            if (!d.SubShadersKnown)
            {
                WarnUnknownSubShaders(d, "ShaderUtil.FindPassTagValue", "returns 0");
                return 0;
            }
            if (subShaderIndex < 0 || subShaderIndex >= d.SubShaders.Count) return 0;
            var sub = d.SubShaders[subShaderIndex];
            if (passIndex < 0 || passIndex >= sub.Passes.Count) return 0;
            string tagKey = Shader.IDToTag(tagName);
            // In Unity 6000.0 (tests/projects/graphicsrest sdata.multi.p1), GrabPass does not expose the synthesized LightMode="GrabPass" tag in ShaderData.Pass.FindTagValue.
            if (passIndex < sub.IsGrabPass.Count && sub.IsGrabPass[passIndex]
                && string.Equals(tagKey, "LightMode", StringComparison.OrdinalIgnoreCase))
                return 0;
            var value = ShaderDeclarations.Tag(sub.Passes[passIndex], tagKey);
            return value != null ? Shader.TagToID(value) : 0;
        }

        static byte StageMaskOf(ShaderType shaderType) => shaderType switch
        {
            ShaderType.Vertex => 1 << 0,
            ShaderType.Fragment => 1 << 1,
            ShaderType.Geometry => 1 << 2,
            ShaderType.Hull => 1 << 3,
            ShaderType.Domain => 1 << 4,
            ShaderType.RayTracing => 1 << 5,
            _ => 0,
        };

        internal static bool PassHasShaderStage(Shader s, int subshaderIndex, int passIndex, ShaderType shaderType)
        {
            if (s == null) throw new ArgumentNullException(nameof(s));
            var d = ShaderDeclarations.Of(s);
            if (!d.SubShadersKnown)
            {
                WarnUnknownSubShaders(d, "ShaderUtil.PassHasShaderStage", "returns false");
                return false;
            }
            if (subshaderIndex < 0 || subshaderIndex >= d.SubShaders.Count) return false;
            var sub = d.SubShaders[subshaderIndex];
            if (passIndex < 0 || passIndex >= sub.Stages.Count) return false;
            if (sub.Stages[passIndex] is byte mask) return (mask & StageMaskOf(shaderType)) != 0;
            Stubs.Ignored("ShaderUtil.PassHasShaderStage", "stage metadata is not known for this pass (built-in, surface, fixed-function, or GLSL pass); answers false");
            return false;
        }

        static bool TryGetPassStageKeywords(Shader s, in PassIdentifier passIdentifier, out (string Name, byte StageMask)[] keywords, out byte passStages, string api)
        {
            keywords = null;
            passStages = 0;
            if (s == null) return false;
            var d = ShaderDeclarations.Of(s);
            if (!d.SerializedSubShadersKnown)
            {
                if (!d.ReasonLogged)
                    Stubs.Ignored(api, "shader serialized SubShader declarations are not known; answers empty/false");
                return false;
            }
            int subIdx = (int)passIdentifier.SubshaderIndex;
            int passIdx = (int)passIdentifier.PassIndex;
            // PassIdentifier.SubshaderIndex indexes only the shader's own serialized SubShaders (Fallback SubShaders are not indexed: tests/projects/graphicsrest passkw.fallback, edge.getKw0/edge.getKw1).
            if (subIdx < 0 || subIdx >= d.SerializedSubShaders.Count)
                return false;
            var sub = d.SerializedSubShaders[subIdx];
            if (passIdx < 0 || passIdx >= sub.Passes.Count) return false;
            passStages = passIdx < sub.Stages.Count && sub.Stages[passIdx] is byte st ? st : (byte)0x7F;
            if (passIdx < sub.StageKeywords.Count && sub.StageKeywords[passIdx] != null)
            {
                keywords = sub.StageKeywords[passIdx];
                return true;
            }
            Stubs.Ignored(api, "per-pass stage keywords are not known for this pass (built-in, surface, fixed-function, or GLSL); answers empty/false");
            return false;
        }

        static bool KeywordMatchesStage(byte kwMask, byte passStages, ShaderType? filterStage)
        {
            if (filterStage is not ShaderType st) return (kwMask & passStages) != 0;
            byte bit = StageMaskOf(st);
            if (bit == 0 || (passStages & bit) == 0) return false;
            return (kwMask & bit) != 0;
        }

        public static bool PassHasKeyword(Shader s, in PassIdentifier passIdentifier, in LocalKeyword keyword) =>
            PassHasKeywordCore(s, passIdentifier, keyword.m_Index, null, "ShaderUtil.PassHasKeyword");

        public static bool PassHasKeyword(Shader s, in PassIdentifier passIdentifier, in LocalKeyword keyword, ShaderType shaderType) =>
            PassHasKeywordCore(s, passIdentifier, keyword.m_Index, shaderType, "ShaderUtil.PassHasKeyword");

        public static bool PassHasKeyword(Shader s, in PassIdentifier passIdentifier, in LocalKeyword keyword, ShaderType shaderType, ShaderCompilerPlatform shaderCompilerPlatform)
        {
            Stubs.Ignored("ShaderUtil.PassHasKeyword(ShaderCompilerPlatform)", "per-compiler-platform filtering is not distinct; answers from the shader's declared stage keywords");
            return PassHasKeywordCore(s, passIdentifier, keyword.m_Index, shaderType, "ShaderUtil.PassHasKeyword");
        }

        static bool PassHasKeywordCore(Shader s, in PassIdentifier passIdentifier, uint keywordIndex, ShaderType? filterStage, string api)
        {
            if (!TryGetPassStageKeywords(s, passIdentifier, out var kws, out var passStages, api)) return false;
            var d = ShaderDeclarations.Of(s);
            if (!d.KeywordsKnown || keywordIndex >= (uint)d.Keywords.Count) return false;
            string name = d.Keywords[(int)keywordIndex].Name;
            // Unity's 4 built-in stereo keywords occupy indices 0..3 of every shader's keywordSpace and are active on non-grab passes.
            if (keywordIndex < 4 && passStages != 0)
                return filterStage == null || (passStages & StageMaskOf(filterStage.Value)) != 0;
            foreach (var (kwName, mask) in kws)
                if (kwName == name && KeywordMatchesStage(mask, passStages, filterStage)) return true;
            return false;
        }

        public static LocalKeyword[] GetPassKeywords(Shader s, in PassIdentifier passIdentifier) =>
            GetPassKeywordsCore(s, passIdentifier, null, "ShaderUtil.GetPassKeywords");

        public static LocalKeyword[] GetPassKeywords(Shader s, in PassIdentifier passIdentifier, ShaderType shaderType) =>
            GetPassKeywordsCore(s, passIdentifier, shaderType, "ShaderUtil.GetPassKeywords");

        public static LocalKeyword[] GetPassKeywords(Shader s, in PassIdentifier passIdentifier, ShaderType shaderType, ShaderCompilerPlatform shaderCompilerPlatform)
        {
            Stubs.Ignored("ShaderUtil.GetPassKeywords(ShaderCompilerPlatform)", "per-compiler-platform filtering is not distinct; answers from the shader's declared stage keywords");
            return GetPassKeywordsCore(s, passIdentifier, shaderType, "ShaderUtil.GetPassKeywords");
        }

        static LocalKeyword[] GetPassKeywordsCore(Shader s, in PassIdentifier passIdentifier, ShaderType? filterStage, string api)
        {
            if (!TryGetPassStageKeywords(s, passIdentifier, out var kws, out var passStages, api)) return Array.Empty<LocalKeyword>();
            var d = ShaderDeclarations.Of(s);
            if (!d.KeywordsKnown) return Array.Empty<LocalKeyword>();
            var space = s.keywordSpace;
            var result = new List<LocalKeyword>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (passStages != 0 && (filterStage == null || (passStages & StageMaskOf(filterStage.Value)) != 0))
            {
                for (int i = 0; i < Math.Min(4, d.Keywords.Count); i++)
                {
                    if (seen.Add(d.Keywords[i].Name))
                        result.Add(new LocalKeyword(space, d.Keywords[i].Name, i));
                }
            }
            foreach (var (kwName, mask) in kws)
            {
                if (!KeywordMatchesStage(mask, passStages, filterStage)) continue;
                int idx = d.IndexOf(kwName);
                if (idx >= 0 && seen.Add(kwName))
                    result.Add(new LocalKeyword(space, kwName, idx));
            }
            return result.ToArray();
        }
    }

    /// <summary>Default textures of a shader's texture properties, which materials made with it
    /// start with (Shader Graph sets them from its graph).</summary>
    public sealed partial class EditorMaterialUtility
    {
        static bool s_DisableApplyMaterialPropertyDrawers;

        internal static bool disableApplyMaterialPropertyDrawers
        {
            [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
            get
            {
                if (!Compat.EditorMaterialEditorMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorMaterialUtility.disableApplyMaterialPropertyDrawers");
                    return default;
                }
                return s_DisableApplyMaterialPropertyDrawers;
            }
            [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
            set
            {
                if (!Compat.EditorMaterialEditorMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorMaterialUtility.disableApplyMaterialPropertyDrawers");
                    return;
                }
                s_DisableApplyMaterialPropertyDrawers = value;
            }
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        internal static Texture GetShaderDefaultTexture(Shader shader, string name)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorMaterialUtility.GetShaderDefaultTexture");
                return default;
            }
            if (shader == null) throw new ArgumentNullException(nameof(shader));
            if (string.IsNullOrEmpty(name)) return null;
            shader.ImportedTextures();
            return shader.m_DefaultTextures.TryGetValue(name, out var tex) && tex != null ? tex : null;
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public static void ResetDefaultTextures(Material material, bool overrideSetTextures)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorMaterialUtility.ResetDefaultTextures");
                return;
            }
            if (material == null) throw new ArgumentNullException(nameof(material));
            var shader = material.shader;
            if (shader == null) return;
            shader.ImportedTextures();
            int count = shader.GetPropertyCount();
            for (int i = 0; i < count; i++)
            {
                if (shader.GetPropertyType(i) != UnityEngine.Rendering.ShaderPropertyType.Texture) continue;
                string propName = shader.GetPropertyName(i);
                if (!shader.m_DefaultTextures.TryGetValue(propName, out var defTex) || defTex == null) continue;
                if (overrideSetTextures || material.GetTexture(propName) == null)
                    material.SetTexture(propName, defTex);
            }
        }

        public static void SetShaderDefaults(Shader shader, string[] name, Texture[] textures) => Set(shader, name, textures, false);

        public static void SetShaderNonModifiableDefaults(Shader shader, string[] name, Texture[] textures) => Set(shader, name, textures, true);

        static void Set(Shader shader, string[] names, Texture[] textures, bool nonModifiable)
        {
            if (shader == null) throw new ArgumentNullException(nameof(shader));
            if (names == null || textures == null) return;
            if (names.Length != textures.Length) throw new ArgumentException("The names and textures arrays must have the same length.");
            shader.ImportedTextures();
            var into = nonModifiable ? shader.m_NonModifiableTextures : shader.m_DefaultTextures;
            var other = nonModifiable ? shader.m_DefaultTextures : shader.m_NonModifiableTextures;
            for (int i = 0; i < names.Length; i++)
            {
                if (string.IsNullOrEmpty(names[i])) continue;
                into[names[i]] = textures[i];
                other.Remove(names[i]);
            }
        }
    }
}

namespace Unbound.Runtime
{
    /// <summary>Shader sources importers generate, written where the shader compiler reads files:
    /// <c>Library/Unbound/GeneratedShaders/&lt;hash&gt;&lt;extension&gt;</c>.</summary>
    internal static class GeneratedShaders
    {
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Shader, string> s_GeneratedFiles = new();

        internal static void RememberFile(Shader shader, string file)
        {
            if (shader == null) return;
            if (string.IsNullOrEmpty(file)) s_GeneratedFiles.Remove(shader);
            else s_GeneratedFiles.AddOrUpdate(shader, file);
        }

        internal static string FileOf(Shader shader) =>
            shader != null && s_GeneratedFiles.TryGetValue(shader, out var file) ? file : null;

        static readonly Regex s_Include = new Regex(@"^([ \t]*#[ \t]*include(?:_with_pragmas)?[ \t]+"")([^""]+)("")", RegexOptions.Multiline);

        /// <summary>The format of the files written: part of every file's name, so a change of
        /// what they hold never reads an older file (2: ShaderLab files declare their key;
        /// 3: deterministic VFX helper function hashes and deduplicated consecutive ShaderLab
        /// ZTest/ZWrite render-state lines).</summary>
        const string FormatVersion = "3";

        static readonly Regex s_PragmaEntry = new Regex(
            @"^[ \t]*#[ \t]*pragma[ \t]+(?:kernel|vertex|fragment|hull|domain|geometry)[ \t]+(?<name>[A-Za-z_][A-Za-z0-9_]*)",
            RegexOptions.Multiline | RegexOptions.Compiled);

        static readonly Regex s_VfxCustomHlslFunc = new Regex(
            @"^[ \t]*(?<ret>[A-Za-z_][A-Za-z0-9_]*)[ \t]+(?<full>(?<prefix>[A-Za-z_][A-Za-z0-9_]*)_(?<hex>[0-9A-F]{1,8})_(?<suffix>[A-Za-z_][A-Za-z0-9_]*))[ \t]*\((?<params>[^()\r\n]*)\)(?<comment>[ \t]*/\*[\s\S]*?\*/)?[ \t]*(?:\r?\n[ \t]*)?\{",
            RegexOptions.Multiline | RegexOptions.Compiled);

        static readonly Regex s_VfxBlockFunc = new Regex(
            @"^[ \t]*void[ \t]+(?<full>(?<prefix>[A-Za-z_][A-Za-z0-9_]*)_(?<hex>[0-9A-F]{1,8}))[ \t]*\((?<params>[^()\r\n]*)\)(?<comment>[ \t]*/\*[\s\S]*?\*/)?[ \t]*(?:\r?\n[ \t]*)?\{",
            RegexOptions.Multiline | RegexOptions.Compiled);

        internal static string Write(string assetPath, string source, string extension) => Write(assetPath, source, extension, out _);

        /// <summary>Writes a generated source (includes made project paths) under a name of its
        /// asset's path and its text. A ShaderLab source's file declares its name with that
        /// hash joined (<paramref name="key"/>; null for other sources), which is the name the
        /// renderer knows the shader by (Shader.m_SourceKey): Unity draws each asset's own
        /// shader, also when two generated shaders share a name (graphs of one file name in
        /// different folders, a graph's earlier versions left here).</summary>
        internal static string Write(string assetPath, string source, string extension, out string key)
        {
            var text = AnchorIncludes(assetPath, source);
            if (IsVfxAsset(assetPath))
                text = NormalizeVfxFunctionHashes(text);
            if (extension == ".shader")
                text = DeduplicateShaderLabRenderStates(text);
            string hash;
            using (var sha = SHA1.Create())
                hash = Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(FormatVersion + "\n" + assetPath + "\n" + text))).ToLowerInvariant();
            key = null;
            if (extension == ".shader" && ShaderLab.Name(text) is string name)
            {
                key = name + Shader.SourceKeySeparator + hash.Substring(0, Shader.SourceKeyLength);
                text = ShaderLab.Renamed(text, key);
            }
            var dir = UnityEngine.ProjectInfo.UnboundPath("GeneratedShaders");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, hash + extension);
            if (!File.Exists(file)) File.WriteAllText(file, text);
            return file;
        }

        static bool IsVfxAsset(string assetPath) =>
            !string.IsNullOrEmpty(assetPath) && assetPath.EndsWith(".vfx", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Replaces per-process randomized hash suffixes in Visual Effect Graph generated helper
        /// functions (<c>VFXCodeGenerator.GetFunctionName</c> block helpers and inline
        /// <c>CustomHLSL</c> functions/wrappers, whose suffixes incorporate
        /// <see cref="string.GetHashCode()"/> under CoreCLR) with deterministic SHA-256 content
        /// hashes of each function's signature and body, so consecutive runs produce identical
        /// generated shader files and shader-cache keys.
        /// </summary>
        internal static string NormalizeVfxFunctionHashes(string source)
        {
            if (string.IsNullOrEmpty(source)) return source;

            var entryPoints = CollectEntryPoints(source);

            // Pass 1: inline CustomHLSL helpers (<name>_<hex>_<suffix>) and their _Wrapper
            // functions. Running this first ensures any VFX block calling an inline CustomHLSL
            // helper already sees the deterministic callee name before its own body is hashed.
            var hlslMap = BuildCustomHlslRenameMap(source, entryPoints);
            if (hlslMap.Count > 0)
                source = ReplaceIdentifiers(source, hlslMap);

            // Pass 2: VFX block helper functions (void <BlockType>_<hex>(...) /*...*/ { ... }).
            var blockMap = BuildBlockRenameMap(source, entryPoints);
            if (blockMap.Count > 0)
                source = ReplaceIdentifiers(source, blockMap);

            return source;
        }

        static HashSet<string> CollectEntryPoints(string source)
        {
            var matches = s_PragmaEntry.Matches(source);
            if (matches.Count == 0) return null;
            var set = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < matches.Count; i++)
                set.Add(matches[i].Groups["name"].Value);
            return set;
        }

        static Dictionary<string, string> BuildCustomHlslRenameMap(string source, HashSet<string> entryPoints)
        {
            var matches = s_VfxCustomHlslFunc.Matches(source);
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            if (matches.Count == 0) return map;

            var primaries = new List<(string Full, string Ret, string Prefix, string Suffix, string Params, string Comment, string Body)>();
            var seenPrimary = new HashSet<string>(StringComparer.Ordinal);
            var wrappers = new List<(string Full, string Ret, string Prefix, string Suffix, string Params, string Comment, string Body)>();
            var seenWrapper = new HashSet<string>(StringComparer.Ordinal);

            for (int i = 0; i < matches.Count; i++)
            {
                var m = matches[i];
                var full = m.Groups["full"].Value;
                if (entryPoints != null && entryPoints.Contains(full)) continue;
                if (m.Groups["ret"].Value == "void" && s_VfxBlockFunc.IsMatch(source.Substring(m.Index, m.Length)))
                    continue;
                int openBrace = m.Index + m.Length - 1;
                int closeBrace = FindMatchingBrace(source, openBrace);
                if (closeBrace < 0) continue;
                var entry = (
                    Full: full,
                    Ret: m.Groups["ret"].Value,
                    Prefix: m.Groups["prefix"].Value,
                    Suffix: m.Groups["suffix"].Value,
                    Params: m.Groups["params"].Value,
                    Comment: m.Groups["comment"].Value,
                    Body: source.Substring(openBrace, closeBrace - openBrace + 1).Replace("\r\n", "\n"));
                if (full.EndsWith("_Wrapper", StringComparison.Ordinal))
                {
                    if (seenWrapper.Add(full)) wrappers.Add(entry);
                }
                else if (seenPrimary.Add(full))
                {
                    primaries.Add(entry);
                }
            }

            if (primaries.Count == 0 && wrappers.Count == 0) return map;

            // Strip randomized hex suffixes from all matched helper names before hashing bodies,
            // so helpers calling other helpers produce hashes independent of per-process seeds.
            var stripped = new Dictionary<string, string>(primaries.Count + wrappers.Count, StringComparer.Ordinal);
            for (int i = 0; i < primaries.Count; i++)
                stripped[primaries[i].Full] = primaries[i].Prefix + "_#_" + primaries[i].Suffix;
            for (int i = 0; i < wrappers.Count; i++)
            {
                var w = wrappers[i];
                var baseName = w.Full.Substring(0, w.Full.Length - "_Wrapper".Length);
                stripped[w.Full] = stripped.TryGetValue(baseName, out var sb) ? sb + "_Wrapper" : w.Prefix + "_#_" + w.Suffix;
            }

            var used = new HashSet<string>(StringComparer.Ordinal);
            bool anyNestedCall = false;
            for (int i = 0; i < primaries.Count; i++)
            {
                var p = primaries[i];
                var canonicalBody = ReplaceIdentifiers(p.Body, stripped);
                if (!ReferenceEquals(canonicalBody, p.Body)) anyNestedCall = true;
                var stable = StableHex8("hlsl\0" + p.Ret + "\0" + p.Prefix + "\0" + p.Suffix + "\0" + p.Params + "\0" + p.Comment + "\0" + canonicalBody);
                map[p.Full] = UniqueTarget(p.Prefix + "_" + stable + "_" + p.Suffix, used);
            }

            if (anyNestedCall)
            {
                var refined = new Dictionary<string, string>(primaries.Count, StringComparer.Ordinal);
                used.Clear();
                for (int i = 0; i < primaries.Count; i++)
                {
                    var p = primaries[i];
                    var canonicalBody = ReplaceIdentifiers(ReplaceIdentifiers(p.Body, map), stripped);
                    var stable = StableHex8("hlsl\0" + p.Ret + "\0" + p.Prefix + "\0" + p.Suffix + "\0" + p.Params + "\0" + p.Comment + "\0" + canonicalBody);
                    refined[p.Full] = UniqueTarget(p.Prefix + "_" + stable + "_" + p.Suffix, used);
                }
                map = refined;
            }

            for (int i = 0; i < wrappers.Count; i++)
            {
                var w = wrappers[i];
                var baseName = w.Full.Substring(0, w.Full.Length - "_Wrapper".Length);
                if (map.TryGetValue(baseName, out var mappedBase))
                {
                    map[w.Full] = UniqueTarget(mappedBase + "_Wrapper", used);
                    continue;
                }
                var canonicalBody = ReplaceIdentifiers(ReplaceIdentifiers(w.Body, map), stripped);
                var stable = StableHex8("hlsl\0" + w.Ret + "\0" + w.Prefix + "\0" + w.Suffix + "\0" + w.Params + "\0" + w.Comment + "\0" + canonicalBody);
                map[w.Full] = UniqueTarget(w.Prefix + "_" + stable + "_" + w.Suffix, used);
            }
            return map;
        }

        static Dictionary<string, string> BuildBlockRenameMap(string source, HashSet<string> entryPoints)
        {
            var matches = s_VfxBlockFunc.Matches(source);
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            if (matches.Count == 0) return map;

            var blocks = new List<(string Full, string Prefix, string Params, string Comment, string Body)>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < matches.Count; i++)
            {
                var m = matches[i];
                var full = m.Groups["full"].Value;
                if (entryPoints != null && entryPoints.Contains(full)) continue;
                if (!seen.Add(full)) continue;
                int openBrace = m.Index + m.Length - 1;
                int closeBrace = FindMatchingBrace(source, openBrace);
                if (closeBrace < 0) continue;
                blocks.Add((
                    Full: full,
                    Prefix: m.Groups["prefix"].Value,
                    Params: m.Groups["params"].Value,
                    Comment: m.Groups["comment"].Value,
                    Body: source.Substring(openBrace, closeBrace - openBrace + 1).Replace("\r\n", "\n")));
            }
            if (blocks.Count == 0) return map;

            var stripped = new Dictionary<string, string>(blocks.Count, StringComparer.Ordinal);
            for (int i = 0; i < blocks.Count; i++)
                stripped[blocks[i].Full] = blocks[i].Prefix + "_#";

            var used = new HashSet<string>(StringComparer.Ordinal);
            bool anyNestedCall = false;
            for (int i = 0; i < blocks.Count; i++)
            {
                var b = blocks[i];
                var canonicalBody = ReplaceIdentifiers(b.Body, stripped);
                if (!ReferenceEquals(canonicalBody, b.Body)) anyNestedCall = true;
                var stable = StableHex8("block\0" + b.Prefix + "\0" + b.Params + "\0" + b.Comment + "\0" + canonicalBody);
                map[b.Full] = UniqueTarget(b.Prefix + "_" + stable, used);
            }

            if (anyNestedCall)
            {
                var refined = new Dictionary<string, string>(blocks.Count, StringComparer.Ordinal);
                used.Clear();
                for (int i = 0; i < blocks.Count; i++)
                {
                    var b = blocks[i];
                    var canonicalBody = ReplaceIdentifiers(b.Body, map);
                    var stable = StableHex8("block\0" + b.Prefix + "\0" + b.Params + "\0" + b.Comment + "\0" + canonicalBody);
                    refined[b.Full] = UniqueTarget(b.Prefix + "_" + stable, used);
                }
                map = refined;
            }
            return map;
        }

        static string UniqueTarget(string baseTarget, HashSet<string> used)
        {
            var candidate = baseTarget;
            int n = 1;
            while (!used.Add(candidate))
            {
                candidate = baseTarget + "_" + n;
                n++;
            }
            return candidate;
        }

        static string StableHex8(string content)
        {
            Span<byte> digest = stackalloc byte[32];
            SHA256.HashData(Encoding.UTF8.GetBytes(content), digest);
            return Convert.ToHexString(digest.Slice(0, 4));
        }

        static int FindMatchingBrace(string s, int openBrace)
        {
            if (openBrace < 0 || openBrace >= s.Length || s[openBrace] != '{') return -1;
            int depth = 1;
            int i = openBrace + 1;
            int len = s.Length;
            while (i < len)
            {
                char c = s[i];
                if (c == '/' && i + 1 < len)
                {
                    char next = s[i + 1];
                    if (next == '/')
                    {
                        i += 2;
                        while (i < len && s[i] != '\n') i++;
                        continue;
                    }
                    if (next == '*')
                    {
                        i += 2;
                        while (i + 1 < len && !(s[i] == '*' && s[i + 1] == '/')) i++;
                        i = Math.Min(i + 2, len);
                        continue;
                    }
                }
                else if (c == '"')
                {
                    i++;
                    while (i < len)
                    {
                        if (s[i] == '\\' && i + 1 < len) { i += 2; continue; }
                        if (s[i] == '"') { i++; break; }
                        i++;
                    }
                    continue;
                }
                else if (c == '{')
                {
                    depth++;
                }
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0) return i;
                }
                i++;
            }
            return -1;
        }

        static bool IsIdentStart(char c) => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c == '_';
        static bool IsIdentPart(char c) => IsIdentStart(c) || (c >= '0' && c <= '9');

        /// <summary>Replaces whole HLSL identifier tokens present in <paramref name="map"/> while
        /// leaving comments and string literals untouched.</summary>
        static string ReplaceIdentifiers(string source, Dictionary<string, string> map)
        {
            var lookup = map.GetAlternateLookup<ReadOnlySpan<char>>();
            StringBuilder sb = null;
            int i = 0;
            int len = source.Length;
            int copyStart = 0;
            ReadOnlySpan<char> span = source.AsSpan();
            while (i < len)
            {
                char c = source[i];
                if (c == '/' && i + 1 < len)
                {
                    char next = source[i + 1];
                    if (next == '/')
                    {
                        i += 2;
                        while (i < len && source[i] != '\n') i++;
                        continue;
                    }
                    if (next == '*')
                    {
                        i += 2;
                        while (i + 1 < len && !(source[i] == '*' && source[i + 1] == '/')) i++;
                        i = Math.Min(i + 2, len);
                        continue;
                    }
                }
                else if (c == '"')
                {
                    i++;
                    while (i < len)
                    {
                        if (source[i] == '\\' && i + 1 < len) { i += 2; continue; }
                        if (source[i] == '"') { i++; break; }
                        i++;
                    }
                    continue;
                }
                else if (IsIdentStart(c))
                {
                    int start = i;
                    i++;
                    while (i < len && IsIdentPart(source[i])) i++;
                    if (lookup.TryGetValue(span.Slice(start, i - start), out var replacement))
                    {
                        sb ??= new StringBuilder(source.Length);
                        if (start > copyStart) sb.Append(source, copyStart, start - copyStart);
                        sb.Append(replacement);
                        copyStart = i;
                    }
                    continue;
                }
                i++;
            }
            if (sb == null) return source;
            if (copyStart < len) sb.Append(source, copyStart, len - copyStart);
            return sb.ToString();
        }

        /// <summary>
        /// Collapses consecutive identical <c>ZTest</c> / <c>ZWrite</c> render-state lines in
        /// ShaderLab pass headers (outside <c>HLSLPROGRAM</c>/<c>CGPROGRAM</c> blocks). URP 2D's
        /// <c>SpriteSubTargetUtility.GetDefaultRenderState</c> appends to the shared static
        /// <c>CoreRenderStates.Default</c> collection on every import, otherwise making generated
        /// sprite shaders depend on import count and order.
        /// </summary>
        internal static string DeduplicateShaderLabRenderStates(string source)
        {
            if (string.IsNullOrEmpty(source)) return source;
            StringBuilder sb = null;
            bool inCodeBlock = false;
            string lastStateLine = null;
            int pos = 0;
            int len = source.Length;
            while (pos < len)
            {
                int lineStart = pos;
                int nl = source.IndexOf('\n', pos);
                int lineEnd = nl >= 0 ? nl + 1 : len;
                int contentEnd = nl >= 0 ? (nl > pos && source[nl - 1] == '\r' ? nl - 1 : nl) : len;
                pos = lineEnd;

                var trimmed = source.AsSpan(lineStart, contentEnd - lineStart).Trim();
                if (!inCodeBlock)
                {
                    if (StartsWithKeyword(trimmed, "HLSLPROGRAM")
                        || StartsWithKeyword(trimmed, "CGPROGRAM")
                        || StartsWithKeyword(trimmed, "HLSLINCLUDE")
                        || StartsWithKeyword(trimmed, "CGINCLUDE"))
                    {
                        inCodeBlock = true;
                        lastStateLine = null;
                    }
                    else if (trimmed.StartsWith("ZTest ".AsSpan(), StringComparison.OrdinalIgnoreCase)
                        || trimmed.StartsWith("ZWrite ".AsSpan(), StringComparison.OrdinalIgnoreCase))
                    {
                        if (lastStateLine != null && trimmed.Equals(lastStateLine.AsSpan(), StringComparison.Ordinal))
                        {
                            if (sb == null)
                            {
                                sb = new StringBuilder(source.Length);
                                sb.Append(source, 0, lineStart);
                            }
                            continue;
                        }
                        lastStateLine = trimmed.ToString();
                    }
                    else
                    {
                        lastStateLine = null;
                    }
                }
                else if (StartsWithKeyword(trimmed, "ENDHLSL") || StartsWithKeyword(trimmed, "ENDCG"))
                {
                    inCodeBlock = false;
                    lastStateLine = null;
                }

                sb?.Append(source, lineStart, lineEnd - lineStart);
            }
            return sb != null ? sb.ToString() : source;
        }

        static bool StartsWithKeyword(ReadOnlySpan<char> trimmed, string keyword)
        {
            if (!trimmed.StartsWith(keyword.AsSpan(), StringComparison.Ordinal)) return false;
            return trimmed.Length == keyword.Length || !IsIdentPart(trimmed[keyword.Length]);
        }

        /// <summary>Includes the asset names relative to its own folder, made project paths
        /// (<c>Assets/...</c>, <c>Packages/...</c>): the generated file lives elsewhere.</summary>
        static string AnchorIncludes(string assetPath, string source)
        {
            var folder = Path.GetDirectoryName(assetPath.Replace('\\', '/'))?.Replace('\\', '/');
            if (string.IsNullOrEmpty(folder)) return source;
            return s_Include.Replace(source, m =>
            {
                var name = m.Groups[2].Value.Replace('\\', '/');
                if (name.StartsWith("Assets/", StringComparison.Ordinal) || name.StartsWith("Packages/", StringComparison.Ordinal) || Path.IsPathRooted(name))
                    return m.Value;
                var candidate = Normalize(folder + "/" + name);
                return File.Exists(UnityEditor.FileUtil.GetPhysicalPath(candidate)) || File.Exists(Path.Combine(UnityEngine.ProjectInfo.ProjectPath, candidate))
                    ? m.Groups[1].Value + candidate + m.Groups[3].Value
                    : m.Value;
            });
        }

        static string Normalize(string path)
        {
            var parts = new List<string>();
            foreach (var part in path.Split('/'))
            {
                if (part == "." || part.Length == 0) continue;
                if (part == ".." && parts.Count > 0) parts.RemoveAt(parts.Count - 1);
                else parts.Add(part);
            }
            return string.Join("/", parts);
        }
    }
}

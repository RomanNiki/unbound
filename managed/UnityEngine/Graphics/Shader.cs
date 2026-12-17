using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine.Rendering;

namespace UnityEngine
{
    /// <summary>
    /// A shader, known by name. Unbound does not compile ShaderLab: the renderer maps the name to one
    /// of its shader families and reads the render states of the source; here the shader carries its
    /// name, default render queue and declared properties.
    /// </summary>
    [ClassId(48)]
    public sealed partial class Shader : Object
    {
        sealed class ShaderState : Unbound.Runtime.ISharedAssetState
        {
            internal int m_RenderQueue = 2000;
            internal readonly Dictionary<string, Texture> m_DefaultTextures = new Dictionary<string, Texture>();
            internal readonly Dictionary<string, Texture> m_NonModifiableTextures = new Dictionary<string, Texture>();
            internal List<(string Name, ObjectRef Texture, bool NonModifiable)> m_ImporterTextures;
            internal readonly List<ShaderPropertyInfo> m_Properties = new List<ShaderPropertyInfo>();
            internal string m_CustomEditor;
            internal readonly List<(string Editor, string Pipeline)> m_PipelineEditors = new List<(string, string)>();
            internal string m_Fallback;
            internal bool m_FallbackParsed;
            internal bool? m_SourceInstancing;
            internal bool? m_SourceTangentChannel;
            internal int m_MaximumLOD = -1;
            internal string m_SourceKey;
            internal string m_CachedDrawnName;
            internal string m_CachedDrawnSourceName;
            internal int m_CachedDrawnLod;
            internal bool m_HasCachedDrawnName;
            internal Unbound.Runtime.ShaderPassInfo m_PassInfo;
            internal int m_PassInfoLod = int.MinValue;
            internal int m_PassInfoGeneration = -1;
            internal int m_PassInfoCacheCount = -1;
            internal sbyte m_InstancingSupport = -1;
            internal int m_InstancingSupportGen = -1;
            internal int m_InstancingSupportLod = int.MinValue;
            internal string m_InstancingSupportPipeline;
            internal HashSet<string>[] m_PassRelevantKeywords;
            internal bool m_PassRelevantKeywordsLoaded;
            internal int m_PassRelevantKeywordsGen = -1;
            internal int m_PassRelevantKeywordsLod = int.MinValue;
            internal string m_PassRelevantKeywordsPipeline;
            internal int m_PassKeywordsStamp;
            internal string m_PassInfoPipeline;
            internal string m_PassInfoName;
            internal bool m_QueueFromSource;
            internal int m_QueueTried = -1;
            internal bool m_Variant;
            internal int? m_SelectedQueue;
            internal bool m_SelectedQueueKept;
            internal string m_SelectedQueueName;
            internal string m_SelectedQueuePipeline;
            internal int m_SelectedQueueEpoch;
            internal Dictionary<int, ShaderPropertyInfo> m_ById;
            internal int m_ByIdCount;
            internal ShaderProfilerLayout m_ProfilerPropertyLayout;
            internal int m_ProfilerLayoutVersion;
            internal string m_AssetFile;
            internal Unbound.Runtime.ShaderPassState m_PassState;
            internal object m_CachedMessages;
            internal bool m_MessagesLoaded;
            internal bool m_MessagesCleared;
        }
        readonly ShaderState m_State = new ShaderState();

        internal int m_RenderQueue { get => m_State.m_RenderQueue; set => m_State.m_RenderQueue = value; }
        internal Unbound.Runtime.ShaderPassState m_PassState { get => m_State.m_PassState; set => m_State.m_PassState = value; }
        /// <summary>Default textures of texture properties (EditorMaterialUtility.SetShaderDefaults):
        /// new materials start with them.</summary>
        internal Dictionary<string, Texture> m_DefaultTextures => m_State.m_DefaultTextures;
        /// <summary>Textures every material of the shader has under their names, whatever the
        /// material sets (EditorMaterialUtility.SetShaderNonModifiableDefaults, the ShaderImporter's
        /// nonModifiableTextures): <see cref="NonModifiableTexture"/>.</summary>
        internal Dictionary<string, Texture> m_NonModifiableTextures => m_State.m_NonModifiableTextures;
        /// <summary>The ShaderImporter's defaultTextures and nonModifiableTextures of a project
        /// shader, as references its .meta holds, loaded into the dictionaries above when first
        /// needed (<see cref="ImportedTextures"/>).</summary>
        internal List<(string Name, ObjectRef Texture, bool NonModifiable)> m_ImporterTextures { get => m_State.m_ImporterTextures; set => m_State.m_ImporterTextures = value; }

        /// <summary>The importer's textures loaded into <see cref="m_DefaultTextures"/> and
        /// <see cref="m_NonModifiableTextures"/> (the shader's own settings through the editor API
        /// win); a reference to no texture that loads is none.</summary>
        internal void ImportedTextures()
        {
            var pending = m_ImporterTextures;
            if (pending == null) return;
            m_ImporterTextures = null;
            foreach (var (name, reference, nonModifiable) in pending)
            {
                Texture texture = null;
                try { texture = AssetDatabaseRuntime.Load(reference.Guid, reference.FileId, typeof(Texture)) as Texture; }
                catch (Exception) { }
                if (texture == null) continue;
                var into = nonModifiable ? m_NonModifiableTextures : m_DefaultTextures;
                into.TryAdd(name, texture);
            }
        }

        /// <summary>The texture every material of the shader has under <paramref name="name"/>, or
        /// null (matches the Unity 6000.0.71f1 Editor, tests/projects/materialsave loaded.*._Locked).</summary>
        internal Texture NonModifiableTexture(string name)
        {
            ImportedTextures();
            return m_NonModifiableTextures.Count > 0 && m_NonModifiableTextures.TryGetValue(name, out var texture) && texture ? texture : null;
        }
        internal List<ShaderPropertyInfo> m_Properties => m_State.m_Properties;
        /// <summary>The ShaderGUI class names the source gives: for any pipeline, and per pipeline
        /// asset type.</summary>
        internal string m_CustomEditor { get => m_State.m_CustomEditor; set => m_State.m_CustomEditor = value; }
        internal List<(string Editor, string Pipeline)> m_PipelineEditors => m_State.m_PipelineEditors;
        /// <summary>The shader's top-level <c>Fallback "..."</c> shader name from ShaderLab source,
        /// or null when none / <c>Fallback Off</c>. <see cref="m_FallbackParsed"/> distinguishes
        /// parsed-as-none from never parsed from source.</summary>
        internal string m_Fallback { get => m_State.m_Fallback; set => m_State.m_Fallback = value; }
        internal bool m_FallbackParsed { get => m_State.m_FallbackParsed; set => m_State.m_FallbackParsed = value; }
        /// <summary>Whether an in-memory shader created from source declares GPU instancing (null: unknown or not created from source).</summary>
        internal bool? m_SourceInstancing { get => m_State.m_SourceInstancing; set => m_State.m_SourceInstancing = value; }
        /// <summary>Whether an in-memory shader created from source declares a vertex TANGENT channel (null: not created from source).</summary>
        internal bool? m_SourceTangentChannel { get => m_State.m_SourceTangentChannel; set => m_State.m_SourceTangentChannel = value; }
        /// <summary>Physical path of the imported <c>.shader</c> source file on disk (null for built-in or in-memory shaders).</summary>
        internal string m_AssetFile { get => m_State.m_AssetFile; set => m_State.m_AssetFile = value; }
        /// <summary>Cached compiler messages for <see cref="UnityEditor.ShaderUtil"/> queries.</summary>
        internal object m_CachedMessages { get => m_State.m_CachedMessages; set => m_State.m_CachedMessages = value; }
        internal bool m_MessagesLoaded { get => m_State.m_MessagesLoaded; set => m_State.m_MessagesLoaded = value; }
        internal bool m_MessagesCleared { get => m_State.m_MessagesCleared; set => m_State.m_MessagesCleared = value; }

        internal void ResetCachedMessages()
        {
            m_CachedMessages = null;
            m_MessagesLoaded = false;
            m_MessagesCleared = false;
        }

        internal void TakeImport(Shader fresh)
        {
            Unregister(this);
            Unregister(fresh);
            m_Name = fresh.m_Name;
            m_RenderQueue = fresh.m_RenderQueue;
            m_SourceKey = fresh.m_SourceKey;
            m_AssetFile = fresh.m_AssetFile;
            m_Properties.Clear();
            m_Properties.AddRange(fresh.m_Properties);
            m_CustomEditor = fresh.m_CustomEditor;
            m_PipelineEditors.Clear();
            m_PipelineEditors.AddRange(fresh.m_PipelineEditors);
            m_Fallback = fresh.m_Fallback;
            m_FallbackParsed = fresh.m_FallbackParsed;
            m_SourceInstancing = fresh.m_SourceInstancing;
            m_SourceTangentChannel = fresh.m_SourceTangentChannel;
            m_ImporterTextures = fresh.m_ImporterTextures;
            m_DefaultTextures.Clear();
            m_NonModifiableTextures.Clear();
            m_PassInfo = null;
            m_PassInfoName = null;
            ResetCachedMessages();
            PropertiesChanged(fresh.ProfilerPropertyLayout != null);
            ProfilerPropertyLayout = fresh.ProfilerPropertyLayout;
            SourceKeysChanged();
            Register(this);
        }

        internal string customEditor
        {
            [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
            get
            {
                if (!Compat.EditorMaterialEditorMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.Shader.customEditor");
                    return default;
                }
                return m_CustomEditor ?? "";
            }
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        internal void Internal_GetCustomEditorForRenderPipeline(string renderPipelineType, out string customEditor)
        {
            customEditor = null;
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEngine.Shader.Internal_GetCustomEditorForRenderPipeline");
                return;
            }
            if (string.IsNullOrEmpty(renderPipelineType)) return;
            foreach (var (editor, pipelineType) in m_PipelineEditors)
            {
                if (string.Equals(pipelineType, renderPipelineType, StringComparison.Ordinal))
                {
                    customEditor = editor;
                    return;
                }
            }
        }
        int m_MaximumLOD { get => m_State.m_MaximumLOD; set => m_State.m_MaximumLOD = value; }

        static readonly Dictionary<string, Shader> s_ByName = new Dictionary<string, Shader>();
        static readonly Dictionary<string, int> s_PropertyIds = new Dictionary<string, int>();
        static string[] s_PropertyNames = new string[256];
        static byte[][] s_PropertyFramedUtf8 = new byte[256][];
        static int s_PropertyCount;
        // The engine's own names come before any shader's, in the order the release gives them ids
        // (texture property names list in id order): Compat.EnginePropertyNames; where that is not
        // measured, the two names Unbound's built-in shaders rely on.
        static readonly int s_EngineNames = RegisterEngineNames();

        static int RegisterEngineNames()
        {
            // (Not a static field: this runs from the static initializers, before later ones.)
            var measured = Compat.EnginePropertyNames;
            s_EngineOrderMeasured = measured != null;
            foreach (var name in measured ?? new[] { "_MainTex", "_Color" }) PropertyToID(name);
            return s_PropertyCount;
        }

        static bool s_EngineOrderMeasured;

        /// <summary>Whether the engine's names were given their ids in the release's measured order
        /// (<see cref="Compat.EnginePropertyNames"/>, read once, when the ids start).</summary>
        internal static bool EngineOrderMeasured
        {
            get
            {
                _ = s_EngineNames;
                return s_EngineOrderMeasured;
            }
        }

        /// <summary>How many names have the engine's ids, given before any other
        /// (<see cref="Compat.EnginePropertyNames"/>).</summary>
        internal static int EngineNameCount => s_EngineNames;

        /// <summary>Gives a shader's declared name its id, a texture's _ST, _TexelSize and _HDR
        /// theirs right after it, as the Editor numbers a shader's names when it loads it (names
        /// given ids before keep theirs; matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/materials fresh.GetPropertyNames, tests/projects/animmaterialbindings).</summary>
        internal static void RegisterPropertyName(ShaderPropertyInfo property)
        {
            int id = PropertyToID(property.Name);
            if (property.Type == ShaderPropertyType.Texture) TextureCompanionIds(id);
        }
        internal static readonly HashSet<string> s_GlobalKeywords = new HashSet<string>();
        internal static readonly Dictionary<int, object> s_Globals = new Dictionary<int, object>();

        Shader() { }

        internal static Shader Create(string name, int renderQueue)
        {
            var shader = new Shader { m_Name = name, m_RenderQueue = renderQueue };
            BuiltinShaders.AddDefaultProperties(shader);
            return shader;
        }

        /// <summary>Whether the shader has at least one device-supported SubShader (own or from its
        /// Fallback chain) rather than falling back to the error shader (matches the Unity
        /// 6000.0.71f1 Editor, tests/projects/shadersubselection `excluded.*`). Unmeasured releases
        /// keep true.</summary>
        public bool isSupported
        {
            get
            {
                if (!Unbound.Runtime.Compat.ShaderSubShaderSelectionMeasured) return true;
                if (string.Equals(m_Name, "Hidden/InternalErrorShader", StringComparison.Ordinal)) return false;
                var d = Unbound.Runtime.ShaderDeclarations.Of(this);
                if (!d.Found) return true;
                if (!d.Supported) return false;
                return !d.SubShadersKnown || !AllSubShadersUnsupported(d);
            }
        }

        /// <summary>The highest SubShader LOD this shader runs; -1 follows
        /// <see cref="globalMaximumLOD"/>, any other value replaces it (measured:
        /// tests/projects/builtinrp lod.*, tests/projects/shadersubselection negLod.*).</summary>
        public int maximumLOD
        {
            get => m_MaximumLOD;
            set
            {
                if (m_MaximumLOD == value) return;
                m_MaximumLOD = value;
                s_LodEpoch++;
            }
        }

        /// <summary>Counts changes of a maximum LOD: materials send their shader again.</summary>
        internal static int s_LodEpoch;

        /// <summary>The LOD the shader's SubShaders are picked under (int.MaxValue: every one;
        /// on 6000.0 only -1 delegates to <see cref="globalMaximumLOD"/>, while other negative
        /// values like -2 override it).</summary>
        internal int EffectiveLOD => Unbound.Runtime.Compat.ShaderSubShaderSelectionMeasured
            ? (m_MaximumLOD != -1 ? m_MaximumLOD : s_GlobalMaximumLOD)
            : (m_MaximumLOD >= 0 ? m_MaximumLOD : s_GlobalMaximumLOD);

        /// <summary>The name the renderer knows the shader by when it has a source file: its
        /// ShaderLab name with its source's key (an importer's generated shader, see
        /// GeneratedShaders; a project or package shader file, see <see cref="ContentKey"/>), so
        /// shaders of one name each draw with their own source; null for others (built-in
        /// shaders, shaders made from source alone), which the renderer knows by name.</summary>
        internal string m_SourceKey { get => m_State.m_SourceKey; set => m_State.m_SourceKey = value; }

        /// <summary>The name the renderer finds the shader's source by (see <see cref="m_SourceKey"/>).</summary>
        internal string SourceName => m_SourceKey ?? m_Name;

        /// <summary>What joins a generated shader's ShaderLab name and its source's key.</summary>
        internal const string SourceKeySeparator = "#";
        /// <summary>The length of a source key's hash (hexadecimal digits).</summary>
        internal const int SourceKeyLength = 16;

        /// <summary>The name the renderer knows a project or package shader file by: its declared
        /// name joined with the FNV-1a 64-bit hash of the file's bytes (the native side's
        /// `content_key`).</summary>
        internal static string ContentKey(string name, byte[] bytes)
        {
            ulong hash = 0xcbf29ce484222325UL;
            foreach (byte b in bytes)
            {
                hash ^= b;
                hash *= 0x100000001b3UL;
            }
            return name + SourceKeySeparator + hash.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>A name the renderer knows a shader by, as scripts and messages show it: without
        /// a generated shader's source key.</summary>
        internal static string ShownName(string sourceName)
        {
            if (sourceName == null) return null;
            int at = sourceName.Length - SourceKeyLength - SourceKeySeparator.Length;
            if (at < 0 || string.CompareOrdinal(sourceName, at, SourceKeySeparator, 0, SourceKeySeparator.Length) != 0) return sourceName;
            for (int i = at + SourceKeySeparator.Length; i < sourceName.Length; i++)
                if (!Uri.IsHexDigit(sourceName[i])) return sourceName;
            return sourceName.Substring(0, at);
        }

        /// <summary>A shader's source key changed (its importer updated it): materials send the
        /// name the renderer knows it by again.</summary>
        internal static void SourceKeysChanged() => s_LodEpoch++;

        /// <summary>The name the renderer knows the shader by: with the maximum LOD when one
        /// applies (<c>Name|lod=N</c>: the first SubShader whose LOD is at most N, SubShaders
        /// without one being LOD 0, else the fallback's under the same limit). Cached until
        /// <see cref="EffectiveLOD"/> or <see cref="SourceName"/> changes.</summary>
        internal string DrawnName
        {
            get
            {
                int lod = EffectiveLOD;
                string source = SourceName;
                if (lod == int.MaxValue) return source;
                if (m_State.m_HasCachedDrawnName && m_State.m_CachedDrawnLod == lod
                    && ReferenceEquals(m_State.m_CachedDrawnSourceName, source))
                    return m_State.m_CachedDrawnName;
                string drawn = source + "|lod=" + lod.ToString(System.Globalization.CultureInfo.InvariantCulture);
                m_State.m_CachedDrawnLod = lod;
                m_State.m_CachedDrawnSourceName = source;
                m_State.m_CachedDrawnName = drawn;
                m_State.m_HasCachedDrawnName = true;
                return drawn;
            }
        }

        Unbound.Runtime.ShaderPassInfo m_PassInfo { get => m_State.m_PassInfo; set => m_State.m_PassInfo = value; }
        int m_PassInfoLod { get => m_State.m_PassInfoLod; set => m_State.m_PassInfoLod = value; }
        int m_PassInfoGeneration { get => m_State.m_PassInfoGeneration; set => m_State.m_PassInfoGeneration = value; }
        int m_PassInfoCacheCount { get => m_State.m_PassInfoCacheCount; set => m_State.m_PassInfoCacheCount = value; }
        string m_PassInfoPipeline { get => m_State.m_PassInfoPipeline; set => m_State.m_PassInfoPipeline = value; }
        string m_PassInfoName { get => m_State.m_PassInfoName; set => m_State.m_PassInfoName = value; }

        /// <summary>The renderer's passes of the shader as drawn now (<see cref="Unbound.Runtime.ShaderPassInfo.Of"/>),
        /// kept while its name (<see cref="UnityEditor.ShaderUtil.UpdateShaderAsset(Shader, string)"/> may
        /// rename it), maximum LOD and the render pipeline stay the same, so a draw reads them
        /// without building its drawn name.</summary>
        internal Unbound.Runtime.ShaderPassInfo PassInfo
        {
            get
            {
                // A destroyed shader has none (Unity's null, as ShaderPassInfo.Of answered it).
                if (this == null) return null;
                int lod = EffectiveLOD;
                bool nullCacheValid = m_PassInfo == null
                    && Unbound.Runtime.ShaderPassInfo.s_CallForTests == null
                    && Unbound.Runtime.Native.CallOverride == null
                    && Unbound.Runtime.Native.IsReady
                    && m_PassInfoCacheCount == Unbound.Runtime.ShaderPassInfo.s_CacheCount;
                if (m_PassInfoGeneration != Unbound.Runtime.ShaderPassInfo.s_Generation || lod != m_PassInfoLod
                    || (!ReferenceEquals(m_PassInfoPipeline, s_GlobalRenderPipeline) && !string.Equals(m_PassInfoPipeline, s_GlobalRenderPipeline, StringComparison.Ordinal))
                    || !ReferenceEquals(m_PassInfoName, m_Name) || (m_PassInfo == null && !nullCacheValid))
                {
                    m_PassInfo = Unbound.Runtime.ShaderPassInfo.OfName(DrawnName);
                    m_PassInfoLod = lod;
                    m_PassInfoPipeline = s_GlobalRenderPipeline;
                    m_PassInfoName = m_Name;
                    m_PassInfoGeneration = Unbound.Runtime.ShaderPassInfo.s_Generation;
                    m_PassInfoCacheCount = Unbound.Runtime.ShaderPassInfo.s_CacheCount;
                }
                return m_PassInfo;
            }
        }

        /// <summary>Whether a maximum LOD leaves the shader (and its fallbacks) without a SubShader:
        /// its renderers draw nothing (measured: not the error shader).</summary>
        internal bool IsLodHidden
        {
            get
            {
                if (EffectiveLOD == int.MaxValue) return false;
                var drawn = Unbound.Runtime.ShaderPassInfo.Of(this);
                if (drawn == null || drawn.Found) return false;
                var plain = Unbound.Runtime.ShaderPassInfo.OfName(SourceName);
                return plain != null && plain.Found;
            }
        }

        static readonly Dictionary<(string, string, string), Shader> s_Replacements = new Dictionary<(string, string, string), Shader>();

        /// <summary>A replacement shader for objects whose shader's <paramref name="tag"/> is
        /// <paramref name="value"/>: its first SubShader with that tag value (<c>Name|tag=K=V</c>;
        /// none found: the objects are not drawn).</summary>
        /// <summary>The shader as the Vertex Lit rendering path draws it: its first SubShader with
        /// Vertex or untagged passes, else its fallback's (the renderer picks by the name).</summary>
        internal static Shader VertexLit(Shader shader)
        {
            var key = (shader.SourceName, "|vertexlit", "");
            if (s_Replacements.TryGetValue(key, out var variant) && variant) return variant;
            using (ObjectRegistry.AsAssets())
                variant = new Shader { m_Name = shader.SourceName + "|vertexlit", m_RenderQueue = shader.m_RenderQueue, m_Variant = true, hideFlags = HideFlags.HideAndDontSave };
            variant.m_Properties.AddRange(shader.m_Properties);
            s_Replacements[key] = variant;
            return variant;
        }

        internal static Shader Replacement(Shader shader, string tag, string value)
        {
            var key = (shader.SourceName, tag, value);
            if (s_Replacements.TryGetValue(key, out var replacement) && replacement) return replacement;
            using (ObjectRegistry.AsAssets())
                replacement = new Shader { m_Name = shader.SourceName + "|tag=" + tag + "=" + value, m_RenderQueue = shader.m_RenderQueue, m_Variant = true, hideFlags = HideFlags.HideAndDontSave };
            replacement.m_Properties.AddRange(shader.m_Properties);
            s_Replacements[key] = replacement;
            return replacement;
        }

        /// <summary>
        /// The render queue the `Queue` tag of the SubShader the shader runs gives (Unity 6000.0
        /// Shader.renderQueue: it depends on the active pipeline and the selected SubShader; a
        /// SubShader without the tag is Geometry, 2000, the Manual's default queue). The SubShader
        /// is the declared one queries answer from (<see cref="ActiveSubShader"/>), so a LOD
        /// limit or pipeline change changes the answer. While that selection is unknown the
        /// earlier answers stay: a project shader's first `Queue` text in its source
        /// (<see cref="Unbound.Runtime.ShaderLab.Queue"/>), a built-in shader's tag from the
        /// renderer's SubShader when it has one, until then a guess from its name.
        /// </summary>
        public int renderQueue
        {
            get
            {
                if (SelectedQueue() is int selected) return selected;
                if (m_QueueFromSource && m_QueueTried != Time.frameCount)
                {
                    // At most once a frame while the renderer cannot answer yet.
                    m_QueueTried = Time.frameCount;
                    var info = Unbound.Runtime.ShaderPassInfo.Of(this);
                    if (info != null)
                    {
                        m_QueueFromSource = false;
                        if (info.Found && info.Tags.TryGetValue("Queue", out var queue) && !string.IsNullOrEmpty(queue))
                            m_RenderQueue = ShaderLab.QueueTag(queue);
                    }
                }
                return m_RenderQueue;
            }
        }

        /// <summary>The queue still comes from the renderer's reading of the source.</summary>
        internal bool m_QueueFromSource { get => m_State.m_QueueFromSource; set => m_State.m_QueueFromSource = value; }
        int m_QueueTried { get => m_State.m_QueueTried; set => m_State.m_QueueTried = value; }
        /// <summary>An engine variant of another shader (see <see cref="VertexLit"/>,
        /// <see cref="Replacement"/>): no declared shader, it keeps the queue it was made with.</summary>
        internal bool m_Variant { get => m_State.m_Variant; set => m_State.m_Variant = value; }

        // The selected SubShader's queue (null: unknown), for the inputs it was found under. A
        // declarations answer that is not transient does not change in the session (edits need a
        // restart), so only the name, the LOD limits and the pipeline invalidate it.
        int? m_SelectedQueue { get => m_State.m_SelectedQueue; set => m_State.m_SelectedQueue = value; }
        bool m_SelectedQueueKept { get => m_State.m_SelectedQueueKept; set => m_State.m_SelectedQueueKept = value; }
        string m_SelectedQueueName { get => m_State.m_SelectedQueueName; set => m_State.m_SelectedQueueName = value; }
        string m_SelectedQueuePipeline { get => m_State.m_SelectedQueuePipeline; set => m_State.m_SelectedQueuePipeline = value; }
        int m_SelectedQueueEpoch { get => m_State.m_SelectedQueueEpoch; set => m_State.m_SelectedQueueEpoch = value; }

        /// <summary>The queue of the declared selected SubShader, null when that selection is
        /// unknown (the getter then keeps its earlier answers).</summary>
        int? SelectedQueue()
        {
            var name = m_Name;
            if (m_Variant || string.IsNullOrEmpty(name)) return null;
            var pipeline = s_GlobalRenderPipeline;
            if (m_SelectedQueueKept && m_SelectedQueueEpoch == s_LodEpoch
                && string.Equals(m_SelectedQueueName, name, StringComparison.Ordinal)
                && string.Equals(m_SelectedQueuePipeline, pipeline, StringComparison.Ordinal))
                return m_SelectedQueue;
            // Before the host can be asked every part is unknown without a reason: nothing is
            // reported or kept.
            bool asked = Unbound.Runtime.ShaderDeclarations.s_CallForTests != null || Unbound.Runtime.Native.IsReady;
            var d = Unbound.Runtime.ShaderDeclarations.Of(this);
            int? queue = null;
            if (!d.SubShadersKnown)
            {
                if (asked)
                    Unbound.Runtime.Stubs.Ignored("Shader.renderQueue for a shader whose SubShaders the host does not know",
                        "keeps the source's first Queue text (a built-in shader: the renderer's SubShader, else a guess from its name)");
            }
            else if (d.SubShaders.Count == 0)
            {
                // A shader whose SubShaders are known to be empty and unsupported falls back to
                // Hidden/InternalErrorShader (renderQueue 2000) in Unity 6000.0.71f1 without
                // emitting an unknown-SubShader warning.
                if (Unbound.Runtime.Compat.ShaderSubShaderSelectionMeasured && !d.Supported)
                    queue = 2000;
                else if (asked)
                    Unbound.Runtime.Stubs.Ignored("Shader.renderQueue for a shader whose SubShaders the host does not know",
                        "keeps the source's first Queue text (a built-in shader: the renderer's SubShader, else a guess from its name)");
            }
            else if (ActiveSubShader("Shader.renderQueue", "keeps the source's first Queue text (a built-in shader: the renderer's SubShader)") is { } sub)
            {
                queue = Unbound.Runtime.ShaderDeclarations.Tag(sub.Tags, "Queue") is string tag ? Unbound.Runtime.ShaderLab.QueueTag(tag) : 2000;
            }
            else if (Unbound.Runtime.Compat.ShaderSubShaderSelectionMeasured && AllSubShadersUnsupported(d))
            {
                // Every declared SubShader is unsupported on this device (Runs == false): Unity 6000.0.71f1
                // falls back to Hidden/InternalErrorShader (renderQueue 2000).
                queue = 2000;
            }
            m_SelectedQueue = queue;
            m_SelectedQueueKept = asked && !d.Transient;
            m_SelectedQueueName = name;
            m_SelectedQueuePipeline = pipeline;
            m_SelectedQueueEpoch = s_LodEpoch;
            return queue;
        }

        /// <summary>Cached silent queue lookup for hot-path rendering (no stub warnings, no regex
        /// allocations on steady-state frames).</summary>
        internal int? SilentSelectedQueue()
        {
            var name = m_Name;
            if (m_Variant || string.IsNullOrEmpty(name)) return null;
            var pipeline = s_GlobalRenderPipeline;
            if (m_SelectedQueueKept && m_SelectedQueueEpoch == s_LodEpoch
                && string.Equals(m_SelectedQueueName, name, StringComparison.Ordinal)
                && string.Equals(m_SelectedQueuePipeline, pipeline, StringComparison.Ordinal))
                return m_SelectedQueue;
            bool asked = Unbound.Runtime.ShaderDeclarations.s_CallForTests != null || Unbound.Runtime.Native.IsReady;
            var d = Unbound.Runtime.ShaderDeclarations.Of(this);
            if (!d.SubShadersKnown || d.SubShaders.Count == 0) return null;
            int? queue = null;
            if (ActiveSubShader(null, null) is { } sub)
                queue = Unbound.Runtime.ShaderDeclarations.Tag(sub.Tags, "Queue") is string tag
                    ? Unbound.Runtime.ShaderLab.QueueTag(tag)
                    : 2000;
            else if (Unbound.Runtime.Compat.ShaderSubShaderSelectionMeasured && AllSubShadersUnsupported(d))
                queue = 2000;
            if (queue.HasValue && asked && !d.Transient)
            {
                m_SelectedQueue = queue;
                m_SelectedQueueKept = true;
                m_SelectedQueueName = name;
                m_SelectedQueuePipeline = pipeline;
                m_SelectedQueueEpoch = s_LodEpoch;
            }
            return queue;
        }

        internal static bool AllSubShadersUnsupported(Unbound.Runtime.ShaderDeclarations d)
        {
            if (d.SubShaders.Count == 0) return false;
            for (int i = 0; i < d.SubShaders.Count; i++)
                if (d.SubShaders[i].Runs != false) return false;
            return true;
        }

        /// <summary>Its SubShaders, then those of its Fallback chain (canonical
        /// tests/projects/shaderkeywords: Standard counts its two and VertexLit's one). 1 while the
        /// host cannot say (the behaviour before SubShaders were read).</summary>
        public int subshaderCount
        {
            get
            {
                var d = Unbound.Runtime.ShaderDeclarations.Of(this);
                if (d.SubShadersKnown) return d.SubShaders.Count;
                Unbound.Runtime.Stubs.Ignored("Shader.subshaderCount", "is 1 for a shader whose SubShaders the host does not know");
                return 1;
            }
        }

        static int s_GlobalMaximumLOD = int.MaxValue;

        /// <summary>The highest SubShader LOD shaders without a <see cref="maximumLOD"/> of their own
        /// run.</summary>
        public static int globalMaximumLOD
        {
            get => s_GlobalMaximumLOD;
            set
            {
                if (s_GlobalMaximumLOD == value) return;
                s_GlobalMaximumLOD = value;
                s_LodEpoch++;
            }
        }

        internal static string s_GlobalRenderPipeline = "";

        /// <summary>The active pipeline's tag: SubShaders whose <c>RenderPipeline</c> tag names
        /// another pipeline are skipped (<see cref="Unbound.Runtime.ShaderDeclarations.RunsUnder"/>;
        /// empty: the built-in pipeline, which skips every tagged one). A new tag selects every
        /// loaded shader's SubShader again, and the Editor then reports a selected SubShader's
        /// undefined Queue value again (tests/projects/graphicsgaps queue.errors.unknown).</summary>
        public static string globalRenderPipeline
        {
            get => s_GlobalRenderPipeline;
            set
            {
                value ??= "";
                if (value == s_GlobalRenderPipeline) return;
                s_GlobalRenderPipeline = value;
                GfxStream.RenderPipeline(value);
                foreach (var shader in Resources.FindObjectsOfTypeAll<Shader>())
                    if (Unbound.Runtime.ShaderDeclarations.Kept(shader) != null)
                        Unbound.Runtime.ShaderDeclarations.ReportUndefinedQueueAfterPipelineChange(shader.ActiveSubShader("Shader.globalRenderPipeline", "reports nothing"));
            }
        }

        static readonly Dictionary<string, int> s_TagIds = new Dictionary<string, int>();
        static readonly List<string> s_TagNames = new List<string> { "" };

        /// <summary>A tag name's id (0: the empty name).</summary>
        internal static int TagToID(string name)
        {
            if (string.IsNullOrEmpty(name)) return 0;
            lock (s_TagIds)
            {
                if (s_TagIds.TryGetValue(name, out var id)) return id;
                id = s_TagNames.Count;
                s_TagNames.Add(name);
                s_TagIds[name] = id;
                return id;
            }
        }

        internal static string IDToTag(int id)
        {
            lock (s_TagIds) return id > 0 && id < s_TagNames.Count ? s_TagNames[id] : "";
        }

        static readonly Dictionary<string, uint> s_KeywordIndices = new Dictionary<string, uint>(StringComparer.Ordinal);
        static readonly List<string> s_KeywordNames = new List<string>();
        static bool s_KeywordsSeeded;

        /// <summary>The global keyword registry starts with the engine's built-in keywords, for a
        /// release whose registry is measured (<see cref="Compat.BuiltinGlobalKeywords"/>).</summary>
        static void SeedGlobalKeywords()
        {
            if (s_KeywordsSeeded) return;
            s_KeywordsSeeded = true;
            if (Compat.BuiltinGlobalKeywords is string[] builtin)
                foreach (var k in builtin) AddGlobalKeyword(k);
        }

        static uint AddGlobalKeyword(string name)
        {
            var index = (uint)s_KeywordNames.Count;
            s_KeywordIndices[name] = index;
            s_KeywordNames.Add(name);
            return index;
        }

        /// <summary>A global keyword's index (uint.MaxValue: there is none by the name). Shader
        /// declarations make no global keywords (canonical global.all.contains[GLOBAL_A] false);
        /// the built-in ones exist from the start, <see cref="GlobalKeyword.Create"/> and
        /// <see cref="EnableKeyword(string)"/> make others. For a release whose registry is not
        /// measured every non-empty name exists (the behaviour before the registry was kept).</summary>
        internal static uint GlobalKeywordIndex(string name)
        {
            if (name == null) return uint.MaxValue;
            lock (s_KeywordIndices)
            {
                SeedGlobalKeywords();
                if (s_KeywordIndices.TryGetValue(name, out var index)) return index;
                if (Compat.BuiltinGlobalKeywords != null || name.Length == 0) return uint.MaxValue;
                Unbound.Runtime.Stubs.Ignored("GlobalKeyword", "exists for every name: this release's global keyword registry is not measured");
                return AddGlobalKeyword(name);
            }
        }

        /// <summary>The global keyword's index, made when there is none by the name.</summary>
        internal static uint RegisterGlobalKeyword(string name)
        {
            if (string.IsNullOrEmpty(name)) return uint.MaxValue;
            lock (s_KeywordIndices)
            {
                SeedGlobalKeywords();
                return s_KeywordIndices.TryGetValue(name, out var index) ? index : AddGlobalKeyword(name);
            }
        }

        /// <summary>Forgets the global keyword registry (tests switch the project's release).</summary>
        internal static void ResetGlobalKeywordsForTests()
        {
            lock (s_KeywordIndices)
            {
                s_KeywordIndices.Clear();
                s_KeywordNames.Clear();
                s_KeywordsSeeded = false;
            }
        }

        /// <summary>Every global keyword, in the order they came to exist (Unity's own registry
        /// order is not measured: the canonical records global sets sorted).</summary>
        internal static List<string> GlobalKeywordNames()
        {
            lock (s_KeywordIndices)
            {
                SeedGlobalKeywords();
                return new List<string>(s_KeywordNames);
            }
        }

        // ------------------------------------------------------------------ lookup

        public static Shader Find(string name) => ResourcesAPI.ActiveAPI.FindShaderByName(name);

        internal static Shader FindInternal(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            if (s_ByName.TryGetValue(name, out var cached) && cached) return (Shader)AssetDatabaseRuntime.Reloaded(cached);
            // A built-in's name is Unity's; another hidden one may be the project's own (SoftMask's
            // `Hidden/UI/Default (SoftMaskable)`), whose queue and properties its file gives.
            var shader = BuiltinShaders.IsBuiltin(name)
                ? BuiltinShaders.ByName(name)
                : ProjectShaders.Find(name) ?? BuiltinShaders.ByName(name);
            if (shader != null) s_ByName[name] = (Shader)AssetDatabaseRuntime.Reloaded(shader);
            return shader;
        }

        internal static void Register(Shader shader)
        {
            if (shader is not null && !string.IsNullOrEmpty(shader.m_Name)
                && !(s_ByName.TryGetValue(shader.m_Name, out var existing) && existing))
                s_ByName[shader.m_Name] = shader;
        }

        internal static void ReplaceRegistered(Shader previous, Shader replacement)
        {
            if (replacement is null || string.IsNullOrEmpty(replacement.m_Name)) return;
            if (s_ByName.TryGetValue(replacement.m_Name, out var known) && ReferenceEquals(known, previous))
                s_ByName[replacement.m_Name] = replacement;
        }

        /// <summary>Forgets a shader <see cref="Register"/> named (tests replace built-ins with stand-ins).</summary>
        internal static void Unregister(Shader shader)
        {
            if (shader is not null && !string.IsNullOrEmpty(shader.m_Name)
                && s_ByName.TryGetValue(shader.m_Name, out var known) && ReferenceEquals(known, shader))
                s_ByName.Remove(shader.m_Name);
        }

        /// <summary>Drops cached project shader lookups (leaving built-in and non-persistent
        /// in-memory shaders registered) so newly imported, renamed, or replaced project `.shader`
        /// files resolve immediately via <see cref="Find"/>.</summary>
        internal static void InvalidateProjectCache()
        {
            if (s_ByName.Count == 0) return;
            List<string> evict = null;
            foreach (var pair in s_ByName)
            {
                var shader = pair.Value;
                if (shader == null || shader.m_Destroyed
                    || (shader.IsPersistentAsset && !BuiltinShaders.IsBuiltin(pair.Key)))
                    (evict ??= new List<string>()).Add(pair.Key);
            }
            if (evict != null)
                for (int i = 0; i < evict.Count; i++)
                    s_ByName.Remove(evict[i]);
        }

        // ------------------------------------------------------------------ property ids

        public static int PropertyToID(string name)
        {
            if (name == null) throw new ArgumentNullException(nameof(name));
            lock (s_PropertyIds)
            {
                if (s_PropertyIds.TryGetValue(name, out var id)) return id;
                id = s_PropertyCount;
                var framed = FramedUtf8(name);
                if (id >= s_PropertyNames.Length)
                {
                    int newLen = s_PropertyNames.Length * 2;
                    var names = new string[newLen];
                    Array.Copy(s_PropertyNames, names, id);
                    var utf8s = new byte[newLen][];
                    Array.Copy(s_PropertyFramedUtf8, utf8s, id);
                    names[id] = name;
                    utf8s[id] = framed;
                    System.Threading.Volatile.Write(ref s_PropertyNames, names);
                    System.Threading.Volatile.Write(ref s_PropertyFramedUtf8, utf8s);
                }
                else
                {
                    s_PropertyNames[id] = name;
                    s_PropertyFramedUtf8[id] = framed;
                }
                System.Threading.Volatile.Write(ref s_PropertyCount, id + 1);
                s_PropertyIds[name] = id;
                return id;
            }
        }

        internal static int PropertyCount =>
            System.Threading.Volatile.Read(ref s_PropertyCount);

        internal static bool IsValidPropertyId(int id) =>
            (uint)id < (uint)PropertyCount;

        internal static string IdToName(int id)
        {
            int count = System.Threading.Volatile.Read(ref s_PropertyCount);
            if ((uint)id >= (uint)count) return null;
            return System.Threading.Volatile.Read(ref s_PropertyNames)[id];
        }

        /// <summary>A name as the command stream writes a string: its UTF-8 length (u32, little
        /// endian), then its UTF-8 bytes.</summary>
        internal static byte[] FramedUtf8(string name)
        {
            int length = System.Text.Encoding.UTF8.GetByteCount(name);
            var framed = new byte[4 + length];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(framed, (uint)length);
            System.Text.Encoding.UTF8.GetBytes(name, 0, name.Length, framed, 4);
            return framed;
        }

        /// <summary>Returns the pre-encoded `[u32_le_len][utf8_bytes]` wire representation for a
        /// property id without locking or re-encoding UTF-8 on every draw.</summary>
        internal static byte[] IdToFramedUtf8(int id)
        {
            int count = System.Threading.Volatile.Read(ref s_PropertyCount);
            if ((uint)id >= (uint)count) return null;
            return System.Threading.Volatile.Read(ref s_PropertyFramedUtf8)[id];
        }

        // ------------------------------------------------------------------ properties

        public int GetPropertyCount() => m_Properties.Count;

        public int FindPropertyIndex(string propertyName) => m_Properties.FindIndex(p => p.Name == propertyName);

        public string GetPropertyName(int propertyIndex) => Property(propertyIndex).Name;

        public int GetPropertyNameId(int propertyIndex) => PropertyToID(Property(propertyIndex).Name);

        public ShaderPropertyType GetPropertyType(int propertyIndex) => Property(propertyIndex).Type;

        public string GetPropertyDescription(int propertyIndex) => Property(propertyIndex).Description ?? "";

        public ShaderPropertyFlags GetPropertyFlags(int propertyIndex) => Property(propertyIndex).Flags;

        public string[] GetPropertyAttributes(int propertyIndex) => (string[])Property(propertyIndex).Attributes.Clone();

        internal bool HasPropertyAttributes(int propertyIndex) => Property(propertyIndex).Attributes.Length > 0;

        public float GetPropertyDefaultFloatValue(int propertyIndex) => Property(propertyIndex).DefaultValue.x;

        public Vector4 GetPropertyDefaultVectorValue(int propertyIndex) => Property(propertyIndex).DefaultValue;

        public int GetPropertyDefaultIntValue(int propertyIndex) => (int)Property(propertyIndex).DefaultValue.x;

        public Vector2 GetPropertyRangeLimits(int propertyIndex) => Property(propertyIndex).Range;

        public string GetPropertyTextureDefaultName(int propertyIndex) => Property(propertyIndex).DefaultTexture ?? "";

        /// <summary>The dimension a texture property declares; another property throws, as in the
        /// Editor (measured, tests/projects/droppedparams dims.*).</summary>
        public TextureDimension GetPropertyTextureDimension(int propertyIndex)
        {
            var property = Property(propertyIndex);
            if (property.Type != ShaderPropertyType.Texture) throw new ArgumentException("Property type is not TexEnv.");
            return property.Dimension;
        }

        /// <summary>The property at an index; out of range, the Editor's exception (measured).</summary>
        ShaderPropertyInfo Property(int propertyIndex)
        {
            if (propertyIndex < 0 || propertyIndex >= m_Properties.Count)
                throw new ArgumentOutOfRangeException(nameof(propertyIndex));
            return m_Properties[propertyIndex];
        }

        /// <summary>The declared property of a name id, else null.</summary>
        internal ShaderPropertyInfo PropertyById(int nameID) =>
            PropertyLookup().TryGetValue(nameID, out var info) ? info : null;

        Dictionary<int, ShaderPropertyInfo> PropertyLookup()
        {
            if (m_ById == null || m_ByIdCount != m_Properties.Count)
            {
                var properties = new Dictionary<int, ShaderPropertyInfo>(m_Properties.Count);
                foreach (var property in m_Properties) properties.TryAdd(PropertyToID(property.Name), property);
                m_ByIdCount = m_Properties.Count;
                m_ById = properties;
            }
            return m_ById;
        }

        Dictionary<int, ShaderPropertyInfo> m_ById { get => m_State.m_ById; set => m_State.m_ById = value; }
        int m_ByIdCount { get => m_State.m_ByIdCount; set => m_State.m_ByIdCount = value; }

        static readonly string[] s_TextureCompanionSuffixes = { "_ST", "_TexelSize", "_HDR" };
        internal static ReadOnlySpan<string> TextureCompanionSuffixes => s_TextureCompanionSuffixes;

        /// <summary>The index of <c>_HDR</c> among <see cref="TextureCompanionSuffixes"/>.</summary>
        internal const int HdrCompanion = 2;

        static readonly Dictionary<int, int[]> s_TextureCompanionIds = new Dictionary<int, int[]>();

        /// <summary>The ids of a texture's _ST, _TexelSize and _HDR names (given on the first call).</summary>
        internal static int[] TextureCompanionIds(int textureId)
        {
            lock (s_TextureCompanionIds)
            {
                if (s_TextureCompanionIds.TryGetValue(textureId, out var ids)) return ids;
                var name = IdToName(textureId) ?? "";
                ids = new int[s_TextureCompanionSuffixes.Length];
                for (int i = 0; i < ids.Length; i++) ids[i] = PropertyToID(name + s_TextureCompanionSuffixes[i]);
                s_TextureCompanionIds[textureId] = ids;
                return ids;
            }
        }

        internal ShaderProfilerLayout ProfilerPropertyLayout { get => m_State.m_ProfilerPropertyLayout; private set => m_State.m_ProfilerPropertyLayout = value; }
        internal int ProfilerLayoutVersion { get => m_State.m_ProfilerLayoutVersion; private set => m_State.m_ProfilerLayoutVersion = value; }

        internal void ResetRuntimeState()
        {
            if (m_MaximumLOD != -1)
            {
                m_MaximumLOD = -1;
                s_LodEpoch++;
            }
            m_PassInfo = null;
            m_PassInfoGeneration = -1;
            m_PassInfoCacheCount = -1;
            m_SelectedQueue = null;
            m_SelectedQueueKept = false;
        }

        internal void PropertiesChanged(bool layoutKnown = false)
        {
            m_ById = null;
            // The shader's names have ids from its load, in declaration order (ShaderLab.Properties
            // gives a project shader's as it reads them; a built-in shader's defaults get theirs here).
            foreach (var property in m_Properties) RegisterPropertyName(property);
            ProfilerLayoutVersion++;
            ProfilerPropertyLayout = layoutKnown && Compat.MaterialScalarMemoryMeasured ? MeasureProfilerPropertyLayout() : null;
        }

        ShaderProfilerLayout MeasureProfilerPropertyLayout()
        {
            // Build the shader's existing lookup here so declared writes reuse it.
            if (PropertyLookup().Count != m_Properties.Count) return null;
            var entries = new Dictionary<ShaderProfilerKey, int>();
            foreach (var property in m_Properties)
            {
                int id = PropertyToID(property.Name);
                switch (property.Type)
                {
                    case ShaderPropertyType.Float:
                    case ShaderPropertyType.Range:
                        entries[new ShaderProfilerKey(ShaderProfilerPropertyType.Float, id)] = 4;
                        break;
                    case ShaderPropertyType.Int:
                        entries[new ShaderProfilerKey(ShaderProfilerPropertyType.Int, id)] = 4;
                        break;
                    case ShaderPropertyType.Color:
                    case ShaderPropertyType.Vector:
                        entries[new ShaderProfilerKey(ShaderProfilerPropertyType.Vector, id)] = 16;
                        break;
                    case ShaderPropertyType.Texture:
                        entries[new ShaderProfilerKey(ShaderProfilerPropertyType.Texture, id)] = 36;
                        foreach (int companionId in TextureCompanionIds(id))
                            entries[new ShaderProfilerKey(ShaderProfilerPropertyType.Vector, companionId)] = 16;
                        break;
                    default:
                        return null;
                }
            }
            return new ShaderProfilerLayout(entries);
        }

        /// <summary>The property flagged with <paramref name="flag"/> (MainTexture, MainColor), else
        /// <paramref name="fallback"/>.</summary>
        internal int FlaggedProperty(ShaderPropertyFlags flag, int fallback)
        {
            foreach (var p in m_Properties)
                if ((p.Flags & flag) != 0) return PropertyToID(p.Name);
            return fallback;
        }

        internal bool TryGetDefault(string name, out ShaderPropertyInfo info)
        {
            foreach (var p in m_Properties)
            {
                if (p.Name == name)
                {
                    info = p;
                    return true;
                }
            }
            info = null;
            return false;
        }

        // ------------------------------------------------------------------ globals

        /// <summary>Enables a global keyword by name, making it when there is none (canonical
        /// global.after.contains[STRING_ENABLED_KW]).</summary>
        public static void EnableKeyword(string keyword)
        {
            if (Compat.BuiltinGlobalKeywords != null) RegisterGlobalKeyword(keyword);
            if (s_GlobalKeywords.Add(keyword) && !DeviceCapability(keyword)) GfxStream.Keyword(keyword, true);
        }

        public static void DisableKeyword(string keyword)
        {
            if (s_GlobalKeywords.Remove(keyword) && !DeviceCapability(keyword)) GfxStream.Keyword(keyword, false);
        }

        /// <summary>A device capability keyword (`UNITY_DEVICE_SUPPORTS_*`, which select a compute
        /// shader's native 16-bit, wave or inline ray tracing variant, 6000.0 Manual "Set a shader
        /// to require GPU features"). Scripts see its state, but the renderer is never told: it
        /// compiles their variants without them, as it translates neither 16-bit types (WGSL has
        /// no 16-bit integers) nor wave operations (see docs/COMPATIBILITY_GAPS.md).</summary>
        static bool DeviceCapability(string keyword) => keyword.StartsWith("UNITY_DEVICE_SUPPORTS_", StringComparison.Ordinal);

        /// <summary>The capability keywords a device enables from the start
        /// (GraphicsDeviceProfile.CapabilityKeywords) replace the previous device's.</summary>
        internal static void SetDeviceKeywords(string[] previous, string[] current)
        {
            foreach (var keyword in previous) s_GlobalKeywords.Remove(keyword);
            foreach (var keyword in current)
            {
                if (Compat.BuiltinGlobalKeywords != null) RegisterGlobalKeyword(keyword);
                s_GlobalKeywords.Add(keyword);
            }
        }

        public static bool IsKeywordEnabled(string keyword) => s_GlobalKeywords.Contains(keyword);

        // Global properties are render state: each change is a command, in order with the draws.
        // Scalar/vector/matrix values update their existing box in s_Globals in place (nothing
        // outside Shader.cs retains references to s_Globals entries), eliminating per-frame boxing.
        static void SetGlobalFloatCore(int nameID, float value)
        {
            if (s_Globals.TryGetValue(nameID, out var held) && held is float)
                System.Runtime.CompilerServices.Unsafe.Unbox<float>(held) = value;
            else
                s_Globals[nameID] = value;
            if (IsValidPropertyId(nameID)) GfxStream.GlobalFloat(nameID, value);
        }

        static void SetGlobalIntCore(int nameID, int value)
        {
            if (s_Globals.TryGetValue(nameID, out var held) && held is int)
                System.Runtime.CompilerServices.Unsafe.Unbox<int>(held) = value;
            else
                s_Globals[nameID] = value;
            if (IsValidPropertyId(nameID)) GfxStream.GlobalInt(nameID, value);
        }

        static void SetGlobalVectorCore(int nameID, Vector4 value)
        {
            if (s_Globals.TryGetValue(nameID, out var held) && held is Vector4)
                System.Runtime.CompilerServices.Unsafe.Unbox<Vector4>(held) = value;
            else
                s_Globals[nameID] = value;
            if (IsValidPropertyId(nameID)) GfxStream.GlobalVector(nameID, value);
        }

        static void SetGlobalMatrixCore(int nameID, in Matrix4x4 value)
        {
            if (s_Globals.TryGetValue(nameID, out var held) && held is Matrix4x4)
                System.Runtime.CompilerServices.Unsafe.Unbox<Matrix4x4>(held) = value;
            else
                s_Globals[nameID] = value;
            if (IsValidPropertyId(nameID)) GfxStream.GlobalMatrix(nameID, value);
        }

        static void SetGlobalTextureCore(int nameID, Texture value)
        {
            s_Globals[nameID] = value;
            if (!IsValidPropertyId(nameID)) return;
            if (value != null)
            {
                GfxStream.GlobalTexture(nameID, TextureHandles.Of(value));
                // Its decode values with it (tests/projects/lightmapencoding global/*).
                GfxStream.GlobalVector(HdrDecode.FastIdOf(nameID), (Vector4)HdrDecode.Of(value));
            }
            else
            {
                GfxStream.GlobalTexture(nameID, 0);
                GfxStream.GlobalVector(HdrDecode.FastIdOf(nameID), (Vector4)HdrDecode.Of(null));
            }
        }

        public static void SetGlobalFloat(string name, float value) => SetGlobalFloatCore(PropertyToID(name), value);
        public static void SetGlobalFloat(int nameID, float value) => SetGlobalFloatCore(nameID, value);
        public static void SetGlobalInt(string name, int value) => SetGlobalFloatCore(PropertyToID(name), (float)value);
        public static void SetGlobalInt(int nameID, int value) => SetGlobalFloatCore(nameID, (float)value);
        public static void SetGlobalInteger(string name, int value) => SetGlobalIntCore(PropertyToID(name), value);
        public static void SetGlobalInteger(int nameID, int value) => SetGlobalIntCore(nameID, value);
        public static void SetGlobalVector(string name, Vector4 value) => SetGlobalVectorCore(PropertyToID(name), value);
        public static void SetGlobalVector(int nameID, Vector4 value) => SetGlobalVectorCore(nameID, value);
        public static void SetGlobalColor(string name, Color value) => SetGlobalVectorCore(PropertyToID(name), (Vector4)value);
        public static void SetGlobalColor(int nameID, Color value) => SetGlobalVectorCore(nameID, (Vector4)value);
        public static void SetGlobalTexture(string name, Texture value) => SetGlobalTextureCore(PropertyToID(name), value);
        public static void SetGlobalTexture(int nameID, Texture value) => SetGlobalTextureCore(nameID, value);

        /// <summary>A global render texture element (CommandBuffer.SetGlobalTexture's): an element
        /// the texture lacks binds the gray default texture (Unbound.Runtime.TextureElements).</summary>
        internal static void SetGlobalTextureElement(int nameID, Texture value, UnityEngine.Rendering.RenderTextureSubElement element)
        {
            if (element == UnityEngine.Rendering.RenderTextureSubElement.Default || value == null)
            {
                SetGlobalTextureCore(nameID, value);
                return;
            }
            s_Globals[nameID] = value;
            if (IsValidPropertyId(nameID)) GfxStream.GlobalTexture(nameID, TextureElements.GlobalHandle(value, element));
        }
        public static void SetGlobalMatrix(string name, Matrix4x4 value) => SetGlobalMatrixCore(PropertyToID(name), value);

        public static void SetGlobalBuffer(int nameID, ComputeBuffer value) => SetGlobalBuffer(nameID, value?.Handle ?? 0, value);
        public static void SetGlobalBuffer(string name, ComputeBuffer value) => SetGlobalBuffer(PropertyToID(name), value);
        public static void SetGlobalBuffer(int nameID, GraphicsBuffer value) => SetGlobalBuffer(nameID, value?.Handle ?? 0, value);
        public static void SetGlobalBuffer(string name, GraphicsBuffer value) => SetGlobalBuffer(PropertyToID(name), value);

        static readonly System.Collections.Concurrent.ConcurrentDictionary<int, (int OffsetId, int SizeId)> s_ConstantBufferRangeIds =
            new System.Collections.Concurrent.ConcurrentDictionary<int, (int, int)>();

        internal static bool TryGetConstantBufferRangeIds(int nameID, out int offsetId, out int sizeId)
        {
            if (s_ConstantBufferRangeIds.TryGetValue(nameID, out var ids))
            {
                offsetId = ids.OffsetId;
                sizeId = ids.SizeId;
                return true;
            }
            var name = IdToName(nameID);
            if (name == null)
            {
                offsetId = sizeId = 0;
                return false;
            }
            ids = (PropertyToID(name + "@offset"), PropertyToID(name + "@size"));
            s_ConstantBufferRangeIds[nameID] = ids;
            offsetId = ids.OffsetId;
            sizeId = ids.SizeId;
            return true;
        }

        /// <summary>A constant buffer bound to a cbuffer by its name: the draws' cbuffer of that name
        /// reads the buffer's bytes from <paramref name="offset"/> for up to <paramref name="size"/> bytes.</summary>
        public static void SetGlobalConstantBuffer(int nameID, ComputeBuffer value, int offset, int size) =>
            SetGlobalConstantBuffer(nameID, value?.Handle ?? 0, value, offset, size);
        public static void SetGlobalConstantBuffer(string name, ComputeBuffer value, int offset, int size) =>
            SetGlobalConstantBuffer(PropertyToID(name), value, offset, size);
        public static void SetGlobalConstantBuffer(int nameID, GraphicsBuffer value, int offset, int size) =>
            SetGlobalConstantBuffer(nameID, value?.Handle ?? 0, value, offset, size);
        public static void SetGlobalConstantBuffer(string name, GraphicsBuffer value, int offset, int size) =>
            SetGlobalConstantBuffer(PropertyToID(name), value, offset, size);

        static void SetGlobalConstantBuffer(int nameID, ulong handle, object buffer, int offset, int size)
        {
            int off = buffer != null ? Math.Max(0, offset) : 0;
            int sz = buffer != null ? Math.Max(0, size) : 0;
            s_Globals[nameID] = buffer;
            if (IsValidPropertyId(nameID))
            {
                if (TryGetConstantBufferRangeIds(nameID, out int offsetId, out int sizeId))
                {
                    GfxStream.GlobalInt(offsetId, off);
                    GfxStream.GlobalInt(sizeId, sz);
                }
                GfxStream.GlobalBuffer(nameID, handle);
            }
        }

        static void SetGlobalBuffer(int nameID, ulong handle, object buffer)
        {
            s_Globals[nameID] = buffer;
            if (IsValidPropertyId(nameID))
            {
                if (s_ConstantBufferRangeIds.TryGetValue(nameID, out var ids))
                {
                    GfxStream.GlobalInt(ids.OffsetId, 0);
                    GfxStream.GlobalInt(ids.SizeId, 0);
                }
                GfxStream.GlobalBuffer(nameID, handle);
            }
        }
        public static void SetGlobalMatrix(int nameID, Matrix4x4 value) => SetGlobalMatrixCore(nameID, value);

        internal static void ClearGlobalArrayPool() { }

        public static void SetGlobalFloatArray(string name, float[] values) => SetGlobalFloatArray(PropertyToID(name), values);
        public static void SetGlobalFloatArray(int nameID, float[] values)
        {
            if (values == null) throw new ArgumentNullException(nameof(values));
            if (values.Length == 0) throw new ArgumentException("Zero-sized array is not allowed.");
            if (s_Globals.TryGetValue(nameID, out var held) && held is float[] copy && copy.Length == values.Length)
                Array.Copy(values, copy, values.Length);
            else
            {
                copy = (float[])values.Clone();
                s_Globals[nameID] = copy;
            }
            if (IsValidPropertyId(nameID)) GfxStream.GlobalArray(nameID, 1, copy);
        }

        public static void SetGlobalVectorArray(string name, Vector4[] values) => SetGlobalVectorArray(PropertyToID(name), values);
        public static void SetGlobalVectorArray(int nameID, Vector4[] values)
        {
            if (values == null) throw new ArgumentNullException(nameof(values));
            if (values.Length == 0) throw new ArgumentException("Zero-sized array is not allowed.");
            if (s_Globals.TryGetValue(nameID, out var held) && held is Vector4[] copy && copy.Length == values.Length)
                Array.Copy(values, copy, values.Length);
            else
            {
                copy = (Vector4[])values.Clone();
                s_Globals[nameID] = copy;
            }
            if (!IsValidPropertyId(nameID)) return;
            GfxStream.GlobalArray(nameID, 4, System.Runtime.InteropServices.MemoryMarshal.Cast<Vector4, float>(copy.AsSpan()));
        }

        public static void SetGlobalMatrixArray(string name, Matrix4x4[] values) => SetGlobalMatrixArray(PropertyToID(name), values);
        public static void SetGlobalMatrixArray(int nameID, Matrix4x4[] values)
        {
            if (values == null) throw new ArgumentNullException(nameof(values));
            if (values.Length == 0) throw new ArgumentException("Zero-sized array is not allowed.");
            if (s_Globals.TryGetValue(nameID, out var held) && held is Matrix4x4[] copy && copy.Length == values.Length)
                Array.Copy(values, copy, values.Length);
            else
            {
                copy = (Matrix4x4[])values.Clone();
                s_Globals[nameID] = copy;
            }
            if (!IsValidPropertyId(nameID)) return;
            GfxStream.GlobalArray(nameID, 16, System.Runtime.InteropServices.MemoryMarshal.Cast<Matrix4x4, float>(copy.AsSpan()));
        }

        public static float GetGlobalFloat(string name) => GetGlobalFloat(PropertyToID(name));
        public static float GetGlobalFloat(int nameID) => s_Globals.TryGetValue(nameID, out var v) && v is float f ? f : 0f;
        public static int GetGlobalInt(string name) => (int)GetGlobalFloat(name);
        public static int GetGlobalInt(int nameID) => (int)GetGlobalFloat(nameID);
        public static int GetGlobalInteger(string name) => GetGlobalInteger(PropertyToID(name));
        public static int GetGlobalInteger(int nameID) => s_Globals.TryGetValue(nameID, out var v) && v is int i ? i : 0;
        public static Vector4 GetGlobalVector(string name) => GetGlobalVector(PropertyToID(name));
        public static Vector4 GetGlobalVector(int nameID) => s_Globals.TryGetValue(nameID, out var v)
            ? v switch { Vector4 x => x, Vector4[] a when a.Length > 0 => a[0], _ => Vector4.zero }
            : Vector4.zero;
        public static Color GetGlobalColor(string name) => GetGlobalVector(name);
        public static Color GetGlobalColor(int nameID) => GetGlobalVector(nameID);
        public static Texture GetGlobalTexture(string name) => GetGlobalTexture(PropertyToID(name));
        public static Texture GetGlobalTexture(int nameID) => s_Globals.TryGetValue(nameID, out var v) ? v as Texture : null;
        public static Matrix4x4 GetGlobalMatrix(string name) => GetGlobalMatrix(PropertyToID(name));
        public static Matrix4x4 GetGlobalMatrix(int nameID) => s_Globals.TryGetValue(nameID, out var v) && v is Matrix4x4 m ? m : Matrix4x4.identity;

        public static void WarmupAllShaders() => Unbound.Runtime.ShaderWarmup.PrepareAll();
    }

    internal enum ShaderProfilerPropertyType : byte
    {
        Float = 0,
        Int = 1,
        Vector = 2,
        Matrix = 3,
        Texture = 4,
        ConstantBuffer = 5,
        Buffer = 6,
    }

    internal readonly struct ShaderProfilerKey : IEquatable<ShaderProfilerKey>
    {
        internal readonly ShaderProfilerPropertyType Type;
        internal readonly int NameId;

        internal ShaderProfilerKey(ShaderProfilerPropertyType type, int nameId)
        {
            Type = type;
            NameId = nameId;
        }

        public bool Equals(ShaderProfilerKey other) => Type == other.Type && NameId == other.NameId;
        public override bool Equals(object obj) => obj is ShaderProfilerKey other && Equals(other);
        public override int GetHashCode() => HashCode.Combine((int)Type, NameId);
    }

    /// <summary>Deduplicated initial material property storage layout for a shader
    /// (Unity 6000.0.71f1, tests/projects/materialmemory and tests/projects/profilermemoryrest).</summary>
    internal sealed class ShaderProfilerLayout
    {
        internal readonly Dictionary<ShaderProfilerKey, int> Entries;
        internal readonly long TotalBytes;
        internal readonly bool HasMaxType;
        internal readonly ShaderProfilerPropertyType MaxType;

        internal int KeyCount => Entries.Count;

        internal ShaderProfilerLayout(Dictionary<ShaderProfilerKey, int> entries)
        {
            Entries = entries;
            long total = 0;
            bool hasMax = false;
            ShaderProfilerPropertyType maxType = default;
            foreach (var pair in entries)
            {
                total += pair.Value;
                if (!hasMax || pair.Key.Type > maxType)
                {
                    maxType = pair.Key.Type;
                    hasMax = true;
                }
            }
            TotalBytes = total;
            HasMaxType = hasMax;
            MaxType = maxType;
        }
    }

    internal sealed class ShaderPropertyInfo
    {
        internal string Name;
        internal string Description;
        internal ShaderPropertyType Type;
        internal Vector4 DefaultValue;
        internal string DefaultTexture;
        /// <summary>A texture property's declared dimension.</summary>
        internal TextureDimension Dimension = TextureDimension.Tex2D;
        internal Vector2 Range;
        internal ShaderPropertyFlags Flags;
        internal string[] Attributes = Array.Empty<string>();
    }
}

namespace Unbound.Runtime
{
    /// <summary>Unity's built-in shaders, by the file ids built-in references use, with the defaults
    /// their materials rely on.</summary>
    internal static class BuiltinShaders
    {
        /// <summary>`{fileID, guid 0000000000000000f000000000000000}` → name (unity_builtin_extra).</summary>
        internal static readonly Dictionary<long, string> ExtraNames = new Dictionary<long, string>();
        /// <summary>The same for `guid 0000000000000000e000000000000000` (unity default resources).</summary>
        internal static readonly Dictionary<long, string> DefaultNames = new Dictionary<long, string>();

        static readonly Dictionary<string, UnityEngine.Shader> s_Shaders = new Dictionary<string, UnityEngine.Shader>();
        static readonly Dictionary<string, UnityEngine.Shader> s_InternalShaders = new Dictionary<string, UnityEngine.Shader>();

        /// <summary>Unity runtime hidden shaders available in standalone managed unit tests when no
        /// bundled built-in resource tables (<see cref="ExtraNames"/> / <see cref="DefaultNames"/>)
        /// are loaded. Never includes Editor-only shaders (<c>Hidden/Preview*</c>,
        /// <c>Hidden/Editor Gizmo*</c>, <c>Hidden/OpaqueSelection</c>) or synthetic Unbound shaders
        /// (note: Unity's built-in clear shader is <c>Hidden/InternalClear</c>, not the
        /// non-existent hyphenated <c>Hidden/Internal-Clear</c>).</summary>
        static readonly HashSet<string> s_StandaloneRuntimeHidden = new HashSet<string>(StringComparer.Ordinal)
        {
            "Hidden/InternalErrorShader",
            "Hidden/InternalClear",
            "Hidden/Internal-Colored",
            "Hidden/Internal-Loading",
            "Hidden/FrameDebuggerRenderTargetDisplay",
            "Hidden/BlitCopy",
            "Hidden/BlitCopyDepth",
            "Hidden/BlitCopyWithDepth",
            "Hidden/Compositing",
            "Hidden/Internal-UIRDefault",
            "Hidden/Internal-UIRDefaultWorld",
            "Hidden/Internal-ScreenSpaceShadows",
            "Hidden/Internal-StencilWrite",
            "Hidden/Internal-DepthNormalsTexture",
            "Hidden/Internal-DeferredShading",
            "Hidden/Internal-DeferredReflections",
            "Hidden/Internal-MotionVectors",
            "Hidden/Internal-Halo",
            "Hidden/Internal-Flare",
            "Hidden/CubeBlend",
            "Hidden/CubeBlur",
            "Hidden/CubeCopy",
            "Hidden/Internal-CubemapToEquirect",
            "Hidden/VideoDecode",
            "Hidden/VideoComposite",
            "Hidden/TerrainEngine/BillboardTree",
            "Hidden/TerrainEngine/Details/WavingDoublePass",
            "Hidden/TerrainEngine/Details/BillboardWavingDoublePass",
            "Hidden/TerrainEngine/Details/Vertexlit",
            "Hidden/TerrainEngine/PaintHeight",
            "Hidden/TerrainEngine/TerrainBlitCopyZWrite",
            "Hidden/TerrainEngine/HeightBlitCopy",
            "Hidden/TerrainEngine/TerrainLayerUtils",
            "Hidden/TerrainEngine/BrushPreview",
            "Hidden/Internal-GUITexture",
            "Hidden/Internal-GUITextureClip",
            "Hidden/Internal-GUITextureClipText",
            "Hidden/Internal-GUITextureBlit",
            "Hidden/Internal-GUIRoundedRect",
            "Hidden/Internal-GUIRoundedRectWithColorPerBorder",
            "Hidden/Internal-UIE-ColorConversionBlit",
            "Hidden/TextCore/Distance Field SSD",
            "Hidden/TextCore/Sprite",
        };

        internal const long DefaultMaterialFileId = 10303;

        internal const string ExtraGuid = "0000000000000000f000000000000000";
        internal const string DefaultGuid = "0000000000000000e000000000000000";

        /// <summary>The resource file and file id of the built-in shader of a name (the extra
        /// resources first; an entry of another class is no shader's); false when no resource file
        /// lists it.</summary>
        static bool TryGetLocation(string name, out string guid, out long fileId)
        {
            int shaderClass = EngineTypes.EngineClassIdOf(typeof(UnityEngine.Shader));
            if (TryFindInTable(ExtraNames, BuiltinObjects.ExtraClasses, shaderClass, name, out fileId))
            {
                guid = ExtraGuid;
                return true;
            }
            if (TryFindInTable(DefaultNames, BuiltinObjects.DefaultClasses, shaderClass, name, out fileId))
            {
                guid = DefaultGuid;
                return true;
            }
            (guid, fileId) = (null, 0);
            return false;
        }

        static bool TryFindInTable(Dictionary<long, string> names, Dictionary<long, int> classes, int shaderClass, string name, out long fileId)
        {
            foreach (var pair in names)
                if (pair.Value == name && (!classes.TryGetValue(pair.Key, out var classId) || classId == shaderClass))
                {
                    fileId = pair.Key;
                    return true;
                }
            fileId = 0;
            return false;
        }

        /// <summary>Whether a name is one of Unity's built-in shaders' (a class 48 entry of
        /// <c>unity_builtin_extra</c> or <c>unity default resources</c>).</summary>
        internal static bool IsBuiltin(string name) => TryGetLocation(name, out _, out _);

        internal static UnityEngine.Shader ByName(string name)
        {
            if (s_Shaders.TryGetValue(name, out var shader) && shader) return shader;
            bool knownBuiltin = TryGetLocation(name, out var guid, out var fileId);
            bool standaloneFallback = !knownBuiltin && !Native.IsReady
                && ExtraNames.Count == 0 && DefaultNames.Count == 0
                && s_StandaloneRuntimeHidden.Contains(name);
            if (!knownBuiltin && !standaloneFallback)
                return null;
            shader = UnityEngine.Shader.Create(name, DefaultQueue(name));
            shader.m_QueueFromSource = true;
            shader.hideFlags = UnityEngine.HideFlags.NotEditable;
            ApplySource(shader, Source(name));
            s_Shaders[name] = shader;
            // It is the object of its resource file however it was found (by name or by a
            // reference), so a saved file names it alike.
            if (knownBuiltin) AssetDatabaseRuntime.Builtin(shader, guid, fileId);
            return shader;
        }

        /// <summary>An internal engine or Editor-only shader (such as Editor preview, gizmo,
        /// picking, or Unbound's synthetic masked UIR shader) kept out of
        /// <see cref="UnityEngine.Shader.Find"/> so Play mode never observes EditorDefaultResources
        /// or internal shaders through <c>Shader.Find</c> (measured in Unity 6000.0.71f1:
        /// <c>tests/projects/shaderfind</c>, <c>tests/projects/editorpreviewtexture</c>).</summary>
        internal static UnityEngine.Shader Internal(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            if (s_InternalShaders.TryGetValue(name, out var shader) && shader) return shader;
            if (IsBuiltin(name)) return ByName(name);
            string source = Source(name);
            if (Native.IsReady && string.IsNullOrEmpty(source)) return null;
            shader = UnityEngine.Shader.Create(name, !string.IsNullOrEmpty(source) ? ShaderLab.Queue(source) : DefaultQueue(name));
            shader.m_QueueFromSource = true;
            if (name.StartsWith("Hidden/Unbound/", StringComparison.Ordinal))
                shader.m_Variant = true;
            shader.hideFlags = UnityEngine.HideFlags.NotEditable;
            ApplySource(shader, source);
            s_InternalShaders[name] = shader;
            return shader;
        }

        /// <summary>The properties a built-in shader's source in the release's built-in shaders
        /// declares, none when it has no `Properties` block (Unity's serialized built-in shaders
        /// of 6000.0.71f1 have no property exactly when their source has no such block, as
        /// Hidden/InternalErrorShader and Hidden/Internal-StencilWrite: canonical shaderkeywords
        /// builtin.*.propertyCount 0). Without a source, or with a block none of whose
        /// declarations is read, the shader keeps the defaults materials rely on.</summary>
        internal static void ApplySource(UnityEngine.Shader shader, string source)
        {
            if (string.IsNullOrEmpty(source)) return;
            shader.m_Fallback = ShaderLab.Fallback(source);
            shader.m_FallbackParsed = true;
            var properties = ShaderLab.Properties(source, out bool layoutKnown);
            if (properties.Count == 0 && !string.IsNullOrWhiteSpace(ShaderLab.PropertiesBlock(source))) return;
            ShaderLab.Editors(source, shader);
            shader.m_Properties.Clear();
            shader.m_Properties.AddRange(properties);
            shader.PropertiesChanged(layoutKnown);
        }

        /// <summary>Optional packed ShaderLab header lookup used by standalone hosts (e.g. Android)
        /// where full built-in shader source trees are not present on disk.</summary>
        internal static Func<string, string> PackedSourceLookup;

        static string Source(string name)
        {
            if (PackedSourceLookup != null && !string.IsNullOrEmpty(name))
            {
                var packed = PackedSourceLookup(name);
                if (!string.IsNullOrEmpty(packed)) return packed;
            }
            if (!Native.IsReady) return null;
            try
            {
                var req = "{\"name\":\"" + System.Text.Json.JsonEncodedText.Encode(name ?? "") + "\"}";
                var text = Native.Call("builtin-shader-source", req);
                if (string.IsNullOrEmpty(text)) return null;
                using var doc = System.Text.Json.JsonDocument.Parse(text);
                return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.String ? doc.RootElement.GetString() : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        internal static int DefaultQueue(string name)
        {
            if (name.StartsWith("UI/") || name.StartsWith("Sprites/") || name.Contains("Particles") ||
                name.Contains("Transparent") || name.StartsWith("TextMeshPro") || name.StartsWith("Spine"))
                return 3000;
            if (name.Contains("Cutout")) return 2450;
            if (name.StartsWith("Skybox")) return 1000;
            return 2000;
        }

        /// <summary>The properties Unity's built-in shaders declare that materials use unset.</summary>
        internal static void AddDefaultProperties(UnityEngine.Shader shader)
        {
            void Color(string n, UnityEngine.Color c) => shader.m_Properties.Add(new UnityEngine.ShaderPropertyInfo { Name = n, Type = UnityEngine.Rendering.ShaderPropertyType.Color, DefaultValue = c });
            void Float(string n, float v) => shader.m_Properties.Add(new UnityEngine.ShaderPropertyInfo { Name = n, Type = UnityEngine.Rendering.ShaderPropertyType.Float, DefaultValue = new UnityEngine.Vector4(v, 0, 0, 0) });
            void Tex(string n, string def) => shader.m_Properties.Add(new UnityEngine.ShaderPropertyInfo { Name = n, Type = UnityEngine.Rendering.ShaderPropertyType.Texture, DefaultTexture = def });
            var name = shader.m_Name ?? "";
            if (name == "UI/Default" || name.StartsWith("UI/"))
            {
                Tex("_MainTex", "white");
                Color("_Color", UnityEngine.Color.white);
                Float("_StencilComp", 8);
                Float("_Stencil", 0);
                Float("_StencilOp", 0);
                Float("_StencilWriteMask", 255);
                Float("_StencilReadMask", 255);
                Float("_ColorMask", 15);
                Float("_UseUIAlphaClip", 0);
            }
            else if (name.StartsWith("Sprites/"))
            {
                Tex("_MainTex", "white");
                Color("_Color", UnityEngine.Color.white);
                Color("_RendererColor", UnityEngine.Color.white);
                Float("PixelSnap", 0);
            }
            else if (name.Contains("Particles"))
            {
                Tex("_MainTex", "white");
                Color("_TintColor", new UnityEngine.Color(0.5f, 0.5f, 0.5f, 0.5f));
                Color("_Color", UnityEngine.Color.white);
            }
            else
            {
                Tex("_MainTex", "white");
                Color("_Color", UnityEngine.Color.white);
                Float("_Cutoff", 0.5f);
                Float("_Glossiness", 0.5f);
                Float("_Metallic", 0f);
                Color("_EmissionColor", UnityEngine.Color.black);
            }
        }

        internal static UnityEngine.Object Resolve(string guid, long fileId)
        {
            if (string.Equals(guid, ExtraGuid, StringComparison.OrdinalIgnoreCase) && ExtraNames.TryGetValue(fileId, out var name) ||
                string.Equals(guid, DefaultGuid, StringComparison.OrdinalIgnoreCase) && DefaultNames.TryGetValue(fileId, out name))
            {
                return BuiltinObjects.Get(guid, fileId, name);
            }
            return null;
        }
    }

    /// <summary>The project's own `.shader` files, found by their declared names.</summary>
    internal static class ProjectShaders
    {
        internal static UnityEngine.Shader Find(string name)
        {
            if (!Native.IsReady) return null;
            try
            {
                var req = "{\"name\":\"" + System.Text.Json.JsonEncodedText.Encode(name ?? "") + "\"}";
                var text = Native.Call("shader-find", req);
                if (string.IsNullOrEmpty(text)) return null;
                using var doc = System.Text.Json.JsonDocument.Parse(text);
                var guid = doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.String ? doc.RootElement.GetString() : null;
                return string.IsNullOrEmpty(guid) ? null : AssetDatabaseRuntime.LoadMain(guid, typeof(UnityEngine.Shader)) as UnityEngine.Shader;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}

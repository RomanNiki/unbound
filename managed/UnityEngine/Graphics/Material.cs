using System;
using System.Collections.Generic;
using System.Text;
using Unbound.Runtime;
using UnityEngine.Rendering;

namespace UnityEngine
{
    /// <summary>A shader and the values of its properties. Changes are sent to the renderer before the
    /// next frame is drawn.</summary>
    [ClassId(21)]
    public partial class Material : Object
    {
        static Material s_Error;

        /// <summary>The material a renderer draws a slot without a material with: Unity's error
        /// shader (magenta, opaque). Made on first need, and again should it be destroyed.</summary>
        internal static Material Error
        {
            get
            {
                if (s_Error == null) s_Error = new Material(Shader.Find("Hidden/InternalErrorShader")) { hideFlags = HideFlags.HideAndDontSave };
                return s_Error;
            }
        }

        internal sealed class TextureSlot
        {
            internal Texture Texture;
            /// <summary>The render texture's element the shader samples (SetTexture's element).</summary>
            internal RenderTextureSubElement Element;
            /// <summary>Set through the element overload: getters do not see it under a name the
            /// shader does not declare (measured: tests/projects/rtdepth api.material.*).</summary>
            internal bool ElementBinding;
            internal Vector2 Scale = Vector2.one;
            internal Vector2 Offset;
            /// <summary>The renderer has the destroyed-texture stand-in for it (Material.Sync).</summary>
            internal bool SentDestroyed;
            /// <summary>The last GPU handle sent for this slot by <see cref="Sync"/> (0: none/unsynced).</summary>
            internal ulong SentHandle;
            /// <summary>The last pre-boxed <see cref="HdrDecode"/> value sent for this slot.</summary>
            internal object SentHdrDecode;
            /// <summary>The reference the material's data holds when it names no texture that loads
            /// (a GUID no asset has, an object its file lacks): kept as it was until a texture is
            /// set, as the Editor saves it (matches the Unity 6000.0.71f1 Editor,
            /// tests/projects/materialsave file.MissingProps, file.NoLocked._Missing).</summary>
            internal ObjectRef? Unresolved;
        }

        /// <summary>
        /// The names a material's saved property sheet (<c>m_SavedProperties</c>) lists, by kind:
        /// what a SerializedObject over it shows and writes (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/toolapis matx.*). A new material lists every property of its shader; a
        /// loaded one, or one a SerializedObject wrote, exactly the entries written, the shader's
        /// or not; a script's value for a name its shader does not declare is not listed. Reading
        /// or writing a property value through the Material API, or assigning a shader, lists every
        /// property of the shader again (the names already listed stay).
        /// </summary>
        internal sealed class SavedSheet
        {
            readonly HashSet<int>[] m_Lists = { null, new HashSet<int>(), new HashSet<int>(), new HashSet<int>(), new HashSet<int>() };
            /// <summary>The shader every property of which is listed (null: none since the sheet was written).</summary>
            internal Shader FilledFor;
            /// <summary>Held by more than one material (copies): changed only through a copy of it.</summary>
            internal bool Shared;

            /// <summary>The names listed of a kind (none for <see cref="SheetKind.None"/>).</summary>
            internal HashSet<int> List(SheetKind kind) => m_Lists[(int)kind];

            internal SavedSheet Clone()
            {
                var copy = new SavedSheet { FilledFor = FilledFor };
                for (int k = 1; k < m_Lists.Length; k++) AddAll(copy.m_Lists[k], m_Lists[k]);
                return copy;
            }

            /// <summary>Lists every property of <paramref name="shader"/>.</summary>
            internal void Fill(Shader shader)
            {
                FilledFor = shader;
                if (shader == null) return;
                foreach (var p in shader.m_Properties)
                    List(KindOf(p.Type))?.Add(Shader.PropertyToID(p.Name));
            }

            internal bool SameAs(SavedSheet other)
            {
                if (other == null) return false;
                if (FilledFor != other.FilledFor) return false;
                for (int k = 1; k < m_Lists.Length; k++)
                    if (m_Lists[k].Count != other.m_Lists[k].Count || !m_Lists[k].SetEquals(other.m_Lists[k]))
                        return false;
                return true;
            }
        }

        /// <summary>The sheet's lists: a legacy Int property is a float, an Integer an int, a
        /// Vector a colour (measured).</summary>
        internal enum SheetKind { None, Textures, Ints, Floats, Colors }

        internal static SheetKind KindOf(ShaderPropertyType type) => type switch
        {
            ShaderPropertyType.Texture => SheetKind.Textures,
            ShaderPropertyType.Int => SheetKind.Ints,
            ShaderPropertyType.Float or ShaderPropertyType.Range => SheetKind.Floats,
            ShaderPropertyType.Color or ShaderPropertyType.Vector => SheetKind.Colors,
            _ => SheetKind.None,
        };

        /// <summary>The sheet, null while it is every property of the current shader and nothing else.</summary>
        SavedSheet m_Sheet { get => m_State.m_Sheet; set => m_State.m_Sheet = value; }

        /// <summary>A property value read or written through the Material API: the sheet lists every
        /// property of the shader again (nothing to do while it does).</summary>
        void TouchSheet(bool profileAccess = true, bool validateDeferred = true)
        {
            if (profileAccess) RealizeProfilerPropertyStorage();
            ValidateOnAccess(validateDeferred);
            var sheet = m_State.m_Sheet;
            if (sheet == null || sheet.FilledFor == m_Shader) return;
            if (sheet.Shared) m_Sheet = sheet = sheet.Clone();
            sheet.Fill(m_Shader);
        }

        /// <summary>The names the sheet lists of one kind (a new list, sorted by name as the Editor
        /// writes them: ordinal); of a variant, those it overrides (matches the Unity 6000.0.71f1
        /// Editor, tests/projects/scenesave material-variants).</summary>
        internal List<int> SheetNames(SheetKind kind)
        {
            var names = new List<int>();
            if (m_Parent != null && m_Own != null)
            {
                if (m_Sheet != null)
                    foreach (var id in m_Sheet.List(kind))
                        if (m_Own.Contains(id) && !names.Contains(id)) names.Add(id);
                if (m_Shader != null)
                    foreach (var p in m_Shader.m_Properties)
                    {
                        int id = Shader.PropertyToID(p.Name);
                        if (KindOf(p.Type) == kind && m_Own.Contains(id) && !names.Contains(id)) names.Add(id);
                    }
            }
            else if (m_Sheet != null)
                names.AddRange(m_Sheet.List(kind));
            else if (m_Shader != null)
                foreach (var p in m_Shader.m_Properties)
                {
                    int id = Shader.PropertyToID(p.Name);
                    if (KindOf(p.Type) == kind && !names.Contains(id)) names.Add(id);
                }
            names.Sort((a, b) => string.CompareOrdinal(Shader.IdToName(a), Shader.IdToName(b)));
            return names;
        }

        /// <summary>The sheet's stored value of a float, int or colour entry: the material's own
        /// (for a float a write validated, the value its validation gave it), else its shader's
        /// default.</summary>
        internal float SheetFloat(int id)
        {
            if (!m_Floats.TryGetValue(id, out var f))
                return m_Shader != null && m_Shader.PropertyById(id) is ShaderPropertyInfo p ? p.DefaultValue.x : 0f;
            var validated = m_State.m_ValidatedFloats;
            if (validated == null || !validated.TryGetValue(id, out var entry)) return f;
            if (entry.Written == f) return entry.Saved;
            validated.Remove(id);
            return f;
        }

        internal int SheetInt(int id) =>
            m_Ints.TryGetValue(id, out var i) ? i : m_Shader != null && m_Shader.PropertyById(id) is ShaderPropertyInfo p ? (int)p.DefaultValue.x : 0;

        internal Vector4 SheetColor(int id) =>
            m_Vectors.TryGetValue(id, out var v) ? v : m_Shader != null && m_Shader.PropertyById(id) is ShaderPropertyInfo p ? p.DefaultValue : Vector4.zero;

        internal (Texture Texture, Vector2 Scale, Vector2 Offset) SheetTexture(int id) =>
            m_Textures.TryGetValue(id, out var slot) ? (slot.Texture ? slot.Texture : null, slot.Scale, slot.Offset) : (null, Vector2.one, Vector2.zero);

        /// <summary>The reference a texture entry of the material's data keeps for a texture that
        /// does not load (see <see cref="TextureSlot.Unresolved"/>), when it holds no texture.</summary>
        internal ObjectRef? UnresolvedTexture(int id) =>
            m_Textures.TryGetValue(id, out var slot) && !slot.Texture ? slot.Unresolved : null;

        // Reload wrappers share one material's values and renderer state. Ordinary copies
        // construct a separate state through the regular constructors.
        sealed class MaterialState
        {
            internal Shader m_Shader;
            /// <summary>The shader reference the material's data holds when it names no shader that
            /// loads (no shader, an asset or object that is not there): the material then has the
            /// error shader, and its data keeps the reference as it was
            /// (see <see cref="UnresolvedShaderReference"/>).</summary>
            internal ObjectRef? m_UnresolvedShader;
            internal PendingValidation m_PendingEditorValidation;
            /// <summary>Floats whose write caused the material's validation: the value written, which
            /// the material reads and draws with, and the one the validation gave it, which its data
            /// holds (what a SerializedObject reads and a save writes) until the float changes.</summary>
            internal Dictionary<int, (float Written, float Saved)> m_ValidatedFloats;
            internal int m_CustomRenderQueue = -1;
            /// <summary>A variant's own serialized queue/flags as stored while inheriting from its
            /// parent (matches the Unity 6000.0.71f1 Editor, tests/projects/scenesave material-variants).</summary>
            internal int m_SerializedQueue = -1;
            internal bool m_SerializedInstancing;
            internal bool m_SerializedDoubleSidedGI;
            internal MaterialGlobalIlluminationFlags m_SerializedGIFlags = MaterialGlobalIlluminationFlags.EmissiveIsBlack;
            internal readonly Dictionary<int, float> m_Floats = new Dictionary<int, float>();
            internal readonly Dictionary<int, int> m_Ints = new Dictionary<int, int>();
            internal readonly Dictionary<int, Vector4> m_Vectors = new Dictionary<int, Vector4>();
            internal readonly HashSet<int> m_RawBindings = new HashSet<int>();
            /// <summary>Vectors set after a texture of the same name's `_HDR` (they win over the
            /// texture's decode values until the texture is set again).</summary>
            internal readonly HashSet<int> m_VectorsAfterTexture = new HashSet<int>();
            internal readonly Dictionary<int, Matrix4x4> m_Matrices = new Dictionary<int, Matrix4x4>();
            internal readonly Dictionary<int, TextureSlot> m_Textures = new Dictionary<int, TextureSlot>();
            /// <summary>Slots a copy dropped (ClearForCopyOf), for the next slot this material needs.</summary>
            internal List<TextureSlot> m_SpareSlots;
            internal readonly Dictionary<int, object> m_Buffers = new Dictionary<int, object>();
            internal Dictionary<int, (int Offset, int Size)> m_ConstantBufferRanges;
            internal readonly Dictionary<int, object> m_Arrays = new Dictionary<int, object>();
            internal readonly HashSet<string> m_Keywords = new HashSet<string>();
            internal readonly List<string> m_KeywordExtras = new List<string>();
            internal readonly HashSet<int> m_ScriptSet = new HashSet<int>();
            internal readonly HashSet<int> m_TextureNames = new HashSet<int>();
            internal readonly Dictionary<string, string> m_Tags = new Dictionary<string, string>(
                Unbound.Runtime.Compat.ShaderSubShaderSelectionMeasured ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            internal ulong m_Handle;
            internal Unbound.Runtime.GpuHandleLease m_NativeLease;
            internal bool m_Dirty = true;
            internal bool m_EnableInstancing;
            internal MaterialGlobalIlluminationFlags m_GIFlags = MaterialGlobalIlluminationFlags.EmissiveIsBlack;
            internal int m_Version;
            internal bool m_DoubleSidedGI;
            internal Material m_Parent;
            internal HashSet<int> m_Own;
            internal HashSet<int> m_Locked;
            internal bool m_AllowLocking = true;
            internal MaterialSerializedProperty m_OwnSerialized;
            internal MaterialSerializedProperty m_LockedSerialized;
            internal int m_InheritedVersion = -1;
            internal bool m_Inheriting;
            internal DisabledPassList m_DisabledPasses;
            internal int m_LodEpoch;
            internal int m_DestroyedTextureEpoch;
            internal int m_TextureSyncEpoch;
            internal bool m_HasDynamicScaleTexture;
            internal float m_DynamicScaleW;
            internal float m_DynamicScaleH;
            internal string m_SentShader;
            internal bool m_InheritQueue;
            internal bool m_InheritFlags;
            internal bool m_InheritKeywords;
            internal SavedSheet m_Sheet;
            internal int? m_ProfilerLayoutVersion;
            internal bool m_ProfilerPersistent;
            internal ProfilerExtraState m_ProfilerState;
            internal ProfilerStorage m_ProfilerStorage;
            internal Material m_ProfilerBlockSource;
            internal int m_VariantKeyVersion = -1;
            internal int m_MobileAlbedoVersion = -1;
            internal int m_MobileAlbedoDestroyedEpoch = -1;
            internal int m_MobileAlbedoSlotId;
            internal bool m_MobileAlbedoFound;
            internal int m_VariantShaderId;
            internal ulong m_VariantKey;
            internal int m_PassKeyVersion = -1;
            internal int m_PassKeyStamp = -1;
            internal int m_PassKey0 = -1, m_PassKey1 = -1, m_PassKey2 = -1;
            internal ulong m_PassVal0, m_PassVal1, m_PassVal2;
            internal string m_FastTag;
            internal ShaderPassInfo m_FastTagPassInfo;
            internal int m_FastTagVersion = -1;
            internal int m_FastTagLodEpoch = -1;
            internal int m_FastTagPassStamp = -1;
            internal int m_FastTagQueue;
            internal int m_FastTagShaderId;
            internal int m_FastTagFirstPass;
            internal int m_FastTagPassCount;
            internal ulong m_FastTagVariantKey;
            internal bool m_FastTagHasPass;
            internal bool m_FastTagHasDisabled;
            internal Material m_CanvasClipVariant;
            internal int m_CanvasClipVariantVersion = -1;
            internal bool m_CanvasClipVariantEnabled;
            internal bool m_CanvasClipVariantSynced;
        }

        static readonly int[] s_RenderStatePropIds =
        {
            Shader.PropertyToID("_Cull"),
            Shader.PropertyToID("_ZWrite"),
            Shader.PropertyToID("_ZTest"),
            Shader.PropertyToID("_SrcBlend"),
            Shader.PropertyToID("_DstBlend"),
            Shader.PropertyToID("_SrcBlendAlpha"),
            Shader.PropertyToID("_DstBlendAlpha"),
            Shader.PropertyToID("_BlendOp"),
            Shader.PropertyToID("_ColorMask"),
            Shader.PropertyToID("_Stencil"),
            Shader.PropertyToID("_StencilComp"),
            Shader.PropertyToID("_StencilOp"),
            Shader.PropertyToID("_StencilReadMask"),
            Shader.PropertyToID("_StencilWriteMask"),
            Shader.PropertyToID("_Surface"),
            Shader.PropertyToID("_Blend"),
            Shader.PropertyToID("_AlphaClip"),
            Shader.PropertyToID("_QueueOffset"),
            Shader.PropertyToID("_RenderFace"),
        };

        /// <summary>Cached shader-variant and render-state key used by state-change sorting and
        /// SRP Batcher SetPass grouping: identical for materials sharing the same shader, local
        /// keywords (ignoring <c>INSTANCING_ON</c>), and ShaderLab render-state properties.
        /// O(1) zero-allocation lookup when <see cref="m_Version"/> has not changed.</summary>
        /// <summary>Cached single-LightMode pass match, queue, and SRP variant key for hot
        /// renderer-list loops (for example shadow-caster lists across many lights). Invalidates
        /// automatically on material edits, LOD changes, shader reloads, or pass-keyword updates.</summary>
        int m_SingleTagEnabledVersion = -1;
        int m_SingleTagEnabledLod = -1;
        int m_SingleTagEnabledPassGen = -1;
        int m_SingleTagEnabledPassStamp = -1;
        Shader m_SingleTagEnabledShader;
        string m_SingleTagEnabledTag;
        bool m_SingleTagEnabledValue;

        internal bool HasEnabledSingleTagPass(string tag)
        {
            var s = m_State;
            var sh = s.m_Shader;
            if (s.m_Parent == null && PendingEditorValidation == PendingValidation.None
                && sh != null && !sh.m_Destroyed
                && ReferenceEquals(m_SingleTagEnabledShader, sh)
                && m_SingleTagEnabledVersion == m_Version
                && m_SingleTagEnabledLod == Shader.s_LodEpoch
                && m_SingleTagEnabledPassGen == ShaderPassInfo.s_Generation
                && m_SingleTagEnabledPassStamp == sh.CurrentPassKeywordsStamp
                && ReferenceEquals(m_SingleTagEnabledTag, tag))
                return m_SingleTagEnabledValue;
            GetSingleTagDrawInfo(tag, out _, out _, out _, out _, out _, out bool hd, out bool hp);
            bool enabled = hp && !hd;
            sh = m_State.m_Shader;
            if (sh != null && !sh.m_Destroyed)
            {
                m_SingleTagEnabledShader = sh;
                m_SingleTagEnabledVersion = m_Version;
                m_SingleTagEnabledLod = Shader.s_LodEpoch;
                m_SingleTagEnabledPassGen = ShaderPassInfo.s_Generation;
                m_SingleTagEnabledPassStamp = sh.CurrentPassKeywordsStamp;
                m_SingleTagEnabledTag = tag;
                m_SingleTagEnabledValue = enabled;
            }
            else
            {
                m_SingleTagEnabledShader = null;
                m_SingleTagEnabledTag = null;
            }
            return enabled;
        }

        internal void GetSingleTagDrawInfo(string tag, out int queue, out int firstPass, out int passCount,
            out ulong variantKey, out int shaderId, out bool hasDisabled, out bool hasPass)
        {
            var s = m_State;
            if (s.m_Parent != null) Inherit();
            if (PendingEditorValidation != PendingValidation.None) ValidateDeferredEditorForDraw();
            var sh = s.m_Shader;
            if (sh != null && !sh.m_Destroyed)
            {
                if (sh.IsLodHidden)
                {
                    queue = renderQueue;
                    firstPass = -1;
                    passCount = 0;
                    variantKey = 0UL;
                    shaderId = sh.GetInstanceID();
                    hasDisabled = false;
                    hasPass = false;
                    return;
                }
                var passInfo = sh.PassInfo;
                int lodEpoch = Shader.s_LodEpoch;
                int passStamp = sh.CurrentPassKeywordsStamp;
                if (s.m_FastTagVersion == s.m_Version
                    && s.m_FastTagLodEpoch == lodEpoch
                    && s.m_FastTagPassStamp == passStamp
                    && ReferenceEquals(s.m_FastTagPassInfo, passInfo)
                    && (ReferenceEquals(s.m_FastTag, tag) || string.Equals(s.m_FastTag, tag, StringComparison.Ordinal)))
                {
                    queue = s.m_FastTagQueue;
                    firstPass = s.m_FastTagFirstPass;
                    passCount = s.m_FastTagPassCount;
                    variantKey = s.m_FastTagVariantKey;
                    shaderId = s.m_FastTagShaderId;
                    hasDisabled = s.m_FastTagHasDisabled;
                    hasPass = s.m_FastTagHasPass;
                    return;
                }
                queue = renderQueue;
                bool matchedAny;
                if (passInfo != null)
                {
                    firstPass = -1;
                    passCount = 0;
                    for (int p = 0; p < passInfo.Passes.Count; p++)
                    {
                        if (!passInfo.CanDraw(p) || passInfo.LightMode(p) != tag) continue;
                        firstPass = p;
                        passCount = 1;
                        break;
                    }
                    matchedAny = passCount > 0;
                }
                else
                {
                    firstPass = -1;
                    passCount = 1;
                    matchedAny = true;
                }
                hasPass = matchedAny;
                hasDisabled = passInfo != null && HasDisabledPasses && PassDisabled(tag);
                int srpPass = passInfo is { Found: true } && matchedAny ? firstPass : -1;
                if (matchedAny)
                {
                    variantKey = SrpVariantKeyForPass(srpPass, out shaderId);
                }
                else
                {
                    variantKey = 0UL;
                    shaderId = sh.GetInstanceID();
                }
                s.m_FastTag = tag;
                s.m_FastTagPassInfo = passInfo;
                s.m_FastTagVersion = s.m_Version;
                s.m_FastTagLodEpoch = lodEpoch;
                s.m_FastTagPassStamp = sh.CurrentPassKeywordsStamp;
                s.m_FastTagQueue = queue;
                s.m_FastTagShaderId = shaderId;
                s.m_FastTagFirstPass = srpPass;
                s.m_FastTagPassCount = passInfo is { Found: true } ? passCount : 1;
                s.m_FastTagVariantKey = variantKey;
                s.m_FastTagHasPass = hasPass;
                s.m_FastTagHasDisabled = hasDisabled;
                firstPass = s.m_FastTagFirstPass;
                passCount = s.m_FastTagPassCount;
                return;
            }
            queue = renderQueue;
            firstPass = -1;
            passCount = 1;
            variantKey = 0UL;
            shaderId = 0;
            hasDisabled = false;
            hasPass = true;
        }

        /// <summary>Multi-tag equivalent of <see cref="GetSingleTagDrawInfo"/> for renderer lists
        /// with one or more LightMode tags (matches <c>FrameBuilder.MatchListPasses</c> and
        /// <c>FrameBuilder.HasDisabledTagPass</c>).</summary>
        internal void GetTagListDrawInfo(List<string> tags, out int queue, out int firstPass, out int passCount,
            out ulong variantKey, out int shaderId, out bool hasDisabled, out bool hasPass)
        {
            if (tags.Count == 1)
            {
                GetSingleTagDrawInfo(tags[0], out queue, out firstPass, out passCount, out variantKey, out shaderId, out hasDisabled, out hasPass);
                return;
            }
            var s = m_State;
            if (s.m_Parent != null) Inherit();
            if (PendingEditorValidation != PendingValidation.None) ValidateDeferredEditorForDraw();
            var sh = s.m_Shader;
            queue = renderQueue;
            if (sh == null || sh.m_Destroyed)
            {
                firstPass = -1;
                passCount = 1;
                variantKey = 0UL;
                shaderId = 0;
                hasDisabled = false;
                hasPass = true;
                return;
            }
            if (sh.IsLodHidden)
            {
                firstPass = -1;
                passCount = 0;
                variantKey = 0UL;
                shaderId = sh.GetInstanceID();
                hasDisabled = false;
                hasPass = false;
                return;
            }
            var passInfo = sh.PassInfo;
            bool matchedAny;
            if (passInfo != null)
            {
                firstPass = -1;
                passCount = 0;
                ulong matchedMask = 0UL;
                List<int> matchedOverflow = null;
                int totalPasses = passInfo.Passes.Count;
                for (int m = 0; m < tags.Count; m++)
                {
                    var mode = tags[m];
                    for (int p = 0; p < totalPasses; p++)
                    {
                        if (!passInfo.CanDraw(p) || passInfo.LightMode(p) != mode) continue;
                        bool seen;
                        if (p < 64)
                        {
                            ulong bit = 1UL << p;
                            seen = (matchedMask & bit) != 0UL;
                            matchedMask |= bit;
                        }
                        else
                        {
                            matchedOverflow ??= new List<int>();
                            seen = matchedOverflow.Contains(p);
                            if (!seen) matchedOverflow.Add(p);
                        }
                        if (!seen)
                        {
                            if (firstPass < 0) firstPass = p;
                            passCount++;
                        }
                        break;
                    }
                }
                matchedAny = passCount > 0;
                bool anyDisabled = false;
                if (HasDisabledPasses)
                {
                    for (int m = 0; m < tags.Count; m++)
                    {
                        if (PassDisabled(tags[m])) { anyDisabled = true; break; }
                    }
                }
                hasDisabled = anyDisabled;
            }
            else
            {
                firstPass = -1;
                passCount = 1;
                matchedAny = true;
                hasDisabled = false;
            }
            hasPass = matchedAny;
            int srpPass = passInfo is { Found: true } && matchedAny ? firstPass : -1;
            if (matchedAny)
            {
                variantKey = SrpVariantKeyForPass(srpPass, out shaderId);
            }
            else
            {
                variantKey = 0UL;
                shaderId = sh.GetInstanceID();
            }
            firstPass = srpPass;
            passCount = passInfo is { Found: true } ? passCount : 1;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal ulong SyncFast()
        {
            var s = m_State;
            if (!s.m_Dirty && s.m_Handle != 0 && s.m_Parent == null && PendingEditorValidation == PendingValidation.None
                && s.m_LodEpoch == Shader.s_LodEpoch
                && s.m_DestroyedTextureEpoch == Texture.s_DestroyedEpoch
                && (s.m_Textures.Count == 0 || s.m_TextureSyncEpoch == Texture.s_SyncEpoch)
                && (!s.m_HasDynamicScaleTexture || (s.m_DynamicScaleW == ScalableBufferManager.widthScaleFactor && s.m_DynamicScaleH == ScalableBufferManager.heightScaleFactor)))
                return s.m_Handle;
            return Sync(profileDraw: false);
        }

        internal ulong SrpVariantKey(out int shaderId) => SrpVariantKeyForPass(-1, out shaderId);

        /// <summary>Computes a zero-allocation cached SRP Batcher pipeline-variant hash for pass
        /// <paramref name="passIndex"/> (or all keywords when <paramref name="passIndex"/> &lt; 0).
        /// When the shader's active SubShader declares pass-specific keywords, only material keywords
        /// declared by that pass are included, matching Unity's per-pass variant compilation.</summary>
        internal ulong SrpVariantKeyForPass(int passIndex, out int shaderId)
        {
            var s = m_State;
            if (s.m_Parent != null) Inherit();
            var sh = s.m_Shader;
            shaderId = sh != null ? sh.GetInstanceID() : 0;
            if (shaderId == 0)
            {
                s.m_VariantKeyVersion = s.m_Version;
                s.m_VariantShaderId = 0;
                s.m_VariantKey = 0;
                return 0;
            }
            if (passIndex < 0)
            {
                if (s.m_VariantKeyVersion == s.m_Version)
                {
                    shaderId = s.m_VariantShaderId;
                    return s.m_VariantKey;
                }
                ulong allKey = ComputeSrpVariantKeyCore(s, shaderId, null);
                s.m_VariantKeyVersion = s.m_Version;
                s.m_VariantShaderId = shaderId;
                s.m_VariantKey = allKey;
                return allKey;
            }
            int stamp = sh.CurrentPassKeywordsStamp;
            if (stamp != 0 && s.m_PassKeyVersion == s.m_Version && s.m_PassKeyStamp == stamp)
            {
                if (s.m_PassKey0 == passIndex) return s.m_PassVal0;
                if (s.m_PassKey1 == passIndex) return s.m_PassVal1;
                if (s.m_PassKey2 == passIndex) return s.m_PassVal2;
            }
            var passKws = sh.PassRelevantKeywords(passIndex, out stamp);
            ulong h = passKws == null ? SrpVariantKey(out shaderId) : ComputeSrpVariantKeyCore(s, shaderId, passKws);
            if (s.m_PassKeyVersion != s.m_Version || s.m_PassKeyStamp != stamp)
            {
                s.m_PassKeyVersion = s.m_Version;
                s.m_PassKeyStamp = stamp;
                s.m_PassKey0 = passIndex;
                s.m_PassVal0 = h;
                s.m_PassKey1 = -1;
                s.m_PassKey2 = -1;
            }
            else
            {
                s.m_PassKey2 = s.m_PassKey1;
                s.m_PassVal2 = s.m_PassVal1;
                s.m_PassKey1 = s.m_PassKey0;
                s.m_PassVal1 = s.m_PassVal0;
                s.m_PassKey0 = passIndex;
                s.m_PassVal0 = h;
            }
            return h;
        }

        static ulong ComputeSrpVariantKeyCore(MaterialState s, int shaderId, HashSet<string> passKeywords)
        {
            ulong h = 14695981039346656037UL;
            h = (h ^ (uint)shaderId) * 1099511628211UL;
            // Order-independent keyword hash (XOR + sum over per-keyword FNV-1a hashes).
            ulong kwXor = 0;
            ulong kwSum = 0;
            int kwCount = 0;
            foreach (var kw in s.m_Keywords)
            {
                if (kw == "INSTANCING_ON") continue;
                if (passKeywords != null && !passKeywords.Contains(kw)) continue;
                ulong kh = 14695981039346656037UL;
                for (int i = 0; i < kw.Length; i++)
                    kh = (kh ^ kw[i]) * 1099511628211UL;
                kwXor ^= kh;
                kwSum += kh;
                kwCount++;
            }
            h = (h ^ kwXor) * 1099511628211UL;
            h = (h ^ kwSum) * 1099511628211UL;
            h = (h ^ (uint)kwCount) * 1099511628211UL;
            // Hash common ShaderLab render-state properties so materials with differing Cull,
            // Blend, ZWrite, ZTest, Stencil, or AlphaClip states stay in distinct variant groups.
            var floats = s.m_Floats;
            var ints = s.m_Ints;
            var propIds = s_RenderStatePropIds;
            for (int i = 0; i < propIds.Length; i++)
            {
                int id = propIds[i];
                uint bits = 0;
                if (floats.TryGetValue(id, out float fv))
                    bits = (uint)BitConverter.SingleToInt32Bits(fv == 0f ? 0f : fv);
                else if (ints.TryGetValue(id, out int iv))
                    bits = (uint)iv;
                else
                    continue;
                h = (h ^ (uint)id) * 1099511628211UL;
                h = (h ^ bits) * 1099511628211UL;
            }
            // Also distinguish materials with disabled passes that could change pass selection.
            if (s.m_DisabledPasses != null && s.m_DisabledPasses.Count > 0)
                h = (h ^ (uint)s.m_DisabledPasses.Count) * 1099511628211UL;
            return h == 0 ? 1UL : h;
        }
        readonly MaterialState m_State = new MaterialState();

        internal Material ReloadWrapper() => (Material)CreateReloadWrapper();

        Shader m_Shader
        {
            get => m_State.m_Shader;
            set => m_State.m_Shader = value;
        }
        /// <summary>The shader the Editor gives a material whose shader reference does not load.</summary>
        static Shader ErrorShader => Shader.Find("Hidden/InternalErrorShader");

        /// <summary>The reference the material's data holds in place of its shader's when that
        /// names no shader that loads; null when the data holds its shader's own. A material read
        /// with a shader reference of no shader (none, a GUID of no asset, a file id of no object
        /// in a project shader or among the built-in ones) has the error shader, and a save writes
        /// the reference as read (matches the Unity 6000.0.71f1 Editor, tests/projects/missingshader
        /// material.*, save.*, saved_after.*). Not measured: a reference to an object that is not
        /// a shader (the Editor logs a failed cast wherever the shader is read), and a shader that
        /// is imported after the material loaded (the material keeps the error shader here).</summary>
        internal ObjectRef? UnresolvedShaderReference => m_State.m_UnresolvedShader;

        internal PendingValidation PendingEditorValidation
        {
            get => m_State.m_PendingEditorValidation;
            set => m_State.m_PendingEditorValidation = value;
        }
        internal int m_CustomRenderQueue { get => m_State.m_CustomRenderQueue; set => m_State.m_CustomRenderQueue = value; }
        int m_SerializedQueue { get => m_State.m_SerializedQueue; set => m_State.m_SerializedQueue = value; }

        internal MaterialSerializedProperty ModifiedSerializedProperties =>
            m_Parent != null ? m_State.m_OwnSerialized : MaterialSerializedProperty.None;

        /// <summary>The queue and flags the material's data holds: a variant that does not override a
        /// serialized property keeps its own stored value, which a SerializedObject and file save
        /// read without overwriting it with the parent's (Unity 6000.0.71f1, tests/projects/gameinterop
        /// mat.variant.* and tests/projects/scenesave material-variants).</summary>
        internal int SerializedRenderQueue =>
            m_Parent != null && (m_State.m_OwnSerialized & MaterialSerializedProperty.CustomRenderQueue) == 0 ? m_SerializedQueue : m_CustomRenderQueue;
        internal bool SerializedEnableInstancing =>
            m_Parent != null && (m_State.m_OwnSerialized & MaterialSerializedProperty.EnableInstancingVariants) == 0 ? m_State.m_SerializedInstancing : m_EnableInstancing;
        internal bool SerializedDoubleSidedGI =>
            m_Parent != null && (m_State.m_OwnSerialized & MaterialSerializedProperty.DoubleSidedGI) == 0 ? m_State.m_SerializedDoubleSidedGI : m_DoubleSidedGI;
        internal MaterialGlobalIlluminationFlags SerializedLightmapFlags =>
            m_Parent != null && (m_State.m_OwnSerialized & MaterialSerializedProperty.LightmapFlags) == 0 ? m_State.m_SerializedGIFlags : m_GIFlags;
        internal Dictionary<int, float> m_Floats { get => m_State.m_Floats; }
        internal Dictionary<int, int> m_Ints { get => m_State.m_Ints; }
        internal Dictionary<int, Vector4> m_Vectors { get => m_State.m_Vectors; }
        // Synthetic renderer copies contain property-block GPU values, already in working space.
        internal HashSet<int> m_RawBindings { get => m_State.m_RawBindings; }
        HashSet<int> m_VectorsAfterTexture { get => m_State.m_VectorsAfterTexture; }
        internal Dictionary<int, Matrix4x4> m_Matrices { get => m_State.m_Matrices; }
        internal Dictionary<int, TextureSlot> m_Textures { get => m_State.m_Textures; }
        /// <summary>Buffers by property (ComputeBuffer or GraphicsBuffer): structured buffers, and
        /// constant buffers by their cbuffer's name.</summary>
        internal Dictionary<int, object> m_Buffers { get => m_State.m_Buffers; }
        internal Dictionary<int, (int Offset, int Size)> m_ConstantBufferRanges => m_State.m_ConstantBufferRanges;
        /// <summary>Array properties: float[], Vector4[] (colors too) or Matrix4x4[].</summary>
        internal Dictionary<int, object> m_Arrays { get => m_State.m_Arrays; }
        internal HashSet<string> m_Keywords { get => m_State.m_Keywords; }
        /// <summary>Keyword names given again, and empty ones: the material keeps them as given
        /// (canonical mat.set.shaderKeywords lists an undeclared name as often as it was set). They
        /// are not drawn with: the renderer gets <see cref="m_Keywords"/> as before.</summary>
        internal List<string> m_KeywordExtras { get => m_State.m_KeywordExtras; }
        /// <summary>Names set from script: the material has them whatever its shader declares.</summary>
        internal HashSet<int> m_ScriptSet { get => m_State.m_ScriptSet; }
        /// <summary>Texture names the material has a slot for: those of the shaders it had, those
        /// saved with it (the values of other saved names are kept for a later shader, unseen).</summary>
        internal HashSet<int> m_TextureNames { get => m_State.m_TextureNames; }
        internal Dictionary<string, string> m_Tags { get => m_State.m_Tags; }
        internal ulong m_Handle
        {
            get => m_State.m_Handle;
            set
            {
                if (m_State.m_Handle != value)
                {
                    m_State.m_Handle = value;
                    m_State.m_NativeLease = Unbound.Runtime.GpuHandleLease.Update(
                        m_State.m_NativeLease, value, Unbound.Runtime.GpuHandleKind.Material);
                }
            }
        }
        internal bool m_Dirty { get => m_State.m_Dirty; set => m_State.m_Dirty = value; }
        bool m_EnableInstancing { get => m_State.m_EnableInstancing; set => m_State.m_EnableInstancing = value; }
        MaterialGlobalIlluminationFlags m_GIFlags { get => m_State.m_GIFlags; set => m_State.m_GIFlags = value; }

        static readonly int s_Color = Shader.PropertyToID("_Color");
        static readonly int s_MainTex = Shader.PropertyToID("_MainTex");

        internal Material() { }

        public Material(Shader shader)
        {
            MainThreadCheck.Check("CreateWithShader");
            if (shader == null) throw new ArgumentNullException(nameof(shader), "Creating a material requires a shader.");
            m_Name = shader.name;
            StartWith(shader);
            StartMeasuringPropertyStorage();
        }

        /// <summary>The shader a new material starts with: its default textures and its keyword
        /// drawers' keywords, and no earlier shader's defaults (see <see cref="KeepDefaultsOf"/>).
        /// Also how a model importer that picks the shader itself makes its material (measured:
        /// the legacy importer's URP Lit materials keep Lit's own _Parallax, tests/projects/modelimport).</summary>
        internal void StartWith(Shader shader)
        {
            m_Shader = shader;
            m_State.m_UnresolvedShader = null;
            m_TextureNames.Clear();
            AddTextureNames();
            shader.ImportedTextures();
            foreach (var pair in shader.m_DefaultTextures)
                if (pair.Value != null) Slot(Shader.PropertyToID(pair.Key)).Texture = pair.Value;
            TakeNonModifiableTextures();
            DrawerKeywords();
        }

        /// <summary>The shader's non-modifiable textures in the material's slots of the texture
        /// properties it declares: a new material starts with them and a loaded one takes them
        /// whatever its data held, which a save then writes (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/materialsave file.OtherLocked, file.NoLocked, file.New). A texture set
        /// from script afterwards is what the slot (and a save) holds, while GetTexture still
        /// answers the shader's (saved.SetLocked._Locked; what draws then is not measured).</summary>
        void TakeNonModifiableTextures()
        {
            if (m_Shader == null) return;
            m_Shader.ImportedTextures();
            if (m_Shader.m_NonModifiableTextures.Count == 0) return;
            foreach (var p in m_Shader.m_Properties)
                if (p.Type == ShaderPropertyType.Texture && m_Shader.NonModifiableTexture(p.Name) is Texture texture)
                {
                    var slot = Slot(Shader.PropertyToID(p.Name));
                    slot.Texture = texture;
                    slot.Unresolved = null;
                }
        }

        void AddTextureNames()
        {
            if (m_Shader == null) return;
            foreach (var p in m_Shader.m_Properties)
                if (p.Type == ShaderPropertyType.Texture) m_TextureNames.Add(Shader.PropertyToID(p.Name));
        }

        /// <summary>A new material's keywords from its shader's keyword drawers at their defaults:
        /// <c>[Toggle]</c>, <c>[ToggleOff]</c>, <c>[KeywordEnum]</c> (measured, 6000.0).</summary>
        void DrawerKeywords()
        {
            foreach (var p in m_Shader.m_Properties)
            {
                foreach (var attribute in p.Attributes)
                {
                    int open = attribute.IndexOf('(');
                    var drawer = (open < 0 ? attribute : attribute.Substring(0, open)).Trim();
                    var args = open < 0 ? "" : attribute.Substring(open + 1).TrimEnd(')').Trim();
                    float value = p.DefaultValue.x;
                    switch (drawer)
                    {
                        case "Toggle":
                            if (value != 0f) m_Keywords.Add(args.Length > 0 ? args : p.Name.ToUpperInvariant() + "_ON");
                            break;
                        case "ToggleOff":
                            if (value == 0f) m_Keywords.Add(args.Length > 0 ? args : p.Name.ToUpperInvariant() + "_OFF");
                            break;
                        case "KeywordEnum":
                        {
                            var options = args.Split(',');
                            int index = (int)value;
                            if (index >= 0 && index < options.Length)
                                m_Keywords.Add((p.Name + "_" + options[index].Trim()).ToUpperInvariant().Replace(' ', '_'));
                            break;
                        }
                    }
                }
            }
        }

        /// <summary>A copy; of a variant, a variant of the same parent with the same overrides
        /// (canonical variant.newFrom; <c>new Material(source)</c> does not copy property locks,
        /// whereas <c>Object.Instantiate</c> via <see cref="CloneObject"/> does: canonical
        /// variant.instance and tests/projects/scenesave material-variants copyOfA.lockBeforeParent).
        /// It has every setting of the source, its GI flags and double-sided GI too ("copying all
        /// properties", 6000.0), but not the names set from script that its shader does not declare
        /// (<see cref="ForgetScriptNamesOutsideShader"/>).</summary>
        public Material(Material source) : this(source, measureProfilerAllocation: true) => ForgetScriptNamesOutsideShader();

        internal Material(Material source, bool measureProfilerAllocation, bool copyLocks = false, bool pendingProfiler = false)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            source.Inherit();
            CopyFrom(source);
            m_DoubleSidedGI = source.m_DoubleSidedGI;
            m_Name = source.m_Name;
            m_Parent = source.m_Parent;
            m_Own = source.m_Own != null ? new HashSet<int>(source.m_Own) : null;
            // Object.Instantiate copies property locks (tests/projects/shaderkeywords variant.instance);
            // new Material(source) does not (tests/projects/scenesave material-variants copyOfA.lockBeforeParent).
            if (copyLocks)
            {
                m_Locked = source.m_Locked != null ? new HashSet<int>(source.m_Locked) : null;
                m_State.m_LockedSerialized = source.m_State.m_LockedSerialized;
            }
            m_State.m_OwnSerialized = source.m_State.m_OwnSerialized;
            // m_AllowLocking defaults to true on copies (measured: tests/projects/materialeditor matState/ser.copy.allowLocking).
            m_InheritQueue = source.m_InheritQueue;
            m_InheritFlags = source.m_InheritFlags;
            m_InheritKeywords = source.m_InheritKeywords;
            // The copy already has what the source inherited.
            m_InheritedVersion = source.m_InheritedVersion;
            // A plain runtime copy starts with its own declared property storage. The source's
            // appended scalar reservation does not carry over (tests/projects/materialmemory).
            if (measureProfilerAllocation)
                StartMeasuringCopiedMaterial(source, pendingProfiler);
        }

        [global::System.@ObsoleteAttribute("Creating materials from shader source string is no longer supported. Use Shader assets instead.", false)] [global::System.ComponentModel.@EditorBrowsableAttribute((global::System.ComponentModel.EditorBrowsableState)1)]
        public Material(string contents) : this(Shader.Find("Unlit/Color")) { }

        void CopyFrom(Material source)
        {
            m_Shader = source.m_Shader;
            m_State.m_UnresolvedShader = source.m_State.m_UnresolvedShader;
            // Copies share the sheet until one of them changes it.
            m_Sheet = source.m_Sheet;
            if (m_Sheet != null) m_Sheet.Shared = true;
            m_CustomRenderQueue = source.m_CustomRenderQueue;
            m_SerializedQueue = source.m_SerializedQueue;
            m_State.m_SerializedInstancing = source.m_State.m_SerializedInstancing;
            m_State.m_SerializedDoubleSidedGI = source.m_State.m_SerializedDoubleSidedGI;
            m_State.m_SerializedGIFlags = source.m_State.m_SerializedGIFlags;
            foreach (var p in source.m_Floats) m_Floats[p.Key] = p.Value;
            foreach (var p in source.m_Ints) m_Ints[p.Key] = p.Value;
            foreach (var p in source.m_Vectors) m_Vectors[p.Key] = p.Value;
            AddAll(m_VectorsAfterTexture, source.m_VectorsAfterTexture);
            foreach (var p in source.m_Matrices) m_Matrices[p.Key] = p.Value;
            foreach (var p in source.m_Textures)
            {
                // A slot this material already has is reused (ResetToCopyOf).
                if (!m_Textures.TryGetValue(p.Key, out var slot)) m_Textures[p.Key] = slot = NewSlot();
                slot.Texture = p.Value.Texture;
                slot.Unresolved = p.Value.Unresolved;
                slot.Element = p.Value.Element;
                slot.ElementBinding = p.Value.ElementBinding;
                slot.Scale = p.Value.Scale;
                slot.Offset = p.Value.Offset;
            }
            foreach (var p in source.m_Buffers) m_Buffers[p.Key] = p.Value;
            if (source.m_State.m_ConstantBufferRanges != null && source.m_State.m_ConstantBufferRanges.Count > 0)
            {
                m_State.m_ConstantBufferRanges ??= new Dictionary<int, (int, int)>();
                foreach (var p in source.m_State.m_ConstantBufferRanges)
                    m_State.m_ConstantBufferRanges[p.Key] = p.Value;
            }
            foreach (var p in source.m_Arrays)
            {
                // An array this material already has of the same type and length is reused (ResetToCopyOf).
                var from = (Array)p.Value;
                if (m_Arrays.TryGetValue(p.Key, out var mine) && mine is Array to && to.GetType() == from.GetType() && to.Length == from.Length)
                    Array.Copy(from, to, from.Length);
                else
                    m_Arrays[p.Key] = from.Clone();
            }
            foreach (var k in source.m_Keywords) m_Keywords.Add(k);
            m_KeywordExtras.AddRange(source.m_KeywordExtras);
            if (source.m_DisabledPasses == null) m_DisabledPasses = null;
            else (m_DisabledPasses ??= new DisabledPassList()).CopyFrom(source.m_DisabledPasses);
            AddAll(m_ScriptSet, source.m_ScriptSet);
            AddAll(m_RawBindings, source.m_RawBindings);
            AddAll(m_TextureNames, source.m_TextureNames);
            foreach (var t in source.m_Tags) m_Tags[t.Key] = t.Value;
            m_EnableInstancing = source.m_EnableInstancing;
            m_GIFlags = source.m_GIFlags;
            MarkChanged();
        }

        /// <summary>HashSet.UnionWith without its boxed enumerator (copies made per change of a
        /// drawn material stay free of allocations).</summary>
        static void AddAll<T>(HashSet<T> into, HashSet<T> from)
        {
            foreach (var item in from) into.Add(item);
        }

        internal Object CloneObject()
        {
            var clone = new Material(this, measureProfilerAllocation: true, copyLocks: true, pendingProfiler: true);
            clone.ForgetScriptNamesOutsideShader();
            if (clone.m_State.m_ProfilerLayoutVersion.HasValue)
                clone.m_State.m_ProfilerStorage = ProfilerStorage.Pending;
            return clone;
        }

        /// <summary>A change made through the API: also an Editor change of a material asset, which
        /// the Editor then saves (AssetDatabase.SaveAssets, its exit; measured in
        /// tests/projects/scenesave: a property set by script dirties the asset in Edit and Play mode).</summary>
        internal void MarkDirty()
        {
            MarkChanged();
            if (IsPersistentAsset) EditorHooks.Current.SetDirty(this);
        }

        /// <summary>A change of the material's state that is no edit (reading it, inheriting from its parent).</summary>
        internal static int s_AnyVersion;

        internal void MarkChanged()
        {
            m_Dirty = true;
            m_Version++;
            s_AnyVersion++;
            ObjectDispatch.Changed(this);
        }

        /// <summary>Marks a write that left the synced GPU material packet bit-identical (preserves
        /// version, asset dirtying and dispatcher notifications without forcing a redundant GPU upload).</summary>
        void MarkUnchangedGpu(bool markAssetDirty)
        {
            m_Version++;
            s_AnyVersion++;
            ObjectDispatch.Changed(this);
            if (markAssetDirty && IsPersistentAsset) EditorHooks.Current.SetDirty(this);
        }

        static bool SameMatrixBits(in Matrix4x4 a, in Matrix4x4 b) =>
            FloatBits.Same(a.m00, b.m00) && FloatBits.Same(a.m01, b.m01) && FloatBits.Same(a.m02, b.m02) && FloatBits.Same(a.m03, b.m03)
            && FloatBits.Same(a.m10, b.m10) && FloatBits.Same(a.m11, b.m11) && FloatBits.Same(a.m12, b.m12) && FloatBits.Same(a.m13, b.m13)
            && FloatBits.Same(a.m20, b.m20) && FloatBits.Same(a.m21, b.m21) && FloatBits.Same(a.m22, b.m22) && FloatBits.Same(a.m23, b.m23)
            && FloatBits.Same(a.m30, b.m30) && FloatBits.Same(a.m31, b.m31) && FloatBits.Same(a.m32, b.m32) && FloatBits.Same(a.m33, b.m33);

        /// <summary>Counts changes, for copies made from this material (property blocks).</summary>
        internal int m_Version { get => m_State.m_Version; set => m_State.m_Version = value; }

        public Shader shader
        {
            get { MainThreadCheck.Check("get_shader"); return m_Shader; }
            set
            { MainThreadCheck.Check("set_shader");
                // No shader gives the error shader, as a material whose data names none has, and
                // its data then holds no shader; any shader assigned, its own included, is the one
                // the data names (tests/projects/missingshader assign.null, saved_after.*).
                m_State.m_UnresolvedShader = value == null ? default(ObjectRef) : null;
                if (value == null) value = ErrorShader;
                if (value != m_Shader)
                {
                    KeepDefaultsOf(m_Shader);
                    ResetRenderQueue(value);
                    // The names set from script stop counting: the material then has the new
                    // shader's names, as it has for saved values (measured:
                    // tests/projects/materials scripted.*: a value set for a name the new shader
                    // lacks is unseen, also back under a shader without it, and seen with its
                    // value under one declaring it).
                    m_ScriptSet.Clear();
                    // The sheet keeps the properties of the shader it leaves (measured).
                    if (m_Sheet == null && m_Shader != null)
                    {
                        m_Sheet = new SavedSheet();
                        m_Sheet.Fill(m_Shader);
                    }
                }
                var previousShader = m_Shader;
                bool changed = value != previousShader;
                m_Shader = value;
                if (changed) RecordProfilerShaderSwap(previousShader, value);
                // A model's material owes the validation of the Editor's own editors only; a loaded
                // asset is validated by the new shader's editor as the shader is set (below).
                if (changed && PendingEditorValidation == PendingValidation.Imported && !EditorHooks.Current.MaterialUsesBuiltinEditor(value))
                    PendingEditorValidation = PendingValidation.None;
                TouchSheet();
                AddTextureNames();
                MarkDirty();
                if (changed && m_ValidateOnShaderChange) EditorHooks.Current.ValidateMaterial(this, editorsOfTheEditor: false);
            }
        }

        /// <summary>Set while a model's import makes the material: the Editor validates it with the
        /// new shader's editor as its shader is set (<see cref="Unbound.Runtime.ModelMaterialImport"/>).</summary>
        internal bool m_ValidateOnShaderChange;

        /// <summary>Set while a project's OnPostprocessMaterial has a model's material: the first
        /// access of a property value through the Material API validates the material with its
        /// shader's editor first; reading its shader, GI flags or keywords does not (matches the
        /// Unity 6000.0.71f1 Editor, tests/projects/modelimport URPHookRecord: the legacy
        /// importer's transparent URP materials end opaque). Measured for HasProperty, GetFloat
        /// and GetColor; writes, setting the shader and the typed Has* queries are not
        /// (writes and a shader change take the same path here, the Has* queries do not).</summary>
        internal bool m_ValidateOnPropertyAccess;

        void ValidateOnAccess(bool validateDeferred = true)
        {
            if (m_ValidateOnPropertyAccess)
            {
                m_ValidateOnPropertyAccess = false;
                EditorHooks.Current.ValidateMaterial(this, editorsOfTheEditor: false);
            }
            if (validateDeferred) ValidateDeferredEditor();
        }

        /// <summary>The validation the material still owes (<see cref="PendingValidation"/>), on a
        /// property value access, SetPass or a shader set.</summary>
        internal void ValidateDeferredEditor()
        {
            if (PendingEditorValidation == PendingValidation.None) return;
            PendingEditorValidation = PendingValidation.None;
            EditorHooks.Current.ValidateMaterial(this);
        }

        /// <summary>The validation a draw makes: a model's imported material's; a loaded material
        /// asset's in Edit mode only (an Edit mode render validates what it draws, a Play mode draw
        /// does not: tests/projects/graphqueue scene.*, tests/projects/urpwrites played.LitStaleDrawn,
        /// <see cref="PendingValidation.Loaded"/>).</summary>
        internal void ValidateDeferredEditorForDraw()
        {
            var pending = PendingEditorValidation;
            if (pending == PendingValidation.Imported || (pending == PendingValidation.Loaded && !Application.IsPlayingRuntime))
                ValidateDeferredEditor();
        }

        internal int QueueForDraw()
        {
            ValidateDeferredEditorForDraw();
            return renderQueue;
        }

        /// <summary>
        /// Documented (Material.renderQueue, 6000.0): "if a shader on the material is changed, the
        /// render queue resets to that of the shader itself": the override goes, the queue is then
        /// the new shader's (rawRenderQueue -1). The same page's limitation: in batch mode an SRP
        /// loads only when something first renders, which can change the selected SubShader and so
        /// the shader's queue read afterwards (Shader.renderQueue answers that; not decided here).
        /// Assigning the shader it has is no change and keeps it; a change to and from the error
        /// shader resets as well, no shader included (tests/projects/missingshader assign.unlit,
        /// assign.null_queue, assign.error_queue). Not documented, so the override stays, with a
        /// warning: a variant that takes its parent's queue (the parent's state, taken again later).
        /// </summary>
        void ResetRenderQueue(Shader next)
        {
            if (m_Parent != null && m_InheritQueue)
            {
                if (Inherited().m_CustomRenderQueue >= 0)
                    Unbound.Runtime.Stubs.Ignored("Material.shader of a variant that takes its parent's render queue",
                        "keeps the parent's queue: a shader change is not measured on variants");
                return;
            }
            if (m_CustomRenderQueue < 0) return;
            m_CustomRenderQueue = -1;
        }

        /// <summary>A material holds a value for every property of its shader from the start, so
        /// the shader it leaves keeps its defaults for names the next one declares too (measured:
        /// a model material the built-in preprocessor made Standard and URP's made Lit keeps
        /// Standard's _Parallax, tests/projects/modelimport).</summary>
        void KeepDefaultsOf(Shader shader)
        {
            if (shader == null || m_Parent != null) return;
            foreach (var p in shader.m_Properties)
            {
                int id = Shader.PropertyToID(p.Name);
                switch (p.Type)
                {
                    case ShaderPropertyType.Float:
                    case ShaderPropertyType.Range:
                        if (!m_Floats.ContainsKey(id)) m_Floats[id] = p.DefaultValue.x;
                        break;
                    case ShaderPropertyType.Int:
                        if (!m_Ints.ContainsKey(id)) m_Ints[id] = (int)p.DefaultValue.x;
                        break;
                    case ShaderPropertyType.Color:
                    case ShaderPropertyType.Vector:
                        if (!m_Vectors.ContainsKey(id)) m_Vectors[id] = p.DefaultValue;
                        break;
                }
            }
        }

        // The main colour and texture: the shader's properties marked [MainColor] and [MainTexture],
        // else _Color and _MainTex (measured, 6000.0).
        int MainColor => m_Shader != null ? m_Shader.FlaggedProperty(ShaderPropertyFlags.MainColor, s_Color) : s_Color;
        int MainTex => m_Shader != null ? m_Shader.FlaggedProperty(ShaderPropertyFlags.MainTexture, s_MainTex) : s_MainTex;

        public Color color
        {
            get { MainThreadCheck.Check("GetFirstPropertyNameIdByAttribute"); return GetColor(MainColor); }
            set { MainThreadCheck.Check("GetFirstPropertyNameIdByAttribute"); SetColor(MainColor, value); }
        }

        public Texture mainTexture
        {
            get { MainThreadCheck.Check("GetFirstPropertyNameIdByAttribute"); return GetTexture(MainTex); }
            set { MainThreadCheck.Check("GetFirstPropertyNameIdByAttribute"); SetTexture(MainTex, value); }
        }

        public Vector2 mainTextureOffset
        {
            get => GetTextureOffset(MainTex);
            set => SetTextureOffset(MainTex, value);
        }

        public Vector2 mainTextureScale
        {
            get => GetTextureScale(MainTex);
            set => SetTextureScale(MainTex, value);
        }

        public int renderQueue
        {
            get { MainThreadCheck.Check("get_renderQueue"); return Inherited().m_CustomRenderQueue >= 0 ? m_CustomRenderQueue : m_Shader != null ? m_Shader.renderQueue : 2000; }
            set
            { MainThreadCheck.Check("set_renderQueue");
                Inherit();
                if (m_CustomRenderQueue == value) return;
                m_CustomRenderQueue = value;
                m_SerializedQueue = value;
                if (m_Parent != null)
                {
                    m_State.m_OwnSerialized |= MaterialSerializedProperty.CustomRenderQueue;
                    m_InheritQueue = false;
                }
                MarkDirty();
            }
        }

        public int rawRenderQueue => Inherited().m_CustomRenderQueue;

        /// <summary>The keywords its shader declares that are on (sorted), then the names it does
        /// not declare (sorted, as often and as empty as given; canonical mat.*.shaderKeywords and
        /// saved.*). Changing the shader sorts them out again by the new shader's space. While the
        /// space is not known: every name once, sorted, as before.</summary>
        public string[] shaderKeywords
        {
            get
            { MainThreadCheck.Check("GetShaderKeywords");
                var (valid, invalid) = SerializedKeywords();
                valid.AddRange(invalid);
                return valid.ToArray();
            }
            set
            { MainThreadCheck.Check("SetShaderKeywords");
                OwnKeywords();
                StopMeasuringPropertyStorage();
                m_Keywords.Clear();
                m_KeywordExtras.Clear();
                if (value != null)
                    foreach (var k in value)
                        if (k != null && (k.Length == 0 || !m_Keywords.Add(k))) m_KeywordExtras.Add(k);
                MarkDirty();
            }
        }

        /// <summary>The keywords as the material stores them (m_ValidKeywords, m_InvalidKeywords):
        /// those its shader declares that are on, and the others, each sorted.</summary>
        internal (List<string> Valid, List<string> Invalid) SerializedKeywords()
        {
            Inherit();
            var declarations = KeywordDeclarations;
            var valid = new List<string>();
            var invalid = new List<string>();
            foreach (var k in m_Keywords)
                if (k.Length > 0) (declarations == null || declarations.IndexOf(k) >= 0 ? valid : invalid).Add(k);
            if (declarations != null)
                foreach (var k in m_KeywordExtras) if (declarations.IndexOf(k) < 0) invalid.Add(k);
            valid.Sort(StringComparer.Ordinal);
            invalid.Sort(StringComparer.Ordinal);
            return (valid, invalid);
        }

        /// <summary>The disabled passes as stored (<see cref="DisabledPassList"/>).</summary>
        internal IEnumerable<string> DisabledPassNames()
        {
            if (m_DisabledPasses == null) yield break;
            for (int i = 0; i < m_DisabledPasses.Count; i++) yield return m_DisabledPasses[i];
        }

        /// <summary>The names of the properties locked for variants.</summary>
        internal IEnumerable<string> LockedPropertyNames()
        {
            if (m_Locked == null) yield break;
            foreach (var id in m_Locked) yield return Shader.IdToName(id);
        }

        /// <summary>The shader's keyword space when it is known (null: not known, every name then
        /// counts as declared, as before declarations were read).</summary>
        internal Unbound.Runtime.ShaderDeclarations KeywordDeclarations
        {
            get
            {
                var d = m_Shader != null ? Unbound.Runtime.ShaderDeclarations.Of(m_Shader) : null;
                return d != null && d.KeywordsKnown ? d : null;
            }
        }

        /// <summary>A keyword set from script: a variant then has its own keywords (it took its
        /// parent's until now) instead of taking the parent's again later.</summary>
        void OwnKeywords()
        {
            if (m_Parent == null) return;
            Inherit();
            m_InheritKeywords = false;
        }

        // A changed flag is a change of the material: its variants and the copies made from it
        // (canvas clipping, property blocks, replacement shaders) take it again.
        public MaterialGlobalIlluminationFlags globalIlluminationFlags
        {
            get { Inherit(); return m_GIFlags; }
            set
            {
                Inherit();
                if (m_GIFlags == value) return;
                StopMeasuringPropertyStorage();
                m_GIFlags = value;
                m_State.m_SerializedGIFlags = value;
                if (m_Parent != null) m_State.m_OwnSerialized |= MaterialSerializedProperty.LightmapFlags;
                MarkDirty();
            }
        }

        public bool doubleSidedGI
        {
            get { Inherit(); return m_DoubleSidedGI; }
            set
            {
                Inherit();
                if (m_DoubleSidedGI == value) return;
                StopMeasuringPropertyStorage();
                m_DoubleSidedGI = value;
                m_State.m_SerializedDoubleSidedGI = value;
                if (m_Parent != null) m_State.m_OwnSerialized |= MaterialSerializedProperty.DoubleSidedGI;
                MarkDirty();
            }
        }
        bool m_DoubleSidedGI { get => m_State.m_DoubleSidedGI; set => m_State.m_DoubleSidedGI = value; }

        public bool enableInstancing
        {
            get { MainThreadCheck.Check("get_enableInstancing"); Inherit(); return m_EnableInstancing; }
            set
            { MainThreadCheck.Check("set_enableInstancing");
                Inherit();
                if (m_EnableInstancing == value) return;
                m_EnableInstancing = value;
                m_State.m_SerializedInstancing = value;
                if (m_Parent != null) m_State.m_OwnSerialized |= MaterialSerializedProperty.EnableInstancingVariants;
                MarkDirty();
            }
        }

        public int passCount { get { MainThreadCheck.Check("get_passCount"); return m_Shader != null ? m_Shader.passCount : 0; } }

        /// <summary>Whether the material is a variant of another (it has a parent).</summary>
        public bool isVariant => m_Parent != null;

        /// <summary>The material this one is a variant of. A variant has the parent's value for
        /// every property it does not override, also when the parent changes later (measured:
        /// tests/projects/builtinfx material.variant.*). A variant loaded from its asset overrides
        /// the properties it saves; one made a variant from script those whose values differ from
        /// the parent's then (canonical tests/projects/shaderkeywords variant.script); either
        /// overrides the properties set from script afterwards. Differing queue and flags are
        /// recorded as overrides while matching ones inherit from the parent; keywords stay the
        /// variant's own (tests/projects/gameinterop mat.variant.*, tests/projects/scenesave
        /// material-variants).</summary>
        public Material parent
        {
            get => m_Parent;
            set
            {
                if (m_Parent != null) Inherit();
                var oldParent = m_Parent;
                var nextParent = value == this ? null : value;
                if (oldParent == nextParent) return;
                if (nextParent == null)
                {
                    // Flattening keeps this variant's own overrides plus its ancestor chain's saved
                    // sheet (including non-shader entries) and all current shader properties, while
                    // dropping any stale entries from reverted overrides or earlier parents
                    // (matches the Unity 6000.0.71f1 Editor, tests/projects/scenesave material-variants).
                    bool hasAnySheet = m_Sheet != null;
                    if (!hasAnySheet)
                        foreach (var a in Ancestors())
                            if (a.m_Sheet != null) { hasAnySheet = true; break; }
                    if (hasAnySheet)
                    {
                        var flattened = new SavedSheet();
                        CollectEffectiveSheet(flattened, new HashSet<Material>(ReferenceEqualityComparer.Instance));
                        flattened.Fill(m_Shader);
                        m_Sheet = flattened;
                    }
                    m_Parent = null;
                    m_Own = null;
                    m_State.m_OwnSerialized = MaterialSerializedProperty.None;
                    m_InheritQueue = m_InheritFlags = m_InheritKeywords = false;
                    m_SerializedQueue = m_CustomRenderQueue;
                    m_State.m_SerializedInstancing = m_EnableInstancing;
                    m_State.m_SerializedDoubleSidedGI = m_DoubleSidedGI;
                    m_State.m_SerializedGIFlags = m_GIFlags;
                }
                else if (oldParent == null)
                {
                    m_Parent = nextParent;
                    ClearProfilerPropertyStorage();
                    m_Own = Differences(nextParent);
                    PruneSheetTo(m_Own);
                    m_State.m_OwnSerialized = SerializedDifferences(nextParent);
                    if ((m_State.m_OwnSerialized & MaterialSerializedProperty.CustomRenderQueue) == 0) m_SerializedQueue = -1;
                    if ((m_State.m_OwnSerialized & MaterialSerializedProperty.EnableInstancingVariants) == 0) m_State.m_SerializedInstancing = false;
                    if ((m_State.m_OwnSerialized & MaterialSerializedProperty.DoubleSidedGI) == 0) m_State.m_SerializedDoubleSidedGI = false;
                    if ((m_State.m_OwnSerialized & MaterialSerializedProperty.LightmapFlags) == 0) m_State.m_SerializedGIFlags = MaterialGlobalIlluminationFlags.EmissiveIsBlack;
                    // Differences already flagged overridden queue/flags in m_OwnSerialized; unoverridden
                    // ones inherit live from the parent (also across SerializedObject apply and reparent).
                    m_InheritQueue = (m_State.m_OwnSerialized & MaterialSerializedProperty.CustomRenderQueue) == 0;
                    m_InheritFlags = true;
                    m_InheritKeywords = false;
                }
                else
                {
                    // Reparenting an existing variant keeps its override set, m_Sheet, and m_ModifiedSerializedProperties
                    // (matches the Unity 6000.0.71f1 Editor, tests/projects/scenesave material-variants).
                    m_Parent = nextParent;
                    ClearProfilerPropertyStorage();
                }
                m_InheritedVersion = -1;
                MarkDirty();
            }
        }

        void PruneSheetTo(HashSet<int> keep)
        {
            var sheet = m_Sheet;
            if (sheet == null) return;
            if (keep == null || keep.Count == 0)
            {
                m_Sheet = null;
                return;
            }
            var pruned = new SavedSheet();
            bool any = false;
            for (int k = 1; k <= 4; k++)
            {
                var src = sheet.List((SheetKind)k);
                var dst = pruned.List((SheetKind)k);
                foreach (var id in src)
                    if (keep.Contains(id)) { dst.Add(id); any = true; }
            }
            m_Sheet = any ? pruned : null;
        }

        void RemoveFromSheet(int nameID)
        {
            var sheet = m_Sheet;
            if (sheet == null) return;
            bool found = false;
            for (int k = 1; k <= 4; k++)
                if (sheet.List((SheetKind)k).Contains(nameID)) { found = true; break; }
            if (!found) return;
            if (sheet.Shared) m_Sheet = sheet = sheet.Clone();
            for (int k = 1; k <= 4; k++) sheet.List((SheetKind)k).Remove(nameID);
            sheet.FilledFor = null;
        }

        void CollectEffectiveSheet(SavedSheet target, HashSet<Material> seen)
        {
            if (!seen.Add(this)) return;
            if (m_Parent != null && m_Own != null)
            {
                m_Parent.CollectEffectiveSheet(target, seen);
                if (m_Sheet != null)
                {
                    for (int k = 1; k <= 4; k++)
                    {
                        var dst = target.List((SheetKind)k);
                        foreach (var id in m_Sheet.List((SheetKind)k))
                            if (m_Own.Contains(id)) dst.Add(id);
                    }
                }
            }
            else if (m_Sheet != null)
            {
                for (int k = 1; k <= 4; k++)
                    AddAll(target.List((SheetKind)k), m_Sheet.List((SheetKind)k));
            }
        }

        MaterialSerializedProperty SerializedDifferences(Material other)
        {
            other.Inherit();
            var diff = MaterialSerializedProperty.None;
            if (m_CustomRenderQueue != other.m_CustomRenderQueue) diff |= MaterialSerializedProperty.CustomRenderQueue;
            if (m_GIFlags != other.m_GIFlags) diff |= MaterialSerializedProperty.LightmapFlags;
            if (m_EnableInstancing != other.m_EnableInstancing) diff |= MaterialSerializedProperty.EnableInstancingVariants;
            if (m_DoubleSidedGI != other.m_DoubleSidedGI) diff |= MaterialSerializedProperty.DoubleSidedGI;
            return diff;
        }

        /// <summary>The properties whose values differ from another material's (a value a material
        /// does not hold is its shader's default).</summary>
        HashSet<int> Differences(Material other)
        {
            other.Inherit();
            var differ = new HashSet<int>();
            void Compare<T>(Dictionary<int, T> mine, Dictionary<int, T> theirs, Func<Material, int, T> fallback)
            {
                var ids = new HashSet<int>(mine.Keys);
                ids.UnionWith(theirs.Keys);
                foreach (var id in ids)
                {
                    var a = mine.TryGetValue(id, out var x) ? x : fallback(this, id);
                    var b = theirs.TryGetValue(id, out var y) ? y : fallback(other, id);
                    if (!EqualityComparer<T>.Default.Equals(a, b)) differ.Add(id);
                }
            }
            Vector4 Default(Material m, int id) => m.m_Shader?.PropertyById(id)?.DefaultValue ?? Vector4.zero;
            Compare(m_Floats, other.m_Floats, (m, id) => Default(m, id).x);
            Compare(m_Ints, other.m_Ints, (m, id) => (int)Default(m, id).x);
            Compare(m_Vectors, other.m_Vectors, Default);
            Compare(m_Matrices, other.m_Matrices, (m, id) => Matrix4x4.zero);
            var textures = new HashSet<int>(m_Textures.Keys);
            textures.UnionWith(other.m_Textures.Keys);
            foreach (var id in textures)
            {
                m_Textures.TryGetValue(id, out var a);
                other.m_Textures.TryGetValue(id, out var b);
                if ((a?.Texture) != (b?.Texture) || (a?.Scale ?? Vector2.one) != (b?.Scale ?? Vector2.one)
                    || (a?.Offset ?? Vector2.zero) != (b?.Offset ?? Vector2.zero))
                    differ.Add(id);
            }
            return differ;
        }

        Material m_Parent { get => m_State.m_Parent; set => m_State.m_Parent = value; }
        /// <summary>The properties a variant overrides (null when it is not one).</summary>
        HashSet<int> m_Own { get => m_State.m_Own; set => m_State.m_Own = value; }
        /// <summary>The properties it locks for its variants (m_LockedProperties).</summary>
        HashSet<int> m_Locked { get => m_State.m_Locked; set => m_State.m_Locked = value; }
        bool m_InheritQueue { get => m_State.m_InheritQueue; set => m_State.m_InheritQueue = value; }
        bool m_InheritFlags { get => m_State.m_InheritFlags; set => m_State.m_InheritFlags = value; }
        bool m_InheritKeywords { get => m_State.m_InheritKeywords; set => m_State.m_InheritKeywords = value; }
        int m_InheritedVersion { get => m_State.m_InheritedVersion; set => m_State.m_InheritedVersion = value; }
        bool m_Inheriting { get => m_State.m_Inheriting; set => m_State.m_Inheriting = value; }

        /// <summary>A property set from script; a variant then overrides it.</summary>
        void ScriptSet(int nameID)
        {
            m_ScriptSet.Add(nameID);
            if (m_Parent != null) m_Own?.Add(nameID);
        }

        /// <summary>A texture, its scale or its offset set from script: a texture property of the
        /// material, whose _ST, _TexelSize and _HDR names get their ids with it (the Editor lists them
        /// in that place among the vectors: tests/projects/materialnames set.names.Vector).</summary>
        void ScriptSetTexture(int nameID)
        {
            if (!m_ScriptSet.Contains(nameID)) Shader.TextureCompanionIds(nameID);
            ScriptSet(nameID);
        }

        /// <summary>A texture's scale or offset set from script (tests/projects/materialnames
        /// set.get._Sc, set.get._Of); a variant then overrides it.</summary>
        void ScriptSetScaleOffset(int nameID)
        {
            if (Compat.MaterialScriptNamesMeasured) ScriptSetTexture(nameID);
            else m_Own?.Add(nameID);
        }

        // Cyclic variant chains are unsupported. Fail explicitly instead of hanging an API call.
        IEnumerable<Material> Ancestors()
        {
            var seen = new HashSet<Material> { this };
            for (var p = m_Parent; p != null; p = p.m_Parent)
            {
                if (!seen.Add(p)) throw new InvalidOperationException("Material parent chain contains a cycle.");
                yield return p;
            }
        }

        public bool IsChildOf(Material ancestor)
        {
            if (ancestor == null) return false;
            foreach (var p in Ancestors())
                if (p == ancestor) return true;
            return false;
        }

        /// <summary>Whether the variant overrides the property; not when an ancestor locks it
        /// (canonical variant.grand.IsPropertyOverriden(_Color), saved but locked by its parent).</summary>
        public bool IsPropertyOverriden(int nameID) =>
            m_Parent != null && m_Own != null && m_Own.Contains(nameID) && !IsPropertyLockedByAncestor(nameID);

        public bool IsPropertyOverriden(string name) => IsPropertyOverriden(Shader.PropertyToID(name));

        public bool IsPropertyLocked(int nameID) => m_Locked != null && m_Locked.Contains(nameID);

        /// <summary>Whether the material locks any of its properties for its variants.</summary>
        internal bool HasLockedProperties => m_Locked is { Count: > 0 };

        public bool IsPropertyLocked(string name) => IsPropertyLocked(Shader.PropertyToID(name));

        /// <summary>Whether a parent, or its parent, locks the property.</summary>
        public bool IsPropertyLockedByAncestor(int nameID)
        {
            foreach (var p in Ancestors())
                if (p.IsPropertyLocked(nameID)) return true;
            return false;
        }

        public bool IsPropertyLockedByAncestor(string name) => IsPropertyLockedByAncestor(Shader.PropertyToID(name));

        /// <summary>Locks or unlocks a property for its variants. A lock does not undo a value a
        /// variant has (canonical variant.revert.set: a set of a property an ancestor locks takes
        /// effect on the variant).</summary>
        public void SetPropertyLock(int nameID, bool value)
        {
            bool changed;
            if (value)
            {
                changed = (m_Locked ??= new HashSet<int>()).Add(nameID);
                if (changed) StopMeasuringPropertyStorage();
            }
            else changed = m_Locked != null && m_Locked.Remove(nameID);
            if (changed) MarkDirty();
        }

        public void SetPropertyLock(string name, bool value) => SetPropertyLock(Shader.PropertyToID(name), value);

        /// <summary>Takes the parent's value for the property again (canonical variant.revert.value:
        /// the render queue stays).</summary>
        public void RevertPropertyOverride(int nameID)
        {
            if (m_Parent == null || m_Own == null || !m_Own.Remove(nameID)) return;
            ClearProfilerPropertyStorage();
            RemoveFromSheet(nameID);
            m_ScriptSet.Remove(nameID);
            m_InheritedVersion = -1;
            Inherit();
            MarkDirty();
        }

        public void RevertPropertyOverride(string name) => RevertPropertyOverride(Shader.PropertyToID(name));

        /// <summary>Takes the parent's values, render queue and flags again (canonical
        /// variant.revert.all and tests/projects/scenesave material-variants richRevertAll.*:
        /// keywords and serialized backup fields stay as set).</summary>
        public void RevertAllPropertyOverrides()
        {
            if (m_Parent == null || m_Own == null) return;
            bool hadOverrides = m_Own.Count > 0 || m_State.m_OwnSerialized != MaterialSerializedProperty.None;
            foreach (var id in m_Own) m_ScriptSet.Remove(id);
            m_Own.Clear();
            m_Sheet = null;
            m_State.m_OwnSerialized = MaterialSerializedProperty.None;
            m_InheritQueue = m_InheritFlags = true;
            m_InheritedVersion = -1;
            if (hadOverrides) ClearProfilerPropertyStorage();
            Inherit();
            MarkDirty();
        }

        internal bool m_AllowLockingValue => m_State.m_AllowLocking;

        internal bool allowLocking
        {
            [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
            get
            {
                if (!Compat.EditorMaterialEditorMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.Material.allowLocking");
                    return default;
                }
                return m_State.m_AllowLocking;
            }
            [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
            set
            {
                if (!Compat.EditorMaterialEditorMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.Material.allowLocking");
                    return;
                }
                m_State.m_AllowLocking = value;
            }
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        internal void GetPropertyState(int nameID, out bool isOverriden, out bool isLockedInChildren, out bool isLockedByAncestor)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                isOverriden = isLockedInChildren = isLockedByAncestor = default;
                Stubs.NotImplemented("UnityEngine.Material.GetPropertyState");
                return;
            }
            isLockedInChildren = IsPropertyLocked(nameID);
            isLockedByAncestor = IsPropertyLockedByAncestor(nameID);
            isOverriden = IsPropertyOverriden(nameID);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        internal void GetPropertyState(MaterialSerializedProperty propertyName, out bool isOverriden, out bool isLockedInChildren, out bool isLockedByAncestor)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                isOverriden = isLockedInChildren = isLockedByAncestor = default;
                Stubs.NotImplemented("UnityEngine.Material.GetPropertyState");
                return;
            }
            isLockedInChildren = (m_State.m_LockedSerialized & propertyName) != 0;
            bool ancestorLocked = false;
            foreach (var p in Ancestors())
            {
                if ((p.m_State.m_LockedSerialized & propertyName) != 0)
                {
                    ancestorLocked = true;
                    break;
                }
            }
            isLockedByAncestor = ancestorLocked;
            isOverriden = m_Parent != null && (m_State.m_OwnSerialized & propertyName) != 0 && !ancestorLocked;
        }

        /// <summary>A variant takes its parent's values for what it does not override.</summary>
        internal void Inherit()
        {
            var parent = m_Parent;
            if (parent == null || m_Own == null || m_Inheriting) return;
            m_Inheriting = true;
            try
            {
                parent.Inherit();
                if (m_InheritedVersion == parent.m_Version) return;
                m_InheritedVersion = parent.m_Version;
                bool Own(int id) => m_Own.Contains(id);
                RemoveStaleInherited(m_Floats, parent.m_Floats, m_Own);
                RemoveStaleInherited(m_Ints, parent.m_Ints, m_Own);
                RemoveStaleInherited(m_Vectors, parent.m_Vectors, m_Own);
                RemoveStaleInherited(m_Matrices, parent.m_Matrices, m_Own);
                RemoveStaleInheritedTextures(parent.m_Textures, m_Own);
                foreach (var p in parent.m_Floats) if (!Own(p.Key)) m_Floats[p.Key] = p.Value;
                foreach (var p in parent.m_Ints) if (!Own(p.Key)) m_Ints[p.Key] = p.Value;
                foreach (var p in parent.m_Vectors) if (!Own(p.Key)) m_Vectors[p.Key] = p.Value;
                foreach (var p in parent.m_Matrices) if (!Own(p.Key)) m_Matrices[p.Key] = p.Value;
                foreach (var p in parent.m_Textures)
                    if (!Own(p.Key)) m_Textures[p.Key] = new TextureSlot { Texture = p.Value.Texture, Unresolved = p.Value.Unresolved, Element = p.Value.Element, ElementBinding = p.Value.ElementBinding, Scale = p.Value.Scale, Offset = p.Value.Offset };
                m_TextureNames.UnionWith(parent.m_TextureNames);
                if (m_InheritKeywords)
                {
                    m_Keywords.Clear();
                    m_Keywords.UnionWith(parent.m_Keywords);
                    m_KeywordExtras.Clear();
                    m_KeywordExtras.AddRange(parent.m_KeywordExtras);
                }
                if (m_InheritQueue && (m_State.m_OwnSerialized & MaterialSerializedProperty.CustomRenderQueue) == 0)
                    m_CustomRenderQueue = parent.m_CustomRenderQueue;
                if (m_InheritFlags)
                {
                    if ((m_State.m_OwnSerialized & MaterialSerializedProperty.EnableInstancingVariants) == 0)
                        m_EnableInstancing = parent.m_EnableInstancing;
                    if ((m_State.m_OwnSerialized & MaterialSerializedProperty.DoubleSidedGI) == 0)
                        m_DoubleSidedGI = parent.m_DoubleSidedGI;
                    if ((m_State.m_OwnSerialized & MaterialSerializedProperty.LightmapFlags) == 0)
                        m_GIFlags = parent.m_GIFlags;
                }
                MarkChanged();
            }
            finally { m_Inheriting = false; }
        }

        static void RemoveStaleInherited<T>(Dictionary<int, T> mine, Dictionary<int, T> theirs, HashSet<int> own)
        {
            List<int> remove = null;
            foreach (var k in mine.Keys)
                if (!own.Contains(k) && !theirs.ContainsKey(k)) (remove ??= new List<int>()).Add(k);
            if (remove != null) foreach (var k in remove) mine.Remove(k);
        }

        void RemoveStaleInheritedTextures(Dictionary<int, TextureSlot> theirs, HashSet<int> own)
        {
            List<int> remove = null;
            foreach (var p in m_Textures)
                if (!own.Contains(p.Key) && !theirs.ContainsKey(p.Key)) (remove ??= new List<int>()).Add(p.Key);
            if (remove == null) return;
            foreach (var k in remove)
            {
                var slot = m_Textures[k];
                slot.Texture = null;
                (m_State.m_SpareSlots ??= new List<TextureSlot>()).Add(slot);
                m_Textures.Remove(k);
            }
        }

        // ------------------------------------------------------------------ keywords

        public void EnableKeyword(string keyword)
        {
            MainThreadCheck.Check("EnableKeyword");
            OwnKeywords();
            if (m_Keywords.Add(keyword))
            {
                RecordProfilerEnableKeyword(keyword);
                MarkDirty();
            }
        }

        public void DisableKeyword(string keyword)
        {
            OwnKeywords();
            if (m_Keywords.Remove(keyword))
            {
                RecordProfilerDisableKeyword(keyword);
                MarkDirty();
            }
        }

        /// <summary>Whether a keyword its shader declares is on: a name a known space does not
        /// declare is not, even when set (canonical mat.IsKeywordEnabled(NOT_DECLARED),
        /// saved.IsKeywordEnabled(STALE_KW)).</summary>
        public bool IsKeywordEnabled(string keyword)
        {
            if (!Inherited().m_Keywords.Contains(keyword)) return false;
            var declarations = KeywordDeclarations;
            return declarations == null || declarations.IndexOf(keyword) >= 0;
        }

        Material Inherited()
        {
            Inherit();
            return this;
        }

        /// <summary>The LightMode tags of passes disabled on this material, compared
        /// case-insensitively (measured: tests/projects/builtinrp passes.*): the renderer skips
        /// them (built-in forward, shadow caster and depth passes, renderer lists).</summary>
        DisabledPassList m_DisabledPasses { get => m_State.m_DisabledPasses; set => m_State.m_DisabledPasses = value; }

        internal bool HasDisabledPasses => m_DisabledPasses != null && m_DisabledPasses.Count > 0;

        /// <summary>Whether passes with this LightMode are disabled on the material.</summary>
        internal bool PassDisabled(string lightMode) => m_DisabledPasses != null && lightMode != null && m_DisabledPasses.Contains(lightMode);

        public void SetShaderPassEnabled(string passName, bool enabled)
        {
            if (passName == null) return;
            bool changed = enabled
                ? m_DisabledPasses != null && m_DisabledPasses.Remove(passName)
                : (m_DisabledPasses ??= new DisabledPassList()).Add(passName);
            // GPU-driven rendering keeps whether the motion vectors pass is enabled.
            if (changed)
            {
                RecordProfilerPassToggle(passName, enabled);
                MarkChanged();
            }
        }

        public bool GetShaderPassEnabled(string passName) => passName == null || m_DisabledPasses == null || !m_DisabledPasses.Contains(passName);

        /// <summary>
        /// The pass names of a shader whose LOD limit leaves no SubShader in reach
        /// (<see cref="Shader.IsLodHidden"/>: the renderer draws none, its pass list is the
        /// error shader's): those of the SubShader <see cref="passCount"/> counts
        /// (<see cref="Shader.ActivePassNames"/>; canonical tests/projects/shaderpasscount
        /// case.global25.*.mat.findPass: the first SubShader's passes are found). Null while the
        /// renderer draws a SubShader: pass indices are then the renderer's, including slots
        /// for generated surface passes whose programs are not supported yet.
        /// </summary>
        List<string> HiddenPassNames(string api) =>
            m_Shader != null && m_Shader.IsLodHidden ? m_Shader.ActivePassNames(api) : null;

        static string FormatPassName(string name, int pass, bool formatUnnamed) =>
            formatUnnamed && name.Length == 0
                ? "<Unnamed Pass " + pass.ToString(System.Globalization.CultureInfo.InvariantCulture) + ">"
                : name;

        static bool MatchesPassName(string name, int pass, bool formatUnnamed, string passName)
        {
            if (name.Length > 0)
                return string.Equals(name, passName, StringComparison.OrdinalIgnoreCase);
            if (!formatUnnamed)
                return false;
            const string prefix = "<Unnamed Pass ";
            if (passName.Length <= prefix.Length + 1
                || !passName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                || passName[passName.Length - 1] != '>')
                return false;
            var digits = passName.AsSpan(prefix.Length, passName.Length - prefix.Length - 1);
            if (digits.Length > 1 && digits[0] == '0')
                return false;
            return int.TryParse(digits, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int parsed) && parsed == pass;
        }

        /// <summary>A pass's name; empty out of range. On Unity 6000.0 an in-range unnamed pass
        /// formats as <c>&lt;Unnamed Pass N&gt;</c> (tests/projects/shadersubselection
        /// `excluded.ExclNoFall.passName0`), and when the renderer did not select a matching
        /// SubShader (for pipeline, LOD or device exclusion) pass names answer from the declared
        /// active SubShader.</summary>
        public string GetPassName(int pass)
        {
            bool measured = Unbound.Runtime.Compat.ShaderSubShaderSelectionMeasured;
            if (HiddenPassNames("Material.GetPassName") is { } names)
                return pass >= 0 && pass < names.Count ? FormatPassName(names[pass], pass, measured) : "";
            var info = Unbound.Runtime.ShaderPassInfo.Of(m_Shader);
            if (info != null)
            {
                if (measured && !info.Found && m_Shader?.ActivePassNames("Material.GetPassName", allowRenderPipeline: true) is { } activeNames)
                    return pass >= 0 && pass < activeNames.Count ? FormatPassName(activeNames[pass], pass, true) : "";
                return pass >= 0 && pass < info.Passes.Count ? FormatPassName(info.Passes[pass].Name, pass, measured && info.Found) : "";
            }
            if (m_Shader?.ActivePassNames("Material.GetPassName", allowRenderPipeline: true) is { } declared)
                return pass >= 0 && pass < declared.Count ? FormatPassName(declared[pass], pass, measured) : "";
            return "";
        }

        /// <summary>The first pass of that name, compared case-insensitively as Unity does; -1
        /// when there is none. On Unity 6000.0 an unnamed pass matches its formatted
        /// <c>&lt;Unnamed Pass N&gt;</c> name as returned by <see cref="GetPassName"/>.</summary>
        public int FindPass(string passName)
        {
            if (string.IsNullOrEmpty(passName)) return -1;
            bool measured = Unbound.Runtime.Compat.ShaderSubShaderSelectionMeasured;
            if (HiddenPassNames("Material.FindPass") is { } names)
            {
                for (int i = 0; i < names.Count; i++)
                    if (MatchesPassName(names[i], i, measured, passName)) return i;
                return -1;
            }
            var info = Unbound.Runtime.ShaderPassInfo.Of(m_Shader);
            if (info != null)
            {
                if (measured && !info.Found
                    && m_Shader?.ActivePassNames("Material.FindPass", allowRenderPipeline: true) is { } activeNames)
                {
                    for (int i = 0; i < activeNames.Count; i++)
                        if (MatchesPassName(activeNames[i], i, true, passName)) return i;
                    return -1;
                }
                bool formatUnnamed = measured && info.Found;
                for (int i = 0; i < info.Passes.Count; i++)
                    if (MatchesPassName(info.Passes[i].Name, i, formatUnnamed, passName)) return i;
                return -1;
            }
            if (m_Shader?.ActivePassNames("Material.FindPass", allowRenderPipeline: true) is { } declared)
            {
                for (int i = 0; i < declared.Count; i++)
                    if (MatchesPassName(declared[i], i, measured, passName)) return i;
            }
            return -1;
        }

        public void SetOverrideTag(string tag, string val)
        {
            if (string.IsNullOrEmpty(val)) m_Tags.Remove(tag);
            else m_Tags[tag] = val;
        }

        /// <summary>
        /// A tag: the material's override, else its shader's. Without fallbacks, the tag of the
        /// SubShader the shader's queries answer from (<see cref="Shader.ActiveSubShader"/>: also
        /// a Fallback's, the first SubShader when none is in reach). With them, the first
        /// SubShader carrying the tag among the shader's own then its Fallback chain's, in
        /// order and whatever its LOD or RenderPipeline tag (canonical
        /// tests/projects/shaderpasscount case.*.mat.subTag / mat.subTagFallbacks: SubShader 0's
        /// tag under every limit, a pipeline-tagged one included; tests/projects/graphicsgaps
        /// select.*.tag / tagFallbacks under URP and other pipeline tags). The renderer's drawn
        /// SubShader while the declarations or, without fallbacks, the selection are unknown.
        /// </summary>
        public string GetTag(string tag, bool searchFallbacks, string defaultValue)
        {
            if (m_Tags.TryGetValue(tag, out var value)) return value;
            if (m_Shader != null && tag != null)
            {
                if (!searchFallbacks)
                {
                    if (m_Shader.ActiveSubShader("Material.GetTag", "follows the renderer's SubShader") is { } active)
                        return Unbound.Runtime.ShaderDeclarations.Tag(active.Tags, tag) ?? defaultValue;
                }
                else
                {
                    var d = Unbound.Runtime.ShaderDeclarations.Of(m_Shader);
                    if (d.SubShadersKnown && d.SubShaders.Count > 0)
                    {
                        foreach (var sub in d.SubShaders)
                            if (Unbound.Runtime.ShaderDeclarations.Tag(sub.Tags, tag) is { } found) return found;
                        return defaultValue;
                    }
                }
            }
            var info = Unbound.Runtime.ShaderPassInfo.Of(m_Shader);
            if (info != null)
            {
                if ((searchFallbacks || info.DrawnShader == m_Shader.SourceName) && info.Tags.TryGetValue(tag, out var shaderValue)) return shaderValue;
                return defaultValue;
            }
            return tag == "RenderType" ? (renderQueue >= 2500 ? "Transparent" : "Opaque") : defaultValue;
        }

        public string GetTag(string tag, bool searchFallbacks) => GetTag(tag, searchFallbacks, "");

        /// <summary>A tag of the SubShader the renderer draws (an override tag first), null
        /// without it: what renderer lists match their per-tag state blocks by, read without the
        /// public query's bookkeeping.</summary>
        internal string DrawnSubShaderTag(string tag)
        {
            if (m_Tags.TryGetValue(tag, out var value)) return value;
            var info = m_Shader != null ? Unbound.Runtime.ShaderPassInfo.Of(m_Shader) : null;
            return info != null && info.DrawnShader == m_Shader.SourceName && info.Tags.TryGetValue(tag, out var drawn) ? drawn : null;
        }

        /// <summary>Silent render queue lookup checking custom queue, cached active SubShader Queue
        /// tag, resolved pass-info Queue tag, and fallback shader queue without emitting stub
        /// warnings or allocating on steady-state frames.</summary>
        internal int SilentRenderQueue()
        {
            int custom = Inherited().m_CustomRenderQueue;
            if (custom >= 0) return custom;
            if (m_Shader == null) return 2000;
            if (m_Shader.SilentSelectedQueue() is int selected) return selected;
            var info = Unbound.Runtime.ShaderPassInfo.Of(m_Shader);
            if (info != null && info.Tags.TryGetValue("Queue", out var infoTag) && !string.IsNullOrEmpty(infoTag))
                return Unbound.Runtime.ShaderLab.QueueTag(infoTag);
            return m_Shader.m_RenderQueue >= 0 ? m_Shader.m_RenderQueue : 2000;
        }

        /// <summary>Silent SubShader tag lookup checking material tag overrides, declared active
        /// SubShader tags, and resolved pass-info tags without emitting stub warnings.</summary>
        internal string SilentSubShaderTag(string tag)
        {
            if (m_Tags.TryGetValue(tag, out var value)) return value;
            if (m_Shader != null)
            {
                var active = m_Shader.ActiveSubShader(null, null);
                if (active == null)
                {
                    var decl = Unbound.Runtime.ShaderDeclarations.Of(m_Shader);
                    if (decl.SubShadersKnown && decl.SubShaders.Count > 0)
                    {
                        var first = decl.SubShaders[0];
                        if (first.Lod == null
                            && Unbound.Runtime.ShaderDeclarations.RunsUnder(
                                Unbound.Runtime.ShaderDeclarations.Tag(first.Tags, "RenderPipeline"), Shader.globalRenderPipeline))
                            active = first;
                    }
                }
                if (active != null && Unbound.Runtime.ShaderDeclarations.Tag(active.Tags, tag) is { } declValue)
                    return declValue;
                var info = Unbound.Runtime.ShaderPassInfo.Of(m_Shader);
                if (info != null && info.DrawnShader == m_Shader.SourceName && info.Tags.TryGetValue(tag, out var drawn))
                    return drawn;
            }
            return null;
        }

        /// <summary>Activates a pass for GL drawing and Graphics.DrawMeshNow.</summary>
        public bool SetPass(int pass)
        {
            ValidateDeferredEditor();
            ObserveProfilerPass(pass, useActivePipeline: true);
            Unbound.Runtime.Immediate.PassMaterial = this;
            Unbound.Runtime.Immediate.PassIndex = pass;
            return true;
        }

        // ------------------------------------------------------------------ properties

        public bool HasProperty(string name) => HasProperty(Shader.PropertyToID(name));

        // A material has the properties its shader declares and the ones set from script; values
        // saved for other names stay unseen (measured, 6000.0, tests/projects/materials).
        public bool HasProperty(int nameID)
        {
            MainThreadCheck.Check("HasProperty");
            ValidateOnAccess();
            return Declared(nameID) != null || m_ScriptSet.Contains(nameID) || ScaleOffsetOf(nameID, out _);
        }

        ShaderPropertyType? Declared(int nameID)
        {
            RealizeProfilerPropertyStorage();
            return m_Shader?.PropertyById(nameID)?.Type;
        }

        bool SetFromScript<T>(int nameID, Dictionary<int, T> values) => m_ScriptSet.Contains(nameID) && values.ContainsKey(nameID);

        bool IsFloat(int nameID)
        {
            ValidateDeferredEditor();
            return Declared(nameID) is ShaderPropertyType.Float or ShaderPropertyType.Range || SetFromScript(nameID, m_Floats)
                || ScriptSetArray(nameID) is float[];
        }
        bool IsInteger(int nameID)
        {
            ValidateDeferredEditor();
            return Declared(nameID) == ShaderPropertyType.Int || SetFromScript(nameID, m_Ints);
        }
        bool IsVector(int nameID)
        {
            ValidateDeferredEditor();
            return Declared(nameID) is ShaderPropertyType.Color or ShaderPropertyType.Vector
                || SetFromScript(nameID, m_Vectors) || ScaleOffsetOf(nameID, out _) || ScriptSetArray(nameID) is Vector4[];
        }
        bool IsTexture(int nameID)
        {
            ValidateDeferredEditor();
            return Declared(nameID) == ShaderPropertyType.Texture || SetFromScript(nameID, m_Textures);
        }
        bool IsMatrix(int nameID)
        {
            ValidateDeferredEditor();
            RealizeProfilerPropertyStorage();
            return SetFromScript(nameID, m_Matrices) || ScriptSetArray(nameID) is Matrix4x4[];
        }

        /// <summary>An array set from script is a property of its element's kind, whose getter
        /// reads its first element (matches the Unity 6000.0.71f1 Editor, tests/projects/materialnames
        /// set.has._Fa, set.get._Va).</summary>
        object ScriptSetArray(int nameID) =>
            m_Arrays.Count == 0 || !m_ScriptSet.Contains(nameID) || !Compat.MaterialScriptNamesMeasured ? null : ScriptArray(nameID);
        /// <summary>Texture getters read every slot the material has, saved for another shader too.</summary>
        bool HasTextureSlot(int nameID) => IsTexture(nameID) || m_Textures.ContainsKey(nameID) || m_TextureNames.Contains(nameID);

        /// <summary>What a getter logs for a name the material does not have (it returns the default):
        /// nothing under the error shader (tests/projects/missingshader material.*, scripted.*).</summary>
        void Missing(int nameID, string kind)
        {
            if (m_Shader != null && m_Shader == ErrorShader) return;
            Debug.LogError($"Material '{m_Name}' with Shader '{(m_Shader != null ? m_Shader.name : "")}' doesn't have {kind} property '{Shader.IdToName(nameID)}'", this);
        }

        public bool HasFloat(string name) => IsFloat(Shader.PropertyToID(name));
        public bool HasFloat(int nameID) => IsFloat(nameID);
        public bool HasInt(string name) => IsFloat(Shader.PropertyToID(name));
        public bool HasInt(int nameID) => IsFloat(nameID);
        public bool HasInteger(string name) => IsInteger(Shader.PropertyToID(name));
        public bool HasInteger(int nameID) => IsInteger(nameID);
        public bool HasColor(string name) => IsVector(Shader.PropertyToID(name));
        public bool HasColor(int nameID) => IsVector(nameID);
        public bool HasVector(string name) => IsVector(Shader.PropertyToID(name));
        public bool HasVector(int nameID) => IsVector(nameID);
        public bool HasTexture(string name) => IsTexture(Shader.PropertyToID(name));
        public bool HasTexture(int nameID) => IsTexture(nameID);
        public bool HasMatrix(string name) => IsMatrix(Shader.PropertyToID(name));
        public bool HasMatrix(int nameID) => IsMatrix(nameID);

        /// <summary>
        /// The material's properties of a kind, its shader's and the ones set from script for names
        /// the shader does not declare, by property id (the order of <see cref="Shader.PropertyToID"/>:
        /// the engine's names first, then each name as it is first given one, a shader's as it
        /// loads, a texture's _ST, _TexelSize and _HDR right after it). A texture brings those
        /// vectors; an array set from script is a property of its element's kind (matches the Unity
        /// 6000.0.71f1 Editor, tests/projects/materialnames set.*, order.*; tests/projects/materials). Where the
        /// engine's names are not measured (<see cref="Shader.EngineOrderMeasured"/>), the shader's
        /// are listed in declaration order before the others.
        /// </summary>
        public string[] GetPropertyNames(MaterialPropertyType type)
        {
            RealizeProfilerPropertyStorage();
            var names = new List<string>();
            if (m_Shader != null)
                foreach (var p in m_Shader.m_Properties)
                {
                    switch (type)
                    {
                        case MaterialPropertyType.Float when p.Type is ShaderPropertyType.Float or ShaderPropertyType.Range:
                        case MaterialPropertyType.Int when p.Type == ShaderPropertyType.Int:
                        case MaterialPropertyType.Texture when p.Type == ShaderPropertyType.Texture:
                        case MaterialPropertyType.Vector when p.Type is ShaderPropertyType.Color or ShaderPropertyType.Vector:
                            names.Add(p.Name);
                            break;
                        case MaterialPropertyType.Vector when p.Type == ShaderPropertyType.Texture:
                            foreach (var suffix in Shader.TextureCompanionSuffixes) names.Add(p.Name + suffix);
                            break;
                    }
                }
            bool byId = Shader.EngineOrderMeasured;
            List<int> scripted = null;
            if (byId)
            {
                // The shader's names among the others, by id.
                foreach (var name in names) (scripted ??= new List<int>()).Add(Shader.PropertyToID(name));
                names.Clear();
            }
            // A declared name given a texture is listed among the textures too (a declared float:
            // tests/projects/materialnames declared_float_texture); its vectors and other kinds of
            // declared names are not measured and not listed.
            foreach (var id in Compat.MaterialScriptNamesMeasured ? m_ScriptSet : s_NoIds)
            {
                if (Declared(id) is ShaderPropertyType declared)
                {
                    if (type == MaterialPropertyType.Texture && declared != ShaderPropertyType.Texture && m_Textures.ContainsKey(id))
                        (scripted ??= new List<int>()).Add(id);
                    continue;
                }
                switch (type)
                {
                    case MaterialPropertyType.Float when m_Floats.ContainsKey(id) || ScriptArray(id) is float[]:
                    case MaterialPropertyType.Int when m_Ints.ContainsKey(id):
                    case MaterialPropertyType.Texture when m_Textures.ContainsKey(id):
                    case MaterialPropertyType.Matrix when m_Matrices.ContainsKey(id) || ScriptArray(id) is Matrix4x4[]:
                        (scripted ??= new List<int>()).Add(id);
                        break;
                    case MaterialPropertyType.Vector:
                        if (m_Vectors.ContainsKey(id) || ScriptArray(id) is Vector4[]) (scripted ??= new List<int>()).Add(id);
                        if (m_Textures.ContainsKey(id)) (scripted ??= new List<int>()).AddRange(Shader.TextureCompanionIds(id));
                        break;
                }
            }
            if (scripted != null)
            {
                scripted.Sort();
                for (int i = 0; i < scripted.Count; i++)
                {
                    var name = Shader.IdToName(scripted[i]);
                    if ((i == 0 || scripted[i] != scripted[i - 1]) && !names.Contains(name)) names.Add(name);
                }
            }
            return names.ToArray();
        }

        static readonly HashSet<int> s_NoIds = new HashSet<int>();

        /// <summary>The array set from script for a name, if any (null for an empty one).</summary>
        object ScriptArray(int nameID) =>
            m_Arrays.TryGetValue(nameID, out var array) && array is Array { Length: > 0 } ? array : null;

        /// <summary>
        /// A copy (<c>new Material(source)</c>, Object.Instantiate) and a save of the material asset
        /// (AssetDatabase.SaveAssetIfDirty, SaveAssets, CreateAsset): the names set from script for
        /// which the shader has no property stop being the material's, of every kind, arrays and
        /// matrices too; a value its data holds (its shader declares it or its saved property sheet
        /// lists it as that kind) stays, unseen as a loaded material's is, and the others are gone
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/materialnames copy.*,
        /// instantiate.*, save_*, create.*, kinds.*; the renderer's own material and
        /// CopyPropertiesFromMaterial keep them). Not measured, kept as they are: a material
        /// variant, buffers, a declared name's values of another kind than the declared one; also
        /// not measured: whether a copy keeps the values of the names it drops (dropped, as a save
        /// does).
        /// </summary>
        internal void ForgetScriptNamesOutsideShader()
        {
            if (m_Parent != null || m_ScriptSet.Count == 0 || !Compat.MaterialScriptNamesMeasured) return;
            // A name the shader declares keeps every value set for it (unmeasured for values of
            // another kind than the declared one).
            List<int> ids = null;
            foreach (var id in m_ScriptSet)
                if (Declared(id) == null && !m_Buffers.ContainsKey(id)) (ids ??= new List<int>()).Add(id);
            if (ids == null) return;
            foreach (var id in ids)
            {
                m_Arrays.Remove(id);
                m_Matrices.Remove(id);
                if (!Keeps(id, SheetKind.Floats))
                {
                    m_Floats.Remove(id);
                    m_State.m_ValidatedFloats?.Remove(id);
                    m_RawBindings.Remove(id);
                }
                if (!Keeps(id, SheetKind.Ints)) m_Ints.Remove(id);
                if (!Keeps(id, SheetKind.Colors))
                {
                    m_Vectors.Remove(id);
                    m_VectorsAfterTexture.Remove(id);
                }
                if (!Keeps(id, SheetKind.Textures) && !m_TextureNames.Contains(id) && m_Textures.Remove(id, out var slot))
                {
                    slot.Texture = null;
                    (m_State.m_SpareSlots ??= new List<TextureSlot>()).Add(slot);
                }
                m_ScriptSet.Remove(id);
            }
            MarkChanged();
        }

        /// <summary>Whether the material's data holds a value of a kind for a name its shader does
        /// not declare: its saved property sheet lists it so (a colour set for a name the data
        /// saves as a float is not kept: tests/projects/materialnames kinds.*).</summary>
        bool Keeps(int id, SheetKind kind) => m_Sheet != null && m_Sheet.List(kind).Contains(id);

        public void SetFloat(string name, float value) => SetFloat(Shader.PropertyToID(name), value);

        public void SetBuffer(string name, ComputeBuffer value) => SetBuffer(Shader.PropertyToID(name), value);
        public void SetBuffer(int nameID, ComputeBuffer value) => SetBufferObject(nameID, value, isConstant: false);
        public void SetBuffer(string name, GraphicsBuffer value) => SetBuffer(Shader.PropertyToID(name), value);
        public void SetBuffer(int nameID, GraphicsBuffer value) => SetBufferObject(nameID, value, isConstant: false);
        public void SetConstantBuffer(string name, ComputeBuffer value, int offset, int size) => SetConstantBuffer(Shader.PropertyToID(name), value, offset, size);
        public void SetConstantBuffer(int nameID, ComputeBuffer value, int offset, int size) => SetBufferObject(nameID, value, isConstant: true, offset, size);
        public void SetConstantBuffer(string name, GraphicsBuffer value, int offset, int size) => SetConstantBuffer(Shader.PropertyToID(name), value, offset, size);
        public void SetConstantBuffer(int nameID, GraphicsBuffer value, int offset, int size) => SetBufferObject(nameID, value, isConstant: true, offset, size);

        void SetBufferObject(int nameID, object buffer, bool isConstant, int offset = 0, int size = 0)
        {
            if (buffer == null)
            {
                m_Buffers.Remove(nameID);
                m_State.m_ConstantBufferRanges?.Remove(nameID);
            }
            else
            {
                m_Buffers[nameID] = buffer;
                int off = isConstant ? Math.Max(0, offset) : 0;
                int sz = isConstant ? Math.Max(0, size) : 0;
                if (isConstant && (off != 0 || sz != 0))
                {
                    m_State.m_ConstantBufferRanges ??= new Dictionary<int, (int, int)>();
                    m_State.m_ConstantBufferRanges[nameID] = (off, sz);
                }
                else
                {
                    m_State.m_ConstantBufferRanges?.Remove(nameID);
                }
            }
            RealizeProfilerPropertyStorage();
            RecordProfilerPropertyWrite(nameID, isConstant ? ShaderProfilerPropertyType.ConstantBuffer : ShaderProfilerPropertyType.Buffer);
            MarkDirty();
        }

        internal static ulong BufferHandle(object buffer) => buffer switch
        {
            ComputeBuffer c => c.Handle,
            GraphicsBuffer g => g.Handle,
            _ => 0,
        };

        /// <summary>True when two finite, non-zero, same-sign IEEE-754 floats differ by at most
        /// 4 ULPs, covering cross-runtime float32 vs double-intermediate evaluation differences
        /// (such as TextMeshPro <c>ShaderUtilities.UpdateShaderRatios</c>) without suppressing real
        /// edits.</summary>
        internal static bool IsWithinCrossRuntimeFloatDrift(float held, float value)
        {
            if (held == value) return true;
            if (held == 0f || value == 0f || !float.IsFinite(held) || !float.IsFinite(value)) return false;
            int a = BitConverter.SingleToInt32Bits(held);
            int b = BitConverter.SingleToInt32Bits(value);
            if ((a ^ b) < 0) return false;
            return Math.Abs((long)a - (long)b) <= 4;
        }

        public void SetFloat(int nameID, float value)
        {
            MainThreadCheck.Check("SetFloatImpl");
            TouchSheet(validateDeferred: false);
            // The value the material's data holds, written again, leaves an asset clean (matches the
            // Unity 6000.0.71f1 Editor, tests/projects/urpwrites same.LitCleanSame); a variant's
            // value it takes from its parent is no data of its own: the write makes it an override.
            // On persistent assets, a 1-4 ULP drift on an already-stored non-zero float (for example
            // CoreCLR strict float32 vs Mono double-intermediate evaluation in ShaderUtilities) also
            // keeps the stored value so the asset is not spuriously dirtied on open.
            bool ownHeld = m_Floats.TryGetValue(nameID, out var held) && !m_RawBindings.Contains(nameID)
                && m_State.m_ValidatedFloats?.ContainsKey(nameID) != true
                && (m_Parent == null || m_Own?.Contains(nameID) == true);
            if (ownHeld && IsPersistentAsset && held != value && IsWithinCrossRuntimeFloatDrift(held, value))
                value = held;
            bool same = ownHeld && held == value;
            bool gpuSame = same && FloatBits.Same(held, value) && PendingEditorValidation == PendingValidation.None && !m_Dirty && m_Handle != 0;
            m_RawBindings.Remove(nameID);
            m_Floats[nameID] = value;
            RecordProfilerPropertyWrite(nameID, ShaderProfilerPropertyType.Float);
            ScriptSet(nameID);
            m_State.m_ValidatedFloats?.Remove(nameID);
            if (PendingEditorValidation != PendingValidation.None)
            {
                // The editor sees the value written by the caller; the material then reads and
                // draws with the written value while its data holds the validation's (a blend
                // factor its mode's; tests/projects/modelimport BuiltinBlend,
                // tests/projects/materialvalidation LaterWrittenCutout, tests/projects/urpwrites
                // edit.LitStaleSrcBlend).
                ValidateDeferredEditor();
                if (m_Floats.TryGetValue(nameID, out var validated) && validated != value)
                    (m_State.m_ValidatedFloats ??= new Dictionary<int, (float, float)>())[nameID] = (value, validated);
                m_Floats[nameID] = value;
            }
            if (gpuSame) MarkUnchangedGpu(markAssetDirty: false);
            else if (same) MarkChanged();
            else MarkDirty();
        }

        public float GetFloat(string name) => GetFloat(Shader.PropertyToID(name));

        public float GetFloat(int nameID)
        {
            MainThreadCheck.Check("GetFloatImpl");
            TouchSheet();
            Inherit();
            if (!IsFloat(nameID)) { Missing(nameID, "a float or range"); return 0f; }
            if (m_Floats.TryGetValue(nameID, out var f)) return ConvertsProperty(nameID) ? Mathf.LinearToGammaSpace(Mathf.GammaToLinearSpace(f)) : f;
            if (m_Ints.TryGetValue(nameID, out var i)) return i;
            if (ScriptSetArray(nameID) is float[] floats) return floats[0];
            return m_Shader != null && m_Shader.TryGetDefault(Shader.IdToName(nameID), out var info) ? info.DefaultValue.x : 0f;
        }

        public void SetInt(string name, int value) => SetFloat(name, value);
        public void SetInt(int nameID, int value) => SetFloat(nameID, value);
        public int GetInt(string name) => (int)GetFloat(name);
        public int GetInt(int nameID) => (int)GetFloat(nameID);

        public void SetInteger(string name, int value) => SetInteger(Shader.PropertyToID(name), value);

        public void SetInteger(int nameID, int value)
        {
            TouchSheet();
            bool gpuSame = !m_Dirty && m_Handle != 0 && PendingEditorValidation == PendingValidation.None
                && (m_Parent == null || m_Own?.Contains(nameID) == true)
                && m_Ints.TryGetValue(nameID, out var held) && held == value;
            m_Ints[nameID] = value;
            RecordProfilerPropertyWrite(nameID, ShaderProfilerPropertyType.Int);
            ScriptSet(nameID);
            if (gpuSame) MarkUnchangedGpu(markAssetDirty: true);
            else MarkDirty();
        }

        public int GetInteger(string name) => GetInteger(Shader.PropertyToID(name));
        public int GetInteger(int nameID)
        {
            TouchSheet();
            if (!IsInteger(nameID)) { Missing(nameID, "an int"); return 0; }
            if (m_Ints.TryGetValue(nameID, out var i)) return i;
            if (m_Floats.TryGetValue(nameID, out var f)) return (int)f;
            return m_Shader != null && m_Shader.PropertyById(nameID) is ShaderPropertyInfo info ? (int)info.DefaultValue.x : 0;
        }

        public void SetColor(string name, Color value) => SetVector(Shader.PropertyToID(name), value);
        public void SetColor(int nameID, Color value) => SetVector(nameID, value);
        public Color GetColor(string name) => GetVector(Shader.PropertyToID(name));
        public Color GetColor(int nameID) => GetVector(nameID);

        public void SetVector(string name, Vector4 value) => SetVector(Shader.PropertyToID(name), value);

        public void SetVector(int nameID, Vector4 value)
        {
            TouchSheet(validateDeferred: false);
            if (ScaleOffsetOf(nameID, out var texture))
            {
                var scale = new Vector2(value.x, value.y);
                var offset = new Vector2(value.z, value.w);
                TextureSlot existingSlot = null;
                bool stSame = !m_Dirty && m_Handle != 0 && PendingEditorValidation == PendingValidation.None
                    && (m_Parent == null || m_Own?.Contains(texture) == true)
                    && m_Textures.TryGetValue(texture, out existingSlot)
                    && FloatBits.Same(existingSlot.Scale, scale) && FloatBits.Same(existingSlot.Offset, offset);
                var slot = existingSlot ?? Slot(texture);
                slot.Scale = scale;
                slot.Offset = offset;
                RecordProfilerTextureWrite(texture);
                ValidateDeferredEditor();
                if (stSame) MarkUnchangedGpu(markAssetDirty: true);
                else MarkDirty();
                return;
            }
            bool gpuSame = !m_Dirty && m_Handle != 0 && PendingEditorValidation == PendingValidation.None
                && (m_Parent == null || m_Own?.Contains(nameID) == true)
                && !m_RawBindings.Contains(nameID)
                && m_VectorsAfterTexture.Contains(nameID)
                && m_Vectors.TryGetValue(nameID, out var held) && FloatBits.Same(held, value);
            m_RawBindings.Remove(nameID);
            m_Vectors[nameID] = value;
            m_VectorsAfterTexture.Add(nameID);
            RecordProfilerPropertyWrite(nameID, ShaderProfilerPropertyType.Vector);
            ScriptSet(nameID);
            ValidateDeferredEditor();
            if (gpuSame) MarkUnchangedGpu(markAssetDirty: true);
            else MarkDirty();
        }

        public Vector4 GetVector(string name) => GetVector(Shader.PropertyToID(name));

        public Vector4 GetVector(int nameID)
        {
            TouchSheet();
            Inherit();
            if (!IsVector(nameID)) { Missing(nameID, "a color"); return Vector4.zero; }
            if (m_Vectors.TryGetValue(nameID, out var v))
                return ConvertsProperty(nameID) ? (Vector4)((Color)v).linear.gamma : v;
            if (ScaleOffsetOf(nameID, out var texture))
            {
                var scale = GetTextureScale(texture);
                var offset = GetTextureOffset(texture);
                return new Vector4(scale.x, scale.y, offset.x, offset.y);
            }
            if (ScriptSetArray(nameID) is Vector4[] vectors) return vectors[0];
            var value = m_Shader != null && m_Shader.TryGetDefault(Shader.IdToName(nameID), out var info) ? info.DefaultValue : Vector4.zero;
            return ConvertsProperty(nameID) ? (Vector4)((Color)value).linear.gamma : value;
        }

        public void SetMatrix(string name, Matrix4x4 value) => SetMatrix(Shader.PropertyToID(name), value);

        public void SetMatrix(int nameID, Matrix4x4 value)
        {
            TouchSheet();
            bool gpuSame = !m_Dirty && m_Handle != 0 && PendingEditorValidation == PendingValidation.None
                && (m_Parent == null || m_Own?.Contains(nameID) == true)
                && m_Matrices.TryGetValue(nameID, out var held) && SameMatrixBits(held, value);
            m_Matrices[nameID] = value;
            RecordProfilerPropertyWrite(nameID, ShaderProfilerPropertyType.Matrix);
            ScriptSet(nameID);
            if (gpuSame) MarkUnchangedGpu(markAssetDirty: true);
            else MarkDirty();
        }

        public Matrix4x4 GetMatrix(string name) => GetMatrix(Shader.PropertyToID(name));

        public Matrix4x4 GetMatrix(int nameID)
        {
            TouchSheet();
            if (!IsMatrix(nameID)) { Missing(nameID, "a matrix"); return Matrix4x4.identity; }
            if (m_Matrices.TryGetValue(nameID, out var m)) return m;
            return ScriptSetArray(nameID) is Matrix4x4[] matrices ? matrices[0] : Matrix4x4.identity;
        }

        public void SetTexture(string name, Texture value) => SetTexture(Shader.PropertyToID(name), value);

        public void SetTexture(int nameID, Texture value) => SetTextureElement(nameID, value, RenderTextureSubElement.Default, false);

        public void SetTexture(string name, RenderTexture value, RenderTextureSubElement element) => SetTexture(Shader.PropertyToID(name), value, element);
        public void SetTexture(int nameID, RenderTexture value, RenderTextureSubElement element) => SetTextureElement(nameID, value, element, true);

        /// <summary>A texture and the element of it the shader samples (Unbound.Runtime.TextureElements);
        /// GetTexture returns the texture whatever the element.</summary>
        void SetTextureElement(int nameID, Texture value, RenderTextureSubElement element, bool elementBinding, bool profileAccess = true)
        {
            TouchSheet(profileAccess, validateDeferred: false);
            bool gpuSame = false;
            int hdrId = HdrDecode.IdOf(nameID);
            if (!m_Dirty && m_Handle != 0 && PendingEditorValidation == PendingValidation.None
                && (m_Parent == null || m_Own?.Contains(nameID) == true)
                && !m_VectorsAfterTexture.Contains(hdrId)
                && m_Textures.TryGetValue(nameID, out var existing)
                && ReferenceEquals(existing.Texture, value)
                && existing.Element == element
                && existing.ElementBinding == elementBinding
                && existing.SentDestroyed == (value is not null && !value))
            {
                gpuSame = MatchesSentTexture(existing, value, element);
            }
            var slot = Slot(nameID);
            slot.Texture = value;
            slot.Unresolved = null;
            slot.Element = element;
            slot.ElementBinding = elementBinding;
            m_VectorsAfterTexture.Remove(hdrId);
            if (profileAccess)
                RecordProfilerTextureWrite(nameID);
            ScriptSetTexture(nameID);
            ValidateDeferredEditor();
            if (gpuSame) MarkUnchangedGpu(markAssetDirty: true);
            else MarkDirty();
        }

        // The immediate blit's texture binding is a draw input. Its pass decides the scope of
        // profiler accounting even when the renderer's binding uses this managed texture slot.
        internal void SetBlitSource(int nameID, Texture value) =>
            SetTextureElement(nameID, value, RenderTextureSubElement.Default, false, profileAccess: false);

        public Texture GetTexture(string name) => GetTexture(Shader.PropertyToID(name));
        public Texture GetTexture(int nameID)
        {
            TouchSheet();
            Inherit();
            if (!HasTextureSlot(nameID) || ScriptOnlyTexture(nameID)) { Missing(nameID, "a texture"); return null; }
            if (!m_Textures.TryGetValue(nameID, out var slot)) return null;
            if (slot.ElementBinding && Declared(nameID) != ShaderPropertyType.Texture) { Missing(nameID, "a texture"); return null; }
            // A non-modifiable texture of the shader is what any of its materials answers
            // (TakeNonModifiableTextures).
            if (Declared(nameID) == ShaderPropertyType.Texture && m_Shader.NonModifiableTexture(Shader.IdToName(nameID)) is Texture locked) return locked;
            // A destroyed texture reads as null itself, not as its destroyed object (matches the
            // Unity 6000.0.71f1 Editor, tests/projects/defaulttextures destroyed.*.held).
            return slot.Texture ? slot.Texture : null;
        }

        /// <summary>A texture, scale or offset set from script for a name the shader does not declare
        /// as a texture and the material's data does not list: HasTexture, GetTextureScale and
        /// GetTextureOffset answer for it, GetTexture and GetTexturePropertyNames do not (matches the
        /// Unity 6000.0.71f1 Editor, tests/projects/materialnames set.get._Zt, set.get._Of,
        /// set.texture_names, declared_float_texture).</summary>
        bool ScriptOnlyTexture(int nameID) =>
            m_ScriptSet.Contains(nameID) && !m_TextureNames.Contains(nameID) && Declared(nameID) != ShaderPropertyType.Texture
            && Compat.MaterialScriptNamesMeasured;

        /// <summary>The texture a slot holds, without the API's checks and logs: what Unbound's own
        /// readers draw with, a texture set from script for a name the shader lacks too.</summary>
        internal Texture SlotTexture(int nameID)
        {
            Inherit();
            return m_Textures.TryGetValue(nameID, out var slot) && slot.Texture ? slot.Texture : null;
        }

        static readonly int s_MobileBaseMapId = Shader.PropertyToID("_BaseMap");
        static readonly int s_MobileMainTexId = Shader.PropertyToID("_MainTex");
        static readonly int s_MobileMainTextureId = Shader.PropertyToID("_MainTexture");
        static readonly int s_MobileAlbedoId = Shader.PropertyToID("_Albedo");
        static readonly int s_MobileAlbedoMapId = Shader.PropertyToID("_AlbedoMap");
        static readonly int s_MobileBaseColorMapId = Shader.PropertyToID("_BaseColorMap");
        static readonly int s_MobileDiffuseId = Shader.PropertyToID("_Diffuse");

        /// <summary>Resolves the albedo/diffuse texture for mobile rendering without logging missing
        /// <c>_MainTex</c> errors on URP or ShaderGraph materials. Checks standard albedo slots first,
        /// then for custom/ShaderGraph shaders falls back to the first non-auxiliary 2D texture slot
        /// (cached per material version to avoid per-draw dictionary scans).</summary>
        internal Texture ResolveMobileAlbedoTexture()
        {
            Inherit();
            var s = m_State;
            if (s.m_MobileAlbedoVersion == s.m_Version
                && s.m_MobileAlbedoDestroyedEpoch == Texture.s_DestroyedEpoch)
            {
                return s.m_MobileAlbedoFound ? SlotTexture(s.m_MobileAlbedoSlotId) : null;
            }

            int foundId = 0;
            Texture found = TrySlot(s_MobileBaseMapId, out foundId)
                ?? TrySlot(s_MobileMainTexId, out foundId)
                ?? TrySlot(s_MobileMainTextureId, out foundId)
                ?? TrySlot(s_MobileAlbedoId, out foundId)
                ?? TrySlot(s_MobileAlbedoMapId, out foundId)
                ?? TrySlot(s_MobileBaseColorMapId, out foundId)
                ?? TrySlot(s_MobileDiffuseId, out foundId);

            if (found == null && !IsStandardBuiltinShaderName(s.m_Shader?.name))
            {
                foreach (var kv in m_Textures)
                {
                    var candidate = kv.Value.Texture;
                    if (candidate == null || !candidate || candidate is Cubemap) continue;
                    string name = Shader.IdToName(kv.Key);
                    if (string.IsNullOrEmpty(name) || IsNonAlbedoTextureProperty(name)) continue;
                    found = candidate;
                    foundId = kv.Key;
                    break;
                }
            }

            s.m_MobileAlbedoFound = found != null;
            s.m_MobileAlbedoSlotId = foundId;
            s.m_MobileAlbedoVersion = s.m_Version;
            s.m_MobileAlbedoDestroyedEpoch = Texture.s_DestroyedEpoch;
            return found;
        }

        Texture TrySlot(int slotId, out int matchedId)
        {
            var tex = SlotTexture(slotId);
            matchedId = tex != null ? slotId : 0;
            return tex;
        }

        static bool IsStandardBuiltinShaderName(string shaderName)
        {
            if (string.IsNullOrEmpty(shaderName)) return false;
            return shaderName.Equals("Standard", StringComparison.OrdinalIgnoreCase)
                || shaderName.Equals("Standard (Specular setup)", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Universal Render Pipeline/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Lightweight Render Pipeline/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("HDRP/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("UI/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Sprites/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Unlit/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Legacy Shaders/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Mobile/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Particles/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Skybox/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("TextMeshPro/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Hidden/", StringComparison.OrdinalIgnoreCase);
        }

        static bool IsNonAlbedoTextureProperty(string name)
        {
            return name.StartsWith("unity_", StringComparison.OrdinalIgnoreCase)
                || name.Equals("_AO", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith("_AO", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Normal", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Bump", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Metallic", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Occlusion", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Smooth", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Roughness", StringComparison.OrdinalIgnoreCase)
                || name.Contains("SpecGloss", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Specular", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Gloss", StringComparison.OrdinalIgnoreCase)
                || name.Contains("ClearCoat", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Detail", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Emission", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Emissive", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Height", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Parallax", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Shadow", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Lightmap", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Mask", StringComparison.OrdinalIgnoreCase)
                || name.Equals("_Alpha", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Every name the material has a texture slot for (a new list).</summary>
        internal List<int> SlotIds()
        {
            Inherit();
            return new List<int>(m_Textures.Keys);
        }

        TextureSlot Slot(int nameID)
        {
            if (!m_Textures.TryGetValue(nameID, out var slot)) m_Textures[nameID] = slot = NewSlot();
            return slot;
        }

        /// <summary>An empty slot: one a copy dropped, else a new one.</summary>
        TextureSlot NewSlot()
        {
            var spare = m_State.m_SpareSlots;
            if (spare == null || spare.Count == 0) return new TextureSlot();
            var slot = spare[spare.Count - 1];
            spare.RemoveAt(spare.Count - 1);
            slot.Texture = null;
            slot.Unresolved = null;
            slot.Element = default;
            slot.ElementBinding = false;
            slot.Scale = Vector2.one;
            slot.Offset = Vector2.zero;
            slot.SentDestroyed = false;
            slot.SentHandle = 0;
            slot.SentHdrDecode = null;
            return slot;
        }

        public void SetTextureOffset(string name, Vector2 value) => SetTextureOffset(Shader.PropertyToID(name), value);

        public void SetTextureOffset(int nameID, Vector2 value)
        {
            TouchSheet();
            TextureSlot existing = null;
            bool gpuSame = !m_Dirty && m_Handle != 0 && PendingEditorValidation == PendingValidation.None
                && (m_Parent == null || m_Own?.Contains(nameID) == true)
                && m_Textures.TryGetValue(nameID, out existing) && FloatBits.Same(existing.Offset, value);
            ScriptSetScaleOffset(nameID);
            (existing ?? Slot(nameID)).Offset = value;
            RecordProfilerTextureWrite(nameID);
            if (gpuSame) MarkUnchangedGpu(markAssetDirty: true);
            else MarkDirty();
        }

        public void SetTextureScale(string name, Vector2 value) => SetTextureScale(Shader.PropertyToID(name), value);

        public void SetTextureScale(int nameID, Vector2 value)
        {
            TouchSheet();
            TextureSlot existing = null;
            bool gpuSame = !m_Dirty && m_Handle != 0 && PendingEditorValidation == PendingValidation.None
                && (m_Parent == null || m_Own?.Contains(nameID) == true)
                && m_Textures.TryGetValue(nameID, out existing) && FloatBits.Same(existing.Scale, value);
            ScriptSetScaleOffset(nameID);
            (existing ?? Slot(nameID)).Scale = value;
            RecordProfilerTextureWrite(nameID);
            if (gpuSame) MarkUnchangedGpu(markAssetDirty: true);
            else MarkDirty();
        }

        static readonly Dictionary<int, (int BaseId, string BaseName)> s_ScaleOffsetCache = new Dictionary<int, (int, string)>();

        /// <summary>Whether a name is a texture property's `_ST` (its scale and offset). Measured on the
        /// 6000.0 Editor: GetVector, SetVector, HasProperty and HasVector take `_MainTex_ST` as
        /// _MainTex's scale and offset; a name without such a texture is no property.</summary>
        bool ScaleOffsetOf(int nameID, out int texture)
        {
            if (!s_ScaleOffsetCache.TryGetValue(nameID, out var entry))
            {
                var name = Shader.IdToName(nameID);
                if (name == null)
                {
                    texture = 0;
                    return false;
                }
                if (name.Length > 3 && name.EndsWith("_ST", StringComparison.Ordinal))
                {
                    var baseName = name.Substring(0, name.Length - 3);
                    entry = (Shader.PropertyToID(baseName), baseName);
                }
                else
                {
                    entry = (-1, null);
                }
                s_ScaleOffsetCache[nameID] = entry;
            }
            if (entry.BaseName == null)
            {
                texture = 0;
                return false;
            }
            texture = entry.BaseId;
            if (m_Textures.ContainsKey(texture)) return true;
            return m_Shader != null && m_Shader.TryGetDefault(entry.BaseName, out var info) && info.Type == UnityEngine.Rendering.ShaderPropertyType.Texture;
        }

        public Vector2 GetTextureOffset(string name) => GetTextureOffset(Shader.PropertyToID(name));
        public Vector2 GetTextureOffset(int nameID)
        {
            TouchSheet();
            Inherit();
            if (!HasTextureSlot(nameID)) { Missing(nameID, "a texture"); return Vector2.zero; }
            return m_Textures.TryGetValue(nameID, out var slot) ? slot.Offset : Vector2.zero;
        }
        public Vector2 GetTextureScale(string name) => GetTextureScale(Shader.PropertyToID(name));
        public Vector2 GetTextureScale(int nameID)
        {
            TouchSheet();
            Inherit();
            if (!HasTextureSlot(nameID)) { Missing(nameID, "a texture"); return Vector2.one; }
            return m_Textures.TryGetValue(nameID, out var slot) ? slot.Scale : Vector2.one;
        }

        /// <summary>Every texture slot, in name id order (measured, 6000.0).</summary>
        public int[] GetTexturePropertyNameIDs()
        {
            var ids = new SortedSet<int>(m_TextureNames);
            foreach (var id in m_Textures.Keys)
                if (!ScriptOnlyTexture(id)) ids.Add(id);
            var array = new int[ids.Count];
            ids.CopyTo(array);
            return array;
        }

        public string[] GetTexturePropertyNames() => Array.ConvertAll(GetTexturePropertyNameIDs(), Shader.IdToName);

        public void GetTexturePropertyNames(List<string> outNames)
        {
            outNames.Clear();
            outNames.AddRange(GetTexturePropertyNames());
        }

        public void GetTexturePropertyNameIDs(List<int> outNames)
        {
            outNames.Clear();
            outNames.AddRange(GetTexturePropertyNameIDs());
        }

        public void SetFloatArray(string name, float[] values) => SetFloatArray(Shader.PropertyToID(name), values);
        public void SetFloatArray(int nameID, float[] values) => SetArray(nameID, values);
        public void SetFloatArray(string name, List<float> values) => SetFloatArray(Shader.PropertyToID(name), values);
        public void SetFloatArray(int nameID, List<float> values) => SetArray(nameID, values);
        // Colors are kept as given (no color space conversion, as for vectors).
        public void SetColorArray(string name, Color[] values) => SetColorArray(Shader.PropertyToID(name), values);
        public void SetColorArray(int nameID, Color[] values) => SetArray(nameID, ToVectors(values));
        public void SetColorArray(string name, List<Color> values) => SetColorArray(Shader.PropertyToID(name), values);
        public void SetColorArray(int nameID, List<Color> values) => SetArray(nameID, ToVectors(values));
        public void SetVectorArray(string name, Vector4[] values) => SetVectorArray(Shader.PropertyToID(name), values);
        public void SetVectorArray(int nameID, Vector4[] values) => SetArray(nameID, values);
        public void SetVectorArray(string name, List<Vector4> values) => SetVectorArray(Shader.PropertyToID(name), values);
        public void SetVectorArray(int nameID, List<Vector4> values) => SetArray(nameID, values);
        public void SetMatrixArray(string name, Matrix4x4[] values) => SetMatrixArray(Shader.PropertyToID(name), values);
        public void SetMatrixArray(int nameID, Matrix4x4[] values) => SetArray(nameID, values);
        public void SetMatrixArray(string name, List<Matrix4x4> values) => SetMatrixArray(Shader.PropertyToID(name), values);
        public void SetMatrixArray(int nameID, List<Matrix4x4> values) => SetArray(nameID, values);

        public float[] GetFloatArray(string name) => GetFloatArray(Shader.PropertyToID(name));
        public float[] GetFloatArray(int nameID) => GetArray<float>(nameID);
        public Vector4[] GetVectorArray(string name) => GetVectorArray(Shader.PropertyToID(name));
        public Vector4[] GetVectorArray(int nameID) => GetArray<Vector4>(nameID);
        public Color[] GetColorArray(string name) => GetColorArray(Shader.PropertyToID(name));
        public Color[] GetColorArray(int nameID) => Array.ConvertAll(GetVectorArray(nameID) ?? Array.Empty<Vector4>(), v => (Color)v) is { Length: > 0 } c ? c : null;
        public Matrix4x4[] GetMatrixArray(string name) => GetMatrixArray(Shader.PropertyToID(name));
        public Matrix4x4[] GetMatrixArray(int nameID) => GetArray<Matrix4x4>(nameID);
        public void GetFloatArray(string name, List<float> values) => GetFloatArray(Shader.PropertyToID(name), values);
        public void GetFloatArray(int nameID, List<float> values) => GetArray(nameID, values);
        public void GetVectorArray(string name, List<Vector4> values) => GetVectorArray(Shader.PropertyToID(name), values);
        public void GetVectorArray(int nameID, List<Vector4> values) => GetArray(nameID, values);
        public void GetColorArray(string name, List<Color> values) => GetColorArray(Shader.PropertyToID(name), values);
        public void GetColorArray(int nameID, List<Color> values)
        {
            if (values == null) throw new ArgumentNullException(nameof(values));
            values.Clear();
            var v = GetColorArray(nameID);
            if (v != null) values.AddRange(v);
        }
        public void GetMatrixArray(string name, List<Matrix4x4> values) => GetMatrixArray(Shader.PropertyToID(name), values);
        public void GetMatrixArray(int nameID, List<Matrix4x4> values) => GetArray(nameID, values);

        static Vector4[] ToVectors(IReadOnlyList<Color> colors)
        {
            if (colors == null) throw new ArgumentNullException("values");
            var v = new Vector4[colors.Count];
            for (int i = 0; i < v.Length; i++) v[i] = colors[i];
            return v;
        }

        T[] GetArray<T>(int nameID)
        {
            RealizeProfilerPropertyStorage();
            return PropertyArrays.Get<T>(m_Arrays, nameID);
        }

        void GetArray<T>(int nameID, List<T> values)
        {
            RealizeProfilerPropertyStorage();
            PropertyArrays.Get(m_Arrays, nameID, values);
        }

        void SetArray<T>(int nameID, IReadOnlyList<T> values)
        {
            PropertyArrays.Set(m_Arrays, nameID, values);
            // A property of the material from here on, not an override of a variant (unmeasured).
            if (Compat.MaterialScriptNamesMeasured) m_ScriptSet.Add(nameID);
            RecordProfilerArrayWrite<T>(nameID, values.Count);
            MarkDirty();
        }

        /// <summary>Takes every setting of <paramref name="saved"/> (the material read from its file
        /// again), optionally destroying it (<see cref="Resources.UnloadAsset"/> passes true;
        /// in-place model reimport passes false so hierarchy remapping still sees it until teardown).</summary>
        internal void RevertTo(Material saved, bool destroySaved = true)
        {
            m_Tags.Clear();
            CopyProperties(saved);
            m_Shader = saved.m_Shader;
            StopMeasuringPropertyStorage();
            m_State.m_UnresolvedShader = saved.m_State.m_UnresolvedShader;
            m_DoubleSidedGI = saved.m_DoubleSidedGI;
            if (Compat.MaterialReloadWrappersMeasured)
            {
                m_Name = saved.m_Name;
                hideFlags = saved.hideFlags;
            }
            if (destroySaved) DestroyImmediate(saved, true);
        }

        /// <summary>
        /// Documented (6000.0): copies the property values, keywords, render queue and global
        /// illumination flags of <paramref name="mat"/>; the shader stays. A variant's values are
        /// read as its getters answer them. The queue is the override as stored (-1: none); whether
        /// Unity copies the source's effective queue instead is not measured. Double-sided GI is
        /// not named and is not copied. Into a variant the values are not made overrides (not
        /// measured): a later change of the parent can replace them, with a warning. A material
        /// copied onto itself is the documented result unchanged.
        /// </summary>
        public void CopyPropertiesFromMaterial(Material mat)
        {
            if (mat == null) throw new ArgumentNullException(nameof(mat));
            if (m_Parent != null && mat != this)
                Unbound.Runtime.Stubs.Ignored("Material.CopyPropertiesFromMaterial into a material variant",
                    "copies the values without making them overrides: a later change of the parent can replace them");
            CopyProperties(mat);
        }

        void CopyProperties(Material mat)
        {
            mat.Inherit();
            Inherit();
            if (mat == this) return;
            var snap = CaptureProfilerCopySnapshot(mat);
            // The material keeps its shader and the reference its data holds for it
            // (tests/projects/missingshader saved_after.copy_*).
            var shaderBefore = m_Shader;
            var referenceBefore = m_State.m_UnresolvedShader;
            ClearForCopyOf(mat);
            CopyFrom(mat);
            m_Shader = shaderBefore;
            m_State.m_UnresolvedShader = referenceBefore;
            ApplyProfilerCopyPropertiesFrom(mat, snap);
        }

        /// <summary><see cref="CopyPropertiesFromMaterial"/> for Unbound's own materials made from
        /// another (a terrain's passes from its template), without the variant warning.</summary>
        internal void CopyPropertiesKeepingShader(Material mat) => CopyProperties(mat);

        /// <summary>Empties the values before <see cref="CopyFrom"/> copies <paramref name="source"/>'s;
        /// texture slots and arrays the source also has are kept for it to fill.</summary>
        void ClearForCopyOf(Material source)
        {
            StopMeasuringPropertyStorage();
            m_Floats.Clear(); m_Ints.Clear(); m_Vectors.Clear(); m_Matrices.Clear(); m_Keywords.Clear(); m_KeywordExtras.Clear();
            m_State.m_ValidatedFloats = null;
            m_ScriptSet.Clear(); m_TextureNames.Clear(); m_RawBindings.Clear(); m_VectorsAfterTexture.Clear();
            m_Buffers.Clear();
            m_State.m_ConstantBufferRanges?.Clear();
            foreach (var id in m_Arrays.Keys)
                if (!source.m_Arrays.ContainsKey(id)) m_Arrays.Remove(id);
            foreach (var p in m_Textures)
                if (!source.m_Textures.ContainsKey(p.Key))
                {
                    p.Value.Texture = null;
                    (m_State.m_SpareSlots ??= new List<TextureSlot>()).Add(p.Value);
                    m_Textures.Remove(p.Key);
                }
        }

        /// <summary>Makes this material what <c>new Material(source) { parent = null }</c> makes,
        /// keeping its identity (a renderer's material under a property block, made again after
        /// the material or the block changed).</summary>
        internal void ResetToCopyOf(Material source)
        {
            m_State.m_ProfilerBlockSource = null;
            source.Inherit();
            ClearForCopyOf(source);
            m_Tags.Clear();
            CopyFrom(source);
            m_DoubleSidedGI = source.m_DoubleSidedGI;
            m_Name = source.m_Name;
            if (source.m_Locked == null) m_Locked = null;
            else if (m_Locked == null) m_Locked = new HashSet<int>(source.m_Locked);
            else
            {
                m_Locked.Clear();
                AddAll(m_Locked, source.m_Locked);
            }
            parent = null;
        }

        internal sealed class UndoSnapshot
        {
            internal Shader Shader;
            internal ObjectRef? UnresolvedShader;
            internal Dictionary<int, (float Written, float Saved)> ValidatedFloats;
            internal int CustomRenderQueue;
            internal int SerializedQueue;
            internal bool SerializedInstancing;
            internal bool SerializedDoubleSidedGI;
            internal MaterialGlobalIlluminationFlags SerializedGIFlags;
            internal Dictionary<int, float> Floats;
            internal Dictionary<int, int> Ints;
            internal Dictionary<int, Vector4> Vectors;
            internal Dictionary<int, Matrix4x4> Matrices;
            internal Dictionary<int, (Texture Texture, ObjectRef? Unresolved, RenderTextureSubElement Element, bool ElementBinding, Vector2 Scale, Vector2 Offset)> Textures;
            internal Dictionary<int, object> Buffers;
            internal Dictionary<int, object> Arrays;
            internal HashSet<string> Keywords;
            internal List<string> KeywordExtras;
            internal Dictionary<string, string> Tags;
            internal bool EnableInstancing;
            internal MaterialGlobalIlluminationFlags GIFlags;
            internal bool DoubleSidedGI;
            internal Material Parent;
            internal HashSet<int> Own;
            internal HashSet<int> Locked;
            internal bool AllowLocking;
            internal MaterialSerializedProperty OwnSerialized;
            internal MaterialSerializedProperty LockedSerialized;
            internal DisabledPassList DisabledPasses;
            internal bool InheritQueue;
            internal bool InheritFlags;
            internal bool InheritKeywords;
            internal SavedSheet Sheet;
            internal HashSet<int> ScriptSet;
            internal HashSet<int> RawBindings;
            internal HashSet<int> VectorsAfterTexture;
            internal HashSet<int> TextureNames;
            internal Dictionary<int, (int Offset, int Size)> ConstantBufferRanges;

            internal bool SameAs(UndoSnapshot other)
            {
                if (other == null) return false;
                if (Shader != other.Shader || !Nullable.Equals(UnresolvedShader, other.UnresolvedShader)
                    || CustomRenderQueue != other.CustomRenderQueue || SerializedQueue != other.SerializedQueue
                    || SerializedInstancing != other.SerializedInstancing || SerializedDoubleSidedGI != other.SerializedDoubleSidedGI || SerializedGIFlags != other.SerializedGIFlags
                    || EnableInstancing != other.EnableInstancing || GIFlags != other.GIFlags || DoubleSidedGI != other.DoubleSidedGI
                    || Parent != other.Parent || AllowLocking != other.AllowLocking
                    || OwnSerialized != other.OwnSerialized || LockedSerialized != other.LockedSerialized
                    || InheritQueue != other.InheritQueue || InheritFlags != other.InheritFlags || InheritKeywords != other.InheritKeywords)
                    return false;
                if (!DisabledPassesEqual(DisabledPasses, other.DisabledPasses))
                    return false;
                if ((Sheet == null) != (other.Sheet == null) || (Sheet != null && !Sheet.SameAs(other.Sheet)))
                    return false;
                return DictEqual(Floats, other.Floats) && DictEqual(Ints, other.Ints) && DictEqual(Vectors, other.Vectors)
                    && DictEqual(Matrices, other.Matrices) && DictEqual(Textures, other.Textures) && DictEqual(Tags, other.Tags)
                    && DictEqual(Buffers, other.Buffers) && EmptyOrDictEqual(ConstantBufferRanges, other.ConstantBufferRanges) && ArraysEqual(Arrays, other.Arrays)
                    && EmptyOrDictEqual(ValidatedFloats, other.ValidatedFloats)
                    && SetEqual(Keywords, other.Keywords) && ListEqual(KeywordExtras, other.KeywordExtras)
                    && SetEqual(Own, other.Own) && EmptyOrSetEqual(Locked, other.Locked)
                    && SetEqual(ScriptSet, other.ScriptSet) && SetEqual(RawBindings, other.RawBindings)
                    && SetEqual(VectorsAfterTexture, other.VectorsAfterTexture) && SetEqual(TextureNames, other.TextureNames);
            }

            static bool DisabledPassesEqual(DisabledPassList a, DisabledPassList b)
            {
                bool aEmpty = a == null || a.Count == 0;
                bool bEmpty = b == null || b.Count == 0;
                if (aEmpty && bEmpty) return true;
                if (aEmpty || bEmpty) return false;
                return a.SequenceEquals(b);
            }

            static bool EmptyOrDictEqual<TK, TV>(Dictionary<TK, TV> a, Dictionary<TK, TV> b)
            {
                bool aEmpty = a == null || a.Count == 0;
                bool bEmpty = b == null || b.Count == 0;
                if (aEmpty && bEmpty) return true;
                if (aEmpty || bEmpty) return false;
                return DictEqual(a, b);
            }

            static bool EmptyOrSetEqual<T>(HashSet<T> a, HashSet<T> b)
            {
                bool aEmpty = a == null || a.Count == 0;
                bool bEmpty = b == null || b.Count == 0;
                if (aEmpty && bEmpty) return true;
                if (aEmpty || bEmpty || a.Count != b.Count) return false;
                return a.SetEquals(b);
            }

            static bool DictEqual<TK, TV>(Dictionary<TK, TV> a, Dictionary<TK, TV> b)
            {
                if (a.Count != b.Count) return false;
                foreach (var p in a)
                    if (!b.TryGetValue(p.Key, out var v) || !EqualityComparer<TV>.Default.Equals(p.Value, v)) return false;
                return true;
            }

            static bool ArraysEqual(Dictionary<int, object> a, Dictionary<int, object> b)
            {
                if (a.Count != b.Count) return false;
                foreach (var p in a)
                {
                    if (!b.TryGetValue(p.Key, out var bv)) return false;
                    if (ReferenceEquals(p.Value, bv)) continue;
                    if (p.Value is not Array arrA || bv is not Array arrB
                        || arrA.GetType() != arrB.GetType() || arrA.Length != arrB.Length)
                        return false;
                    for (int i = 0; i < arrA.Length; i++)
                        if (!Equals(arrA.GetValue(i), arrB.GetValue(i))) return false;
                }
                return true;
            }

            static bool ListEqual(List<string> a, List<string> b)
            {
                if (a.Count != b.Count) return false;
                for (int i = 0; i < a.Count; i++)
                    if (!string.Equals(a[i], b[i], StringComparison.Ordinal)) return false;
                return true;
            }

            static bool SetEqual<T>(HashSet<T> a, HashSet<T> b)
            {
                if (a == null && b == null) return true;
                if (a == null || b == null || a.Count != b.Count) return false;
                return a.SetEquals(b);
            }
        }

        internal UndoSnapshot CaptureUndoSnapshot()
        {
            var textures = new Dictionary<int, (Texture, ObjectRef?, RenderTextureSubElement, bool, Vector2, Vector2)>(m_Textures.Count);
            foreach (var p in m_Textures)
                textures[p.Key] = (p.Value.Texture, p.Value.Unresolved, p.Value.Element, p.Value.ElementBinding, p.Value.Scale, p.Value.Offset);
            var arrays = new Dictionary<int, object>(m_Arrays.Count);
            foreach (var p in m_Arrays)
                arrays[p.Key] = p.Value is Array arr ? arr.Clone() : p.Value;
            return new UndoSnapshot
            {
                Shader = m_Shader,
                UnresolvedShader = m_State.m_UnresolvedShader,
                ValidatedFloats = m_State.m_ValidatedFloats != null ? new Dictionary<int, (float, float)>(m_State.m_ValidatedFloats) : null,
                CustomRenderQueue = m_CustomRenderQueue,
                SerializedQueue = m_SerializedQueue,
                SerializedInstancing = m_State.m_SerializedInstancing,
                SerializedDoubleSidedGI = m_State.m_SerializedDoubleSidedGI,
                SerializedGIFlags = m_State.m_SerializedGIFlags,
                Floats = new Dictionary<int, float>(m_Floats),
                Ints = new Dictionary<int, int>(m_Ints),
                Vectors = new Dictionary<int, Vector4>(m_Vectors),
                Matrices = new Dictionary<int, Matrix4x4>(m_Matrices),
                Textures = textures,
                Buffers = new Dictionary<int, object>(m_Buffers),
                ConstantBufferRanges = m_State.m_ConstantBufferRanges is { Count: > 0 }
                    ? new Dictionary<int, (int Offset, int Size)>(m_State.m_ConstantBufferRanges)
                    : null,
                Arrays = arrays,
                Keywords = new HashSet<string>(m_Keywords),
                KeywordExtras = new List<string>(m_KeywordExtras),
                Tags = new Dictionary<string, string>(m_Tags),
                EnableInstancing = m_EnableInstancing,
                GIFlags = m_GIFlags,
                DoubleSidedGI = m_DoubleSidedGI,
                Parent = m_Parent,
                Own = m_Own != null ? new HashSet<int>(m_Own) : null,
                Locked = m_Locked != null ? new HashSet<int>(m_Locked) : null,
                AllowLocking = m_State.m_AllowLocking,
                OwnSerialized = m_State.m_OwnSerialized,
                LockedSerialized = m_State.m_LockedSerialized,
                DisabledPasses = m_DisabledPasses?.Clone(),
                InheritQueue = m_InheritQueue,
                InheritFlags = m_InheritFlags,
                InheritKeywords = m_InheritKeywords,
                Sheet = m_Sheet?.Clone(),
                ScriptSet = new HashSet<int>(m_ScriptSet),
                RawBindings = new HashSet<int>(m_RawBindings),
                VectorsAfterTexture = new HashSet<int>(m_VectorsAfterTexture),
                TextureNames = new HashSet<int>(m_TextureNames),
            };
        }

        internal void RestoreUndoSnapshot(UndoSnapshot s)
        {
            if (s == null) return;
            StopMeasuringPropertyStorage();
            m_Shader = s.Shader;
            m_State.m_UnresolvedShader = s.UnresolvedShader;
            m_State.m_ValidatedFloats = s.ValidatedFloats != null ? new Dictionary<int, (float, float)>(s.ValidatedFloats) : null;
            m_CustomRenderQueue = s.CustomRenderQueue;
            m_SerializedQueue = s.SerializedQueue;
            m_State.m_SerializedInstancing = s.SerializedInstancing;
            m_State.m_SerializedDoubleSidedGI = s.SerializedDoubleSidedGI;
            m_State.m_SerializedGIFlags = s.SerializedGIFlags;
            m_Floats.Clear(); foreach (var p in s.Floats) m_Floats[p.Key] = p.Value;
            m_Ints.Clear(); foreach (var p in s.Ints) m_Ints[p.Key] = p.Value;
            m_Vectors.Clear(); foreach (var p in s.Vectors) m_Vectors[p.Key] = p.Value;
            m_Matrices.Clear(); foreach (var p in s.Matrices) m_Matrices[p.Key] = p.Value;
            m_Textures.Clear();
            foreach (var p in s.Textures)
            {
                var slot = NewSlot();
                slot.Texture = p.Value.Texture;
                slot.Unresolved = p.Value.Unresolved;
                slot.Element = p.Value.Element;
                slot.ElementBinding = p.Value.ElementBinding;
                slot.Scale = p.Value.Scale;
                slot.Offset = p.Value.Offset;
                m_Textures[p.Key] = slot;
            }
            m_Buffers.Clear(); foreach (var p in s.Buffers) m_Buffers[p.Key] = p.Value;
            if (s.ConstantBufferRanges is { Count: > 0 })
            {
                m_State.m_ConstantBufferRanges ??= new Dictionary<int, (int Offset, int Size)>(s.ConstantBufferRanges.Count);
                m_State.m_ConstantBufferRanges.Clear();
                foreach (var p in s.ConstantBufferRanges) m_State.m_ConstantBufferRanges[p.Key] = p.Value;
            }
            else
            {
                m_State.m_ConstantBufferRanges?.Clear();
            }
            m_Arrays.Clear(); foreach (var p in s.Arrays) m_Arrays[p.Key] = p.Value is Array arr ? arr.Clone() : p.Value;
            m_Keywords.Clear(); foreach (var k in s.Keywords) m_Keywords.Add(k);
            m_KeywordExtras.Clear(); m_KeywordExtras.AddRange(s.KeywordExtras);
            m_Tags.Clear(); foreach (var t in s.Tags) m_Tags[t.Key] = t.Value;
            m_EnableInstancing = s.EnableInstancing;
            m_GIFlags = s.GIFlags;
            m_DoubleSidedGI = s.DoubleSidedGI;
            m_Parent = s.Parent;
            m_Own = s.Own != null ? new HashSet<int>(s.Own) : null;
            m_Locked = s.Locked != null ? new HashSet<int>(s.Locked) : null;
            m_State.m_AllowLocking = s.AllowLocking;
            m_State.m_OwnSerialized = s.OwnSerialized;
            m_State.m_LockedSerialized = s.LockedSerialized;
            m_DisabledPasses = s.DisabledPasses?.Clone();
            m_InheritQueue = s.InheritQueue;
            m_InheritFlags = s.InheritFlags;
            m_InheritKeywords = s.InheritKeywords;
            m_Sheet = s.Sheet?.Clone();
            m_ScriptSet.Clear(); foreach (var id in s.ScriptSet) m_ScriptSet.Add(id);
            m_RawBindings.Clear(); foreach (var id in s.RawBindings) m_RawBindings.Add(id);
            m_VectorsAfterTexture.Clear(); foreach (var id in s.VectorsAfterTexture) m_VectorsAfterTexture.Add(id);
            m_TextureNames.Clear(); foreach (var id in s.TextureNames) m_TextureNames.Add(id);
            m_InheritedVersion = -1;
            MarkChanged();
        }

        /// <summary>Copies the properties this material's shader declares (measured: a shader
        /// without _MainTex gets no texture slot), the states of the keywords both shaders declare,
        /// and the settings every material has: double-sided GI, instancing, render queue (the
        /// override as stored, as <see cref="CopyPropertiesFromMaterial"/>) and GI flags
        /// (documented, 6000.0). Keyword states are not copied while either keyword space is
        /// unknown (warns). Into a variant, as <see cref="CopyPropertiesFromMaterial"/>.</summary>
        public void CopyMatchingPropertiesFromMaterial(Material mat)
        {
            if (mat == null) throw new ArgumentNullException(nameof(mat));
            mat.Inherit();
            Inherit();
            if (mat == this) return;
            if (m_Parent != null)
                Unbound.Runtime.Stubs.Ignored("Material.CopyMatchingPropertiesFromMaterial into a material variant",
                    "copies the values without making them overrides: a later change of the parent can replace them");
            RecordProfilerCopyMatchingPropertiesFrom(mat);
            bool Declares(int id) => Declared(id) != null;
            foreach (var p in mat.m_Floats) if (Declares(p.Key)) m_Floats[p.Key] = p.Value;
            foreach (var p in mat.m_Ints) if (Declares(p.Key)) m_Ints[p.Key] = p.Value;
            foreach (var p in mat.m_Vectors) if (Declares(p.Key)) m_Vectors[p.Key] = p.Value;
            foreach (var p in mat.m_Matrices) if (Declares(p.Key)) m_Matrices[p.Key] = p.Value;
            foreach (var p in mat.m_Textures)
                if (Declares(p.Key)) m_Textures[p.Key] = new TextureSlot { Texture = p.Value.Texture, Unresolved = p.Value.Unresolved, Element = p.Value.Element, ElementBinding = p.Value.ElementBinding, Scale = p.Value.Scale, Offset = p.Value.Offset };
            CopyMatchingKeywords(mat);
            m_DoubleSidedGI = mat.m_DoubleSidedGI;
            m_EnableInstancing = mat.m_EnableInstancing;
            m_CustomRenderQueue = mat.m_CustomRenderQueue;
            m_GIFlags = mat.m_GIFlags;
            MarkDirty();
        }

        /// <summary>A keyword both keyword spaces declare is on here when it is on there. Names
        /// either space does not declare, and given again or empty, stay as they are.</summary>
        void CopyMatchingKeywords(Material mat)
        {
            if (m_Keywords.Count == 0 && mat.m_Keywords.Count == 0) return;
            var mine = KeywordDeclarations;
            var theirs = mat.KeywordDeclarations;
            if (mine == null || theirs == null)
            {
                Unbound.Runtime.Stubs.Ignored("Material.CopyMatchingPropertiesFromMaterial keyword states",
                    "are not copied: whether both shaders declare a keyword is not known");
                return;
            }
            bool Both(string k) => mine.IndexOf(k) >= 0 && theirs.IndexOf(k) >= 0;
            var on = new List<string>();
            var off = new List<string>();
            foreach (var k in mat.m_Keywords) if (!m_Keywords.Contains(k) && Both(k)) on.Add(k);
            foreach (var k in m_Keywords) if (!mat.m_Keywords.Contains(k) && Both(k)) off.Add(k);
            if (on.Count == 0 && off.Count == 0) return;
            OwnKeywords();
            foreach (var k in on) m_Keywords.Add(k);
            foreach (var k in off) m_Keywords.Remove(k);
        }

        /// <summary>Interpolates the colors, floats, vectors and texture scales and offsets both
        /// materials have (textures stay). In a linear project colors, and floats marked [Gamma],
        /// interpolate in linear space (measured: tests/projects/builtinfx material.lerp.*).</summary>
        public void Lerp(Material start, Material end, float t)
        {
            if (start == null) throw new ArgumentNullException(nameof(start));
            if (end == null) throw new ArgumentNullException(nameof(end));
            start.Inherit();
            end.Inherit();
            Inherit();
            StopMeasuringPropertyStorage();
            bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
            foreach (var p in start.m_Floats)
            {
                if (!end.m_Floats.TryGetValue(p.Key, out var e)) continue;
                if (linear && IsGamma(start.m_Shader, p.Key))
                    m_Floats[p.Key] = Mathf.LinearToGammaSpace(Mathf.Lerp(Mathf.GammaToLinearSpace(p.Value), Mathf.GammaToLinearSpace(e), t));
                else m_Floats[p.Key] = Mathf.Lerp(p.Value, e, t);
            }
            foreach (var p in start.m_Vectors)
            {
                if (!end.m_Vectors.TryGetValue(p.Key, out var e)) continue;
                bool color = (start.m_Shader?.PropertyById(p.Key)?.Type ?? ShaderPropertyType.Color) == ShaderPropertyType.Color;
                if (linear && color)
                {
                    var c = Color.Lerp(((Color)p.Value).linear, ((Color)e).linear, t).gamma;
                    c.a = Mathf.Lerp(p.Value.w, e.w, t);
                    m_Vectors[p.Key] = c;
                }
                else m_Vectors[p.Key] = Vector4.Lerp(p.Value, e, t);
            }
            foreach (var p in start.m_Textures)
            {
                if (!end.m_Textures.TryGetValue(p.Key, out var e)) continue;
                var slot = Slot(p.Key);
                slot.Scale = Vector2.Lerp(p.Value.Scale, e.Scale, t);
                slot.Offset = Vector2.Lerp(p.Value.Offset, e.Offset, t);
            }
            MarkDirty();
        }

        static bool IsGamma(Shader shader, int nameID)
        {
            var info = shader?.PropertyById(nameID);
            if (info != null && (info.Flags & ShaderPropertyFlags.Gamma) != 0) return true;
            // A built-in shader's attributes come from the renderer's reading of its source.
            return shader != null && ShaderPassInfo.Of(shader) is { } passes && passes.Gamma.Contains(Shader.IdToName(nameID) ?? "");
        }

        /// <summary>A checksum of what the material draws with: its shader, queue, keywords and
        /// property values (equal settings, equal checksums; Unity's own values differ).</summary>
        public int ComputeCRC()
        {
            Inherit();
            uint crc = 0xffffffffu;
            void Add(string s) { foreach (char c in s ?? "") crc = Crc(crc, (byte)c, (byte)(c >> 8)); }
            void Bytes(float f) { int b = BitConverter.SingleToInt32Bits(f); crc = Crc(Crc(crc, (byte)b, (byte)(b >> 8)), (byte)(b >> 16), (byte)(b >> 24)); }
            Add(m_Shader?.name);
            Bytes(renderQueue);
            var keywords = new List<string>(m_Keywords);
            keywords.Sort(StringComparer.Ordinal);
            foreach (var k in keywords) Add(k);
            foreach (var p in Sorted(m_Floats)) { Bytes(p.Key); Bytes(p.Value); }
            foreach (var p in Sorted(m_Ints)) { Bytes(p.Key); Bytes(p.Value); }
            foreach (var p in Sorted(m_Vectors)) { Bytes(p.Key); Bytes(p.Value.x); Bytes(p.Value.y); Bytes(p.Value.z); Bytes(p.Value.w); }
            foreach (var p in Sorted(m_Textures))
            {
                Bytes(p.Key);
                Bytes(p.Value.Texture != null ? p.Value.Texture.GetInstanceID() : 0);
                Bytes(p.Value.Scale.x); Bytes(p.Value.Scale.y); Bytes(p.Value.Offset.x); Bytes(p.Value.Offset.y);
            }
            return (int)~crc;
        }

        static List<KeyValuePair<int, T>> Sorted<T>(Dictionary<int, T> d)
        {
            var list = new List<KeyValuePair<int, T>>(d);
            list.Sort((a, b) => a.Key.CompareTo(b.Key));
            return list;
        }

        static uint Crc(uint crc, byte a, byte b)
        {
            foreach (var x in new[] { a, b })
            {
                crc ^= x;
                for (int k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
            return crc;
        }

        // ------------------------------------------------------------------ serialized data

        internal void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            StopMeasuringPropertyStorage();
            var shaderRef = body.Ref("m_Shader");
            var shader = shaderRef.IsNull ? null : resolver.Resolve(shaderRef, typeof(Shader)) as Shader;
            m_State.m_UnresolvedShader = shader == null ? shaderRef : null;
            m_Shader = shader != null ? shader : ErrorShader;
            m_CustomRenderQueue = body.Int("m_CustomRenderQueue", -1);
            m_SerializedQueue = m_CustomRenderQueue;
            var keywords = body.Str("m_ShaderKeywords");
            bool hasLegacyKeywords = !string.IsNullOrWhiteSpace(keywords);
            foreach (var k in keywords.Split(' ', StringSplitOptions.RemoveEmptyEntries)) m_Keywords.Add(k);
            // Keywords the shader does not declare are kept too (shaderKeywords lists them), as
            // often and as empty as the lists have them.
            var listed = new HashSet<string>(StringComparer.Ordinal);
            List<string> yamlValidKeywords = null;
            List<string> yamlInvalidKeywords = null;
            foreach (var list in new[] { "m_ValidKeywords", "m_InvalidKeywords" })
                foreach (var k in body.Get(list)?.Seq() ?? Array.Empty<YNode>())
                {
                    if (k.Kind != YKind.Scalar) continue;
                    if (k.Scalar.Length == 0 || !listed.Add(k.Scalar)) m_KeywordExtras.Add(k.Scalar);
                    else
                    {
                        m_Keywords.Add(k.Scalar);
                        if (list == "m_ValidKeywords") (yamlValidKeywords ??= new List<string>()).Add(k.Scalar);
                        else (yamlInvalidKeywords ??= new List<string>()).Add(k.Scalar);
                    }
                }
            foreach (var pass in body.Get("disabledShaderPasses")?.Seq() ?? Array.Empty<YNode>())
                if (pass.Kind == YKind.Scalar && pass.Scalar.Length > 0)
                    (m_DisabledPasses ??= new DisabledPassList()).AddAsRead(pass.Scalar);
            var tags = body.Get("stringTagMap");
            if (tags != null && tags.Kind == YKind.Map)
                for (int i = 0; i < tags.Keys.Length; i++) m_Tags[tags.Keys[i]] = tags.Values[i].AsString();
            var saved = body.Get("m_SavedProperties");
            // The sheet lists exactly the entries read (measured: tests/projects/toolapis matx.partial).
            var sheet = new SavedSheet();
            m_Sheet = sheet;
            if (saved != null)
            {
                foreach (var (name, value) in Entries(saved.Get("m_TexEnvs")))
                {
                    sheet.List(SheetKind.Textures).Add(Shader.PropertyToID(name));
                    var slot = Slot(Shader.PropertyToID(name));
                    var texRef = value.Ref("m_Texture");
                    slot.Texture = texRef.IsNull ? null : resolver.Resolve(texRef, typeof(Texture)) as Texture;
                    slot.Unresolved = slot.Texture == null && !texRef.IsNull ? texRef : null;
                    slot.Scale = value.Get("m_Scale") != null ? value.Vector2("m_Scale") : Vector2.one;
                    slot.Offset = value.Vector2("m_Offset");
                }
                TakeNonModifiableTextures();
                foreach (var (name, value) in Entries(saved.Get("m_Floats")))
                {
                    int id = Shader.PropertyToID(name);
                    sheet.List(SheetKind.Floats).Add(id);
                    m_Floats[id] = value.AsFloat();
                }
                foreach (var (name, value) in Entries(saved.Get("m_Ints")))
                {
                    int id = Shader.PropertyToID(name);
                    sheet.List(SheetKind.Ints).Add(id);
                    m_Ints[id] = value.AsInt();
                }
                foreach (var (name, value) in Entries(saved.Get("m_Colors")))
                {
                    int id = Shader.PropertyToID(name);
                    sheet.List(SheetKind.Colors).Add(id);
                    m_Vectors[id] = new Vector4(value.Float("r"), value.Float("g"), value.Float("b"), value.Float("a"));
                }
            }
            // Instancing and GI flags (a variant takes its parent's, its own unless overridden).
            m_EnableInstancing = body.Bool("m_EnableInstancingVariants");
            m_DoubleSidedGI = body.Bool("m_DoubleSidedGI");
            m_GIFlags = (MaterialGlobalIlluminationFlags)body.Int("m_LightmapFlags", (int)MaterialGlobalIlluminationFlags.EmissiveIsBlack);
            m_State.m_SerializedInstancing = m_EnableInstancing;
            m_State.m_SerializedDoubleSidedGI = m_DoubleSidedGI;
            m_State.m_SerializedGIFlags = m_GIFlags;
            m_State.m_AllowLocking = body.Get("m_AllowLocking") != null ? body.Bool("m_AllowLocking") : true;
            // Properties locked for variants: names separated by spaces (do not mark dirty on load).
            foreach (var name in body.Str("m_LockedProperties").Split(' ', StringSplitOptions.RemoveEmptyEntries))
                (m_Locked ??= new HashSet<int>()).Add(Shader.PropertyToID(name));
            var parentRef = body.Ref("m_Parent");
            if (!parentRef.IsNull && resolver.Resolve(parentRef, typeof(Material)) is Material parentMaterial && parentMaterial != this)
            {
                // The saved properties are the variant's overrides; the rest is the parent's
                // (6000.0 stores only those, with m_ModifiedSerializedProperties flagging the
                // overridden settings: none here takes the parent's queue, keywords and flags).
                m_Parent = parentMaterial;
                m_Own = new HashSet<int>();
                foreach (var key in new[] { "m_TexEnvs", "m_Floats", "m_Ints", "m_Colors" })
                    foreach (var (name, _) in Entries(saved?.Get(key)))
                        m_Own.Add(Shader.PropertyToID(name));
                var modified = (MaterialSerializedProperty)body.Long("m_ModifiedSerializedProperties");
                m_State.m_OwnSerialized = modified;
                m_InheritQueue = (modified & MaterialSerializedProperty.CustomRenderQueue) == 0;
                m_InheritFlags = true;
                bool ownKeywords = (body.Get("m_ValidKeywords")?.Count ?? 0) + (body.Get("m_InvalidKeywords")?.Count ?? 0) > 0;
                m_InheritKeywords = !ownKeywords;
                m_InheritedVersion = -1;
            }
            AddTextureNames();
            MarkChanged();
            // A material sub-asset of an imported model: made by its importer.
            if (body.Get("m_UnboundMaterialImport") is YNode import && import.Kind == YKind.Map)
                EditorHooks.Current.ApplyModelMaterialImport(this, import, resolver);
            else
                StartMeasuringSerializedMaterial(yamlValidKeywords, yamlInvalidKeywords, hasLegacyKeywords);
        }

        /// <summary>
        /// What a SerializedObject applied: the material becomes what its serialized data reads
        /// as, as a loaded one does (<see cref="ReadSerialized"/>): the saved properties, keywords,
        /// passes, tags, locks, queue and flags it holds replace the material's, so values a script
        /// set for names the sheet does not list are gone and a declared property the sheet leaves
        /// out reads its shader's default (measured: tests/projects/toolapis matx.edit, mat.after).
        /// Matrices and arrays set from script are gone too (tests/projects/materialnames
        /// serialized.*); buffers (unmeasured) and the parent stay.
        /// </summary>
        internal void ApplySerialized(YNode body, IReferenceResolver resolver)
        {
            Inherit();
            var parent = m_Parent;
            if (parent != null)
                Unbound.Runtime.Stubs.Ignored("SerializedObject.ApplyModifiedProperties on a material variant",
                    "is not measured: the applied sheet becomes the variant's overrides, the rest is taken from the parent again");
            m_Floats.Clear(); m_Ints.Clear(); m_Vectors.Clear(); m_RawBindings.Clear(); m_VectorsAfterTexture.Clear();
            m_State.m_ValidatedFloats = null;
            m_Keywords.Clear(); m_KeywordExtras.Clear(); m_Tags.Clear(); m_TextureNames.Clear();
            m_DisabledPasses = null;
            m_Locked = null;
            // Matrices and arrays, which the sheet never holds, go too (tests/projects/materialnames
            // serialized.after); other releases keep them (unmeasured).
            if (Compat.MaterialScriptNamesMeasured)
            {
                m_Matrices.Clear();
                m_Arrays.Clear();
            }
            m_ScriptSet.RemoveWhere(id => !m_Matrices.ContainsKey(id) && !m_Buffers.ContainsKey(id) && !m_Arrays.ContainsKey(id));
            foreach (var p in m_Textures)
            {
                p.Value.Texture = null;
                (m_State.m_SpareSlots ??= new List<TextureSlot>()).Add(p.Value);
            }
            m_Textures.Clear();
            m_Name = body.Str("m_Name");
            hideFlags = (HideFlags)body.Int("m_ObjectHideFlags");
            ReadSerialized(body, resolver);
            if (parent != null)
            {
                // The data has no parent field: the variant keeps its parent, overrides what the
                // sheet lists and takes the rest from the parent again.
                m_Own = new HashSet<int>();
                foreach (var kind in new[] { SheetKind.Textures, SheetKind.Ints, SheetKind.Floats, SheetKind.Colors })
                    AddAll(m_Own, m_Sheet.List(kind));
                m_InheritedVersion = -1;
                Inherit();
            }
        }

        /// <summary>A built-in Material's stored state from its record (the install's object as
        /// the host reads it: references as {fileID, guid} into the built-in files), read as a
        /// project material's: its shader, keywords, saved properties and flags.</summary>
        internal void ReadBuiltinRecord(System.Text.Json.JsonElement fields)
        {
            if (fields.ValueKind != System.Text.Json.JsonValueKind.Object)
                throw new FormatException($"the record of built-in Material '{m_Name}' is not an object");
            ReadSerialized(YNode.FromJson(fields), BuiltinReferences.Instance);
        }

        /// <summary>References of the install's built-in resource files, resolved to their objects.</summary>
        sealed class BuiltinReferences : IReferenceResolver
        {
            internal static readonly BuiltinReferences Instance = new BuiltinReferences();

            public Object Resolve(ObjectRef reference, Type expected) =>
                reference.Guid == null || reference.FileId == 0 ? null : BuiltinShaders.Resolve(reference.Guid, reference.FileId);
        }

        /// <summary>Saved properties are lists of one-key maps (`- _Color: {...}`), or maps in old files.</summary>
        static IEnumerable<(string, YNode)> Entries(YNode list)
        {
            if (list == null) yield break;
            if (list.Kind == YKind.Map)
            {
                for (int i = 0; i < list.Keys.Length; i++) yield return (list.Keys[i], list.Values[i]);
                yield break;
            }
            foreach (var item in list.Seq())
            {
                if (item.Kind != YKind.Map) continue;
                if (item.Keys.Length == 1) yield return (item.Keys[0], item.Values[0]);
                else if (item.Get("first") is YNode first)
                    yield return (first.Kind == YKind.Map ? first.Str("name") : first.AsString(), item.Get("second"));
            }
        }

        /// <summary>Measured in materialcolortransfer: Color converts unless HDR; [Gamma]
        /// requests conversion for Color, Vector and Float, including HDR Color. CPU storage
        /// retains the assigned value. Packets carry working-space values just like draw overrides.</summary>
        internal bool ConvertsProperty(int id)
        {
            if (QualitySettings.activeColorSpace != ColorSpace.Linear || m_RawBindings.Contains(id)) return false;
            // Built-in Shader objects have only a minimal managed property list. Use the
            // selected source's binding flags when the renderer can supply them.
            var bindings = ShaderPassInfo.Of(m_Shader);
            if (bindings != null && bindings.Found && bindings.ColorProperties != null)
                return bindings.ColorProperties.Contains(Shader.IdToName(id) ?? "");
            var p = m_Shader?.PropertyById(id);
            return p != null && ((p.Flags & ShaderPropertyFlags.Gamma) != 0 ||
                (p.Type == ShaderPropertyType.Color && (p.Flags & ShaderPropertyFlags.HDR) == 0));
        }

        // ------------------------------------------------------------------ renderer side

        /// <summary>Sends the material to the renderer when it changed; returns its handle.</summary>
        int m_LodEpoch { get => m_State.m_LodEpoch; set => m_State.m_LodEpoch = value; }
        int m_DestroyedTextureEpoch { get => m_State.m_DestroyedTextureEpoch; set => m_State.m_DestroyedTextureEpoch = value; }
        int m_TextureSyncEpoch { get => m_State.m_TextureSyncEpoch; set => m_State.m_TextureSyncEpoch = value; }
        bool m_HasDynamicScaleTexture { get => m_State.m_HasDynamicScaleTexture; set => m_State.m_HasDynamicScaleTexture = value; }
        float m_DynamicScaleW { get => m_State.m_DynamicScaleW; set => m_State.m_DynamicScaleW = value; }
        float m_DynamicScaleH { get => m_State.m_DynamicScaleH; set => m_State.m_DynamicScaleH = value; }
        string m_SentShader { get => m_State.m_SentShader; set => m_State.m_SentShader = value; }

        /// <summary>Whether <paramref name="slot"/> already holds the exact GPU handle, pending-upload
        /// state, and HDR decode value that <see cref="Sync"/> would emit for <paramref name="value"/>
        /// and <paramref name="element"/> without triggering any upload side effects.</summary>
        static bool MatchesSentTexture(TextureSlot slot, Texture value, RenderTextureSubElement element)
        {
            if (value is null)
                return slot.SentHandle == 0 && ReferenceEquals(slot.SentHdrDecode, HdrDecode.Of(null));
            if (!value)
                return slot.SentDestroyed && slot.SentHandle != 0 && ReferenceEquals(slot.SentHdrDecode, HdrDecode.Of(value));
            if (!ReferenceEquals(slot.SentHdrDecode, HdrDecode.Of(value)))
                return false;
            if (value is RenderTexture rt)
            {
                var binding = TextureElements.Of(rt, element);
                if (binding == TextureElements.Binding.Nothing)
                    return slot.SentHandle == 0;
                if (rt.HasPendingGpuSync)
                    return false;
                ulong rtExpected = binding switch
                {
                    TextureElements.Binding.Depth => rt.m_NativeHandle | TextureElements.DepthElement,
                    TextureElements.Binding.Stencil => rt.m_NativeHandle | TextureElements.StencilElement,
                    _ => rt.m_NativeHandle,
                };
                return slot.SentHandle == rtExpected;
            }
            if (value.HasPendingGpuSync)
                return false;
            ulong expected = value is SparseTexture sparse
                ? (sparse.Tiles != null ? sparse.Tiles.m_NativeHandle : 0)
                : value.m_NativeHandle;
            return slot.SentHandle == expected;
        }

        /// <summary>Whether <paramref name="hdr"/> is a texture's `_HDR` whose texture was set after
        /// any vector of that name.</summary>
        bool IsStaleSerializedTexture(int id) =>
            !m_ScriptSet.Contains(id) && m_Shader?.PropertyById(id)?.Type is ShaderPropertyType declaredTex && declaredTex != ShaderPropertyType.Texture;

        bool TextureDecodeWins(int hdr) =>
            HdrDecode.TextureOf(hdr, out int texture) && m_Textures.ContainsKey(texture)
            && !IsStaleSerializedTexture(texture) && !m_VectorsAfterTexture.Contains(hdr);

        /// <summary>The texture handle a property holding <paramref name="texture"/> sends: a
        /// destroyed texture the material still holds samples opaque black, whatever the
        /// property's default (matches the Unity 6000.0.71f1 Editor, tests/projects/defaulttextures
        /// destroyed.*).</summary>
        internal static ulong SentTexture(Texture texture, RenderTextureSubElement element) =>
            texture is not null && !texture ? TextureHandles.Of(TextureElements.DestroyedTexture) : TextureElements.MaterialHandle(texture, element);

        sealed class SyncScratch
        {
            static readonly Stack<SyncScratch> s_Pool = new Stack<SyncScratch>();

            internal byte[] Bytes = new byte[4096];
            internal int ByteLength;
            internal float[] Floats = new float[256];
            internal int FloatLength;
            internal MaterialPropertyPacket[] Props = new MaterialPropertyPacket[64];
            internal int[] NameOffsets = new int[64];
            internal int[] DataOffsets = new int[64];
            internal int PropCount;

            internal static SyncScratch Rent() => s_Pool.Count > 0 ? s_Pool.Pop() : new SyncScratch();

            internal static void Return(SyncScratch s)
            {
                s.ByteLength = 0;
                s.FloatLength = 0;
                s.PropCount = 0;
                s_Pool.Push(s);
            }

            internal static void ClearDomainState() => s_Pool.Clear();

            void EnsureBytes(int extra)
            {
                int need = ByteLength + extra;
                if (need <= Bytes.Length) return;
                Array.Resize(ref Bytes, Math.Max(Bytes.Length * 2, need));
            }

            void EnsureFloats(int extra)
            {
                int need = FloatLength + extra;
                if (need <= Floats.Length) return;
                Array.Resize(ref Floats, Math.Max(Floats.Length * 2, need));
            }

            void EnsureProps()
            {
                if (PropCount < Props.Length) return;
                int next = Props.Length * 2;
                Array.Resize(ref Props, next);
                Array.Resize(ref NameOffsets, next);
                Array.Resize(ref DataOffsets, next);
            }

            internal (int Offset, int Length) WriteUtf8(string s)
            {
                int offset = ByteLength;
                if (string.IsNullOrEmpty(s)) return (offset, 0);
                int count = Encoding.UTF8.GetByteCount(s);
                EnsureBytes(count);
                Encoding.UTF8.GetBytes(s, 0, s.Length, Bytes, offset);
                ByteLength = offset + count;
                return (offset, count);
            }

            internal (int Offset, int Length) WriteKeywords(HashSet<string> keywords)
            {
                int offset = ByteLength;
                bool first = true;
                foreach (var kw in keywords)
                {
                    if (!first)
                    {
                        EnsureBytes(1);
                        Bytes[ByteLength++] = (byte)' ';
                    }
                    first = false;
                    if (!string.IsNullOrEmpty(kw))
                    {
                        int count = Encoding.UTF8.GetByteCount(kw);
                        EnsureBytes(count);
                        Encoding.UTF8.GetBytes(kw, 0, kw.Length, Bytes, ByteLength);
                        ByteLength += count;
                    }
                }
                return (offset, ByteLength - offset);
            }

            internal (int Offset, int Length) WritePropertyName(int id)
            {
                int offset = ByteLength;
                var framed = Shader.IdToFramedUtf8(id);
                if (framed != null && framed.Length > 4)
                {
                    int len = framed.Length - 4;
                    EnsureBytes(len);
                    Buffer.BlockCopy(framed, 4, Bytes, offset, len);
                    ByteLength = offset + len;
                    return (offset, len);
                }
                return WriteUtf8(Shader.IdToName(id) ?? "");
            }

            internal int WriteMatrix(in Matrix4x4 m)
            {
                int offset = FloatLength;
                EnsureFloats(16);
                for (int i = 0; i < 16; i++) Floats[offset + i] = m[i];
                FloatLength = offset + 16;
                return offset;
            }

            internal int WriteArray(object value, out int components, out int length)
            {
                switch (value)
                {
                    case float[] fs:
                    {
                        components = 1;
                        length = fs.Length;
                        int offset = FloatLength;
                        EnsureFloats(length);
                        Array.Copy(fs, 0, Floats, offset, length);
                        FloatLength = offset + length;
                        return offset;
                    }
                    case Vector4[] vs:
                    {
                        components = 4;
                        length = vs.Length * 4;
                        int offset = FloatLength;
                        EnsureFloats(length);
                        for (int i = 0; i < vs.Length; i++)
                        {
                            int j = offset + i * 4;
                            Floats[j] = vs[i].x;
                            Floats[j + 1] = vs[i].y;
                            Floats[j + 2] = vs[i].z;
                            Floats[j + 3] = vs[i].w;
                        }
                        FloatLength = offset + length;
                        return offset;
                    }
                    case Matrix4x4[] ms:
                    {
                        components = 16;
                        length = ms.Length * 16;
                        int offset = FloatLength;
                        EnsureFloats(length);
                        for (int i = 0; i < ms.Length; i++)
                        {
                            int j = offset + i * 16;
                            for (int k = 0; k < 16; k++) Floats[j + k] = ms[i][k];
                        }
                        FloatLength = offset + length;
                        return offset;
                    }
                    default:
                        components = 0;
                        length = 0;
                        return -1;
                }
            }

            internal void AddProp(int id, int kind, Vector4 value, ulong texture, Vector4 st, int dataOffset = -1, int dataLength = 0, int components = 0)
            {
                var (nameOffset, nameLen) = WritePropertyName(id);
                EnsureProps();
                int idx = PropCount++;
                NameOffsets[idx] = nameOffset;
                DataOffsets[idx] = dataOffset;
                Props[idx] = new MaterialPropertyPacket
                {
                    Kind = kind,
                    Value = value,
                    Texture = texture,
                    TextureST = st,
                    NameLength = nameLen,
                    DataLength = dataLength,
                    Components = components,
                };
            }
        }

        internal static void ClearSyncPool()
        {
            SyncScratch.ClearDomainState();
            s_ScaleOffsetCache.Clear();
        }

        bool ConvertsPropertyFast(int id, bool linear, ShaderPassInfo bindings)
        {
            if (!linear || m_RawBindings.Contains(id)) return false;
            if (bindings != null && bindings.Found && bindings.ColorProperties != null)
                return bindings.ColorProperties.Contains(Shader.IdToName(id) ?? "");
            var p = m_Shader?.PropertyById(id);
            return p != null && ((p.Flags & ShaderPropertyFlags.Gamma) != 0 ||
                (p.Type == ShaderPropertyType.Color && (p.Flags & ShaderPropertyFlags.HDR) == 0));
        }

        internal unsafe ulong Sync(bool profileDraw = true)
        {
            if (!m_Dirty && m_Handle != 0 && m_Parent == null && PendingEditorValidation == PendingValidation.None
                && m_LodEpoch == Shader.s_LodEpoch
                && m_DestroyedTextureEpoch == Texture.s_DestroyedEpoch
                && (m_Textures.Count == 0 || m_TextureSyncEpoch == Texture.s_SyncEpoch)
                && (!m_HasDynamicScaleTexture || (m_DynamicScaleW == ScalableBufferManager.widthScaleFactor && m_DynamicScaleH == ScalableBufferManager.heightScaleFactor)))
            {
                if (profileDraw) MarkProfilerDrawEmitted();
                return m_Handle;
            }
            ValidateDeferredEditorForDraw();
            if (profileDraw) MarkProfilerDrawEmitted();
            if (m_Handle == 0) m_Handle = RenderHandles.Next();
            // A maximum LOD changed: the shader goes again when the SubShader it names changed.
            if (m_LodEpoch != Shader.s_LodEpoch)
            {
                m_LodEpoch = Shader.s_LodEpoch;
                if (m_Shader != null && m_Shader.DrawnName != m_SentShader) m_Dirty = true;
            }
            Inherit();
            // A texture was destroyed since the last send: one the material holds samples
            // differently now (see DestroyedTexture).
            if (m_DestroyedTextureEpoch != Texture.s_DestroyedEpoch)
            {
                m_DestroyedTextureEpoch = Texture.s_DestroyedEpoch;
                if (!m_Dirty)
                    foreach (var p in m_Textures)
                        if (!p.Value.SentDestroyed && p.Value.Texture is not null && !p.Value.Texture) { m_Dirty = true; break; }
            }
            // A bound texture may have pending deferred pixel uploads (e.g. dynamic font atlas),
            // a changed native handle (e.g. Apply() on a previously un-uploaded texture or a
            // released RenderTexture), or a dynamic-resolution resize. Flush pending uploads even
            // when SetTexture was not called again, and only resend the material packet if a
            // bound handle or HDR decode value actually changed.
            if (m_Textures.Count > 0 && !m_Dirty
                && (m_TextureSyncEpoch != Texture.s_SyncEpoch
                    || (m_HasDynamicScaleTexture && (m_DynamicScaleW != ScalableBufferManager.widthScaleFactor || m_DynamicScaleH != ScalableBufferManager.heightScaleFactor))))
            {
                bool hasDynamicScale = false;
                foreach (var p in m_Textures)
                {
                    var slot = p.Value;
                    var tex = slot.Texture;
                    if (tex is null || !tex) continue;
                    if (tex is RenderTexture rt && rt.useDynamicScale) hasDynamicScale = true;
                    if (MatchesSentTexture(slot, tex, slot.Element)) continue;
                    ulong texHandle = SentTexture(tex, slot.Element);
                    if (texHandle != slot.SentHandle || !ReferenceEquals(slot.SentHdrDecode, HdrDecode.Of(tex)))
                    {
                        m_Dirty = true;
                        break;
                    }
                }
                if (!m_Dirty)
                {
                    m_HasDynamicScaleTexture = hasDynamicScale;
                    m_TextureSyncEpoch = Texture.s_SyncEpoch;
                    m_DynamicScaleW = ScalableBufferManager.widthScaleFactor;
                    m_DynamicScaleH = ScalableBufferManager.heightScaleFactor;
                }
            }
            if (!m_Dirty) return m_Handle;
            m_Dirty = false;
            m_SentShader = m_Shader != null ? m_Shader.DrawnName : "Hidden/InternalErrorShader";
            bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
            var bindings = linear ? ShaderPassInfo.Of(m_Shader) : null;
            var scratch = SyncScratch.Rent();
            try
            {
                var (shaderOffset, shaderLen) = scratch.WriteUtf8(m_SentShader);
                var (kwOffset, kwLen) = scratch.WriteKeywords(m_Keywords);
                FillSyncScratch(scratch, linear, bindings);
                int count = scratch.PropCount;
                fixed (byte* b = scratch.Bytes)
                fixed (float* f = scratch.Floats)
                fixed (MaterialPropertyPacket* p = scratch.Props)
                {
                    for (int i = 0; i < count; i++)
                    {
                        p[i].Name = b + scratch.NameOffsets[i];
                        int dOff = scratch.DataOffsets[i];
                        p[i].Data = dOff >= 0 ? f + dOff : null;
                    }
                    var packet = new MaterialPacket
                    {
                        ShaderName = b + shaderOffset,
                        ShaderNameLength = shaderLen,
                        RenderQueue = renderQueue,
                        Keywords = b + kwOffset,
                        KeywordsLength = kwLen,
                        PropertyCount = count,
                        Properties = count > 0 ? p : null,
                    };
                    Native.UpdateMaterial(m_Handle, &packet);
                }
            }
            finally
            {
                SyncScratch.Return(scratch);
            }
            return m_Handle;
        }

        void FillSyncScratch(SyncScratch scratch, bool linear, ShaderPassInfo bindings)
        {
            foreach (var p in m_Floats)
            {
                if (!m_ScriptSet.Contains(p.Key) && m_Shader?.PropertyById(p.Key)?.Type is ShaderPropertyType.Color or ShaderPropertyType.Vector or ShaderPropertyType.Texture)
                    continue;
                scratch.AddProp(p.Key, 0, new Vector4(ConvertsPropertyFast(p.Key, linear, bindings) ? Mathf.GammaToLinearSpace(p.Value) : p.Value, 0, 0, 0), 0, default);
            }
            foreach (var p in m_Ints)
            {
                if (!m_ScriptSet.Contains(p.Key) && m_Shader?.PropertyById(p.Key)?.Type is ShaderPropertyType.Color or ShaderPropertyType.Vector or ShaderPropertyType.Texture)
                    continue;
                scratch.AddProp(p.Key, 3, new Vector4(p.Value, 0, 0, 0), 0, default);
            }
            // `<name>_HDR` of every texture property: the texture's decode values, which Unity sets
            // with the texture, unless a vector of that name was set after it (matches the Unity
            // 6000.0.71f1 Editor, tests/projects/lightmapencoding material/* and precedence/*).
            foreach (var p in m_Textures)
                if (!IsStaleSerializedTexture(p.Key)) HdrDecode.IdOf(p.Key);
            foreach (var p in m_Vectors)
            {
                if (TextureDecodeWins(p.Key)) continue;
                if (!m_ScriptSet.Contains(p.Key) && m_Shader?.PropertyById(p.Key)?.Type is ShaderPropertyType.Float or ShaderPropertyType.Range or ShaderPropertyType.Int or ShaderPropertyType.Texture)
                    continue;
                scratch.AddProp(p.Key, 1, ConvertsPropertyFast(p.Key, linear, bindings) ? (Vector4)((Color)p.Value).linear : p.Value, 0, default);
            }
            bool hasDynamicScale = false;
            foreach (var p in m_Textures)
            {
                var tex = p.Value.Texture;
                p.Value.SentDestroyed = tex is not null && !tex;
                ulong texHandle = SentTexture(tex, p.Value.Element);
                p.Value.SentHandle = texHandle;
                object hdrDecode = HdrDecode.Of(tex);
                p.Value.SentHdrDecode = hdrDecode;
                if (tex is RenderTexture rt && rt && rt.useDynamicScale) hasDynamicScale = true;
                if (IsStaleSerializedTexture(p.Key))
                    continue;
                scratch.AddProp(p.Key, 2, default, texHandle, new Vector4(p.Value.Scale.x, p.Value.Scale.y, p.Value.Offset.x, p.Value.Offset.y));
                int hdr = HdrDecode.IdOf(p.Key);
                if (TextureDecodeWins(hdr) || !m_Vectors.ContainsKey(hdr))
                    scratch.AddProp(hdr, 1, (Vector4)hdrDecode, 0, default);
            }
            m_HasDynamicScaleTexture = hasDynamicScale;
            m_TextureSyncEpoch = Texture.s_SyncEpoch;
            m_DynamicScaleW = ScalableBufferManager.widthScaleFactor;
            m_DynamicScaleH = ScalableBufferManager.heightScaleFactor;
            foreach (var p in m_Buffers)
                scratch.AddProp(p.Key, 5, default, BufferHandle(p.Value), default);
            if (m_State.m_ConstantBufferRanges != null)
            {
                foreach (var p in m_State.m_ConstantBufferRanges)
                {
                    if (!Shader.TryGetConstantBufferRangeIds(p.Key, out int offsetId, out int sizeId)) continue;
                    scratch.AddProp(offsetId, 3, new Vector4(p.Value.Offset, 0, 0, 0), 0, default);
                    scratch.AddProp(sizeId, 3, new Vector4(p.Value.Size, 0, 0, 0), 0, default);
                }
            }
            foreach (var p in m_Matrices)
            {
                int dataOffset = scratch.WriteMatrix(p.Value);
                scratch.AddProp(p.Key, 4, default, 0, default, dataOffset, 16, 16);
            }
            foreach (var p in m_Arrays)
            {
                int dataOffset = scratch.WriteArray(p.Value, out int components, out int length);
                if (dataOffset >= 0) scratch.AddProp(p.Key, 6, default, 0, default, dataOffset, length, components);
            }
        }

        internal (string Name, int Kind, Vector4 Value, ulong Texture)[] CollectSyncedPropertiesForTests()
        {
            bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
            var bindings = linear ? ShaderPassInfo.Of(m_Shader) : null;
            var scratch = SyncScratch.Rent();
            try
            {
                FillSyncScratch(scratch, linear, bindings);
                var result = new (string, int, Vector4, ulong)[scratch.PropCount];
                for (int i = 0; i < scratch.PropCount; i++)
                {
                    var prop = scratch.Props[i];
                    string name = System.Text.Encoding.UTF8.GetString(scratch.Bytes, scratch.NameOffsets[i], prop.NameLength);
                    result[i] = (name, prop.Kind, prop.Value, prop.Texture);
                }
                return result;
            }
            finally
            {
                SyncScratch.Return(scratch);
            }
        }

        internal Material GetOrUpdateCanvasClipVariant(string clipKeyword, bool clipEnabled)
        {
            var s = m_State;
            var variant = s.m_CanvasClipVariant;
            if (variant == null || variant.m_Destroyed)
            {
                using (ObjectRegistry.AsAssets())
                    variant = new Material(this, measureProfilerAllocation: false) { hideFlags = HideFlags.HideAndDontSave, parent = null };
                s.m_CanvasClipVariant = variant;
                s.m_CanvasClipVariantVersion = -1;
                s.m_CanvasClipVariantSynced = false;
            }
            if (s.m_CanvasClipVariantVersion != m_Version)
            {
                variant.ResetToCopyOf(this);
                s.m_CanvasClipVariantVersion = m_Version;
                s.m_CanvasClipVariantSynced = false;
            }
            if (!s.m_CanvasClipVariantSynced || s.m_CanvasClipVariantEnabled != clipEnabled)
            {
                if (clipEnabled) variant.EnableKeyword(clipKeyword);
                else variant.DisableKeyword(clipKeyword);
                s.m_CanvasClipVariantEnabled = clipEnabled;
                s.m_CanvasClipVariantSynced = true;
            }
            return variant;
        }

        internal override void OnEngineDestroy()
        {
            var clipVariant = m_State.m_CanvasClipVariant;
            m_State.m_CanvasClipVariant = null;
            if (clipVariant != null && !clipVariant.m_Destroyed)
                DestroyImmediate(clipVariant, true);
            m_State.m_ProfilerBlockSource = null;
            Native.ReleaseMaterial(m_Handle);
            m_Handle = 0;
        }

        internal override Action CreateDetachedNativeReleaser()
        {
            ulong handle = m_Handle;
            return handle != 0 ? () => Native.ReleaseMaterial(handle) : null;
        }
    }


    public enum MaterialPropertyType
    {
        Float = 0,
        Int = 1,
        Vector = 2,
        Matrix = 3,
        Texture = 4,
        ConstantBuffer = 5,
        ComputeBuffer = 6,
    }

    [Flags]
    public enum MaterialGlobalIlluminationFlags
    {
        None = 0,
        RealtimeEmissive = 1,
        BakedEmissive = 2,
        EmissiveIsBlack = 4,
        AnyEmissive = 3,
    }

    internal enum MaterialSerializedProperty
    {
        None = 0,
        LightmapFlags = 2,
        EnableInstancingVariants = 4,
        DoubleSidedGI = 8,
        CustomRenderQueue = 16,
    }
}

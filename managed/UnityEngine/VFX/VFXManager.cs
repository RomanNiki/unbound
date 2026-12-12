using System;
using System.Collections.Generic;
using Unbound.Runtime;

namespace UnityEngine.VFX
{
    /// <summary>The effect's renderer: the component its outputs draw through.</summary>
    [ClassId(73398921)]
    [RejectDragAndDropMaterial]
    public sealed partial class VFXRenderer : Renderer
    {
        /// <summary>An effect's renderer starts without material slots, casting and receiving
        /// no shadows and using no probes (Unity 6000.0.71f1, tests/projects/defaultstate).</summary>
        [UnityEngine.Scripting.RequiredMember]
        public VFXRenderer()
        {
            m_Materials = System.Array.Empty<Material>();
            shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            receiveShadows = false;
            lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
            reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;
        }

        internal override void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            ReadRendererData(body, resolver);
            if (TryGetComponent<VisualEffect>(out var effect)) effect.SyncRendererFromAsset(this);
        }

        internal override void CopyFrom(Component source, Func<Object, Object> remap)
        {
            bool hasEffect = TryGetComponent<VisualEffect>(out var effect);
            CopyRendererData((Renderer)source, remap, copyMaterials: !hasEffect);
            if (hasEffect) effect.SyncRendererFromAsset(this);
        }

        /// <summary>The draws of the effect's outputs, system by system.</summary>
        internal override void CollectDraws(FrameBuilder.CameraContext camera, System.Collections.Generic.List<FrameBuilder.DrawItem> into)
        {
            if (TryGetComponent<VisualEffect>(out var effect)) effect.CollectDraws(this, camera, into);
        }

        /// <summary>The renderer's bounds are its effect's: the union of the systems' bounds.</summary>
        internal override Bounds GetLocalBounds() =>
            TryGetComponent<VisualEffect>(out var effect) && effect.RendererBounds(out var bounds) ? bounds : new Bounds(Vector3.zero, Vector3.zero);
    }

    internal partial struct VFXBatchInfo
    {
        public uint capacity;
        public uint activeInstanceCount;
    }

    public partial struct VFXBatchedEffectInfo
    {
        public VisualEffectAsset vfxAsset;
        public uint activeBatchCount;
        public uint inactiveBatchCount;
        public uint activeInstanceCount;
        public uint unbatchedInstanceCount;
        public uint totalInstanceCapacity;
        public uint maxInstancePerBatchCapacity;
        public ulong totalGPUSizeInBytes;
        public ulong totalCPUSizeInBytes;
    }

    /// <summary>
    /// The Visual Effect module's project settings (<c>ProjectSettings/VFXManager.asset</c>): the
    /// fixed time step effects in Fixed Delta Time mode advance by, the longest step any effect
    /// takes, the longest time a scrubbed effect simulates and the Visual Effect Graph package's
    /// runtime resources. A project without the file has the Editor's defaults.
    /// </summary>
    public static partial class VFXManager
    {
        /// <summary>A new project's settings, as the Unity 6000.0.71f1 Editor writes them.</summary>
        const float DefaultFixedTimeStep = 1f / 60f, DefaultMaxDeltaTime = 0.05f, DefaultMaxScrubTime = 30f;
        const uint DefaultMaxCapacity = 100000000u, DefaultBatchEmptyLifetime = 300u;

        static bool s_Loaded;
        static float s_FixedTimeStep = DefaultFixedTimeStep, s_MaxDeltaTime = DefaultMaxDeltaTime, s_MaxScrubTime = DefaultMaxScrubTime;
        static uint s_MaxCapacity = DefaultMaxCapacity, s_BatchEmptyLifetime = DefaultBatchEmptyLifetime;
        static bool s_RenderInSceneView = true;
        static string s_RenderPipeSettingsPath = "";
        static ObjectRef s_RuntimeResources;

        internal static void ResetForTests()
        {
            s_Loaded = false;
            s_FixedTimeStep = DefaultFixedTimeStep;
            s_MaxDeltaTime = DefaultMaxDeltaTime;
            s_MaxScrubTime = DefaultMaxScrubTime;
            s_MaxCapacity = DefaultMaxCapacity;
            s_BatchEmptyLifetime = DefaultBatchEmptyLifetime;
            s_RenderInSceneView = true;
            s_RenderPipeSettingsPath = "";
            s_RuntimeResources = default;
        }

        static void Load()
        {
            if (s_Loaded) return;
            s_Loaded = true;
            var body = EditorHooks.Current.ReadSettingsAssetAtPath("ProjectSettings/VFXManager.asset")?.ToNode();
            if (body == null) return;
            s_FixedTimeStep = body.Float("m_FixedTimeStep", DefaultFixedTimeStep);
            s_MaxDeltaTime = body.Float("m_MaxDeltaTime", DefaultMaxDeltaTime);
            s_MaxScrubTime = body.Float("m_MaxScrubTime", DefaultMaxScrubTime);
            s_MaxCapacity = (uint)body.Long("m_MaxCapacity", DefaultMaxCapacity);
            s_BatchEmptyLifetime = (uint)body.Long("m_BatchEmptyLifetime", DefaultBatchEmptyLifetime);
            s_RenderPipeSettingsPath = body.Str("m_RenderPipeSettingsPath") ?? "";
            s_RuntimeResources = body.Ref("m_RuntimeResources");
        }

        /// <summary>The longest time an effect scrubbed in the Editor simulates
        /// (<c>m_MaxScrubTime</c>).</summary>
        internal static float maxScrubTime
        {
            get { Load(); return s_MaxScrubTime; }
            set { Load(); s_MaxScrubTime = value; }
        }

        /// <summary>The runtime resources the Visual Effect Graph package keeps in the settings
        /// (<c>m_RuntimeResources</c>; null when the settings name none).</summary>
        internal static ScriptableObject runtimeResources
        {
            get
            {
                Load();
                var r = s_RuntimeResources;
                if (string.IsNullOrEmpty(r.Guid) || r.FileId == 0) return null;
                return AssetDatabaseRuntime.Load(r.Guid, r.FileId, typeof(ScriptableObject)) as ScriptableObject;
            }
        }

        public static float fixedTimeStep
        {
            get { Load(); return s_FixedTimeStep; }
            set { Load(); s_FixedTimeStep = value; }
        }

        public static float maxDeltaTime
        {
            get { Load(); return s_MaxDeltaTime; }
            set { Load(); s_MaxDeltaTime = value; }
        }

        internal static uint maxCapacity
        {
            get { Load(); return s_MaxCapacity; }
            set { Load(); s_MaxCapacity = value; }
        }

        internal static uint batchEmptyLifetime
        {
            get { Load(); return s_BatchEmptyLifetime; }
            set { Load(); s_BatchEmptyLifetime = value; }
        }

        internal static bool renderInSceneView
        {
            get => s_RenderInSceneView;
            set => s_RenderInSceneView = value;
        }

        internal static string renderPipeSettingsPath
        {
            get { Load(); return s_RenderPipeSettingsPath; }
        }

        [Unbound.EditorFaithful("Unbound releases effect buffers immediately on destroy and retains no empty batches")]
        internal static void CleanupEmptyBatches(bool force = false) { }

        public static void FlushEmptyBatches() => CleanupEmptyBatches(true);

        public static VFXBatchedEffectInfo GetBatchedEffectInfo(VisualEffectAsset vfx)
        {
            Object.ThrowIfNullArgument(vfx, nameof(vfx));
            Stubs.NotImplemented("UnityEngine.VFX.VFXManager.GetBatchedEffectInfo");
            return default;
        }

        public static void GetBatchedEffectInfos(List<VFXBatchedEffectInfo> infos)
        {
            if (infos == null) throw new ArgumentNullException(nameof(infos));
            infos.Clear();
            for (int i = 0; i < s_Effects.Count; i++)
            {
                if (s_Effects[i]?.visualEffectAsset != null)
                {
                    Stubs.Ignored("VFXManager.GetBatchedEffectInfos", "live VFX batch metrics are not implemented; returns empty list");
                    break;
                }
            }
        }

        [Unbound.ImplementedIn(Compat.VfxResourceRestFamily)]
        internal static void ResyncMaterials(VisualEffectAsset asset)
        {
            if (!Compat.VfxResourceRestMeasured)
            {
                Stubs.NotImplemented("UnityEngine.VFX.VFXManager.ResyncMaterials");
                return;
            }
            Object.ThrowIfNullArgument(asset, nameof(asset));
            var materials = VFXRendererSetup.OutputMaterials(asset.m_Data);
            foreach (var o in ObjectRegistry.All(typeof(VisualEffect)))
            {
                if (o is VisualEffect effect && !effect.IsPersistentAsset && effect.visualEffectAsset == asset
                    && effect.TryGetComponent<VFXRenderer>(out var renderer))
                {
                    renderer.m_Materials = materials.Length == 0 ? Array.Empty<Material>() : (Material[])materials.Clone();
                }
            }
        }
    }
}

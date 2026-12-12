using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Unbound.Runtime;

namespace UnityEngine.Rendering
{
    /// <summary>A scriptable render pipeline's asset: makes the pipeline that renders the cameras.</summary>
    public abstract partial class RenderPipelineAsset : ScriptableObject
    {
        protected RenderPipelineAsset() { }

        [Unbound.EditorFaithful("Unity's base-class default (a pipeline overrides it)")]
        public virtual int terrainBrushPassIndex => 2500;
        [Unbound.EditorFaithful("Unity's base-class default (a pipeline overrides it)")]
        public virtual Material defaultMaterial => null;
        [Unbound.EditorFaithful("Unity's base-class default (a pipeline overrides it)")]
        public virtual Shader autodeskInteractiveShader => null;
        [Unbound.EditorFaithful("Unity's base-class default (a pipeline overrides it)")]
        public virtual Shader autodeskInteractiveTransparentShader => null;
        [Unbound.EditorFaithful("Unity's base-class default (a pipeline overrides it)")]
        public virtual Shader autodeskInteractiveMaskedShader => null;
        [Unbound.EditorFaithful("Unity's base-class default (a pipeline overrides it)")]
        public virtual Shader terrainDetailLitShader => null;
        [Unbound.EditorFaithful("Unity's base-class default (a pipeline overrides it)")]
        public virtual Shader terrainDetailGrassShader => null;
        [Unbound.EditorFaithful("Unity's base-class default (a pipeline overrides it)")]
        public virtual Shader terrainDetailGrassBillboardShader => null;
        [Unbound.EditorFaithful("Unity's base-class default (a pipeline overrides it)")]
        public virtual Material defaultParticleMaterial => null;
        [Unbound.EditorFaithful("Unity's base-class default (a pipeline overrides it)")]
        public virtual Material defaultLineMaterial => null;
        [Unbound.EditorFaithful("Unity's base-class default (a pipeline overrides it)")]
        public virtual Material defaultTerrainMaterial => null;
        [Unbound.EditorFaithful("Unity's base-class default (a pipeline overrides it)")]
        public virtual Material defaultUIMaterial => null;
        [Unbound.EditorFaithful("Unity's base-class default (a pipeline overrides it)")]
        public virtual Material defaultUIOverdrawMaterial => null;
        [Unbound.EditorFaithful("Unity's base-class default (a pipeline overrides it)")]
        public virtual Material defaultUIETC1SupportedMaterial => null;
        [Unbound.EditorFaithful("Unity's base-class default (a pipeline overrides it)")]
        public virtual Material default2DMaterial => null;
        [Unbound.EditorFaithful("Unity's base-class default (a pipeline overrides it)")]
        public virtual Material default2DMaskMaterial => null;
        [Unbound.EditorFaithful("Unity's base-class default (a pipeline overrides it)")]
        public virtual Shader defaultShader => null;
        [Unbound.EditorFaithful("Unity's base-class default (a pipeline overrides it)")]
        public virtual Shader defaultSpeedTree7Shader => null;
        [Unbound.EditorFaithful("Unity's base-class default (a pipeline overrides it)")]
        public virtual Shader defaultSpeedTree8Shader => null;
        [Unbound.EditorFaithful("Unity's base-class default (a pipeline overrides it)")]
        public virtual Shader defaultSpeedTree9Shader => null;

        public virtual string renderPipelineShaderTag
        {
            get
            {
                Debug.LogWarning("The property renderPipelineShaderTag has not been overridden. At build time, any shader variants that use any RenderPipeline tag will be stripped.");
                return string.Empty;
            }
        }

        public virtual Type pipelineType
        {
            get
            {
                Debug.LogWarning("You must either inherit from RenderPipelineAsset<TRenderPipeline> or override pipelineType property.");
                return null;
            }
        }

        internal string pipelineTypeFullName => pipelineType?.FullName ?? string.Empty;

        protected internal virtual bool requiresCompatibleRenderPipelineGlobalSettings { get; } = false;

        [Obsolete("This property is obsolete. Use pipelineType instead. #from(23.2)", false)]
        protected internal virtual Type renderPipelineType
        {
            get
            {
                Debug.LogWarning("You must either inherit from RenderPipelineAsset<TRenderPipeline> or override renderPipelineType property");
                return null;
            }
        }

        [Obsolete("This property is obsolete. Use RenderingLayerMask API and Tags & Layers project settings instead. #from(23.3)", false)]
        [Unbound.EditorFaithful("Unity's base-class default (a pipeline overrides it)")]
        public virtual string[] renderingLayerMaskNames => null;

        [Obsolete("This property is obsolete. Use RenderingLayerMask API and Tags & Layers project settings instead. #from(23.3)", false)]
        [Unbound.EditorFaithful("Unity's base-class default (a pipeline overrides it)")]
        public virtual string[] prefixedRenderingLayerMaskNames => null;

        /// <summary>The pipeline, or null (the exception logged) when making it throws.</summary>
        internal RenderPipeline InternalCreatePipeline()
        {
            RenderPipeline pipeline = null;
            try
            {
                EnsureGlobalSettings();
                pipeline = CreatePipeline();
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
            if (pipelineType != null && pipeline != null && pipelineType != pipeline.GetType())
                Debug.LogWarning($"{GetType()}.CreatePipeline. Type error: {pipelineType} is different from {pipeline.GetType()}. The property pipelineType must return the same type");
            return pipeline;
        }

        protected abstract RenderPipeline CreatePipeline();

        [Unbound.EditorFaithful("Unity's base-class default (a pipeline overrides it)")]
        protected virtual void EnsureGlobalSettings() { }

        protected virtual void OnValidate() => RenderPipelineManager.RecreateCurrentPipeline(this);

        protected virtual void OnDisable() => RenderPipelineManager.CleanupRenderPipeline();
    }

    public abstract partial class RenderPipelineAsset<TRenderPipeline> : RenderPipelineAsset where TRenderPipeline : RenderPipeline
    {
        protected RenderPipelineAsset() { }

        public sealed override Type pipelineType => typeof(TRenderPipeline);

        public override string renderPipelineShaderTag => typeof(TRenderPipeline).Name;

        [Obsolete("This property is obsolete. Use pipelineType instead. #from(23.2)", false)]
        protected internal sealed override Type renderPipelineType => typeof(TRenderPipeline);
    }

    /// <summary>A scriptable render pipeline: renders the cameras each frame.</summary>
    public abstract partial class RenderPipeline
    {
        public partial class StandardRequest
        {
            public RenderTexture destination;
            public int mipLevel;
            public CubemapFace face = CubemapFace.Unknown;
            public int slice;
        }

        protected RenderPipeline() { }

        public bool disposed { get; private set; }

        [Unbound.EditorFaithful("Unity's base-class default (a pipeline overrides it)")]
        public virtual RenderPipelineGlobalSettings defaultSettings => null;

        protected abstract void Render(ScriptableRenderContext context, Camera[] cameras);

        protected virtual void Render(ScriptableRenderContext context, List<Camera> cameras) => Render(context, cameras.ToArray());

        [Unbound.EditorFaithful("Unity's base-class default (a pipeline overrides it)")]
        protected virtual void ProcessRenderRequests<RequestData>(ScriptableRenderContext context, Camera camera, RequestData renderRequest) { }

        [Unbound.EditorFaithful("Unity's base-class default (a pipeline overrides it)")]
        protected internal virtual bool IsRenderRequestSupported<RequestData>(Camera camera, RequestData data) => false;

        protected static void BeginFrameRendering(ScriptableRenderContext context, Camera[] cameras) => RenderPipelineManager.BeginContextRendering(context, new List<Camera>(cameras));
        protected static void BeginContextRendering(ScriptableRenderContext context, List<Camera> cameras) => RenderPipelineManager.BeginContextRendering(context, cameras);
        protected static void BeginCameraRendering(ScriptableRenderContext context, Camera camera) => RenderPipelineManager.BeginCameraRendering(context, camera);
        protected static void EndContextRendering(ScriptableRenderContext context, List<Camera> cameras) => RenderPipelineManager.EndContextRendering(context, cameras);
        protected static void EndFrameRendering(ScriptableRenderContext context, Camera[] cameras) => RenderPipelineManager.EndContextRendering(context, new List<Camera>(cameras));
        protected static void EndCameraRendering(ScriptableRenderContext context, Camera camera) => RenderPipelineManager.EndCameraRendering(context, camera);

        internal void InternalRender(ScriptableRenderContext context, List<Camera> cameras)
        {
            if (disposed) throw new ObjectDisposedException($"{this} has been disposed. Do not call Render on disposed a RenderPipeline.");
            Render(context, cameras);
        }

        internal void InternalProcessRenderRequests<RequestData>(ScriptableRenderContext context, Camera camera, RequestData renderRequest)
        {
            if (disposed) throw new ObjectDisposedException($"{this} has been disposed. Do not call Render on disposed a RenderPipeline.");
            ProcessRenderRequests(context, camera, renderRequest);
        }

        /// <summary>Whether the pipeline takes the request; an ObjectIdRequest is always taken
        /// (the Editor's own pass answers it otherwise; Unity's C#).</summary>
        public static bool SupportsRenderRequest<RequestData>(Camera camera, RequestData data)
        {
            bool supported = false;
            if (GraphicsSettings.currentRenderPipeline != null)
            {
                if (RenderPipelineManager.currentPipeline == null) RenderPipelineManager.TryPrepareRenderPipeline(GraphicsSettings.currentRenderPipeline);
                supported = RenderPipelineManager.currentPipeline?.IsRenderRequestSupported(camera, data) ?? false;
            }
            return supported || data is ObjectIdRequest;
        }

        public static void SubmitRenderRequest<RequestData>(Camera camera, RequestData data) => camera.SubmitRenderRequest(data);

        /// <summary>The pipeline renders the request (what Camera.SubmitRenderRequest hands it).</summary>
        internal static void ProcessRenderRequest<RequestData>(Camera camera, RequestData data)
        {
            if (!RenderPipelineManager.TryPrepareRenderPipeline(GraphicsSettings.currentRenderPipeline)) return;
            using var renderScope = ScriptableRenderContext.EnterRender(null, out var context);
            using var observations = context.TrackProfilerDraws();
            FrameBuilder.BeginCameraRendering();
            try { RenderPipelineManager.currentPipeline.InternalProcessRenderRequests(context, camera, data); }
            finally
            {
                FrameBuilder.EndCameraRendering();
            }
        }

        internal void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
            disposed = true;
        }

        [Unbound.EditorFaithful("Unity's base-class default (a pipeline overrides it)")]
        protected virtual void Dispose(bool disposing) { }
    }

    /// <summary>Makes the active pipeline from the current asset and runs it each frame.</summary>
    public static partial class RenderPipelineManager
    {
        static bool s_CleanUpPipeline;
        static RenderPipelineAsset s_CurrentPipelineAsset;
        static RenderPipeline s_CurrentPipeline;

        internal static void ResetForDomainReload()
        {
            if (s_CurrentPipeline != null && !s_CurrentPipeline.disposed)
            {
                try { s_CurrentPipeline.Dispose(); }
                catch (Exception) { }
            }
            s_CurrentPipeline = null;
            s_CurrentPipelineAsset = null;
            s_CleanUpPipeline = false;
            SupportedRenderingFeatures.active = null;
        }

        internal static RenderPipelineAsset currentPipelineAsset => s_CurrentPipelineAsset;

        public static RenderPipeline currentPipeline
        {
            get => s_CurrentPipeline;
            private set => s_CurrentPipeline = value;
        }

        public static bool pipelineSwitchCompleted => ReferenceEquals(s_CurrentPipelineAsset, GraphicsSettings.currentRenderPipeline) && !IsPipelineRequireCreation();

        static bool isCurrentPipelineValid => s_CurrentPipeline != null && !s_CurrentPipeline.disposed;

        public static event Action<ScriptableRenderContext, List<Camera>> beginContextRendering;
        public static event Action<ScriptableRenderContext, List<Camera>> endContextRendering;
        public static event Action<ScriptableRenderContext, Camera> beginCameraRendering;
        public static event Action<ScriptableRenderContext, Camera> endCameraRendering;
        public static event Action activeRenderPipelineTypeChanged;
        public static event Action<RenderPipelineAsset, RenderPipelineAsset> activeRenderPipelineAssetChanged;
        public static event Action activeRenderPipelineCreated;
        public static event Action activeRenderPipelineDisposed;

        [Obsolete("beginFrameRendering is deprecated. Use beginContextRendering instead. #from 2023.3", false)]
        public static event Action<ScriptableRenderContext, Camera[]> beginFrameRendering;

        [Obsolete("endFrameRendering is deprecated. Use endContextRendering instead. #from 2023.3", false)]
        public static event Action<ScriptableRenderContext, Camera[]> endFrameRendering;

        internal static void BeginContextRendering(ScriptableRenderContext context, List<Camera> cameras)
        {
            beginContextRendering?.Invoke(context, cameras);
#pragma warning disable CS0618
            beginFrameRendering?.Invoke(context, cameras.ToArray());
#pragma warning restore CS0618
        }

        internal static void BeginCameraRendering(ScriptableRenderContext context, Camera camera) => beginCameraRendering?.Invoke(context, camera);

        internal static void EndContextRendering(ScriptableRenderContext context, List<Camera> cameras)
        {
#pragma warning disable CS0618
            endFrameRendering?.Invoke(context, cameras.ToArray());
#pragma warning restore CS0618
            endContextRendering?.Invoke(context, cameras);
        }

        internal static void EndCameraRendering(ScriptableRenderContext context, Camera camera) => endCameraRendering?.Invoke(context, camera);

        internal static void OnActiveRenderPipelineTypeChanged() => activeRenderPipelineTypeChanged?.Invoke();

        internal static void OnActiveRenderPipelineAssetChanged(ScriptableObject from, ScriptableObject to) =>
            activeRenderPipelineAssetChanged?.Invoke(from as RenderPipelineAsset, to as RenderPipelineAsset);

        internal static void HandleRenderPipelineChange(RenderPipelineAsset pipelineAsset)
        {
            bool changed = !ReferenceEquals(s_CurrentPipelineAsset, pipelineAsset);
            if (s_CleanUpPipeline || changed)
            {
                CleanupRenderPipeline();
                s_CurrentPipelineAsset = pipelineAsset;
            }
        }

        internal static void RecreateCurrentPipeline(RenderPipelineAsset pipelineAsset)
        {
            if (ReferenceEquals(s_CurrentPipelineAsset, pipelineAsset)) s_CleanUpPipeline = true;
        }

        internal static void CleanupRenderPipeline()
        {
            if (!isCurrentPipelineValid) return;
            if (GraphicsSettings.currentRenderPipeline == null) Shader.globalRenderPipeline = string.Empty;
            activeRenderPipelineDisposed?.Invoke();
            s_CurrentPipeline.Dispose();
            s_CurrentPipeline = null;
            s_CleanUpPipeline = false;
            s_CurrentPipelineAsset = null;
            SupportedRenderingFeatures.active = null;
        }

        /// <summary>Play mode starts in an Editor that has drawn its views through the configured
        /// pipeline: that pipeline's shader tag is active before the first scene loads, so the
        /// scene's materials see its SubShaders (their render queues as they validate), though
        /// the pipeline itself is made at the first render (tests/projects/graphqueue, Unity
        /// 6000.0.71f1: `early`).</summary>
        internal static void ActivateConfiguredPipelineTag()
        {
            var asset = GraphicsSettings.currentRenderPipeline;
            if (asset != null) Shader.globalRenderPipeline = asset.renderPipelineShaderTag;
        }

        internal static bool TryPrepareRenderPipeline(RenderPipelineAsset pipelineAsset)
        {
            HandleRenderPipelineChange(pipelineAsset);
            if (!IsPipelineRequireCreation()) return s_CurrentPipeline != null;
            // The pipeline's tag is set before it is made: its renderers look passes up as they
            // are constructed (URP's final blit), which sees the pipeline's SubShaders.
            Shader.globalRenderPipeline = s_CurrentPipelineAsset.renderPipelineShaderTag;
            s_CurrentPipeline = s_CurrentPipelineAsset.InternalCreatePipeline();
            activeRenderPipelineCreated?.Invoke();
            return s_CurrentPipeline != null;
        }

        static bool IsPipelineRequireCreation() => s_CurrentPipelineAsset != null && (s_CurrentPipeline == null || s_CurrentPipeline.disposed);

        /// <summary>The frame's cameras through the active pipeline (DoRenderLoop): false when there
        /// is no pipeline (the built-in one renders).</summary>
        internal static bool Render(List<Camera> cameras)
        {
            var asset = GraphicsSettings.currentRenderPipeline;
            GfxStream.SyncDefaultRenderingLayer();
            if (asset == null)
            {
                if (s_CurrentPipelineAsset != null) CleanupRenderPipeline();
                return false;
            }
            if (!TryPrepareRenderPipeline(asset)) return true;
            using var renderScope = ScriptableRenderContext.EnterRender(cameras, out var context);
            using var observations = context.TrackProfilerDraws();
            // The engine's per-renderer lighting (ambient probe) for the pipeline's draws.
            FrameBuilder.EmitLightingGlobals(srp: true);
            FrameBuilder.BeginCameraRendering();
            try { s_CurrentPipeline.InternalRender(context, cameras); }
            catch (Exception e) { Debug.LogException(e); }
            finally
            {
                FrameBuilder.EndCameraRendering();
            }
            return true;
        }
    }

    public partial interface IRenderPipelineGraphicsSettings
    {
        int version { get; }
        bool isAvailableInPlayerBuild => false;
        void Reset() { }
    }

    public partial interface IRenderPipelineResources : IRenderPipelineGraphicsSettings
    {
    }

    /// <summary>Settings and resources a pipeline keeps per project (the asset the GraphicsSettings
    /// map names for the pipeline type).</summary>
    public abstract partial class RenderPipelineGlobalSettings : ScriptableObject, ISerializationCallbackReceiver
    {
        protected RenderPipelineGlobalSettings() { }

        protected virtual List<IRenderPipelineGraphicsSettings> settingsList
        {
            get
            {
                Debug.LogWarning($"To be able to use IRenderPipelineGraphicsSettings in your {GetType()} you must override settingsList");
                return null;
            }
        }

        readonly Dictionary<Type, int> m_SettingsMap = new Dictionary<Type, int>();

        void RecreateSettingsMap()
        {
            m_SettingsMap.Clear();
            var list = settingsList;
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
                if (list[i] != null) m_SettingsMap[list[i].GetType()] = i;
        }

        [Unbound.EditorFaithful("Unity's base-class default (a pipeline overrides it)")]
        public virtual void Initialize(RenderPipelineGlobalSettings source = null) { }

        protected internal bool Add(IRenderPipelineGraphicsSettings settings)
        {
            var list = settingsList;
            if (list == null || m_SettingsMap.ContainsKey(settings.GetType())) return false;
            m_SettingsMap.Add(settings.GetType(), list.Count);
            list.Add(settings);
            return true;
        }

        protected internal bool Remove(IRenderPipelineGraphicsSettings settings)
        {
            var list = settingsList;
            if (list == null || !m_SettingsMap.TryGetValue(settings.GetType(), out var index)) return false;
            list.RemoveAt(index);
            RecreateSettingsMap();
            return true;
        }

        /// <summary>Puts the settings in place of the held settings of their type
        /// (RenderPipelineGraphicsSettingsEditorUtility.Rebind); false when none is held.</summary>
        internal bool Replace(IRenderPipelineGraphicsSettings settings)
        {
            var list = settingsList;
            if (list == null || settings == null) return false;
            if (m_SettingsMap.Count == 0 && list.Count > 0) RecreateSettingsMap();
            if (!m_SettingsMap.TryGetValue(settings.GetType(), out var index)) return false;
            list[index] = settings;
            return true;
        }

        internal int IndexOf(Type settingsType) => settingsList == null ? -1 : m_SettingsMap.GetValueOrDefault(settingsType, -1);

        internal void CleanNullSettings()
        {
            var list = settingsList;
            if (list == null) return;
            list.RemoveAll(s => s == null);
            RecreateSettingsMap();
        }

        protected internal bool TryGet(Type type, out IRenderPipelineGraphicsSettings settings)
        {
            settings = null;
            var list = settingsList;
            if (list == null) return false;
            if (m_SettingsMap.Count == 0 && list.Count > 0) RecreateSettingsMap();
            if (!m_SettingsMap.TryGetValue(type, out var index)) return false;
            settings = list[index];
            return settings != null;
        }

        protected internal bool TryGetFirstSettingsImplementingInterface<TSettingsInterfaceType>(out TSettingsInterfaceType settings)
            where TSettingsInterfaceType : class, IRenderPipelineGraphicsSettings
        {
            settings = null;
            var list = settingsList;
            if (list == null) return false;
            foreach (var s in list)
            {
                if (s is TSettingsInterfaceType match)
                {
                    settings = match;
                    return true;
                }
            }
            return false;
        }

        protected internal bool GetSettingsImplementingInterface<TSettingsInterfaceType>(out List<TSettingsInterfaceType> settings)
            where TSettingsInterfaceType : class, IRenderPipelineGraphicsSettings
        {
            settings = new List<TSettingsInterfaceType>();
            var list = settingsList;
            if (list == null) return false;
            foreach (var s in list)
                if (s is TSettingsInterfaceType match) settings.Add(match);
            return settings.Count > 0;
        }

        protected internal bool Contains(Type type) => settingsList != null && m_SettingsMap.ContainsKey(type);

        [Unbound.EditorFaithful("Unity's base-class default (a pipeline overrides it)")]
        public virtual void OnBeforeSerialize() { }

        public virtual void OnAfterDeserialize() => RecreateSettingsMap();
    }

    public static partial class RenderPipelineGraphicsSettingsExtensions
    {
        public static void SetValueAndNotify<T>(this IRenderPipelineGraphicsSettings settings, ref T currentPropertyValue, T newValue, [CallerMemberName] string propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(currentPropertyValue, newValue)) return;
            currentPropertyValue = newValue;
            GraphicsSettings.CallOnIRenderPipelineGraphicsSettingsChange(settings, propertyName);
        }

        public static void NotifyValueChanged(this IRenderPipelineGraphicsSettings settings, [CallerMemberName] string propertyName = null) =>
            GraphicsSettings.CallOnIRenderPipelineGraphicsSettingsChange(settings, propertyName);
    }

    [AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
    public partial class SupportedOnRenderPipelineAttribute : Attribute
    {
        public enum SupportedMode
        {
            Unsupported = 0,
            Supported = 1,
            SupportedByBaseClass = 2,
        }

        public Type[] renderPipelineTypes { get; }

        public bool isSupportedOnCurrentPipeline => GetSupportedMode(renderPipelineTypes, GraphicsSettings.currentRenderPipelineAssetType) != SupportedMode.Unsupported;

        public SupportedOnRenderPipelineAttribute(Type renderPipeline) : this(new[] { renderPipeline }) { }

        public SupportedOnRenderPipelineAttribute(params Type[] renderPipeline)
        {
            if (renderPipeline == null)
            {
                Debug.LogError("The SupportedOnRenderPipelineAttribute parameters cannot be null.");
                return;
            }
            foreach (var type in renderPipeline)
            {
                if (type == null || !typeof(RenderPipelineAsset).IsAssignableFrom(type))
                {
                    Debug.LogError("The SupportedOnRenderPipelineAttribute Attribute targets an invalid RenderPipelineAsset.");
                    return;
                }
            }
            renderPipelineTypes = renderPipeline.Length == 0 ? new[] { typeof(RenderPipelineAsset) } : renderPipeline;
        }

        public SupportedMode GetSupportedMode(Type renderPipelineAssetType) => GetSupportedMode(renderPipelineTypes, renderPipelineAssetType);

        internal static SupportedMode GetSupportedMode(Type[] renderPipelineTypes, Type renderPipelineAssetType)
        {
            if (renderPipelineTypes == null) throw new ArgumentNullException("Parameter renderPipelineTypes cannot be null.");
            if (renderPipelineAssetType == null) return SupportedMode.Unsupported;
            foreach (var t in renderPipelineTypes)
                if (t == renderPipelineAssetType) return SupportedMode.Supported;
            foreach (var t in renderPipelineTypes)
                if (t.IsAssignableFrom(renderPipelineAssetType)) return SupportedMode.SupportedByBaseClass;
            return SupportedMode.Unsupported;
        }

        public static bool IsTypeSupportedOnRenderPipeline(Type type, Type renderPipelineAssetType)
        {
            var attribute = type.GetCustomAttribute<SupportedOnRenderPipelineAttribute>();
            return attribute == null || attribute.GetSupportedMode(renderPipelineAssetType) != SupportedMode.Unsupported;
        }
    }

    internal enum DefaultMaterialType
    {
        Default = 0,
        Particle = 1,
        Line = 2,
        Terrain = 3,
        Sprite = 4,
        SpriteMask = 5,
        UGUI = 6,
        UGUI_Overdraw = 7,
        UGUI_ETC1Supported = 8,
    }

    internal enum DefaultShaderType
    {
        Default = 0,
        AutodeskInteractive = 1,
        AutodeskInteractiveTransparent = 2,
        AutodeskInteractiveMasked = 3,
        TerrainDetailLit = 4,
        TerrainDetailGrass = 5,
        TerrainDetailGrassBillboard = 6,
        SpeedTree7 = 7,
        SpeedTree8 = 8,
        SpeedTree9 = 9,
    }

    public enum LightProbeOutsideHullStrategy
    {
        [InspectorName("Find closest Light Probe")]
        kLightProbeSearchTetrahedralHull = 0,
        [InspectorName("Use Ambient Probe")]
        kLightProbeUseAmbientProbe = 1,
    }

    /// <summary>The project's graphics settings: the default render pipeline (a quality level may
    /// override it) and each pipeline's global settings asset.</summary>
    public sealed partial class GraphicsSettings : Object
    {
        GraphicsSettings() { }

        static RenderPipelineAsset s_DefaultRenderPipeline;
        static bool s_DefaultLoaded;
        static RenderPipelineGlobalSettings s_CurrentGlobalSettings;
        static readonly Dictionary<string, RenderPipelineGlobalSettings> s_GlobalSettings = new Dictionary<string, RenderPipelineGlobalSettings>();

        /// <summary>Set at start: the asset references of the project's settings.</summary>
        internal static ProjectRenderPipeline Project = new ProjectRenderPipeline();

        internal sealed class ProjectRenderPipeline
        {
            internal (string Guid, long FileId)? Default;
            internal List<(string Guid, long FileId)?> QualityLevels = new List<(string, long)?>();

            internal Dictionary<string, (string Guid, long FileId)> GlobalSettings = new Dictionary<string, (string, long)>();
        }

        internal static T LoadRef<T>((string Guid, long FileId)? reference) where T : Object =>
            reference.HasValue ? AssetDatabaseRuntime.Load(reference.Value.Guid, reference.Value.FileId, typeof(T)) as T : null;

        /// <summary>Populates <see cref="Project"/>, light/sort flags, and quality-level pipeline
        /// references from <c>ProjectSettings/GraphicsSettings.asset</c> and
        /// <c>ProjectSettings/QualitySettings.asset</c> for standalone mobile hosts.</summary>
        internal static void LoadProjectRenderPipelinesFromSettings()
        {
            if ((!Native.IsReady && Native.DocumentLoaderOverride == null) || string.IsNullOrEmpty(ProjectInfo.ProjectPath))
                return;

            static string ResolveProjectSettingFile(string fileName)
            {
                var direct = System.IO.Path.Combine(ProjectInfo.ProjectPath, "ProjectSettings", fileName);
                if (System.IO.File.Exists(direct))
                    return direct;
                var underAssets = System.IO.Path.Combine(ProjectInfo.ProjectPath, "assets", "ProjectSettings", fileName);
                if (System.IO.File.Exists(underAssets))
                    return underAssets;
                return null;
            }

            static (string Guid, long FileId)? ReadAssetRef(YNode node)
            {
                if (node == null) return null;
                var r = node.AsRef();
                if (r.IsNull || string.IsNullOrEmpty(r.Guid))
                    return null;
                return (r.Guid, r.FileId);
            }

            var project = new ProjectRenderPipeline();
            var gfxPath = ResolveProjectSettingFile("GraphicsSettings.asset");
            try
            {
                if (gfxPath != null)
                {
                    foreach (var doc in Native.LoadDocuments(gfxPath))
                    {
                        if (doc.ClassId != 30) continue;
                        var body = doc.Body;
                        project.Default = ReadAssetRef(body.Get("m_CustomRenderPipeline"));
                        if (body.Get("m_RenderPipelineGlobalSettingsMap") is YNode mapNode && mapNode.Kind == YKind.Map && mapNode.Keys != null)
                        {
                            for (int i = 0; i < mapNode.Keys.Length; i++)
                            {
                                if (ReadAssetRef(mapNode.Values[i]) is { } gsRef)
                                    project.GlobalSettings[mapNode.Keys[i]] = gsRef;
                            }
                        }
                        if (body.Get("m_LightsUseLinearIntensity") is YNode lin)
                            lightsUseLinearIntensity = lin.AsInt() != 0;
                        if (body.Get("m_LightsUseColorTemperature") is YNode temp)
                            lightsUseColorTemperature = temp.AsInt() != 0;
                        if (body.Get("m_TransparencySortMode") is YNode sortMode)
                            transparencySortMode = (TransparencySortMode)sortMode.AsInt();
                        if (body.Get("m_LightProbeOutsideHullStrategy") is YNode lp)
                            lightProbeOutsideHullStrategy = (LightProbeOutsideHullStrategy)lp.AsInt();
                        break;
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: reading GraphicsSettings: {e.Message}");
            }

            var qualityPath = ResolveProjectSettingFile("QualitySettings.asset");
            string[] qualityLevelNames = null;
            int initialQuality = -1;
            try
            {
                if (qualityPath != null)
                {
                    foreach (var doc in Native.LoadDocuments(qualityPath))
                    {
                        if (doc.ClassId != 47) continue;
                        var body = doc.Body;
                        if (body.Get("m_QualitySettings") is YNode levels && levels.Kind == YKind.Seq && levels.Items != null && levels.Items.Length > 0)
                        {
                            var levelNames = new List<string>(levels.Items.Length);
                            for (int i = 0; i < levels.Items.Length; i++)
                            {
                                var lvl = levels.Items[i];
                                levelNames.Add(lvl.Get("name")?.AsString() ?? "");
                                project.QualityLevels.Add(ReadAssetRef(lvl.Get("customRenderPipeline")));
                            }
                            qualityLevelNames = levelNames.ToArray();
                            int current = body.Get("m_CurrentQuality")?.AsInt() ?? 0;
                            if (current >= 0 && current < levelNames.Count)
                                initialQuality = current;
                        }
                        break;
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: reading QualitySettings: {e.Message}");
            }

            Project = project;
            s_DefaultLoaded = false;
            s_DefaultRenderPipeline = null;
            s_GlobalSettings.Clear();
            s_CurrentGlobalSettings = null;
            QualitySettings.ClearPipelineCache();
            if (qualityLevelNames != null && qualityLevelNames.Length > 0)
            {
                QualitySettings.Internal_SetNames(qualityLevelNames);
                if (initialQuality >= 0)
                    QualitySettings.Internal_SetInitialQualityLevel(initialQuality);
            }
            GfxStream.SyncDefaultRenderingLayer();
        }

        public static RenderPipelineAsset defaultRenderPipeline
        {
            get
            {
                if (!s_DefaultLoaded)
                {
                    s_DefaultLoaded = true;
                    s_DefaultRenderPipeline = LoadRef<RenderPipelineAsset>(Project.Default);
                }
                return s_DefaultRenderPipeline;
            }
            set
            {
                s_DefaultLoaded = true;
                s_DefaultRenderPipeline = value;
                GfxStream.SyncDefaultRenderingLayer();
            }
        }

        [Obsolete("renderPipelineAsset has been deprecated. Use defaultRenderPipeline instead (UnityUpgradable) -> defaultRenderPipeline", false)]
        public static RenderPipelineAsset renderPipelineAsset { get => defaultRenderPipeline; set => defaultRenderPipeline = value; }

        /// <summary>The quality level's pipeline, else the default one.</summary>
        public static RenderPipelineAsset currentRenderPipeline
        {
            get
            {
                var qualityPipeline = QualitySettings.renderPipeline;
                if (qualityPipeline != null) return qualityPipeline;
                var defaultPipeline = defaultRenderPipeline;
                return defaultPipeline != null ? defaultPipeline : null;
            }
        }

        public static bool isScriptableRenderPipelineEnabled => currentRenderPipeline != null;

        public static Type currentRenderPipelineAssetType => currentRenderPipeline?.GetType();

        /// <summary>Default shader for the active scriptable render pipeline, or null on the built-in
        /// pipeline (matches Unity 6000.0.71f1, <c>tests/projects/terraintoolsstatic</c>).</summary>
        [Unbound.ImplementedIn(Unbound.Runtime.Compat.EditorTerrainToolsStaticFamily)]
        internal static Shader GetDefaultShader(DefaultShaderType type)
        {
            if (!Unbound.Runtime.Compat.EditorTerrainToolsStaticMeasured)
            {
                Unbound.Runtime.Stubs.NotImplemented("UnityEngine.Rendering.GraphicsSettings.GetDefaultShader");
                return default;
            }
            var rp = currentRenderPipeline;
            if (rp == null) return null;
            return type switch
            {
                DefaultShaderType.Default => rp.defaultShader,
                DefaultShaderType.AutodeskInteractive => rp.autodeskInteractiveShader,
                DefaultShaderType.AutodeskInteractiveTransparent => rp.autodeskInteractiveTransparentShader,
                DefaultShaderType.AutodeskInteractiveMasked => rp.autodeskInteractiveMaskedShader,
                DefaultShaderType.TerrainDetailLit => rp.terrainDetailLitShader,
                DefaultShaderType.TerrainDetailGrass => rp.terrainDetailGrassShader,
                DefaultShaderType.TerrainDetailGrassBillboard => rp.terrainDetailGrassBillboardShader,
                DefaultShaderType.SpeedTree7 => rp.defaultSpeedTree7Shader,
                DefaultShaderType.SpeedTree8 => rp.defaultSpeedTree8Shader,
                DefaultShaderType.SpeedTree9 => rp.defaultSpeedTree9Shader,
                _ => throw new NotImplementedException($"DefaultShaderType {type} not implemented"),
            };
        }

        /// <summary>Default material for the active scriptable render pipeline, or null on the built-in
        /// pipeline (matches Unity 6000.0.71f1, <c>tests/projects/terraintoolsstatic</c>).</summary>
        [Unbound.ImplementedIn(Unbound.Runtime.Compat.EditorTerrainToolsStaticFamily)]
        internal static Material GetDefaultMaterial(DefaultMaterialType type)
        {
            if (!Unbound.Runtime.Compat.EditorTerrainToolsStaticMeasured)
            {
                Unbound.Runtime.Stubs.NotImplemented("UnityEngine.Rendering.GraphicsSettings.GetDefaultMaterial");
                return default;
            }
            var rp = currentRenderPipeline;
            if (rp == null) return null;
            return type switch
            {
                DefaultMaterialType.Default => rp.defaultMaterial,
                DefaultMaterialType.Particle => rp.defaultParticleMaterial,
                DefaultMaterialType.Line => rp.defaultLineMaterial,
                DefaultMaterialType.Terrain => rp.defaultTerrainMaterial,
                DefaultMaterialType.Sprite => rp.default2DMaterial,
                DefaultMaterialType.SpriteMask => rp.default2DMaskMaterial,
                DefaultMaterialType.UGUI => rp.defaultUIMaterial,
                DefaultMaterialType.UGUI_Overdraw => rp.defaultUIOverdrawMaterial,
                DefaultMaterialType.UGUI_ETC1Supported => rp.defaultUIETC1SupportedMaterial,
                _ => throw new NotImplementedException($"DefaultMaterialType {type} not implemented"),
            };
        }

        public static RenderPipelineAsset[] allConfiguredRenderPipelines
        {
            get
            {
                var all = new List<RenderPipelineAsset>();
                if (defaultRenderPipeline != null) all.Add(defaultRenderPipeline);
                for (int i = 0; i < QualitySettings.count; i++)
                {
                    var p = QualitySettings.GetRenderPipelineAssetAt(i);
                    if (p != null && !all.Contains(p)) all.Add(p);
                }
                return all.ToArray();
            }
        }

        /// <summary>Each built-in shader type's setting in the project's graphics settings, by type
        /// (none for the removed legacy deferred lighting).</summary>
        static readonly string[] s_ShaderModeSettings =
        {
            "m_Deferred", "m_DeferredReflections", null, "m_ScreenSpaceShadows", "m_DepthNormals",
            "m_MotionVectors", "m_LightHalo", "m_LensFlare",
        };
        static readonly BuiltinShaderMode[] s_ShaderModes =
        {
            BuiltinShaderMode.UseBuiltin, BuiltinShaderMode.UseBuiltin, BuiltinShaderMode.UseBuiltin, BuiltinShaderMode.UseBuiltin,
            BuiltinShaderMode.UseBuiltin, BuiltinShaderMode.UseBuiltin, BuiltinShaderMode.UseBuiltin, BuiltinShaderMode.UseBuiltin,
        };
        static readonly (string Guid, long FileId)?[] s_ShaderRefs = new (string, long)?[8];
        static readonly Shader[] s_CustomShaders = new Shader[8];
        static readonly bool[] s_CustomShaderLoaded = new bool[8];
        /// <summary>Whether the project's graphics settings list each setting.</summary>
        static readonly bool[] s_ShaderListed = new bool[8];
        /// <summary>The shader the built-in renderer last drew each setting's effect with.</summary>
        static readonly Shader[] s_RendererShaders = new Shader[8];
        /// <summary>Unity's own shader of each setting.</summary>
        static readonly string[] s_BuiltinShaderNames =
        {
            "Hidden/Internal-DeferredShading", "Hidden/Internal-DeferredReflections", null, "Hidden/Internal-ScreenSpaceShadows",
            "Hidden/Internal-DepthNormalsTexture", "Hidden/Internal-MotionVectors", "Hidden/Internal-Halo", "Hidden/Internal-Flare",
        };

        /// <summary>Takes the project's built-in shader modes and shaders; a type the settings do
        /// not list uses the built-in shader, and its shader is none, as is a disabled type's
        /// (measured: tests/projects/runtimeapis custom_shader.type1, the project's deferred
        /// reflections disabled; disabling one later keeps its shader, set_mode.depth_disabled.shader).
        /// Not measured: a built-in-mode type whose stored shader is a custom one.</summary>
        internal static void LoadShaderModes(IReadOnlyDictionary<string, int> modes, IReadOnlyDictionary<string, (string Guid, long FileId)> shaders = null)
        {
            for (int i = 0; i < s_ShaderModes.Length; i++)
            {
                string setting = s_ShaderModeSettings[i];
                s_ShaderListed[i] = setting != null && modes.ContainsKey(setting);
                s_ShaderModes[i] = setting != null && modes.TryGetValue(setting, out int mode) ? (BuiltinShaderMode)mode : BuiltinShaderMode.UseBuiltin;
                s_ShaderRefs[i] = setting != null && s_ShaderModes[i] != BuiltinShaderMode.Disabled && shaders != null
                    && shaders.TryGetValue(setting, out var reference) ? reference : null;
                s_CustomShaders[i] = null;
                s_CustomShaderLoaded[i] = false;
                s_RendererShaders[i] = null;
            }
            s_ScreenShadowsDisabledReported = false;
        }

        /// <summary>The shader the built-in renderer draws a setting's effect with when it draws it:
        /// the setting's shader (<see cref="GetCustomShader"/>) when it has one, whatever its mode;
        /// without one, the shader it last drew that effect with. Measured in the Editor
        /// (tests/projects/builtinfx settings.*, settings_*): a custom shader draws in the custom,
        /// built-in and No Support modes alike; SetCustomShader(null) keeps the last shader drawn
        /// with, and so does a shader set and unset again before any draw
        /// (settings_halo_unrendered); a depth-normals or motion vector texture whose listed setting
        /// never had a shader is not made (none is returned). Unmeasured, chosen: the other effects
        /// whose listed setting never had a shader draw with Unity's own (with a warning once: the
        /// project's No Support without a shader, say); a setting the project does not list, of any
        /// effect, draws with Unity's own quietly.</summary>
        internal static Shader RendererShader(BuiltinShaderType type)
        {
            int slot = (int)type;
            var shader = GetCustomShader(type);
            if (shader != null) s_RendererShaders[slot] = shader;
            // Unlisted: Unity's own. Listed without a shader: none for depth-normals and motion
            // vectors (measured), Unity's own for the others (unmeasured).
            else if (s_RendererShaders[slot] == null && s_BuiltinShaderNames[slot] != null
                && (!s_ShaderListed[slot] || (type != BuiltinShaderType.DepthNormals && type != BuiltinShaderType.MotionVectors)))
            {
                s_RendererShaders[slot] = Shader.Find(s_BuiltinShaderNames[slot]);
                if (s_ShaderListed[slot])
                    Debug.LogWarning($"Unbound: the graphics settings give {s_ShaderModeSettings[slot]} no shader; it draws with Unity's own (what the Editor draws then is unmeasured)");
            }
            return s_RendererShaders[slot];
        }

        /// <summary><paramref name="cached"/>, made anew for the setting's <see cref="RendererShader"/>
        /// when that changed; null when there is none.</summary>
        internal static Material RendererMaterial(BuiltinShaderType type, ref Material cached)
        {
            var shader = RendererShader(type);
            if (shader == null) return null;
            if (cached == null || cached.shader != shader)
            {
                if (cached != null) UnityEngine.Object.DestroyImmediate(cached);
                cached = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            }
            return cached;
        }

        static bool s_ScreenShadowsDisabledReported;

        /// <summary>Whether the build target collects directional shadows in screen space (its
        /// shaders lack UNITY_NO_SCREENSPACE_SHADOWS, as on desktop; the Graphics settings call the
        /// screen-space shadows shader the one for cascaded shadow maps on PC and consoles). Where
        /// it does not, forward rendering binds a single-cascade depth shadow map directly and skips
        /// the screen-space collector (deferred rendering still collects into a 2D mask).</summary>
        internal static bool UsesScreenSpaceShadows => !HasShaderDefine(BuiltinShaderDefine.UNITY_NO_SCREENSPACE_SHADOWS);

        /// <summary>Whether screen-space shadows are switched off (the No Support mode, where the
        /// target uses them): a directional light then casts no shadows, with the Editor's warning
        /// (measured on the desktop target, tests/projects/builtinfx
        /// settings.screenSpaceShadows.disabled; logged once a mode change here, the Editor's
        /// repetition is unmeasured). The other settings' No Support mode draws as the others do,
        /// except deferred reflections (<see cref="DeferredReflectionsDisabled"/>).</summary>
        internal static bool ScreenShadowsDisabled()
        {
            if (s_ShaderModes[(int)BuiltinShaderType.ScreenSpaceShadows] != BuiltinShaderMode.Disabled || !UsesScreenSpaceShadows) return false;
            if (!s_ScreenShadowsDisabledReported)
            {
                s_ScreenShadowsDisabledReported = true;
                Debug.LogWarning("Screenspace cascaded shadow map support is disabled in graphics settings");
            }
            return true;
        }

        /// <summary>Deferred reflections in the No Support mode are not drawn: no probe or default
        /// reflection reaches the deferred lighting (measured, tests/projects/builtinfx
        /// settings_deferredReflections_disabled).</summary>
        internal static bool DeferredReflectionsDisabled =>
            s_ShaderModes[(int)BuiltinShaderType.DeferredReflections] == BuiltinShaderMode.Disabled;

        /// <summary>The slot of a built-in shader type; a type without a setting (the removed legacy
        /// deferred lighting, values outside the enum) asserts and shares the deferred shading
        /// one (measured: tests/projects/runtimeapis shader_mode.*, set_mode.type*, custom_shader.type*).</summary>
        static int ShaderSlot(BuiltinShaderType type)
        {
            if ((uint)type < (uint)s_ShaderModeSettings.Length && s_ShaderModeSettings[(int)type] != null) return (int)type;
            Unbound.Runtime.Log.Engine(LogType.Assert, $"Unknown builtin shader type {(int)type}", null);
            return (int)BuiltinShaderType.DeferredShading;
        }

        /// <summary>The project's mode of a built-in shader, as last set (any value is kept).</summary>
        public static BuiltinShaderMode GetShaderMode(BuiltinShaderType type) => s_ShaderModes[ShaderSlot(type)];

        /// <summary>Keeps the mode; the built-in renderer draws as <see cref="RendererShader"/>,
        /// <see cref="ScreenShadowsDisabled"/> and <see cref="DeferredReflectionsDisabled"/> say.</summary>
        public static void SetShaderMode(BuiltinShaderType type, BuiltinShaderMode mode)
        {
            int slot = ShaderSlot(type);
            if (slot == (int)BuiltinShaderType.ScreenSpaceShadows && s_ShaderModes[slot] != mode) s_ScreenShadowsDisabledReported = false;
            s_ShaderModes[slot] = mode;
        }

        /// <summary>The shader a built-in shader type uses: the project's (null when it does not
        /// resolve), else the one set; setting one leaves the mode as it is (measured:
        /// tests/projects/runtimeapis custom_shader.*, set_custom.*).</summary>
        public static Shader GetCustomShader(BuiltinShaderType type)
        {
            int slot = ShaderSlot(type);
            if (!s_CustomShaderLoaded[slot])
            {
                s_CustomShaderLoaded[slot] = true;
                s_CustomShaders[slot] = LoadRef<Shader>(s_ShaderRefs[slot]);
            }
            return s_CustomShaders[slot];
        }

        public static void SetCustomShader(BuiltinShaderType type, Shader shader)
        {
            int slot = ShaderSlot(type);
            s_CustomShaderLoaded[slot] = true;
            s_CustomShaders[slot] = shader;
        }

        public static bool lightsUseLinearIntensity { get; set; }
        public static bool lightsUseColorTemperature { get; set; }
        static bool s_UseScriptableRenderPipelineBatching;
        public static bool useScriptableRenderPipelineBatching
        {
            get => s_UseScriptableRenderPipelineBatching;
            set
            {
                if (s_UseScriptableRenderPipelineBatching == value) return;
                s_UseScriptableRenderPipelineBatching = value;
                GfxStream.SrpBatching(value);
            }
        }
        public static TransparencySortMode transparencySortMode { get; set; }
        public static Vector3 transparencySortAxis { get; set; } = new Vector3(0f, 0f, 1f);
        public static LightProbeOutsideHullStrategy lightProbeOutsideHullStrategy { get; set; } = LightProbeOutsideHullStrategy.kLightProbeUseAmbientProbe;
        [global::System.@ObsoleteAttribute("This property is obsolete. Use RenderingLayerMask API and Tags & Layers project settings instead. #from(23.3)")] public static uint defaultRenderingLayerMask { get; set; } = 1;
        public static bool realtimeDirectRectangularAreaLights { get; set; }
        public static bool logWhenShaderIsCompiled { get; set; }
        public static bool disableBuiltinCustomRenderTextureUpdate { get; set; }
        public static bool cameraRelativeLightCulling { get; set; }
        public static bool cameraRelativeShadowCulling { get; set; }

        /// <summary>The global settings of the active pipeline: set by the pipeline, else the asset
        /// the project registers for its type.</summary>
        internal static RenderPipelineGlobalSettings currentRenderPipelineGlobalSettings
        {
            get
            {
                if (s_CurrentGlobalSettings != null) return s_CurrentGlobalSettings;
                var asset = currentRenderPipeline;
                return asset == null ? null : GetSettingsForRenderPipeline(asset.pipelineTypeFullName);
            }
            set => s_CurrentGlobalSettings = value;
        }

        static RenderPipelineGlobalSettings GetSettingsForRenderPipeline(string pipelineTypeFullName)
        {
            if (string.IsNullOrEmpty(pipelineTypeFullName)) return null;
            if (s_GlobalSettings.TryGetValue(pipelineTypeFullName, out var settings) && settings != null) return settings;
            if (Project.GlobalSettings.TryGetValue(pipelineTypeFullName, out var reference))
            {
                settings = LoadRef<RenderPipelineGlobalSettings>(reference);
                if (settings != null) s_GlobalSettings[pipelineTypeFullName] = settings;
            }
            return settings;
        }

        /// <summary>Every pipeline's global settings asset the project registers.</summary>
        internal static List<RenderPipelineGlobalSettings> AllGlobalSettings()
        {
            var all = new List<RenderPipelineGlobalSettings>();
            foreach (var type in Project.GlobalSettings.Keys)
                if (GetSettingsForRenderPipeline(type) is { } settings && !all.Contains(settings)) all.Add(settings);
            foreach (var settings in s_GlobalSettings.Values)
                if (settings != null && !all.Contains(settings)) all.Add(settings);
            return all;
        }

        static void CheckRenderPipelineType(Type renderPipelineType)
        {
            if (renderPipelineType == null) throw new ArgumentNullException(nameof(renderPipelineType));
            if (!typeof(RenderPipeline).IsAssignableFrom(renderPipelineType))
                throw new ArgumentException($"{renderPipelineType} must be a valid RenderPipeline");
        }

        [Obsolete("Please use EditorGraphicsSettings.SetRenderPipelineGlobalSettingsAsset(renderPipelineType, newSettings). #from(23.2)", false)]
        public static void UpdateGraphicsSettings(RenderPipelineGlobalSettings newSettings, Type renderPipelineType)
        {
            CheckRenderPipelineType(renderPipelineType);
            if (newSettings != null) s_GlobalSettings[renderPipelineType.FullName] = newSettings;
            else s_GlobalSettings.Remove(renderPipelineType.FullName);
        }

        [Obsolete("Please use EditorGraphicsSettings.SetRenderPipelineGlobalSettingsAsset(renderPipelineType, settings). #from(23.2)", false)]
        public static void RegisterRenderPipelineSettings(Type renderPipelineType, RenderPipelineGlobalSettings settings)
        {
            CheckRenderPipelineType(renderPipelineType);
            s_GlobalSettings[renderPipelineType.FullName] = settings;
        }

        [global::System.@ObsoleteAttribute("Please use EditorGraphicsSettings.SetRenderPipelineGlobalSettingsAsset<TRenderPipelineType>(settings). #from(23.2)", false)]
        public static void RegisterRenderPipelineSettings<T>(RenderPipelineGlobalSettings settings) where T : RenderPipeline =>
            s_GlobalSettings[typeof(T).FullName] = settings;

        [global::System.@ObsoleteAttribute("Please use EditorGraphicsSettings.SetRenderPipelineGlobalSettingsAsset<TRenderPipelineType>(null). #from(23.2)", false)]
        public static void UnregisterRenderPipelineSettings<T>() where T : RenderPipeline => s_GlobalSettings.Remove(typeof(T).FullName);

        [Obsolete("Please use EditorGraphicsSettings.SetRenderPipelineGlobalSettingsAsset(renderPipelineType, null). #from(23.2)", false)]
        public static void UnregisterRenderPipelineSettings(Type renderPipelineType)
        {
            CheckRenderPipelineType(renderPipelineType);
            s_GlobalSettings.Remove(renderPipelineType.FullName);
        }

        public static RenderPipelineGlobalSettings GetSettingsForRenderPipeline<T>() where T : RenderPipeline => GetSettingsForRenderPipeline(typeof(T).FullName);

        public static RenderPipelineGlobalSettings GetSettingsForRenderPipeline(Type renderPipelineType)
        {
            CheckRenderPipelineType(renderPipelineType);
            return GetSettingsForRenderPipeline(renderPipelineType.FullName);
        }

        public static bool TrySetCurrentRenderPipelineGlobalSettings(RenderPipelineGlobalSettings asset)
        {
            currentRenderPipelineGlobalSettings = asset;
            return asset != null;
        }

        public static bool TryGetCurrentRenderPipelineGlobalSettings(out RenderPipelineGlobalSettings asset)
        {
            asset = currentRenderPipelineGlobalSettings;
            return asset != null;
        }

        public static T GetRenderPipelineSettings<T>() where T : class, IRenderPipelineGraphicsSettings
        {
            TryGetRenderPipelineSettings<T>(out var settings);
            return settings;
        }

        public static bool TryGetRenderPipelineSettings<T>(out T settings) where T : class, IRenderPipelineGraphicsSettings
        {
            settings = null;
            if (!TryGetCurrentRenderPipelineGlobalSettings(out var asset)) return false;
            if (asset.TryGet(typeof(T), out var found)) settings = found as T;
            return settings != null;
        }

        internal static event Action<IRenderPipelineGraphicsSettings, string> OnIRenderPipelineGraphicsSettingsChange;

        internal static void CallOnIRenderPipelineGraphicsSettingsChange(IRenderPipelineGraphicsSettings instance, string propertyName)
        {
            if (instance == null || string.IsNullOrEmpty(propertyName)) return;
            OnIRenderPipelineGraphicsSettingsChange?.Invoke(instance, propertyName);
            if (s_Subscribers.TryGetValue(instance.GetType(), out var entry) && entry.Handler != null)
                entry.Invoke(entry.Handler, instance, propertyName);
        }

        static readonly Dictionary<Type, (Delegate Handler, Action<Delegate, IRenderPipelineGraphicsSettings, string> Invoke)> s_Subscribers =
            new Dictionary<Type, (Delegate Handler, Action<Delegate, IRenderPipelineGraphicsSettings, string> Invoke)>();

        internal static void ResetForDomainReload(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            s_DefaultRenderPipeline = null;
            s_DefaultLoaded = false;
            s_CurrentGlobalSettings = null;
            s_GlobalSettings.Clear();
            if (oldContext != null)
            {
                var removeTypes = new List<Type>();
                var updated = new List<(Type Key, Delegate Handler, Action<Delegate, IRenderPipelineGraphicsSettings, string> Invoke)>();
                foreach (var pair in s_Subscribers)
                {
                    if (GameDomain.BelongsTo(pair.Key, oldContext)) { removeTypes.Add(pair.Key); continue; }
                    Delegate kept = null;
                    bool changed = false;
                    if (pair.Value.Handler != null)
                    {
                        foreach (var single in pair.Value.Handler.GetInvocationList())
                        {
                            if (GameDomain.BelongsTo(single, oldContext)) changed = true;
                            else kept = Delegate.Combine(kept, single);
                        }
                    }
                    if (!changed) continue;
                    if (kept == null) removeTypes.Add(pair.Key);
                    else updated.Add((pair.Key, kept, pair.Value.Invoke));
                }
                foreach (var t in removeTypes) s_Subscribers.Remove(t);
                foreach (var item in updated) s_Subscribers[item.Key] = (item.Handler, item.Invoke);
            }
        }

        public static void Subscribe<TChild>(Action<TChild, string> callback) where TChild : class, IRenderPipelineGraphicsSettings
        {
            if (callback == null) return;
            if (s_Subscribers.TryGetValue(typeof(TChild), out var entry))
                s_Subscribers[typeof(TChild)] = (Delegate.Combine(entry.Handler, callback), entry.Invoke);
            else
                s_Subscribers[typeof(TChild)] = (callback, static (d, s, p) => ((Action<TChild, string>)d)((TChild)s, p));
        }

        public static void Unsubscribe<TChild>(Action<TChild, string> callback) where TChild : class, IRenderPipelineGraphicsSettings
        {
            if (callback == null || !s_Subscribers.TryGetValue(typeof(TChild), out var entry)) return;
            var remaining = Delegate.Remove(entry.Handler, callback);
            if (remaining == null) s_Subscribers.Remove(typeof(TChild));
            else s_Subscribers[typeof(TChild)] = (remaining, entry.Invoke);
        }

        public static void ForEach(Action<IRenderPipelineGraphicsSettings> callback)
        {
            if (callback == null || !TryGetCurrentRenderPipelineGlobalSettings(out var asset)) return;
            if (!asset.GetSettingsImplementingInterface<IRenderPipelineGraphicsSettings>(out var settings)) return;
            foreach (var s in settings) callback(s);
        }
    }
}

namespace UnityEngine.Rendering
{
    /// <summary>A serialized list of graphics settings (a pipeline's global settings hold them).</summary>
    [Serializable]
    public partial class RenderPipelineGraphicsSettingsCollection
    {
        [SerializeReference]
        List<IRenderPipelineGraphicsSettings> m_List = new List<IRenderPipelineGraphicsSettings>();

        public List<IRenderPipelineGraphicsSettings> settingsList => m_List;
    }
}

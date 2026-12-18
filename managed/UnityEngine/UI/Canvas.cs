using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine.Rendering;

namespace UnityEngine
{
    /// <summary>
    /// The root of a UI hierarchy. A root canvas drives its RectTransform from the screen (overlay and
    /// camera modes) and draws the CanvasRenderers below it in hierarchy order; a nested canvas with
    /// overrideSorting draws as a canvas of its own.
    /// </summary>
    [ClassId(223)]
    [RequireComponent(typeof(RectTransform))]
    public sealed partial class Canvas : Behaviour
    {
        public delegate void WillRenderCanvases();

        public static event WillRenderCanvases preWillRenderCanvases;
        public static event WillRenderCanvases willRenderCanvases;

        internal RenderMode m_RenderMode = RenderMode.WorldSpace;
        internal Camera m_Camera;
        internal float m_PlaneDistance = 100f;
        internal bool m_PixelPerfect;
        internal bool m_ReceivesEvents = true;
        internal bool m_OverrideSorting;
        internal bool m_OverridePixelPerfect;
        const float DefaultSortingGridSize = 0.1f;
        internal float m_SortingBucketNormalizedSize;
        internal bool m_VertexColorAlwaysGammaSpace;
        internal AdditionalCanvasShaderChannels m_AdditionalShaderChannels;
        internal int m_SortingLayerID;
        internal short m_SortingOrder;
        internal int m_TargetDisplay;
        internal float m_ScaleFactor = 1f;
        internal float m_ReferencePixelsPerUnit = 100f;
        internal bool m_UpdateRectTransformForStandalone = true;

        bool m_HasEnabled;
        bool m_AddedActive;
        /// <summary>The depth update that last numbered this canvas as a sorting canvas, and
        /// whether it numbered any renderer then (CanvasSystem.UpdateDepths).</summary>
        internal int m_DepthPass;
        internal bool m_NumbersRenderers;

        internal override void OnAttached() => m_AddedActive = m_GameObject.ActiveInHierarchyNoThrow;

        public Canvas() { }

        internal override void OnEngineEnable()
        {
            CanvasSystem.Register(this);
            CanvasSystem.ReleaseDepths(transform);
            SendHierarchyChanged(transform);
            CanvasSystem.MarkLayoutDirty(this);
            if (!m_HasEnabled && m_AddedActive && m_RenderMode == RenderMode.WorldSpace)
                UiMessages.DimensionsChanged((RectTransform)transform);
            m_HasEnabled = true;
        }

        static void SendHierarchyChanged(Transform t)
        {
            if (t == null) return;
            Messaging.SendFast(t.gameObject, "OnCanvasHierarchyChanged");
            foreach (var child in t.m_Children)
                if (child.gameObject.activeInHierarchy) SendHierarchyChanged(child);
        }

        internal override void OnEngineDisable()
        {
            CanvasSystem.Unregister(this);
            if (m_GameObject != null) CanvasSystem.ReleaseDepths(m_GameObject.m_Transform);
            if (m_GameObject != null && !m_GameObject.m_Destroyed) SendHierarchyChanged(m_GameObject.m_Transform);
        }

        internal override void OnEngineDestroy()
        {
            CanvasSystem.Unregister(this);
            // The canvas alone goes (its object stays): what was below it changed canvas.
            if (m_GameObject != null && !m_GameObject.m_Destroyed) CanvasSystem.ReleaseDepths(m_GameObject.m_Transform);
            if (m_GameObject != null && !m_GameObject.m_Destroyed) SendHierarchyChanged(m_GameObject.m_Transform);
        }

        // A nested canvas reports its root's render mode, camera and plane distance, whatever its
        // own (a prefab saved as World Space instantiated under a Screen Space - Camera canvas):
        // its GraphicRaycaster casts with the root's camera (measured, 6000.0).
        public RenderMode renderMode
        {
            get { MainThreadCheck.Check("get_renderMode"); return ParentCanvas() is Canvas parent ? parent.renderMode :
                m_RenderMode == RenderMode.ScreenSpaceCamera && m_Camera == null ? RenderMode.ScreenSpaceOverlay : m_RenderMode; }
            set
            { MainThreadCheck.Check("set_renderMode");
                if (ParentCanvas() is Canvas parent) { parent.renderMode = value; return; }
                if (m_RenderMode == value) return;
                m_RenderMode = value;
                CanvasSystem.MarkRenderOrderDirty();
                CanvasSystem.MarkLayoutDirty(this);
            }
        }

        public bool isRootCanvas { get { MainThreadCheck.Check("get_isRootCanvas"); return ParentCanvas() == null; } }

        /// <summary>The canvas this one belongs to (itself for a root canvas).</summary>
        public Canvas rootCanvas
        {
            get
            {
                var c = this;
                for (var p = ParentCanvas(); p != null; p = p.ParentCanvas()) c = p;
                return c;
            }
        }

        internal Canvas ParentCanvas()
        {
            // A disabled Canvas disconnects from its ancestor canvases in Unity 6000.0.71f1
            // (tests/projects/canvasrenderorder underDis.meta.*): isRootCanvas becomes true and
            // children inherit from this disabled canvas rather than climbing past it.
            if (Compat.CanvasRenderOrderMeasured && !m_Enabled) return null;
            for (var t = transform.m_Parent; t != null; t = t.m_Parent)
            {
                var go = t.m_GameObject;
                if (!go.activeInHierarchy) continue;
                foreach (var c in go.m_Components)
                    if (c is Canvas canvas && !canvas.m_Destroyed) return canvas;
            }
            return null;
        }

        public Rect pixelRect
        {
            get
            { MainThreadCheck.Check("get_pixelRect");
                var root = rootCanvas;
                if (root.m_RenderMode == RenderMode.ScreenSpaceCamera && root.m_Camera != null) return root.m_Camera.pixelRect;
                return new Rect(0, 0, Screen.width, Screen.height);
            }
        }

        /// <summary>The size of the display the canvas is shown on: the game view; a world-space
        /// canvas's own rectangle (Unity 6000.0.71f1, tests/projects/defaultcontrols canvas.*:
        /// overlay and camera without a camera answer the game view, world space the canvas's
        /// size, also resized; other releases keep the game view, unmeasured); and for
        /// ScreenSpaceCamera with a camera, that camera's pixelRect size when non-empty.</summary>
        public Vector2 renderingDisplaySize
        {
            get
            {
                if (Compat.DefaultConstructorStateMeasured && renderMode == RenderMode.WorldSpace && transform is RectTransform rect)
                    return rect.rect.size;
                var root = rootCanvas;
                if (root.m_RenderMode == RenderMode.ScreenSpaceCamera && root.m_Camera != null)
                {
                    var pr = root.m_Camera.pixelRect;
                    if (pr.width > 0f && pr.height > 0f)
                        return new Vector2(pr.width, pr.height);
                }
                return new Vector2(Screen.width, Screen.height);
            }
        }

        public float scaleFactor
        {
            get { MainThreadCheck.Check("get_scaleFactor"); return isRootCanvas ? m_ScaleFactor : rootCanvas.scaleFactor; }
            set
            { MainThreadCheck.Check("set_scaleFactor");
                if (!isRootCanvas || value <= 0f) return;
                if (Mathf.Approximately(m_ScaleFactor, value)) return;
                m_ScaleFactor = value;
                CanvasSystem.MarkLayoutDirty(this);
                UiMessages.DimensionsChanged((RectTransform)transform);
            }
        }

        // Minimum non-NaN value accepted by Canvas.referencePixelsPerUnit (measured in Unity 6000.0.71f1:
        // nested canvases read and write rootCanvas, values < 1e-4f clamp to 1e-4f, NaN is preserved,
        // and any change synchronously delivers OnRectTransformDimensionsChange on the root canvas).
        const float MinReferencePixelsPerUnit = 1e-4f;

        public float referencePixelsPerUnit
        {
            get
            {
                MainThreadCheck.Check("get_referencePixelsPerUnit");
                return rootCanvas.m_ReferencePixelsPerUnit;
            }
            set
            {
                MainThreadCheck.Check("set_referencePixelsPerUnit");
                var root = rootCanvas;
                if (value < MinReferencePixelsPerUnit) value = MinReferencePixelsPerUnit;
                if (root.m_ReferencePixelsPerUnit == value) return;
                root.m_ReferencePixelsPerUnit = value;
                CanvasSystem.MarkLayoutDirty(root);
                if (root.transform is RectTransform rt) UiMessages.DimensionsChanged(rt);
            }
        }
        public bool overridePixelPerfect { get => m_OverridePixelPerfect; set => m_OverridePixelPerfect = value; }
        public bool vertexColorAlwaysGammaSpace { get => m_VertexColorAlwaysGammaSpace; set => m_VertexColorAlwaysGammaSpace = value; }

        public bool pixelPerfect
        {
            get => isRootCanvas || !m_OverridePixelPerfect ? (isRootCanvas ? m_PixelPerfect : rootCanvas.m_PixelPerfect) : m_PixelPerfect;
            set => m_PixelPerfect = value;
        }

        public float planeDistance
        {
            get => ParentCanvas() is Canvas parent ? parent.planeDistance : m_PlaneDistance;
            set
            {
                if (m_PlaneDistance == value) return;
                m_PlaneDistance = value;
                CanvasSystem.MarkRenderOrderDirty();
            }
        }
        public int renderOrder => CanvasSystem.RenderOrderOf(this);

        public bool overrideSorting
        {
            get => m_OverrideSorting;
            set
            {
                if (m_OverrideSorting == value) return;
                m_OverrideSorting = value;
                CanvasSystem.MarkRenderOrderDirty();
                CanvasSystem.ReleaseDepths(transform);
                Messaging.SendCanvasHierarchyChanged(transform);
            }
        }

        // A nested canvas that does not override sorting answers the sorting of the canvas it
        // draws with (measured, 6000.0): its GraphicRaycaster's hits sort with that.
        Canvas SortingSource => !m_OverrideSorting && ParentCanvas() is Canvas parent ? parent.SortingSource : this;

        public int sortingOrder
        {
            get { MainThreadCheck.Check("get_sortingOrder"); return SortingSource.m_SortingOrder; }
            set
            {
                MainThreadCheck.Check("set_sortingOrder");
                short clamped = (short)Mathf.Clamp(value, short.MinValue, short.MaxValue);
                if (m_SortingOrder == clamped) return;
                m_SortingOrder = clamped;
                CanvasSystem.MarkRenderOrderDirty();
            }
        }

        public int targetDisplay { get => m_TargetDisplay; set => m_TargetDisplay = value; }

        public int sortingLayerID
        {
            get => SortingSource.m_SortingLayerID;
            set
            {
                if (Compat.CanvasRenderOrderMeasured)
                {
                    if (renderMode == RenderMode.ScreenSpaceOverlay) return;
                    if (!isRootCanvas && !m_OverrideSorting) return;
                    m_SortingLayerID = SortingLayer.IsValid(value) ? value : 0;
                    return;
                }
                m_SortingLayerID = value;
            }
        }

        public string sortingLayerName
        {
            get => SortingLayer.IDToName(sortingLayerID);
            set => sortingLayerID = SortingLayer.NameToID(value);
        }

        public int cachedSortingLayerValue => SortingLayer.GetLayerValueFromID(sortingLayerID);

        public AdditionalCanvasShaderChannels additionalShaderChannels
        {
            get => m_AdditionalShaderChannels;
            set => m_AdditionalShaderChannels = value;
        }

        public Camera worldCamera
        {
            get => ParentCanvas() is Canvas parent ? parent.worldCamera : m_Camera;
            set
            {
                if (ParentCanvas() is Canvas parent) { parent.worldCamera = value; return; }
                if (m_Camera == value) return;
                m_Camera = value;
                CanvasSystem.MarkRenderOrderDirty();
                if (m_RenderMode == RenderMode.ScreenSpaceCamera)
                {
                    CanvasSystem.MarkLayoutDirty(this);
                    UiMessages.DimensionsChanged((RectTransform)transform);
                }
            }
        }

        public float normalizedSortingGridSize
        {
            get
            {
                var root = rootCanvas;
                float size = root.m_SortingBucketNormalizedSize;
                return size == 0f ? DefaultSortingGridSize : size;
            }
            set { if (isRootCanvas) m_SortingBucketNormalizedSize = Mathf.Clamp01(value); }
        }

        public StandaloneRenderResize updateRectTransformForStandalone { get; set; } = StandaloneRenderResize.Enabled;

        [Obsolete("Setting normalizedSize via a int is not supported. Please use normalizedSortingGridSize", false)]
        public int sortingGridNormalizedSize { get; set; }

        public static void ForceUpdateCanvases() => CanvasSystem.SendWillRenderCanvases();

        public static Material GetDefaultCanvasMaterial() => CanvasSystem.DefaultMaterial;

        public static Material GetETC1SupportedCanvasMaterial() => CanvasSystem.Etc1Material;

        [Obsolete("Shared default material now used for text and general UI elements, call Canvas.GetDefaultCanvasMaterial()", false)]
        public static Material GetDefaultCanvasTextMaterial() => CanvasSystem.DefaultMaterial;

        internal static void InvokePreWillRender() => preWillRenderCanvases?.Invoke();

        internal static void InvokeWillRender() => willRenderCanvases?.Invoke();

        internal override void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            m_RenderMode = (RenderMode)body.Int("m_RenderMode");
            var camera = body.Ref("m_Camera");
            m_Camera = camera.IsNull ? null : resolver.Resolve(camera, typeof(Camera)) as Camera;
            m_PlaneDistance = body.Float("m_PlaneDistance", 100f);
            m_PixelPerfect = body.Bool("m_PixelPerfect");
            m_ReceivesEvents = body.Bool("m_ReceivesEvents", true);
            m_OverrideSorting = body.Bool("m_OverrideSorting");
            m_OverridePixelPerfect = body.Bool("m_OverridePixelPerfect");
            m_SortingBucketNormalizedSize = body.Float("m_SortingBucketNormalizedSize");
            m_VertexColorAlwaysGammaSpace = body.Bool("m_VertexColorAlwaysGammaSpace");
            m_AdditionalShaderChannels = (AdditionalCanvasShaderChannels)body.Int("m_AdditionalShaderChannelsFlag");
            updateRectTransformForStandalone = (StandaloneRenderResize)body.Int("m_UpdateRectTransformForStandalone");
            m_SortingLayerID = body.Int("m_SortingLayerID");
            m_SortingOrder = (short)body.Int("m_SortingOrder");
            m_TargetDisplay = body.Int("m_TargetDisplay");
        }

        internal override void WriteSerialized(UnityYamlWriter.Writer w)
        {
            w.Bool("m_Enabled", m_Enabled);
            w.Int("m_RenderMode", (int)m_RenderMode);
            w.Ref("m_Camera", m_Camera);
            w.Float("m_PlaneDistance", m_PlaneDistance);
            w.Bool("m_PixelPerfect", m_PixelPerfect);
            w.Bool("m_ReceivesEvents", m_ReceivesEvents);
            w.Bool("m_OverrideSorting", m_OverrideSorting);
            w.Bool("m_OverridePixelPerfect", m_OverridePixelPerfect);
            w.Float("m_SortingBucketNormalizedSize", m_SortingBucketNormalizedSize);
            w.Bool("m_VertexColorAlwaysGammaSpace", m_VertexColorAlwaysGammaSpace);
            w.Int("m_AdditionalShaderChannelsFlag", (int)m_AdditionalShaderChannels);
            w.Int("m_UpdateRectTransformForStandalone", (int)updateRectTransformForStandalone);
            w.Int("m_SortingLayerID", m_SortingLayerID);
            w.Int("m_SortingOrder", m_SortingOrder);
            w.Int("m_TargetDisplay", m_TargetDisplay);
        }

        internal override void CopyFrom(Component source, Func<Object, Object> remap)
        {
            var s = (Canvas)source;
            m_RenderMode = s.m_RenderMode;
            m_Camera = remap(s.m_Camera) as Camera;
            m_PlaneDistance = s.m_PlaneDistance;
            m_PixelPerfect = s.m_PixelPerfect;
            m_ReceivesEvents = s.m_ReceivesEvents;
            m_OverrideSorting = s.m_OverrideSorting;
            m_OverridePixelPerfect = s.m_OverridePixelPerfect;
            m_SortingBucketNormalizedSize = s.m_SortingBucketNormalizedSize;
            m_VertexColorAlwaysGammaSpace = s.m_VertexColorAlwaysGammaSpace;
            m_AdditionalShaderChannels = s.m_AdditionalShaderChannels;
            updateRectTransformForStandalone = s.updateRectTransformForStandalone;
            m_SortingLayerID = s.m_SortingLayerID;
            m_SortingOrder = s.m_SortingOrder;
            m_TargetDisplay = s.m_TargetDisplay;
            m_ScaleFactor = s.m_ScaleFactor;
            m_ReferencePixelsPerUnit = s.m_ReferencePixelsPerUnit;
        }
    }

    /// <summary>Alpha, interactability and raycast blocking for a UI subtree.</summary>
    [ClassId(225)]
    public sealed partial class CanvasGroup : Behaviour, ICanvasRaycastFilter
    {
        internal float m_Alpha = 1f;
        internal bool m_Interactable = true;
        internal bool m_BlocksRaycasts = true;
        internal bool m_IgnoreParentGroups;

        public CanvasGroup() { }

        public float alpha
        {
            get => m_Alpha;
            set
            {
                if (m_Alpha == value) return;
                m_Alpha = value;
                GroupChanged();
            }
        }

        public bool interactable
        {
            get => m_Interactable;
            set
            {
                if (m_Interactable == value) return;
                m_Interactable = value;
                GroupChanged();
            }
        }

        public bool blocksRaycasts
        {
            get => m_BlocksRaycasts;
            set
            {
                if (m_BlocksRaycasts == value) return;
                m_BlocksRaycasts = value;
                GroupChanged();
            }
        }

        public bool ignoreParentGroups
        {
            get => m_IgnoreParentGroups;
            set
            {
                if (m_IgnoreParentGroups == value) return;
                m_IgnoreParentGroups = value;
                GroupChanged();
            }
        }

        public bool IsRaycastLocationValid(Vector2 sp, Camera eventCamera) => blocksRaycasts;

        /// <summary>Unity sends OnCanvasGroupChanged to the subtree.</summary>
        void GroupChanged()
        {
            if (m_GameObject == null || !m_GameObject.activeInHierarchy) return;
            Messaging.SendToHierarchy(transform, "OnCanvasGroupChanged");
        }

        internal override void OnEngineEnable() => GroupChanged();

        internal override void OnEngineDisable() => GroupChanged();

        internal override void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            m_Alpha = body.Float("m_Alpha", 1f);
            m_Interactable = body.Bool("m_Interactable", true);
            m_BlocksRaycasts = body.Bool("m_BlocksRaycasts", true);
            m_IgnoreParentGroups = body.Bool("m_IgnoreParentGroups");
        }

        internal override void WriteSerialized(UnityYamlWriter.Writer w)
        {
            w.Bool("m_Enabled", m_Enabled);
            w.Float("m_Alpha", m_Alpha);
            w.Bool("m_Interactable", m_Interactable);
            w.Bool("m_BlocksRaycasts", m_BlocksRaycasts);
            w.Bool("m_IgnoreParentGroups", m_IgnoreParentGroups);
        }

        internal override void CopyFrom(Component source, Func<Object, Object> remap)
        {
            var s = (CanvasGroup)source;
            m_Alpha = s.m_Alpha;
            m_Interactable = s.m_Interactable;
            m_BlocksRaycasts = s.m_BlocksRaycasts;
            m_IgnoreParentGroups = s.m_IgnoreParentGroups;
        }
    }

    public partial interface ICanvasRaycastFilter
    {
        bool IsRaycastLocationValid(Vector2 sp, Camera eventCamera);
    }

    /// <summary>The geometry of one UI element: what uGUI's Graphic fills and the canvas draws.</summary>
    [ClassId(222)]
    public sealed partial class CanvasRenderer : Component
    {
        public delegate void OnRequestRebuild();

        public static event OnRequestRebuild onRequestRebuild;

        /// <summary>The geometry drawn: a copy owned by this renderer.</summary>
        internal Mesh m_Mesh;
        Mesh m_Own;
        internal Material[] m_Materials = new Material[1];
        internal Material[] m_PopMaterials = new Material[1];
        internal int m_MaterialCount;
        internal int m_PopMaterialCount;
        internal Texture m_Texture;
        internal Texture m_AlphaTexture;
        internal static int s_AlphaTextureCount;
        internal Color m_Color = Color.white;
        internal bool m_Cull;
        internal bool m_HasRectClipping;
        internal Rect m_ClipRect;
        internal Vector2 m_ClippingSoftness;
        internal bool m_CullTransparentMesh = true;
        internal int m_AbsoluteDepth = -1;
        internal int m_RelativeDepth = -1;
        /// <summary>The canvas and the sorting canvas that numbered the depths, and in which
        /// update (CanvasSystem.UpdateDepths).</summary>
        internal Canvas m_DepthCanvas, m_DepthRoot;
        internal int m_DepthPass;

        public CanvasRenderer() { }

        public bool hasPopInstruction { get; set; }

        public int materialCount
        {
            get => m_MaterialCount;
            set
            {
                m_MaterialCount = Math.Max(0, value);
                if (m_Materials.Length < m_MaterialCount) Array.Resize(ref m_Materials, m_MaterialCount);
            }
        }

        public int popMaterialCount
        {
            get => m_PopMaterialCount;
            set
            {
                m_PopMaterialCount = Math.Max(0, value);
                if (m_PopMaterials.Length < m_PopMaterialCount) Array.Resize(ref m_PopMaterials, m_PopMaterialCount);
            }
        }

        public int absoluteDepth => m_AbsoluteDepth;
        [Unbound.EditorFaithful("no-op is equivalent: answering true only makes RectMask2D re-cull, which gives the same result")]
        public bool hasMoved => true;
        public bool cullTransparentMesh { get => m_CullTransparentMesh; set => m_CullTransparentMesh = value; }
        public bool hasRectClipping => m_HasRectClipping;
        public int relativeDepth => m_RelativeDepth;
        public bool cull { get => m_Cull; set => m_Cull = value; }
        public Vector2 clippingSoftness { get => m_ClippingSoftness; set => m_ClippingSoftness = value; }

        [Obsolete("isMask is no longer supported.See EnableClipping for vertex clipping configuration", false)]
        public bool isMask { get; set; }

        public void SetColor(Color color) => m_Color = color;
        public Color GetColor() => m_Color;
        public void EnableRectClipping(Rect rect)
        {
            m_HasRectClipping = true;
            m_ClipRect = rect;
        }

        public void DisableRectClipping() => m_HasRectClipping = false;

        public void SetMaterial(Material material, int index)
        {
            if (index < 0) return;
            if (index >= m_Materials.Length) Array.Resize(ref m_Materials, index + 1);
            m_Materials[index] = material;
            if (m_MaterialCount <= index) m_MaterialCount = index + 1;
        }

        public void SetMaterial(Material material, Texture texture)
        {
            materialCount = Math.Max(1, materialCount);
            SetMaterial(material, 0);
            SetTexture(texture);
        }

        public Material GetMaterial() => GetMaterial(0);

        /// <summary>The material in a slot; a destroyed one reads as null (6000.0.71f1,
        /// tests/projects/uitransparentcull `modifier.single.held`), although the renderer still
        /// draws nothing for it (CanvasSystem).</summary>
        public Material GetMaterial(int index) => index >= 0 && index < m_MaterialCount && m_Materials[index] != null ? m_Materials[index] : null;

        public void SetPopMaterial(Material material, int index)
        {
            if (index < 0 || index >= m_PopMaterialCount)
            {
                Debug.LogError("Failed setting material. Index is out of bounds.");
                return;
            }
            m_PopMaterials[index] = material;
        }

        /// <summary>A pop material; a destroyed one reads as null, by analogy with a destroyed
        /// material (unmeasured for pop materials).</summary>
        public Material GetPopMaterial(int index) => index >= 0 && index < m_PopMaterials.Length && m_PopMaterials[index] != null ? m_PopMaterials[index] : null;

        public void SetTexture(Texture texture) => m_Texture = texture;

        /// <summary>The texture each draw of this renderer passes to the shader as <c>_AlphaTex</c>
        /// (6000.0 Scripting API); null passes none; the last call wins (tests/projects/uialphaborders
        /// canvas etc1.replaced). A renderer batched after another draws with that one's
        /// (CanvasSystem.AlphaRun).</summary>
        public void SetAlphaTexture(Texture texture)
        {
            bool had = !ReferenceEquals(m_AlphaTexture, null);
            bool has = !ReferenceEquals(texture, null);
            if (had != has) s_AlphaTextureCount += has ? 1 : -1;
            m_AlphaTexture = texture;
        }

        /// <summary>The geometry is copied, as in Unity: uGUI fills one shared worker mesh for
        /// every graphic.</summary>
        public void SetMesh(Mesh mesh)
        {
            // A mesh scripts cannot read is refused (matches the Unity 6000.0.71f1 Editor,
            // tests/projects/meshreadable `canvasRenderer.setMesh`; what the renderer keeps then is
            // unmeasured: its mesh stays as it was).
            if (mesh != null && !mesh.ScriptsCanRead)
            {
                Debug.LogError($"Mesh '{mesh.name}' is not readable and can not be used. The CanvasRenderer requires read access to the mesh.");
                return;
            }
            m_MeshVersion++;
            if (mesh == null)
            {
                m_Mesh = null;
                return;
            }
            if (ReferenceEquals(mesh, m_Own))
            {
                m_Mesh = m_Own;
                return;
            }
            if (m_Own == null)
            {
                using (ObjectRegistry.AsAssets())
                    m_Own = new Mesh { name = "CanvasRenderer", hideFlags = HideFlags.HideAndDontSave };
            }
            // The renderer's own retained copy, refilled in place.
            m_Own.CopyGeometryFrom(mesh, reuseArrays: true);
            m_Mesh = m_Own;
        }

        public Mesh GetMesh() => m_Mesh;

        internal override void OnEngineDestroy()
        {
            if (!ReferenceEquals(m_AlphaTexture, null))
            {
                s_AlphaTextureCount--;
                m_AlphaTexture = null;
            }
            if (m_Own != null) DestroyImmediate(m_Own, true);
            if (m_PreparedMesh != null) DestroyImmediate(m_PreparedMesh, true);
            m_PreparedMesh = null;
            m_Own = null;
            m_Mesh = null;
        }

        public void Clear()
        {
            m_MeshVersion++;
            m_Mesh = null;
            m_Texture = null;
            // The API says only "Remove all cached vertices"; the alpha texture goes with the
            // texture, until it is set again (matches the Unity 6000.0.71f1 Editor,
            // tests/projects/uialphaborders canvas etc1.cleared).
            if (!ReferenceEquals(m_AlphaTexture, null))
            {
                s_AlphaTextureCount--;
                m_AlphaTexture = null;
            }
            m_MaterialCount = 0;
        }

        public float GetAlpha() => m_Color.a;

        public void SetAlpha(float alpha) => m_Color.a = alpha;

        /// <summary>The product of the alphas of the CanvasGroups above, as Unity applies it.</summary>
        public float GetInheritedAlpha()
        {
            float alpha = 1f;
            for (var t = transform; t != null; t = t.m_Parent)
            {
                foreach (var c in t.m_GameObject.m_Components)
                {
                    if (c is CanvasGroup g && g.m_Enabled && !g.m_Destroyed)
                    {
                        alpha *= g.m_Alpha;
                        if (g.m_IgnoreParentGroups) return alpha;
                    }
                }
            }
            return alpha;
        }

        static void SplitUIVertexStreamsCore(List<UIVertex> verts, List<Vector3> positions, List<Color32> colors, List<Vector4> uv0S, List<Vector4> uv1S, List<Vector4> uv2S, List<Vector4> uv3S, List<Vector3> normals, List<Vector4> tangents, List<int> indices)
        {
            positions.Clear(); colors.Clear(); uv0S.Clear(); uv1S.Clear(); uv2S?.Clear(); uv3S?.Clear(); normals.Clear(); tangents.Clear(); indices?.Clear();
            int count = verts.Count;
            for (int i = 0; i < count; i++)
            {
                var v = verts[i];
                positions.Add(v.position); colors.Add(v.color); uv0S.Add(v.uv0); uv1S.Add(v.uv1);
                uv2S?.Add(v.uv2); uv3S?.Add(v.uv3);
                normals.Add(v.normal); tangents.Add(v.tangent);
            }
            // The stream is a triangle list: each vertex once, in order (measured, 6000.0). Text
            // with an Outline or Shadow comes back through here (VertexHelper.AddUIVertexTriangleStream).
            if (indices != null)
                for (int i = 0; i < count; i++) indices.Add(i);
        }

        public static void SplitUIVertexStreams(List<UIVertex> verts, List<Vector3> positions, List<Color32> colors, List<Vector4> uv0S, List<Vector4> uv1S, List<Vector4> uv2S, List<Vector4> uv3S, List<Vector3> normals, List<Vector4> tangents, List<int> indices) =>
            SplitUIVertexStreamsCore(verts, positions, colors, uv0S, uv1S, uv2S, uv3S, normals, tangents, indices);

        public static void SplitUIVertexStreams(List<UIVertex> verts, List<Vector3> positions, List<Color32> colors, List<Vector4> uv0S, List<Vector4> uv1S, List<Vector3> normals, List<Vector4> tangents, List<int> indices) =>
            SplitUIVertexStreamsCore(verts, positions, colors, uv0S, uv1S, null, null, normals, tangents, indices);

        static void CreateUIVertexStreamCore(List<UIVertex> verts, List<Vector3> positions, List<Color32> colors, List<Vector4> uv0S, List<Vector4> uv1S, List<Vector4> uv2S, List<Vector4> uv3S, List<Vector3> normals, List<Vector4> tangents, List<int> indices)
        {
            verts.Clear();
            int count = indices.Count;
            for (int idx = 0; idx < count; idx++)
            {
                int i = indices[idx];
                verts.Add(new UIVertex
                {
                    position = positions[i], color = colors[i], uv0 = uv0S[i], uv1 = i < uv1S.Count ? uv1S[i] : default,
                    uv2 = uv2S != null && i < uv2S.Count ? uv2S[i] : default, uv3 = uv3S != null && i < uv3S.Count ? uv3S[i] : default,
                    normal = i < normals.Count ? normals[i] : Vector3.back, tangent = i < tangents.Count ? tangents[i] : new Vector4(1, 0, 0, -1),
                });
            }
        }

        public static void CreateUIVertexStream(List<UIVertex> verts, List<Vector3> positions, List<Color32> colors, List<Vector4> uv0S, List<Vector4> uv1S, List<Vector4> uv2S, List<Vector4> uv3S, List<Vector3> normals, List<Vector4> tangents, List<int> indices) =>
            CreateUIVertexStreamCore(verts, positions, colors, uv0S, uv1S, uv2S, uv3S, normals, tangents, indices);

        public static void CreateUIVertexStream(List<UIVertex> verts, List<Vector3> positions, List<Color32> colors, List<Vector4> uv0S, List<Vector4> uv1S, List<Vector3> normals, List<Vector4> tangents, List<int> indices) =>
            CreateUIVertexStreamCore(verts, positions, colors, uv0S, uv1S, null, null, normals, tangents, indices);

        public static void AddUIVertexStream(List<UIVertex> verts, List<Vector3> positions, List<Color32> colors, List<Vector4> uv0S, List<Vector4> uv1S, List<Vector3> normals, List<Vector4> tangents) =>
            SplitUIVertexStreamsCore(verts, positions, colors, uv0S, uv1S, null, null, normals, tangents, null);

        public static void AddUIVertexStream(List<UIVertex> verts, List<Vector3> positions, List<Color32> colors, List<Vector4> uv0S, List<Vector4> uv1S, List<Vector4> uv2S, List<Vector4> uv3S, List<Vector3> normals, List<Vector4> tangents) =>
            SplitUIVertexStreamsCore(verts, positions, colors, uv0S, uv1S, uv2S, uv3S, normals, tangents, null);

        [Obsolete("UI System now uses meshes.Generate a mesh and use 'SetMesh' instead", false)]
        public void SetVertices(List<UIVertex> vertices) => SetVertices(vertices.ToArray(), vertices.Count);

        /// <summary>As Unity does: every four vertices are a quad (two triangles), set as the mesh.</summary>
        [Obsolete("UI System now uses meshes.Generate a mesh and use 'SetMesh' instead", false)]
        public void SetVertices(UIVertex[] vertices, int size)
        {
            var positions = new List<Vector3>();
            var colors = new List<Color32>();
            var uv0 = new List<Vector4>();
            var uv1 = new List<Vector4>();
            var uv2 = new List<Vector4>();
            var uv3 = new List<Vector4>();
            var normals = new List<Vector3>();
            var tangents = new List<Vector4>();
            var indices = new List<int>();
            for (int i = 0; i + 3 < size; i += 4)
            {
                for (int k = 0; k < 4; k++)
                {
                    var v = vertices[i + k];
                    positions.Add(v.position);
                    colors.Add(v.color);
                    uv0.Add(v.uv0);
                    uv1.Add(v.uv1);
                    uv2.Add(v.uv2);
                    uv3.Add(v.uv3);
                    normals.Add(v.normal);
                    tangents.Add(v.tangent);
                }
                indices.Add(i); indices.Add(i + 1); indices.Add(i + 2);
                indices.Add(i + 2); indices.Add(i + 3); indices.Add(i);
            }
            var mesh = new Mesh();
            mesh.SetVertices(positions);
            mesh.SetColors(colors);
            mesh.SetNormals(normals);
            mesh.SetTangents(tangents);
            mesh.SetUVs(0, uv0);
            mesh.SetUVs(1, uv1);
            mesh.SetUVs(2, uv2);
            mesh.SetUVs(3, uv3);
            mesh.SetIndices(indices.ToArray(), MeshTopology.Triangles, 0);
            mesh.UpdateBounds();
            SetMesh(mesh);
            Object.DestroyImmediate(mesh);
        }

        internal static void RequestRebuild() => onRequestRebuild?.Invoke();

        internal override void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            m_CullTransparentMesh = body.Bool("m_CullTransparentMesh", true);
        }

        internal override void WriteSerialized(UnityYamlWriter.Writer w)
        {
            w.Bool("m_CullTransparentMesh", m_CullTransparentMesh);
        }

        internal override void CopyFrom(Component source, Func<Object, Object> remap)
        {
            m_CullTransparentMesh = ((CanvasRenderer)source).m_CullTransparentMesh;
        }
    }

    /// <summary>The vertex the UI builds meshes from.</summary>
    public partial struct UIVertex
    {
        public Vector3 position;
        public Vector3 normal;
        public Vector4 tangent;
        public Color32 color;
        public Vector4 uv0;
        public Vector4 uv1;
        public Vector4 uv2;
        public Vector4 uv3;

        static readonly Color32 s_DefaultColor = new Color32(255, 255, 255, 255);
        static readonly Vector4 s_DefaultTangent = new Vector4(1f, 0f, 0f, -1f);

        public static UIVertex simpleVert = new UIVertex
        {
            position = Vector3.zero,
            normal = Vector3.back,
            tangent = s_DefaultTangent,
            color = s_DefaultColor,
            uv0 = Vector4.zero,
            uv1 = Vector4.zero,
            uv2 = Vector4.zero,
            uv3 = Vector4.zero,
        };
    }

    /// <summary>Screen points against RectTransforms, for the UI's raycasts and drags.</summary>
    public sealed partial class RectTransformUtility
    {
        static readonly Vector3[] s_Corners = new Vector3[4];

        public static Vector2 PixelAdjustPoint(Vector2 point, Transform elementTransform, Canvas canvas)
        {
            if (canvas == null || !canvas.pixelPerfect || canvas.renderMode == RenderMode.WorldSpace) return point;
            float scale = canvas.scaleFactor;
            var world = elementTransform.TransformPoint(point);
            var screen = canvas.renderMode == RenderMode.ScreenSpaceOverlay || canvas.worldCamera == null
                ? (Vector2)world
                : (Vector2)canvas.worldCamera.WorldToScreenPoint(world);
            screen = new Vector2(Mathf.Round(screen.x), Mathf.Round(screen.y));
            Vector3 back;
            if (canvas.renderMode == RenderMode.ScreenSpaceOverlay || canvas.worldCamera == null) back = screen;
            else back = canvas.worldCamera.ScreenToWorldPoint(new Vector3(screen.x, screen.y, canvas.worldCamera.WorldToScreenPoint(world).z));
            var local = elementTransform.InverseTransformPoint(back);
            return new Vector2(local.x, local.y);
        }

        public static Rect PixelAdjustRect(RectTransform rectTransform, Canvas canvas)
        {
            if (canvas == null || !canvas.pixelPerfect || canvas.renderMode == RenderMode.WorldSpace) return rectTransform.rect;
            var r = rectTransform.rect;
            var min = PixelAdjustPoint(r.min, rectTransform, canvas);
            var max = PixelAdjustPoint(r.max, rectTransform, canvas);
            return Rect.MinMaxRect(min.x, min.y, max.x, max.y);
        }

        public static bool RectangleContainsScreenPoint(RectTransform rect, Vector2 screenPoint) => RectangleContainsScreenPoint(rect, screenPoint, null);

        public static bool RectangleContainsScreenPoint(RectTransform rect, Vector2 screenPoint, Camera cam) => RectangleContainsScreenPoint(rect, screenPoint, cam, Vector4.zero);

        public static bool RectangleContainsScreenPoint(RectTransform rect, Vector2 screenPoint, Camera cam, Vector4 offset)
        {
            if (rect == null) return false;
            if (!ScreenPointToLocalPointInRectangle(rect, screenPoint, cam, out var local)) return false;
            var r = rect.rect;
            return local.x >= r.xMin - offset.x && local.x <= r.xMax + offset.z && local.y >= r.yMin - offset.y && local.y <= r.yMax + offset.w;
        }

        public static bool ScreenPointToWorldPointInRectangle(RectTransform rect, Vector2 screenPoint, Camera cam, out Vector3 worldPoint)
        {
            worldPoint = Vector2.zero;
            var ray = ScreenPointToRay(cam, screenPoint);
            var plane = new Plane(rect.rotation * Vector3.back, rect.position);
            if (!plane.Raycast(ray, out var distance))
            {
                // Overlay canvases face the screen: the point is on the plane at the ray's origin.
                if (cam == null)
                {
                    worldPoint = new Vector3(screenPoint.x, screenPoint.y, rect.position.z);
                    return true;
                }
                return false;
            }
            worldPoint = ray.GetPoint(distance);
            return true;
        }

        public static bool ScreenPointToLocalPointInRectangle(RectTransform rect, Vector2 screenPoint, Camera cam, out Vector2 localPoint)
        {
            localPoint = Vector2.zero;
            if (!ScreenPointToWorldPointInRectangle(rect, screenPoint, cam, out var world)) return false;
            localPoint = rect.InverseTransformPoint(world);
            return true;
        }

        public static Ray ScreenPointToRay(Camera cam, Vector2 screenPos)
        {
            if (cam != null) return cam.ScreenPointToRay(screenPos);
            var pos = (Vector3)screenPos;
            pos.z -= 100f;
            return new Ray(pos, Vector3.forward);
        }

        public static Vector2 WorldToScreenPoint(Camera cam, Vector3 worldPoint) => cam == null ? new Vector2(worldPoint.x, worldPoint.y) : (Vector2)cam.WorldToScreenPoint(worldPoint);

        static void AccumulateRelativeRectBounds(Transform t, in Matrix4x4 toLocal, ref Vector3 vMin, ref Vector3 vMax, ref bool any)
        {
            if (t is RectTransform r && !r.m_Destroyed)
            {
                r.GetWorldCorners(s_Corners);
                for (int k = 0; k < 4; k++)
                {
                    var v = toLocal.MultiplyPoint3x4(s_Corners[k]);
                    vMin = Vector3.Min(v, vMin);
                    vMax = Vector3.Max(v, vMax);
                }
                any = true;
            }
            var children = t.m_Children;
            for (int i = 0; i < children.Count; i++)
            {
                var c = children[i];
                var g = c.m_GameObject;
                if (!g.m_Destroyed && g.m_IsActive) AccumulateRelativeRectBounds(c, in toLocal, ref vMin, ref vMax, ref any);
            }
        }

        public static Bounds CalculateRelativeRectTransformBounds(Transform root, Transform child)
        {
            if (child.m_GameObject.m_Destroyed) return new Bounds(Vector3.zero, Vector3.zero);
            var vMin = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            var vMax = new Vector3(float.MinValue, float.MinValue, float.MinValue);
            var toLocal = root.worldToLocalMatrix;
            bool any = false;
            AccumulateRelativeRectBounds(child, in toLocal, ref vMin, ref vMax, ref any);
            if (!any) return new Bounds(Vector3.zero, Vector3.zero);
            var b = new Bounds(vMin, Vector3.zero);
            b.Encapsulate(vMax);
            return b;
        }

        public static Bounds CalculateRelativeRectTransformBounds(Transform trans) => CalculateRelativeRectTransformBounds(trans, trans);

        public static void FlipLayoutOnAxis(RectTransform rect, int axis, bool keepPositioning, bool recursive)
        {
            if (rect == null) return;
            if (recursive)
                for (int i = 0; i < rect.childCount; i++)
                    if (rect.GetChild(i) is RectTransform child) FlipLayoutOnAxis(child, axis, false, true);
            var pivot = rect.pivot;
            pivot[axis] = 1f - pivot[axis];
            rect.pivot = pivot;
            if (keepPositioning) return;
            var anchored = rect.anchoredPosition;
            anchored[axis] = -anchored[axis];
            rect.anchoredPosition = anchored;
            var min = rect.anchorMin;
            var max = rect.anchorMax;
            float temp = min[axis];
            min[axis] = 1f - max[axis];
            max[axis] = 1f - temp;
            rect.anchorMin = min;
            rect.anchorMax = max;
        }

        public static void FlipLayoutAxes(RectTransform rect, bool keepPositioning, bool recursive)
        {
            if (rect == null) return;
            if (recursive)
                for (int i = 0; i < rect.childCount; i++)
                    if (rect.GetChild(i) is RectTransform child) FlipLayoutAxes(child, false, true);
            rect.pivot = Swap(rect.pivot);
            rect.sizeDelta = Swap(rect.sizeDelta);
            if (keepPositioning) return;
            rect.anchoredPosition = Swap(rect.anchoredPosition);
            rect.anchorMin = Swap(rect.anchorMin);
            rect.anchorMax = Swap(rect.anchorMax);
        }

        static Vector2 Swap(Vector2 v) => new Vector2(v.y, v.x);
    }

    public static partial class UISystemProfilerApi
    {
        public enum SampleType
        {
            Layout = 0,
            Render = 1,
        }

        [Unbound.EditorFaithful("profiler markers only: nothing a game observes (no profiler is attached)")]
        public static void BeginSample(SampleType type) { }
        [Unbound.EditorFaithful("profiler markers only: nothing a game observes (no profiler is attached)")]
        public static void EndSample(SampleType type) { }
        [Unbound.EditorFaithful("profiler markers only: nothing a game observes (no profiler is attached)")]
        public static void AddMarker(string name, Object obj) { }
    }
}

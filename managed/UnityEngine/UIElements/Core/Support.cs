using System;
using System.Collections.Generic;

// Small engine-side pieces UI Toolkit needs from other modules.

namespace UnityEngine
{
    public sealed partial class Texture2D
    {
        float m_UaPixelsPerPoint = 1f;

        /// <summary>Points per pixel of the image (2 for the @2x variant of a UI image).</summary>
        internal float pixelsPerPoint
        {
            get => m_UaPixelsPerPoint;
            set => m_UaPixelsPerPoint = value;
        }
    }

    public sealed partial class Font
    {
        /// <summary>A font of the Editor's resources (UI Toolkit's default theme fonts and built-in
        /// Editor skin fonts). OS-referenced Editor fonts with empty embedded font data resolve via
        /// their declared <paramref name="fontNames"/> instead of failing embedded font open.</summary>
        internal static Font UaFromEditorResource(long pathId, string name, float fontSize, string[] fontNames = null, bool hasEmbeddedData = true)
        {
            var source = hasEmbeddedData
                ? Unbound.Runtime.NativeGlyphSource.OpenEditorResource(pathId)
                : Unbound.Runtime.NativeGlyphSource.OpenNames(fontNames ?? Array.Empty<string>());
            if (source == null) throw new InvalidOperationException($"the font {name} could not be opened");
            using (Unbound.Runtime.ObjectRegistry.AsAssets())
            {
                var font = new Font { m_Name = name, IsPersistentAsset = true };
                if (fontNames != null && fontNames.Length > 0) font.m_FontNames = fontNames;
                font.InitFromSource(source, Mathf.RoundToInt(fontSize), name);
                font.m_UaEditorResourceId = pathId;
                return font;
            }
        }

        /// <summary>The path id of a font of the Editor's resources (its face for TextCore).</summary>
        internal long m_UaEditorResourceId { get => m_State.m_UaEditorResourceId; set => m_State.m_UaEditorResourceId = value; }
    }
}

namespace UnityEngine.UIElements
{
    [Serializable]
    public sealed partial class VectorImage : ScriptableObject
    {
        [SerializeField] internal int version;
        /// <summary>The texture its gradients sample (null for an image without gradients).</summary>
        [SerializeField] internal Texture2D atlas;
        /// <summary>The image's geometry (Painter2D.SaveToVectorImage or an SVG importer writes it):
        /// UIR vertices relative to the image's top-left corner, and triangle indices.</summary>
        [SerializeField] internal VectorImageVertex[] vertices;
        [SerializeField] internal ushort[] indices;
        /// <summary>Where each gradient lies in <see cref="atlas"/> and how it is sampled.</summary>
        [SerializeField] internal GradientSettings[] settings;
        /// <summary>The image's size in points (its vector geometry is drawn scaled to the element).</summary>
        [SerializeField] internal Vector2 size;

        public float width => size.x;

        public float height => size.y;
    }

    /// <summary>A gradient of a VectorImage: its type, how texture coordinates outside 0..1 are
    /// addressed, the radial focus (-1..1) and the texels of its row in the image's atlas.</summary>
    [Serializable]
    internal partial struct GradientSettings
    {
        public GradientType gradientType;
        public AddressMode addressMode;
        public Vector2 radialFocus;
        public RectInt location;
    }

    internal enum GradientType
    {
        Linear,
        Radial,
    }

    internal enum AddressMode
    {
        Wrap,
        Clamp,
        Mirror,
    }

    [Serializable]
    internal partial struct VectorImageVertex
    {
        public Vector3 position;
        public Color32 tint;
        public Vector2 uv;
        public uint settingIndex;
        public Color32 flags;
        public Vector4 circle;
    }

    public partial class IMGUIContainer : VisualElement, IDisposable
    {
        public static readonly string ussClassName = "unity-imgui-container";

        internal static readonly string ussFoldoutChildDepthClassName = $"{Foldout.ussClassName}__{ussClassName}--depth-";
        internal static readonly System.Collections.Generic.List<string> ussFoldoutChildDepthClassNames = FoldoutChildDepthClassNames();

        // One class per depth up to the foldouts' greatest styled depth, then "max".
        static System.Collections.Generic.List<string> FoldoutChildDepthClassNames()
        {
            var names = new System.Collections.Generic.List<string>(Foldout.ussFoldoutMaxDepth + 2);
            for (int i = 0; i <= Foldout.ussFoldoutMaxDepth; i++) names.Add(ussFoldoutChildDepthClassName + i);
            names.Add(ussFoldoutChildDepthClassName + "max");
            return names;
        }

        internal Action m_OnGUIHandler;
        ContextType m_ContextType;
        internal bool useOwnerObjectGUIState;

        public IMGUIContainer() { InitializeContainer(); }
        public IMGUIContainer(Action onGUIHandler)
        {
            if (!Unbound.Runtime.Compat.DefaultConstructorStateMeasured)
            { Unbound.Runtime.Stubs.NotImplemented("UnityEngine.UIElements.IMGUIContainer.ctor"); return; }
            InitializeContainer();
            m_OnGUIHandler = onGUIHandler;
        }

        void InitializeContainer()
        {
            isIMGUIContainer = true;
            if (!Unbound.Runtime.Compat.DefaultConstructorStateMeasured) return;
            AddToClassList(ussClassName);
            focusable = true;
            m_ContextType = ContextType.Editor;
            requireMeasureFunction = true;
            generateVisualContent += OnGenerateVisualContent;
        }

        public Action onGUIHandler
        {
            get
            {
                if (Unbound.Runtime.Compat.DefaultConstructorStateMeasured) return m_OnGUIHandler;
                Unbound.Runtime.Stubs.NotImplemented("UnityEngine.UIElements.IMGUIContainer.onGUIHandler"); return null;
            }
            set
            {
                if (!Unbound.Runtime.Compat.DefaultConstructorStateMeasured)
                {
                    Unbound.Runtime.Stubs.NotImplemented("UnityEngine.UIElements.IMGUIContainer.onGUIHandler");
                    return;
                }
                if (m_OnGUIHandler == value) return;
                m_OnGUIHandler = value;
                IncrementVersion(VersionChangeType.Layout);
                IncrementVersion(VersionChangeType.Repaint);
            }
        }

        [Unity.Properties.CreateProperty]
        public ContextType contextType
        {
            get
            {
                if (Unbound.Runtime.Compat.DefaultConstructorStateMeasured) return m_ContextType;
                Unbound.Runtime.Stubs.NotImplemented("UnityEngine.UIElements.IMGUIContainer.contextType"); return default;
            }
            set
            {
                if (Unbound.Runtime.Compat.DefaultConstructorStateMeasured) m_ContextType = value;
                else Unbound.Runtime.Stubs.NotImplemented("UnityEngine.UIElements.IMGUIContainer.contextType");
            }
        }
        [Unbound.EditorFaithful("this container keeps no IMGUI state to release")]
        public void Dispose() { }
    }

    public partial interface IManipulator
    {
        VisualElement target { get; set; }
    }
}

namespace Unbound.UIElements
{
    using UnityEngine;
    using UnityEngine.UIElements;

    /// <summary>Input for player panels (filled in by the event system integration).</summary>
    internal static partial class UaInput
    {
        internal static void Process(DefaultEventSystem system) => ProcessInput(system);

        static partial void ProcessInputImpl(DefaultEventSystem system);

        static void ProcessInput(DefaultEventSystem system) => ProcessInputImpl(system);
    }
}

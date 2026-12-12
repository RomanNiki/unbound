using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.UIElements;

namespace UnityEditor.Overlays
{
    public abstract partial class Overlay
    {
        [global::Unbound.Stub]
        protected Overlay() => Stubs.NotImplemented("UnityEditor.Overlays.Overlay.ctor");

        public abstract VisualElement CreatePanelContent();
    }

    [Serializable]
    public sealed partial class OverlayCanvas : ISerializationCallbackReceiver
    {
        readonly List<Overlay> m_Overlays = new List<Overlay>();
        [SerializeField] bool m_OverlaysVisible = true;
        bool m_HasContainers;

        internal OverlayCanvas()
        {
            if (!Compat.DefaultConstructorStateMeasured)
                Stubs.NotImplemented("UnityEditor.Overlays.OverlayCanvas.ctor");
        }

        public IEnumerable<Overlay> overlays
        {
            [Unbound.ImplementedIn("6000.0")]
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Overlays.OverlayCanvas.overlays");
                    return Array.Empty<Overlay>();
                }
                return m_Overlays.AsReadOnly();
            }
        }

        public bool overlaysEnabled
        {
            [Unbound.ImplementedIn("6000.0")]
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.Overlays.OverlayCanvas.overlaysEnabled");
                    return default;
                }
                return m_HasContainers && m_OverlaysVisible;
            }
            [global::Unbound.Stub]
            set => Stubs.NotImplemented("UnityEditor.Overlays.OverlayCanvas.overlaysEnabled");
        }

        [Unbound.ImplementedIn("6000.0")]
        [Unbound.EditorFaithful("Unity 6000.0 OverlayCanvas.OnBeforeSerialize returns early when containers are uninitialized")]
        public void OnBeforeSerialize()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Overlays.OverlayCanvas.OnBeforeSerialize");
                return;
            }
            if (!m_HasContainers)
                return;
        }

        [Unbound.ImplementedIn("6000.0")]
        [Unbound.EditorFaithful("Unity 6000.0 OverlayCanvas.OnAfterDeserialize is a no-op")]
        public void OnAfterDeserialize()
        {
            if (!Compat.DefaultConstructorStateMeasured)
                Stubs.NotImplemented("UnityEditor.Overlays.OverlayCanvas.OnAfterDeserialize");
        }
    }
}

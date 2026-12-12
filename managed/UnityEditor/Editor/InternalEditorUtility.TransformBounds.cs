using System;
using Unbound.Runtime;
using UnityEngine;

namespace UnityEditorInternal
{
    public partial class InternalEditorUtility
    {
        [Unbound.ImplementedIn(Compat.BoundsTransformFamily)]
        public static Bounds TransformBounds(Bounds b, Transform t)
        {
            if (!Compat.BoundsTransformMeasured)
            {
                Stubs.NotImplemented("UnityEditorInternal.InternalEditorUtility.TransformBounds: unmeasured Unity release family");
                return default;
            }

            // The native binding requires a live transform. Invalid inputs fail in managed code.
            if (t is null) throw new ArgumentNullException(nameof(t));
            if (t.m_Destroyed) throw ObjectErrors.Receiver(t);
            return Renderer.TransformBoundsToWorld(b, t.localToWorldMatrix);
        }
    }
}

using System;
using Unbound.Runtime;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityEditor
{
    /// <summary>Inspector rotation and constrain-proportions helpers on <see cref="Transform"/>,
    /// matching Unity 6000.0.71f1 (tests/projects/editortoolsutils tu.*).</summary>
    public static partial class TransformUtils
    {
        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        public static Vector3 GetInspectorRotation(Transform t)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TransformUtils.GetInspectorRotation");
                return default;
            }
            if (t == null) throw MonoExceptions.NullReference();
            return t.GetLocalEulerAngles(t.rotationOrder);
        }

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        public static void SetInspectorRotation(Transform t, Vector3 r)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TransformUtils.SetInspectorRotation");
                return;
            }
            if (t == null) throw MonoExceptions.NullReference();
            t.SetLocalEulerAngles(r, t.rotationOrder);
        }

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        public static bool GetConstrainProportions(Transform transform)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TransformUtils.GetConstrainProportions");
                return default;
            }
            return GetConstrainProportions(new[] { transform });
        }

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        public static bool GetConstrainProportions(Transform[] transforms)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TransformUtils.GetConstrainProportions");
                return default;
            }
            return Selection.DoAllGOsHaveConstrainProportionsEnabled(transforms);
        }

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        public static void SetConstrainProportions(Transform transform, bool enabled)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TransformUtils.SetConstrainProportions");
                return;
            }
            SetConstrainProportions(new[] { transform }, enabled);
        }

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        public static void SetConstrainProportions(Transform[] transforms, bool enabled)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TransformUtils.SetConstrainProportions");
                return;
            }
            if (transforms == null) throw MonoExceptions.NullReference();
            for (int i = 0; i < transforms.Length; i++)
            {
                if (transforms[i] == null)
                    throw new ArgumentNullException("transform", "One or more transforms are null");
            }
            ConstrainProportionsTransformScale.SetConstrainProportions(transforms, enabled);
        }
    }

    public sealed partial class Selection
    {
        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        internal static bool DoAllGOsHaveConstrainProportionsEnabled(Object[] targetObjects)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Selection.DoAllGOsHaveConstrainProportionsEnabled");
                return default;
            }
            if (targetObjects == null)
                throw new ArgumentNullException(nameof(targetObjects));
            for (int i = 0; i < targetObjects.Length; i++)
            {
                var obj = targetObjects[i];
                Transform t = obj as Transform ?? (obj as GameObject)?.transform;
                if (t == null || !t.m_ConstrainProportionsScale)
                    return false;
            }
            return true;
        }
    }

    internal partial class ConstrainProportionsTransformScale
    {
        [Unbound.Stub]
        internal ConstrainProportionsTransformScale(Vector3 previousScale)
        {
            Stubs.NotImplemented("UnityEditor.ConstrainProportionsTransformScale..ctor");
        }

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        internal static void SetConstrainProportions(Object[] objects, bool value)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.ConstrainProportionsTransformScale.SetConstrainProportions");
                return;
            }
            if (objects == null) throw MonoExceptions.NullReference();
            for (int i = 0; i < objects.Length; i++)
            {
                var obj = objects[i];
                Transform t = obj as Transform ?? (obj as GameObject)?.transform;
                if (t != null)
                {
                    Undo.RecordObject(t, "Proportional Scale Toggle Changed");
                    t.m_ConstrainProportionsScale = value;
                }
            }
        }
    }
}

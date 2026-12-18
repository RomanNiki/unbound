using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Unbound.Runtime
{
    /// <summary>
    /// An animated property of one object, written as a whole: a Transform's position, a color, a
    /// field. Its float channels are consecutive in the bindings' channel space; an object-valued
    /// property (a sprite) has one object channel instead.
    /// </summary>
    internal abstract class PropertyGroup
    {
        internal Object Target;
        /// <summary>The Transform of the animated object (animation masks and mixing transforms).</summary>
        internal Transform Transform;
        internal int First;
        internal int Width;
        internal bool IsObject;
        /// <summary>A rotation's four channels (x, y, z, w): blended as a quaternion.</summary>
        internal bool IsQuaternion;
        /// <summary>A Transform's scale (an additive reference without it subtracts one).</summary>
        internal bool IsScale;
        /// <summary>A Transform's local position, rotation, Euler angles or scale (what legacy
        /// additive states add to).</summary>
        internal bool IsTransformTrs;
        /// <summary>A humanoid body curve (RootT, RootQ): additive layers leave it to the root
        /// motion pass, which composes their body differences (<see cref="AnimatorPlayer"/>).</summary>
        internal bool HumanBody;
        /// <summary>The humanoid curve (<see cref="Unbound.Runtime.Humanoid.HumanClipImport"/>) this
        /// writes, −1 for other properties: layer masks filter it by its body part.</summary>
        internal int HumanCurve = -1;

        /// <summary>A script whose fields this writes: it gets OnDidApplyAnimationProperties.</summary>
        internal MonoBehaviour Script;

        /// <summary>A skeleton node's property (<see cref="SkeletonGroup"/>): its path below the root,
        /// which masks filter it by.</summary>
        internal string SkeletonPath;

        /// <summary>True when this group targets a Transform, SkeletonGroup, or humanoid curve
        /// (skipped when an Animator is culled with CullUpdateTransforms).</summary>
        internal bool IsTransformOrHuman;

        internal bool Alive => !ReferenceEquals(Target, null) && !Target.m_Destroyed;

        /// <summary>Current values into values[offset..offset+Width).</summary>
        internal virtual void Read(float[] values, int offset) { }

        /// <summary>Writes values[offset..offset+Width); returns whether anything changed.</summary>
        internal virtual bool Write(float[] values, int offset) => false;

        internal virtual Object ReadObject() => null;

        internal virtual bool WriteObject(Object value) => false;
    }

    /// <summary>A float, vector or color property read and written through accessors.</summary>
    internal sealed class AccessorGroup : PropertyGroup
    {
        readonly Func<Vector4> m_Get;
        readonly Action<Vector4> m_Set;
        /// <summary>Written even when the value reads the same (the getter gives the default, not
        /// what was written: material channels).</summary>
        internal bool AlwaysWrite;

        internal AccessorGroup(Object target, int width, Func<Vector4> get, Action<Vector4> set)
        {
            Target = target;
            Width = width;
            m_Get = get;
            m_Set = set;
        }

        internal override void Read(float[] values, int offset)
        {
            var v = m_Get();
            for (int i = 0; i < Width; i++) values[offset + i] = v[i];
        }

        internal override bool Write(float[] values, int offset)
        {
            var current = m_Get();
            var v = current;
            for (int i = 0; i < Width; i++) v[i] = values[offset + i];
            if (!AlwaysWrite && v.x == current.x && v.y == current.y && v.z == current.z && v.w == current.w) return false;
            m_Set(v);
            return true;
        }
    }

    /// <summary>An object reference property written through accessors.</summary>
    internal sealed class ObjectAccessorGroup : PropertyGroup
    {
        readonly Func<Object> m_Get;
        readonly Action<Object> m_Set;

        internal ObjectAccessorGroup(Object target, Func<Object> get, Action<Object> set)
        {
            Target = target;
            IsObject = true;
            m_Get = get;
            m_Set = set;
        }

        internal override Object ReadObject() => m_Get();

        internal override bool WriteObject(Object value)
        {
            if (ReferenceEquals(m_Get(), value)) return false;
            m_Set(value);
            return true;
        }
    }

    internal sealed class TransformPositionGroup : PropertyGroup
    {
        readonly Transform m_Transform;

        internal TransformPositionGroup(Transform t)
        {
            Target = t;
            Transform = t;
            m_Transform = t;
            Width = 3;
            IsTransformTrs = true;
        }

        internal override void Read(float[] values, int offset)
        {
            var p = m_Transform.localPosition;
            values[offset] = p.x;
            values[offset + 1] = p.y;
            values[offset + 2] = p.z;
        }

        internal override bool Write(float[] values, int offset)
        {
            var cur = m_Transform.localPosition;
            float x = values[offset], y = values[offset + 1], z = values[offset + 2];
            if (x == cur.x && y == cur.y && z == cur.z) return false;
            m_Transform.localPosition = new Vector3(x, y, z);
            return true;
        }
    }

    internal sealed class TransformRotationGroup : PropertyGroup
    {
        readonly Transform m_Transform;

        internal TransformRotationGroup(Transform t)
        {
            Target = t;
            Transform = t;
            m_Transform = t;
            Width = 4;
            IsQuaternion = true;
            IsTransformTrs = true;
        }

        internal override void Read(float[] values, int offset)
        {
            var q = m_Transform.localRotation;
            values[offset] = q.x;
            values[offset + 1] = q.y;
            values[offset + 2] = q.z;
            values[offset + 3] = q.w;
        }

        internal override bool Write(float[] values, int offset)
        {
            var cur = m_Transform.localRotation;
            float x = values[offset], y = values[offset + 1], z = values[offset + 2], w = values[offset + 3];
            if (x == cur.x && y == cur.y && z == cur.z && w == cur.w) return false;
            float m = MathF.Sqrt(x * x + y * y + z * z + w * w);
            if (m < 1e-6f) return true;
            m_Transform.localRotation = new Quaternion(x / m, y / m, z / m, w / m);
            return true;
        }
    }

    internal sealed class TransformEulerGroup : PropertyGroup
    {
        readonly Transform m_Transform;

        internal TransformEulerGroup(Transform t)
        {
            Target = t;
            Transform = t;
            m_Transform = t;
            Width = 3;
            IsTransformTrs = true;
        }

        internal override void Read(float[] values, int offset)
        {
            var e = m_Transform.localEulerAngles;
            values[offset] = e.x;
            values[offset + 1] = e.y;
            values[offset + 2] = e.z;
        }

        internal override bool Write(float[] values, int offset)
        {
            var cur = m_Transform.localEulerAngles;
            float x = values[offset], y = values[offset + 1], z = values[offset + 2];
            if (x == cur.x && y == cur.y && z == cur.z) return false;
            m_Transform.localRotation = Quaternion.Euler(x, y, z);
            return true;
        }
    }

    internal sealed class TransformScaleGroup : PropertyGroup
    {
        readonly Transform m_Transform;

        internal TransformScaleGroup(Transform t)
        {
            Target = t;
            Transform = t;
            m_Transform = t;
            Width = 3;
            IsScale = true;
            IsTransformTrs = true;
        }

        internal override void Read(float[] values, int offset)
        {
            var s = m_Transform.localScale;
            values[offset] = s.x;
            values[offset + 1] = s.y;
            values[offset + 2] = s.z;
        }

        internal override bool Write(float[] values, int offset)
        {
            var cur = m_Transform.localScale;
            float x = values[offset], y = values[offset + 1], z = values[offset + 2];
            if (x == cur.x && y == cur.y && z == cur.z) return false;
            m_Transform.localScale = new Vector3(x, y, z);
            return true;
        }
    }

    internal enum RectTransformVec2Kind : byte { AnchoredPosition, SizeDelta, AnchorMin, AnchorMax, Pivot }

    internal sealed class RectTransformVec2Group : PropertyGroup
    {
        readonly RectTransform m_Rect;
        readonly RectTransformVec2Kind m_Kind;

        internal RectTransformVec2Group(RectTransform rt, RectTransformVec2Kind kind)
        {
            Target = rt;
            Transform = rt;
            m_Rect = rt;
            m_Kind = kind;
            Width = 2;
        }

        Vector2 Get() => m_Kind switch
        {
            RectTransformVec2Kind.AnchoredPosition => m_Rect.anchoredPosition,
            RectTransformVec2Kind.SizeDelta => m_Rect.sizeDelta,
            RectTransformVec2Kind.AnchorMin => m_Rect.anchorMin,
            RectTransformVec2Kind.AnchorMax => m_Rect.anchorMax,
            _ => m_Rect.pivot,
        };

        void Set(Vector2 v)
        {
            switch (m_Kind)
            {
                case RectTransformVec2Kind.AnchoredPosition: m_Rect.anchoredPosition = v; break;
                case RectTransformVec2Kind.SizeDelta: m_Rect.sizeDelta = v; break;
                case RectTransformVec2Kind.AnchorMin: m_Rect.anchorMin = v; break;
                case RectTransformVec2Kind.AnchorMax: m_Rect.anchorMax = v; break;
                default: m_Rect.pivot = v; break;
            }
        }

        internal override void Read(float[] values, int offset)
        {
            var v = Get();
            values[offset] = v.x;
            values[offset + 1] = v.y;
        }

        internal override bool Write(float[] values, int offset)
        {
            var cur = Get();
            float x = values[offset], y = values[offset + 1];
            if (x == cur.x && y == cur.y) return false;
            Set(new Vector2(x, y));
            return true;
        }
    }

    internal sealed class HumanCurveGroup : PropertyGroup
    {
        readonly Animator m_Animator;
        readonly float m_Default;

        internal HumanCurveGroup(Animator animator, int humanCurve)
        {
            Target = animator;
            m_Animator = animator;
            Width = 1;
            HumanCurve = humanCurve;
            HumanBody = humanCurve >= Unbound.Runtime.Humanoid.HumanClipImport.RootFirst
                && humanCurve < Unbound.Runtime.Humanoid.HumanClipImport.GoalFirst;
            m_Default = Unbound.Runtime.Humanoid.AnimatorHuman.DefaultValue(humanCurve);
        }

        internal override void Read(float[] values, int offset) => values[offset] = m_Default;

        internal override bool Write(float[] values, int offset)
        {
            m_Animator.Human.Set(HumanCurve, values[offset]);
            return true;
        }
    }

    internal sealed class GameObjectActiveGroup : PropertyGroup
    {
        readonly GameObject m_GameObject;

        internal GameObjectActiveGroup(GameObject go)
        {
            Target = go;
            m_GameObject = go;
            Width = 1;
        }

        internal override void Read(float[] values, int offset) => values[offset] = m_GameObject.m_IsActive ? 1f : 0f;

        internal override bool Write(float[] values, int offset)
        {
            float cur = m_GameObject.m_IsActive ? 1f : 0f;
            float next = values[offset];
            if (next == cur) return false;
            m_GameObject.SetActive(AnimationBindings.AnimatedBool(next));
            return true;
        }
    }

    internal sealed class BehaviourEnabledGroup : PropertyGroup
    {
        readonly Behaviour m_Behaviour;

        internal BehaviourEnabledGroup(Behaviour b) { Target = b; m_Behaviour = b; Width = 1; }

        internal override void Read(float[] values, int offset) => values[offset] = m_Behaviour.enabled ? 1f : 0f;

        internal override bool Write(float[] values, int offset)
        {
            float cur = m_Behaviour.enabled ? 1f : 0f;
            float next = values[offset];
            if (next == cur) return false;
            m_Behaviour.enabled = AnimationBindings.AnimatedBool(next);
            return true;
        }
    }

    internal sealed class RendererEnabledGroup : PropertyGroup
    {
        readonly Renderer m_Renderer;

        internal RendererEnabledGroup(Renderer r) { Target = r; m_Renderer = r; Width = 1; }

        internal override void Read(float[] values, int offset) => values[offset] = m_Renderer.enabled ? 1f : 0f;

        internal override bool Write(float[] values, int offset)
        {
            float cur = m_Renderer.enabled ? 1f : 0f;
            float next = values[offset];
            if (next == cur) return false;
            m_Renderer.enabled = AnimationBindings.AnimatedBool(next);
            return true;
        }
    }

    internal sealed class ColliderEnabledGroup : PropertyGroup
    {
        readonly Collider m_Collider;

        internal ColliderEnabledGroup(Collider c) { Target = c; m_Collider = c; Width = 1; }

        internal override void Read(float[] values, int offset) => values[offset] = m_Collider.enabled ? 1f : 0f;

        internal override bool Write(float[] values, int offset)
        {
            float cur = m_Collider.enabled ? 1f : 0f;
            float next = values[offset];
            if (next == cur) return false;
            m_Collider.enabled = AnimationBindings.AnimatedBool(next);
            return true;
        }
    }

    internal sealed class SpriteRendererColorGroup : PropertyGroup
    {
        readonly SpriteRenderer m_Renderer;

        internal SpriteRendererColorGroup(SpriteRenderer sr) { Target = sr; m_Renderer = sr; Width = 4; }

        internal override void Read(float[] values, int offset)
        {
            var c = m_Renderer.color;
            values[offset] = c.r; values[offset + 1] = c.g; values[offset + 2] = c.b; values[offset + 3] = c.a;
        }

        internal override bool Write(float[] values, int offset)
        {
            var c = m_Renderer.color;
            float r = values[offset], g = values[offset + 1], b = values[offset + 2], a = values[offset + 3];
            if (r == c.r && g == c.g && b == c.b && a == c.a) return false;
            m_Renderer.color = new Color(r, g, b, a);
            return true;
        }
    }

    internal sealed class SpriteRendererSizeGroup : PropertyGroup
    {
        readonly SpriteRenderer m_Renderer;

        internal SpriteRendererSizeGroup(SpriteRenderer sr) { Target = sr; m_Renderer = sr; Width = 2; }

        internal override void Read(float[] values, int offset)
        {
            var s = m_Renderer.size;
            values[offset] = s.x; values[offset + 1] = s.y;
        }

        internal override bool Write(float[] values, int offset)
        {
            var s = m_Renderer.size;
            float x = values[offset], y = values[offset + 1];
            if (x == s.x && y == s.y) return false;
            m_Renderer.size = new Vector2(x, y);
            return true;
        }
    }

    internal sealed class SpriteRendererFlipGroup : PropertyGroup
    {
        readonly SpriteRenderer m_Renderer;
        readonly bool m_FlipY;

        internal SpriteRendererFlipGroup(SpriteRenderer sr, bool flipY) { Target = sr; m_Renderer = sr; m_FlipY = flipY; Width = 1; }

        internal override void Read(float[] values, int offset) =>
            values[offset] = (m_FlipY ? m_Renderer.flipY : m_Renderer.flipX) ? 1f : 0f;

        internal override bool Write(float[] values, int offset)
        {
            float cur = (m_FlipY ? m_Renderer.flipY : m_Renderer.flipX) ? 1f : 0f;
            float next = values[offset];
            if (next == cur) return false;
            if (m_FlipY) m_Renderer.flipY = AnimationBindings.AnimatedBool(next);
            else m_Renderer.flipX = AnimationBindings.AnimatedBool(next);
            return true;
        }
    }

    internal sealed class SpriteRendererSpriteGroup : PropertyGroup
    {
        readonly SpriteRenderer m_Renderer;

        internal SpriteRendererSpriteGroup(SpriteRenderer sr) { Target = sr; m_Renderer = sr; IsObject = true; }

        internal override Object ReadObject() => m_Renderer.sprite;

        internal override bool WriteObject(Object value)
        {
            if (ReferenceEquals(m_Renderer.sprite, value)) return false;
            m_Renderer.sprite = value as Sprite;
            return true;
        }
    }

    internal sealed class CanvasGroupPropGroup : PropertyGroup
    {
        internal enum Kind : byte { Alpha, Interactable, BlocksRaycasts }

        readonly CanvasGroup m_Group;
        readonly Kind m_Kind;

        internal CanvasGroupPropGroup(CanvasGroup cg, Kind kind) { Target = cg; m_Group = cg; m_Kind = kind; Width = 1; }

        float ReadVal() => m_Kind switch
        {
            Kind.Alpha => m_Group.alpha,
            Kind.Interactable => m_Group.interactable ? 1f : 0f,
            _ => m_Group.blocksRaycasts ? 1f : 0f,
        };

        internal override void Read(float[] values, int offset) => values[offset] = ReadVal();

        internal override bool Write(float[] values, int offset)
        {
            float cur = ReadVal();
            float next = values[offset];
            if (next == cur) return false;
            switch (m_Kind)
            {
                case Kind.Alpha: m_Group.alpha = next; break;
                case Kind.Interactable: m_Group.interactable = AnimationBindings.AnimatedBool(next); break;
                default: m_Group.blocksRaycasts = AnimationBindings.AnimatedBool(next); break;
            }
            return true;
        }
    }

    internal sealed class BlendShapeGroup : PropertyGroup
    {
        readonly SkinnedMeshRenderer m_Skinned;
        readonly string m_Shape;
        Mesh m_CachedMesh;
        int m_CachedShapeCount = -1;
        int m_CachedIndex = -1;

        internal BlendShapeGroup(SkinnedMeshRenderer skinned, string shape)
        {
            Target = skinned;
            m_Skinned = skinned;
            m_Shape = shape;
            Width = 1;
        }

        int Index()
        {
            var mesh = m_Skinned.sharedMesh;
            if (mesh == null) return -1;
            int count = mesh.blendShapeCount;
            if (ReferenceEquals(m_CachedMesh, mesh) && m_CachedShapeCount == count
                && ((m_CachedIndex < 0 && count == 0)
                    || (m_CachedIndex >= 0 && m_CachedIndex < count && string.Equals(mesh.GetBlendShapeName(m_CachedIndex), m_Shape, StringComparison.Ordinal))))
                return m_CachedIndex;
            m_CachedMesh = mesh;
            m_CachedShapeCount = count;
            m_CachedIndex = mesh.GetBlendShapeIndex(m_Shape);
            return m_CachedIndex;
        }

        internal override void Read(float[] values, int offset)
        {
            int i = Index();
            values[offset] = i >= 0 ? m_Skinned.GetBlendShapeWeight(i) : 0f;
        }

        internal override bool Write(float[] values, int offset)
        {
            int i = Index();
            float cur = i >= 0 ? m_Skinned.GetBlendShapeWeight(i) : 0f;
            float next = values[offset];
            if (next == cur) return false;
            if (i >= 0) m_Skinned.SetBlendShapeWeight(i, next);
            return true;
        }
    }

    internal sealed class SortingOrderGroup : PropertyGroup
    {
        readonly Renderer m_Renderer;

        internal SortingOrderGroup(Renderer r) { Target = r; m_Renderer = r; Width = 1; }

        internal override void Read(float[] values, int offset) => values[offset] = m_Renderer.sortingOrder;

        internal override bool Write(float[] values, int offset)
        {
            float cur = m_Renderer.sortingOrder;
            float next = values[offset];
            if (next == cur) return false;
            m_Renderer.sortingOrder = (int)Math.Floor(next + 0.5f);
            return true;
        }
    }

    internal sealed class ConstraintPropGroup : PropertyGroup
    {
        readonly UnityEngine.Animations.IConstraint m_Constraint;
        readonly bool m_IsActive;

        internal ConstraintPropGroup(Component component, UnityEngine.Animations.IConstraint constraint, bool isActive)
        {
            Target = component;
            m_Constraint = constraint;
            m_IsActive = isActive;
            Width = 1;
        }

        internal override void Read(float[] values, int offset) =>
            values[offset] = m_IsActive ? (m_Constraint.constraintActive ? 1f : 0f) : m_Constraint.weight;

        internal override bool Write(float[] values, int offset)
        {
            float cur = m_IsActive ? (m_Constraint.constraintActive ? 1f : 0f) : m_Constraint.weight;
            float next = values[offset];
            if (next == cur) return false;
            if (m_IsActive) m_Constraint.constraintActive = AnimationBindings.AnimatedBool(next);
            else m_Constraint.weight = next;
            return true;
        }
    }

    /// <summary>Material property animated through the renderer's own MaterialPropertyBlock in place
    /// (zero per-frame MaterialPropertyBlock allocation or dictionary copy).</summary>
    internal sealed class MaterialPropertyGroup : PropertyGroup
    {
        readonly Renderer m_Renderer;
        readonly int m_PropertyId;
        readonly int m_Channel; // -1 for float, 0..3 for vector channel

        internal MaterialPropertyGroup(Renderer renderer, int propertyId, int channel)
        {
            Target = renderer;
            m_Renderer = renderer;
            m_PropertyId = propertyId;
            m_Channel = channel;
            Width = 1;
        }

        Material Holder()
        {
            var materials = m_Renderer.m_Materials;
            for (int i = 0; i < materials.Length; i++)
            {
                var m = materials[i];
                if (m != null && m.HasProperty(m_PropertyId)) return m;
            }
            return null;
        }

        static MaterialPropertyBlock EnsureBlock(Renderer renderer, out bool attached)
        {
            var block = renderer.m_PropertyBlock;
            if (block != null && ReferenceEquals(block, renderer.m_OwnBlock))
            {
                attached = false;
                return block;
            }
            var own = renderer.m_OwnBlock ??= new MaterialPropertyBlock();
            if (block != null) own.Assign(block);
            else own.Clear();
            renderer.m_PropertyBlock = own;
            attached = true;
            return own;
        }

        internal override void Read(float[] values, int offset)
        {
            var m = Holder();
            if (m == null) { values[offset] = 0f; return; }
            values[offset] = m_Channel < 0 ? m.GetFloat(m_PropertyId) : m.GetVector(m_PropertyId)[m_Channel];
        }

        internal override bool Write(float[] values, int offset)
        {
            float v = values[offset];
            var block = EnsureBlock(m_Renderer, out bool attached);
            if (m_Channel < 0)
            {
                if (!attached && block.m_Values.TryGetValue(m_PropertyId, out var existing) && existing is float f
                    && BitConverter.SingleToInt32Bits(f) == BitConverter.SingleToInt32Bits(v))
                    return true;
                block.SetFloat(m_PropertyId, v);
                m_Renderer.Dirty();
                return true;
            }
            var cur = block.GetVector(m_PropertyId);
            if (!attached && block.m_Values.TryGetValue(m_PropertyId, out var existingVec) && existingVec is Vector4
                && BitConverter.SingleToInt32Bits(cur[m_Channel]) == BitConverter.SingleToInt32Bits(v))
                return true;
            cur[m_Channel] = v;
            block.SetVector(m_PropertyId, cur);
            m_Renderer.Dirty();
            return true;
        }
    }

    /// <summary>
    /// An Animator float parameter channel: clip curves of its name (Animator parameter curves,
    /// documented, 6000.0 Manual "Animation curves on imported clips": a curve with the name of a
    /// parameter in the Animator Controller gives that parameter its value; the curves of several
    /// clips of the same controller blend, a clip without the curve blends with the parameter's
    /// default).
    /// <list type="bullet">
    /// <item><see cref="OwnDriven"/>: the Animator's own controller had a float of this name when the
    /// channel was bound. Every write drives the Animator's own parameter, exactly as the plain
    /// accessor did before (any curve of the name on these bindings, whoever plays it).</item>
    /// <item>A controller playable (an AnimatorControllerPlayable on an animation output targeting
    /// the Animator) whose own clips feed this channel, and whose controller has a float of this
    /// name, owns its parameter of the channel, whether or not the Animator's controller has one.
    /// The channel's writes never reach it: the playable takes its own controller's layered sample
    /// when it is evaluated (<see cref="PlayableParameters.Sample"/>), before outer graph mixing.</item>
    /// </list>
    /// </summary>
    internal sealed class ParameterCurveGroup : PropertyGroup
    {
        readonly Animator m_Animator;
        internal readonly string Name;
        /// <summary>The Animator's own controller has the float (decided when bound, as before).</summary>
        internal readonly bool OwnDriven;
        /// <summary>The bindings the channel belongs to; null for a scene handle (own only).</summary>
        internal AnimationBindings Bindings;
        /// <summary>The clip whose curve made a channel for a controller playable's parameter (its
        /// player is being made while the channel is bound): see <see cref="PlayableValue"/>.</summary>
        internal AnimationClip MadeBy;
        AnimatorPlayer m_FedPlayer;
        int m_FedEpoch = -1;
        int m_FedOverride;
        bool m_Fed;

        internal ParameterCurveGroup(Animator animator, string name, bool ownDriven)
        {
            Target = animator;
            Width = 1;
            m_Animator = animator;
            Name = name;
            OwnDriven = ownDriven;
        }

        internal override void Read(float[] values, int offset) =>
            values[offset] = OwnDriven ? m_Animator.GetParameterAsFloat(Name) : PlayableValue();

        /// <summary>The own parameter, as the accessor wrote it (only when the value changes). A
        /// controller playable's parameter is never written from the channel: the channel holds the
        /// Animator-wide blend of every source (outputs, mixers, other playables, jobs and stream
        /// writes), not its controller's own sample.</summary>
        internal override bool Write(float[] values, int offset)
        {
            float v = values[offset];
            if (!OwnDriven || v == m_Animator.GetParameterAsFloat(Name)) return false;
            m_Animator.SetParameterFromCurve(Name, v);
            return true;
        }

        /// <summary>The channel's value on the playables' side (what is captured as its default and
        /// read as its current value; no playable parameter is written from it): the first owning
        /// playable's parameter, else, while an owning playable's player is being made (its clips
        /// binding), its controller's default. Only a controller whose own clips feed the channel
        /// counts: an unrelated playable's default never does. Which owning playable comes first
        /// (the graph's node order) is Unbound's choice (unmeasured).</summary>
        float PlayableValue()
        {
            foreach (var kind in PlayableParameters.ControllersOn(m_Animator))
            {
                var player = kind.Player;
                if (player != null)
                {
                    int i = FedIndex(player);
                    if (i < 0 && !player.Attached && (Bindings == null || player.Bindings == Bindings) && PlayableParameters.Plays(player.Controller, player.Graph, MadeBy))
                        i = PlayableParameters.FloatIndex(player.Graph, Name);
                    if (i >= 0) return player.Floats[i];
                    continue;
                }
                var controller = kind.Controller;
                var graph = controller.Graph;
                int d = PlayableParameters.FloatIndex(graph, Name);
                if (d < 0) continue;
                if (PlayableParameters.Plays(controller, graph, MadeBy) || (Bindings != null && Bindings.Feeds(controller, graph, First)))
                    return graph.Parameters[d].DefaultFloat;
            }
            return 0f;
        }

        /// <summary>The index of this float parameter in a controller playable's player whose own
        /// clips feed this channel through these bindings, or -1.</summary>
        internal int FedIndex(AnimatorPlayer player)
        {
            if (player == null || player.Attached || Bindings == null || player.Bindings != Bindings) return -1;
            int i = PlayableParameters.FloatIndex(player.Graph, Name);
            if (i < 0) return -1;
            int version = player.Controller.OverrideVersion;
            if (!ReferenceEquals(player, m_FedPlayer) || m_FedEpoch != Bindings.ClipEpoch || m_FedOverride != version)
            {
                m_FedPlayer = player;
                m_FedEpoch = Bindings.ClipEpoch;
                m_FedOverride = version;
                m_Fed = Bindings.Feeds(player, First);
            }
            return m_Fed ? i : -1;
        }
    }

    /// <summary>The controller playables that animate an Animator (through animation outputs
    /// targeting it), for the parameters their clips drive.</summary>
    internal static class PlayableParameters
    {
        internal static bool HasOutputs(Animator animator) =>
            animator != null && Unbound.Runtime.Playables.AnimationOutputs.Of(animator) is { Count: > 0 };

        /// <summary>The controller playables of the live graphs with an animation output targeting
        /// <paramref name="animator"/>, each graph once, connected to the output or not (they may
        /// own a parameter channel; only an evaluated one samples it).</summary>
        internal static IEnumerable<Unbound.Runtime.Playables.ControllerKind> ControllersOn(Animator animator)
        {
            var outputs = animator != null ? Unbound.Runtime.Playables.AnimationOutputs.Of(animator) : null;
            if (outputs == null) yield break;
            for (int o = 0; o < outputs.Count; o++)
            {
                var output = outputs[o];
                var graph = output.Graph;
                if (output.Destroyed || graph == null || graph.Destroyed) continue;
                if (!ReferenceEquals((output.Engine as Unbound.Runtime.Playables.AnimationOutputState)?.Target, animator)) continue;
                bool seen = false;
                for (int e = 0; e < o && !seen; e++) seen = ReferenceEquals(outputs[e].Graph, graph) && !outputs[e].Destroyed;
                if (seen) continue;
                foreach (var node in graph.Nodes)
                    if (!node.Destroyed && node.Kind is Unbound.Runtime.Playables.ControllerKind kind && kind.Controller != null
                        && (!Compat.AnimSyncAndPlayableCurveMeasured || Unbound.Runtime.Playables.ControllerKind.ReachesAnimator(node, animator)))
                        yield return kind;
            }
        }

        /// <summary>Whether any non-legacy clip currently reachable from <paramref name="animator"/>'s
        /// own controller or live animation outputs carries a non-humanoid root Animator curve named
        /// <paramref name="name"/> (matches the Unity 6000.0.71f1 Editor, tests/projects/animsynccurve
        /// <c>playablecurve.*</c>; zero-allocation).</summary>
        internal static bool HasAnimatorCurveOn(Animator animator, string name)
        {
            if (animator == null || string.IsNullOrEmpty(name)) return false;
            if (animator.m_Player is { } attached && ControllerHasAnimatorCurve(attached.Controller, attached.Graph, name))
                return true;
            var outputs = Unbound.Runtime.Playables.AnimationOutputs.Of(animator);
            if (outputs == null) return false;
            for (int i = 0; i < outputs.Count; i++)
            {
                var o = outputs[i];
                if (o.Destroyed || o.Source == null || o.Graph == null || o.Graph.Destroyed) continue;
                if (!ReferenceEquals((o.Engine as Unbound.Runtime.Playables.AnimationOutputState)?.Target, animator)) continue;
                if (TreeHasAnimatorCurve(o.Source, name, 0)) return true;
            }
            return false;
        }

        static bool ControllerHasAnimatorCurve(RuntimeAnimatorController controller, ControllerGraph graph, string name)
        {
            if (controller == null || graph == null) return false;
            foreach (var original in graph.Clips)
            {
                var clip = controller.MapClip(original);
                if (clip != null && !clip.m_Legacy && clip.HasAnimatorParameterCurve(name)) return true;
            }
            return false;
        }

        static bool TreeHasAnimatorCurve(Unbound.Runtime.Playables.PlayableNode node, string name, int depth)
        {
            if (node == null || node.Destroyed || depth > 64) return false;
            if (node.Kind is Unbound.Runtime.Playables.ClipKind ck)
            {
                if (ck.Clip != null && !ck.Clip.m_Legacy && ck.Clip.HasAnimatorParameterCurve(name)) return true;
            }
            else if (node.Kind is Unbound.Runtime.Playables.ControllerKind ctrl)
            {
                if (ctrl.Controller != null && ControllerHasAnimatorCurve(ctrl.Controller, ctrl.Controller.Graph, name)) return true;
            }
            for (int i = 0; i < node.Inputs.Count; i++)
            {
                var inp = node.Inputs[i].Node;
                if (inp != null && TreeHasAnimatorCurve(inp, name, depth + 1)) return true;
            }
            return false;
        }

        internal static int FloatIndex(ControllerGraph graph, string name)
        {
            int i = graph != null ? graph.ParameterIndex(name) : -1;
            return i >= 0 && graph.Parameters[i].Type == AnimatorControllerParameterType.Float ? i : -1;
        }

        /// <summary>Whether <paramref name="clip"/> is one of the controller's clips (after overrides).</summary>
        internal static bool Plays(RuntimeAnimatorController controller, ControllerGraph graph, AnimationClip clip)
        {
            if (clip == null || controller == null || graph == null) return false;
            clip = clip.Asset;
            foreach (var original in graph.Clips)
                if (ReferenceEquals(controller.MapClip(original), clip)) return true;
            return false;
        }

        sealed class SampleMap
        {
            internal AnimationBindings Bindings;
            internal int Epoch = -1;
            internal int Override;
            internal int Count;
            internal int Parameters;
            internal int[] Parameter = Array.Empty<int>();
            internal int[] Channel = Array.Empty<int>();
        }

        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AnimatorPlayer, SampleMap> s_Maps =
            new System.Runtime.CompilerServices.ConditionalWeakTable<AnimatorPlayer, SampleMap>();

        /// <summary>
        /// A controller playable's own parameter curves, right after its player evaluated its pose
        /// (AnimatorControllerPlayable's evaluation, before the graph mixes it with anything): each
        /// float parameter whose channel its own clips feed takes that player's layered sample of the
        /// channel (<see cref="AnimatorPlayer.LayeredSample"/>), over the parameter's own default.
        /// Nothing else writes it: not the Animator-wide channel, other playables, other graphs,
        /// jobs or stream writes; a playable that is not evaluated (unconnected, its graph not
        /// evaluated) keeps its values.
        /// Documented (6000.0 Manual, "Animation curves on imported clips"): the parameter takes the
        /// curve's value; the clips of the same controller blend; a clip without the curve blends
        /// with the parameter's default. On Unity 6000.0.71f1 (tests/projects/animsynccurve), outer
        /// graph weights do not scale a playable's own curve value while its effective weight is
        /// nonzero, and a playable whose effective weight is 0 freezes its curve-driven parameter
        /// value while remaining curve-controlled (other releases keep the unmeasured fallback that
        /// samples at weight 0 too). Remaining unmeasured choices: "keep" (a state without write
        /// defaults) holds the parameter's current value; the sample is taken at each evaluation of
        /// the playable (a playable reached twice samples twice, with the same layers); a layer that
        /// animates nothing of the channel leaves the parameter unchanged.
        /// </summary>
        internal static void Sample(AnimatorPlayer player, Animator animator)
        {
            if (player == null || player.Attached || animator == null) return;
            var bindings = player.Bindings;
            var graph = player.Graph;
            if (bindings == null || graph == null || graph.Parameters.Length == 0) return;
            var map = s_Maps.GetValue(player, _ => new SampleMap());
            int version = player.Controller.OverrideVersion;
            if (!ReferenceEquals(map.Bindings, bindings) || map.Epoch != bindings.ClipEpoch || map.Override != version || map.Parameters != graph.Parameters.Length)
            {
                map.Bindings = bindings;
                map.Epoch = bindings.ClipEpoch;
                map.Override = version;
                map.Parameters = graph.Parameters.Length;
                map.Count = 0;
                for (int i = 0; i < graph.Parameters.Length; i++)
                {
                    if (graph.Parameters[i].Type != AnimatorControllerParameterType.Float) continue;
                    var group = bindings.ParameterChannel(animator, graph.Parameters[i].Name);
                    if (group == null || group.FedIndex(player) != i) continue;
                    if (map.Count == map.Parameter.Length)
                    {
                        Array.Resize(ref map.Parameter, Math.Max(4, map.Count * 2));
                        Array.Resize(ref map.Channel, map.Parameter.Length);
                    }
                    map.Parameter[map.Count] = i;
                    map.Channel[map.Count] = group.First;
                    map.Count++;
                }
            }
            for (int k = 0; k < map.Count; k++)
            {
                int i = map.Parameter[k];
                if (player.LayeredSample(map.Channel[k], graph.Parameters[i].DefaultFloat, player.Floats[i], out float value))
                    player.Floats[i] = value;
            }
        }
    }

    /// <summary>A serialized field of a script (or an engine object's own field), by its property
    /// path (`m_Color.r`): numbers, bools and enums are one float channel each. A script's
    /// discrete field (<see cref="IsDiscrete"/>) travels in its channel as the integer's bits, not
    /// as a number: a curve's key of 1.0 sets 1065353216, and a key written as the bits of 2 sets
    /// 2 (matches the Unity 6000.0.71f1 Editor, tests/projects/animatorapi <c>typed.*</c> mode,
    /// mode2, mode3, counted). Unmeasured: enums that are not 32 bits wide, and such a channel
    /// blended at a partial weight (the bits are blended as a number here).</summary>
    internal sealed class FieldGroup : PropertyGroup
    {
        readonly FieldInfo[] m_Chain;
        readonly Type m_Leaf;
        /// <summary>The field holds its integer's bits (a script's discrete field).</summary>
        internal readonly bool Discrete;
        readonly CompiledAccessor m_Compiled;

        enum CompiledKind : byte { None, Float, Double, Bool, Int32, UInt32Enum, Object }

        sealed class CompiledAccessor
        {
            internal readonly CompiledKind Kind;
            internal readonly Func<object, float> GetFloat;
            internal readonly Action<object, float> SetFloat;
            internal readonly Func<object, double> GetDouble;
            internal readonly Action<object, double> SetDouble;
            internal readonly Func<object, bool> GetBool;
            internal readonly Action<object, bool> SetBool;
            internal readonly Func<object, int> GetInt;
            internal readonly Action<object, int> SetInt;
            internal readonly Func<object, Object> GetObject;
            internal readonly Action<object, Object> SetObject;

            internal CompiledAccessor(CompiledKind kind,
                Func<object, float> gf = null, Action<object, float> sf = null,
                Func<object, double> gd = null, Action<object, double> sd = null,
                Func<object, bool> gb = null, Action<object, bool> sb = null,
                Func<object, int> gi = null, Action<object, int> si = null,
                Func<object, Object> go = null, Action<object, Object> so = null)
            {
                Kind = kind;
                GetFloat = gf; SetFloat = sf;
                GetDouble = gd; SetDouble = sd;
                GetBool = gb; SetBool = sb;
                GetInt = gi; SetInt = si;
                GetObject = go; SetObject = so;
            }
        }

        readonly struct FieldChainKey : IEquatable<FieldChainKey>
        {
            readonly FieldInfo[] m_Fields;
            readonly int m_Hash;

            internal FieldChainKey(FieldInfo[] fields)
            {
                m_Fields = fields;
                int h = fields.Length;
                for (int i = 0; i < fields.Length; i++)
                    h = unchecked(h * 31 + fields[i].GetHashCode());
                m_Hash = h;
            }

            public bool Equals(FieldChainKey other)
            {
                if (m_Hash != other.m_Hash || m_Fields.Length != other.m_Fields.Length) return false;
                for (int i = 0; i < m_Fields.Length; i++)
                    if (!ReferenceEquals(m_Fields[i], other.m_Fields[i])) return false;
                return true;
            }

            public override bool Equals(object obj) => obj is FieldChainKey k && Equals(k);
            public override int GetHashCode() => m_Hash;
        }

        static readonly ConcurrentDictionary<FieldChainKey, CompiledAccessor> s_Compiled =
            new ConcurrentDictionary<FieldChainKey, CompiledAccessor>();

        internal static void ClearDomainCaches() => s_Compiled.Clear();

        static CompiledAccessor GetOrCompile(FieldInfo[] chain)
        {
            var key = new FieldChainKey(chain);
            if (s_Compiled.TryGetValue(key, out var cached)) return cached;
            var compiled = TryCompile(chain);
            return s_Compiled.GetOrAdd(key, compiled);
        }

        static CompiledAccessor TryCompile(FieldInfo[] chain)
        {
            if (chain == null || chain.Length == 0) return null;
            var rootType = chain[0].DeclaringType;
            if (rootType == null || rootType.IsValueType) return null;
            for (int i = 0; i < chain.Length; i++)
            {
                var f = chain[i];
                if (f.IsStatic || f.DeclaringType == null) return null;
                if (i < chain.Length - 1 && f.FieldType.IsValueType && f.IsInitOnly) return null;
            }
            var leaf = chain[chain.Length - 1].FieldType;
            CompiledKind kind;
            Type ilType;
            if (leaf == typeof(float)) { kind = CompiledKind.Float; ilType = typeof(float); }
            else if (leaf == typeof(double)) { kind = CompiledKind.Double; ilType = typeof(double); }
            else if (leaf == typeof(bool)) { kind = CompiledKind.Bool; ilType = typeof(bool); }
            else if (leaf == typeof(int)) { kind = CompiledKind.Int32; ilType = typeof(int); }
            else if (leaf.IsEnum && Enum.GetUnderlyingType(leaf) == typeof(int)) { kind = CompiledKind.Int32; ilType = typeof(int); }
            else if (leaf.IsEnum && Enum.GetUnderlyingType(leaf) == typeof(uint)) { kind = CompiledKind.UInt32Enum; ilType = typeof(int); }
            else if (typeof(Object).IsAssignableFrom(leaf)) { kind = CompiledKind.Object; ilType = typeof(Object); }
            else return null;

            try
            {
                var getter = new DynamicMethod("AnimFieldGet", ilType, new[] { typeof(object) }, rootType, skipVisibility: true);
                var gil = getter.GetILGenerator();
                var nullGet = gil.DefineLabel();
                bool hasNullCheck = false;
                gil.Emit(OpCodes.Ldarg_0);
                gil.Emit(OpCodes.Castclass, rootType);
                for (int i = 0; i < chain.Length - 1; i++)
                {
                    var f = chain[i];
                    if (f.FieldType.IsValueType)
                    {
                        gil.Emit(OpCodes.Ldflda, f);
                    }
                    else
                    {
                        gil.Emit(OpCodes.Ldfld, f);
                        gil.Emit(OpCodes.Dup);
                        gil.Emit(OpCodes.Brfalse, nullGet);
                        hasNullCheck = true;
                        var nextDecl = chain[i + 1].DeclaringType;
                        if (nextDecl != f.FieldType) gil.Emit(OpCodes.Castclass, nextDecl);
                    }
                }
                gil.Emit(OpCodes.Ldfld, chain[chain.Length - 1]);
                gil.Emit(OpCodes.Ret);
                if (hasNullCheck)
                {
                    gil.MarkLabel(nullGet);
                    gil.Emit(OpCodes.Pop);
                    if (ilType == typeof(float)) gil.Emit(OpCodes.Ldc_R4, 0f);
                    else if (ilType == typeof(double)) gil.Emit(OpCodes.Ldc_R8, 0.0);
                    else if (ilType == typeof(Object)) gil.Emit(OpCodes.Ldnull);
                    else gil.Emit(OpCodes.Ldc_I4_0);
                    gil.Emit(OpCodes.Ret);
                }

                var setter = new DynamicMethod("AnimFieldSet", typeof(void), new[] { typeof(object), ilType }, rootType, skipVisibility: true);
                var sil = setter.GetILGenerator();
                var nullSet = sil.DefineLabel();
                bool hasNullSet = false;
                sil.Emit(OpCodes.Ldarg_0);
                sil.Emit(OpCodes.Castclass, rootType);
                for (int i = 0; i < chain.Length - 1; i++)
                {
                    var f = chain[i];
                    if (f.FieldType.IsValueType)
                    {
                        sil.Emit(OpCodes.Ldflda, f);
                    }
                    else
                    {
                        sil.Emit(OpCodes.Ldfld, f);
                        sil.Emit(OpCodes.Dup);
                        sil.Emit(OpCodes.Brfalse, nullSet);
                        hasNullSet = true;
                        var nextDecl = chain[i + 1].DeclaringType;
                        if (nextDecl != f.FieldType) sil.Emit(OpCodes.Castclass, nextDecl);
                    }
                }
                sil.Emit(OpCodes.Ldarg_1);
                if (kind == CompiledKind.Object && leaf != typeof(Object))
                    sil.Emit(OpCodes.Castclass, leaf);
                sil.Emit(OpCodes.Stfld, chain[chain.Length - 1]);
                sil.Emit(OpCodes.Ret);
                if (hasNullSet)
                {
                    sil.MarkLabel(nullSet);
                    sil.Emit(OpCodes.Pop);
                    sil.Emit(OpCodes.Ret);
                }

                return kind switch
                {
                    CompiledKind.Float => new CompiledAccessor(kind, gf: (Func<object, float>)getter.CreateDelegate(typeof(Func<object, float>)), sf: (Action<object, float>)setter.CreateDelegate(typeof(Action<object, float>))),
                    CompiledKind.Double => new CompiledAccessor(kind, gd: (Func<object, double>)getter.CreateDelegate(typeof(Func<object, double>)), sd: (Action<object, double>)setter.CreateDelegate(typeof(Action<object, double>))),
                    CompiledKind.Bool => new CompiledAccessor(kind, gb: (Func<object, bool>)getter.CreateDelegate(typeof(Func<object, bool>)), sb: (Action<object, bool>)setter.CreateDelegate(typeof(Action<object, bool>))),
                    CompiledKind.Int32 or CompiledKind.UInt32Enum => new CompiledAccessor(kind, gi: (Func<object, int>)getter.CreateDelegate(typeof(Func<object, int>)), si: (Action<object, int>)setter.CreateDelegate(typeof(Action<object, int>))),
                    CompiledKind.Object => new CompiledAccessor(kind, go: (Func<object, Object>)getter.CreateDelegate(typeof(Func<object, Object>)), so: (Action<object, Object>)setter.CreateDelegate(typeof(Action<object, Object>))),
                    _ => null,
                };
            }
            catch
            {
                return null;
            }
        }

        internal FieldGroup(Object target, FieldInfo[] chain)
        {
            Target = target;
            m_Chain = chain;
            m_Leaf = chain[chain.Length - 1].FieldType;
            IsObject = typeof(Object).IsAssignableFrom(m_Leaf);
            Width = IsObject ? 0 : 1;
            Discrete = target is MonoBehaviour && IsDiscrete(chain[chain.Length - 1]);
            m_Compiled = GetOrCompile(chain);
        }

        /// <summary>A field whose curves are discrete integer curves: an enum, or an int with
        /// <see cref="UnityEngine.Animations.DiscreteEvaluationAttribute"/>.</summary>
        internal static bool IsDiscrete(FieldInfo field) =>
            field.FieldType.IsEnum || (field.FieldType == typeof(int) && field.IsDefined(typeof(UnityEngine.Animations.DiscreteEvaluationAttribute), true));

        /// <summary>Whether an object curve binds a script's field of this declared type: fields
        /// typed UnityEngine.Object itself, MonoBehaviour, ScriptableObject or a script class are
        /// left alone, whatever the curve's values; engine classes (Component and Behaviour too,
        /// then with script values as well) are set. Matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/animatorapi <c>typed.animator.*</c>.</summary>
        internal static bool BindsObjectField(Type type) =>
            type != typeof(Object) && !typeof(MonoBehaviour).IsAssignableFrom(type) && !typeof(ScriptableObject).IsAssignableFrom(type);

        internal static bool IsAnimatable(Type t) =>
            t == typeof(float) || t == typeof(double) || t == typeof(int) || t == typeof(uint) || t == typeof(bool) || t.IsEnum ||
            t == typeof(short) || t == typeof(ushort) || t == typeof(byte) || t == typeof(sbyte) || t == typeof(long) || t == typeof(ulong) ||
            typeof(Object).IsAssignableFrom(t);

        object GetLeaf()
        {
            object o = Target;
            foreach (var f in m_Chain)
            {
                if (o == null) return null;
                o = f.GetValue(o);
            }
            return o;
        }

        void SetLeaf(object value) => SetAt(Target, 0, value);

        void SetAt(object owner, int depth, object value)
        {
            var field = m_Chain[depth];
            if (depth == m_Chain.Length - 1)
            {
                field.SetValue(owner, value);
                return;
            }
            var child = field.GetValue(owner);
            if (child == null) return;
            SetAt(child, depth + 1, value);
            if (field.FieldType.IsValueType) field.SetValue(owner, child); // write the modified copy back
        }

        internal override void Read(float[] values, int offset)
        {
            var c = m_Compiled;
            if (c != null)
            {
                switch (c.Kind)
                {
                    case CompiledKind.Float: values[offset] = c.GetFloat(Target); return;
                    case CompiledKind.Bool: values[offset] = c.GetBool(Target) ? 1f : 0f; return;
                    case CompiledKind.Double: values[offset] = (float)c.GetDouble(Target); return;
                    case CompiledKind.Int32:
                    {
                        int n = c.GetInt(Target);
                        values[offset] = Discrete ? BitConverter.Int32BitsToSingle(n) : (float)n;
                        return;
                    }
                    case CompiledKind.UInt32Enum:
                    {
                        int n = c.GetInt(Target);
                        values[offset] = Discrete ? BitConverter.Int32BitsToSingle(n) : (float)unchecked((uint)n);
                        return;
                    }
                }
            }
            values[offset] = ToFloat(GetLeaf());
        }

        internal override bool Write(float[] values, int offset)
        {
            var c = m_Compiled;
            if (c != null)
            {
                float v = values[offset];
                switch (c.Kind)
                {
                    case CompiledKind.Float:
                    {
                        float cur = c.GetFloat(Target);
                        if (cur.Equals(v)) return false;
                        c.SetFloat(Target, v);
                        return true;
                    }
                    case CompiledKind.Bool:
                    {
                        bool next = AnimationBindings.AnimatedBool(v);
                        if (c.GetBool(Target) == next) return false;
                        c.SetBool(Target, next);
                        return true;
                    }
                    case CompiledKind.Double:
                    {
                        double next = (double)v;
                        if (c.GetDouble(Target).Equals(next)) return false;
                        c.SetDouble(Target, next);
                        return true;
                    }
                    case CompiledKind.Int32:
                    {
                        int next = Discrete ? BitConverter.SingleToInt32Bits(v)
                            : m_Leaf.IsEnum ? unchecked((int)(long)Math.Floor(v + 0.5f))
                            : Convert.ToInt32((long)Math.Floor(v + 0.5f));
                        if (c.GetInt(Target) == next) return false;
                        c.SetInt(Target, next);
                        return true;
                    }
                    case CompiledKind.UInt32Enum:
                    {
                        int next = Discrete ? BitConverter.SingleToInt32Bits(v) : unchecked((int)(long)Math.Floor(v + 0.5f));
                        if (c.GetInt(Target) == next) return false;
                        c.SetInt(Target, next);
                        return true;
                    }
                }
            }
            var current = GetLeaf();
            var value = FromFloat(values[offset]);
            if (Equals(current, value)) return false;
            SetLeaf(value);
            return true;
        }

        internal override Object ReadObject() =>
            m_Compiled != null && m_Compiled.Kind == CompiledKind.Object ? m_Compiled.GetObject(Target) : GetLeaf() as Object;

        internal override bool WriteObject(Object value)
        {
            if (value != null && !m_Leaf.IsInstanceOfType(value)) return false;
            var c = m_Compiled;
            if (c != null && c.Kind == CompiledKind.Object)
            {
                if (ReferenceEquals(c.GetObject(Target), value)) return false;
                c.SetObject(Target, value);
                return true;
            }
            if (ReferenceEquals(GetLeaf(), value)) return false;
            SetLeaf(value);
            return true;
        }

        float ToFloat(object v)
        {
            if (Discrete) return BitConverter.Int32BitsToSingle(v is int n ? n : v is Enum e ? EnumBits(e) : 0);
            switch (v)
            {
                case null: return 0f;
                case float f: return f;
                case bool b: return b ? 1f : 0f;
                case Enum e: return Convert.ToInt64(e);
                default: return Convert.ToSingle(v);
            }
        }

        /// <summary>An enum's value in 32 bits (wider ones lose their high bits: unmeasured).</summary>
        static int EnumBits(Enum e) =>
            Type.GetTypeCode(e.GetType()) == TypeCode.UInt64 ? unchecked((int)Convert.ToUInt64(e)) : unchecked((int)Convert.ToInt64(e));

        object FromFloat(float v)
        {
            var t = m_Leaf;
            if (t == typeof(float)) return v;
            if (t == typeof(bool)) return AnimationBindings.AnimatedBool(v);
            if (t == typeof(double)) return (double)v;
            if (Discrete)
            {
                int bits = BitConverter.SingleToInt32Bits(v);
                return t.IsEnum ? Enum.ToObject(t, bits) : bits;
            }
            // Integers round half up (0.5 is 1, 2.5 is 3: measured).
            long n = (long)Math.Floor(v + 0.5f);
            if (t.IsEnum) return Enum.ToObject(t, n);
            return Convert.ChangeType(n, t);
        }
    }

    /// <summary>A stepped-and-blended view of every property one animation player animates on its
    /// hierarchy: groups, their channels and default values, and the clips bound to them.</summary>
    internal sealed class AnimationBindings
    {
        /// <summary>The Animator whose pose these bindings write (null for legacy Animation and
        /// editor sampling).</summary>
        internal Animator Owner;

        /// <summary>A bool property (GameObject activity, enabled flags, bool fields) takes a
        /// blended value as true when it is more than <see cref="BoolThreshold"/> from 0 (matches
        /// the Unity 6000.0.71f1 Editor, tests/projects/animpartial bools, legacy.bools).</summary>
        internal static bool AnimatedBool(float v) => v < -BoolThreshold || v > BoolThreshold;

        const float BoolThreshold = 0.001f;

        static int[] NewMinusOnes(int n)
        {
            var a = new int[n];
            for (int i = 0; i < n; i++) a[i] = -1;
            return a;
        }

        internal readonly GameObject Root;
        internal readonly List<PropertyGroup> Groups = new List<PropertyGroup>();
        internal int FloatCount;
        internal int ObjectCount;
        /// <summary>Values when the property was bound: what write-defaults restores.</summary>
        internal float[] Defaults = new float[16];
        internal Object[] ObjectDefaults = new Object[4];
        internal PropertyGroup[] FloatOwner = new PropertyGroup[16];
        internal PropertyGroup[] ObjectOwner = new PropertyGroup[4];
        /// <summary>Whether a channel starts a humanoid rotation (the body's RootQ or an IK
        /// goal's) bound as four consecutive curves, which humanoid poses blend as a rotation and
        /// not curve by curve.</summary>
        internal bool HumanRotationStart(int c)
        {
            const int RootQ = Unbound.Runtime.Humanoid.HumanClipImport.RootFirst + 3;
            const int GoalFirst = Unbound.Runtime.Humanoid.HumanClipImport.GoalFirst, MuscleFirst = Unbound.Runtime.Humanoid.HumanClipImport.MuscleFirst;
            if (c < 0 || c + 3 >= FloatCount || c + 3 >= FloatOwner.Length) return false;
            int curve = FloatOwner[c]?.HumanCurve ?? -1;
            if (curve != RootQ && (curve < GoalFirst || curve >= MuscleFirst || (curve - GoalFirst) % 7 != 3)) return false;
            for (int k = 1; k < 4; k++)
                if (FloatOwner[c + k]?.HumanCurve != curve + k) return false;
            return true;
        }

        int[] m_HumanChannels;
        int m_HumanChannelsFor = -1;

        /// <summary>The float channel a humanoid curve is bound to (-1 when it is not bound).</summary>
        internal int HumanChannel(int curve)
        {
            if (m_HumanChannelsFor != FloatCount)
            {
                m_HumanChannels ??= new int[Unbound.Runtime.Humanoid.HumanClipImport.CurveCount];
                Array.Fill(m_HumanChannels, -1);
                foreach (var g in Groups)
                    if (g.HumanCurve >= 0 && g.HumanCurve < m_HumanChannels.Length && g.First < FloatCount) m_HumanChannels[g.HumanCurve] = g.First;
                m_HumanChannelsFor = FloatCount;
            }
            return curve >= 0 && curve < m_HumanChannels.Length ? m_HumanChannels[curve] : -1;
        }
        readonly Dictionary<(Object, string), PropertyGroup> m_Index = new Dictionary<(Object, string), PropertyGroup>(IdentityKeyComparer<Object>.Instance);
        readonly Dictionary<AnimationClip, BoundClip> m_Clips = new Dictionary<AnimationClip, BoundClip>();

        /// <summary>The bound properties by target and key.</summary>
        internal IReadOnlyDictionary<(Object, string), PropertyGroup> Index => m_Index;

        /// <summary>The skeleton of an Animator without its transform hierarchy that groups here
        /// animate: posed after each write.</summary>
        internal AnimatorSkeleton Skeleton;

        /// <summary>Puts <paramref name="group"/> in place of <paramref name="old"/> on the same
        /// channels (an optimized or deoptimized hierarchy's transform properties).</summary>
        internal void Replace(PropertyGroup old, (Object, string) key, PropertyGroup group)
        {
            int index = Groups.IndexOf(old);
            if (index < 0 || group.Width != old.Width || group.IsObject != old.IsObject) return;
            group.First = old.First;
            group.Transform = group is SkeletonGroup ? null : (key.Item1 as Component)?.transform;
            group.IsTransformOrHuman = group.Target is Transform || group is SkeletonGroup || group.HumanCurve >= 0;
            Groups[index] = group;
            for (int i = 0; i < group.Width; i++) FloatOwner[group.First + i] = group;
            foreach (var entry in m_Index)
                if (ReferenceEquals(entry.Value, old))
                {
                    m_Index.Remove(entry.Key);
                    break;
                }
            m_Index[key] = group;
            if (group is SkeletonGroup skeleton) Skeleton = skeleton.Skeleton;
            ClipEpoch++;
        }

        /// <summary>Changes whenever a clip is (re)bound: what <see cref="ParameterCurveGroup"/>
        /// caches which clips feed it by.</summary>
        internal int ClipEpoch;

        /// <summary>The bindings of a legacy Animation or of AnimationClip.SampleAnimation, which
        /// sample a clip's curves as they are: object curves are not applied and discrete curves
        /// interpolate like any other, where an Animator applies and steps them (matches the Unity
        /// 6000.0.71f1 Editor, tests/projects/animatorapi <c>typed.legacy.*</c>,
        /// <c>typed.legacySample.*</c>, <c>typed.sample.*</c>, <c>typed.mode.*</c> against
        /// <c>typed.animator.*</c>).</summary>
        internal readonly bool CurvesOnly;

        internal AnimationBindings(GameObject root, bool curvesOnly = false)
        {
            Root = root;
            CurvesOnly = curvesOnly;
        }

        /// <summary>The transform curve paths start from, and layer masks' transform paths: an
        /// Animator's avatar root (see <see cref="Animator.AvatarRootTransform"/>), else the root's own.</summary>
        internal Transform PathRoot()
        {
            if (Root == null) return null;
            if (!CurvesOnly)
            {
                if (Owner != null) return Owner.AvatarRootTransform();
                if (m_PathAnimator == null) m_PathAnimator = Root.GetComponent<Animator>();
                return m_PathAnimator != null ? m_PathAnimator.AvatarRootTransform() : Root.transform;
            }
            return Root.transform;
        }

        /// <summary>The root's Animator, looked up once it has one (masks ask for the path root on
        /// every evaluation).</summary>
        Animator m_PathAnimator;

        AnimationClip m_LastBindClip;
        int m_LastBindVersion;
        int m_LastBindEpoch = -1;
        BoundClip m_LastBound;

        internal BoundClip Bind(AnimationClip clip)
        {
            if (ReferenceEquals(clip, m_LastBindClip) && m_LastBindVersion == clip.m_Version
                && m_LastBindEpoch == ClipEpoch)
                return m_LastBound;
            clip.EnsureHumanCurves();
            if (m_Clips.TryGetValue(clip, out var bound) && bound.Version == clip.m_Version)
            {
                m_LastBindClip = clip;
                m_LastBindVersion = clip.m_Version;
                m_LastBindEpoch = ClipEpoch;
                m_LastBound = bound;
                return bound;
            }
            // A humanoid clip is a whole human pose, whatever curves it has: on a humanoid
            // Animator every humanoid curve is bound with it, the body's and each goal's in
            // curve order.
            var rootAnimator = Owner ?? (Root != null ? Root.GetComponent<Animator>() : null);
            if (!m_HumanCurvesBound && clip.HasHumanCurves && Root != null && rootAnimator is { isHuman: true }) BindHumanCurves();
            bound = Map(clip, create: true);
            m_Clips[clip] = bound;
            ClipEpoch++;
            m_LastBindClip = clip;
            m_LastBindVersion = clip.m_Version;
            m_LastBindEpoch = ClipEpoch;
            m_LastBound = bound;
            return bound;
        }

        /// <summary>A discrete float curve of an engine component's property as an Animator's
        /// outputs play it: it animates nothing, whether its keys are the integer's bits or numbers
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/enginediscrete: engine components
        /// offer discrete bindings for object references only). Scripts' discrete fields bind
        /// (FieldGroup); the Animator's own curves, the legacy Animation component and
        /// AnimationClip.SampleAnimation (curves only, which treat discrete curves otherwise) keep
        /// binding it (unmeasured).</summary>
        bool EngineDiscrete(ClipCurve curve)
        {
            if (CurvesOnly || curve.Flags != 1) return false;
            var type = curve.Binding.ResolveType();
            return type != null && typeof(Component).IsAssignableFrom(type)
                && !typeof(MonoBehaviour).IsAssignableFrom(type) && type != typeof(Animator);
        }

        /// <summary>A clip's curves on channels; without <paramref name="create"/> only on the
        /// properties bound already (-1 for the others).</summary>
        BoundClip Map(AnimationClip clip, bool create)
        {
            var bound = new BoundClip { Clip = clip, Version = clip.m_Version };
            bound.Float = new int[clip.m_Curves.Count];
            for (int i = 0; i < clip.m_Curves.Count; i++)
            {
                var curve = clip.m_Curves[i];
                if (curve.EulerStart && i + 2 < clip.m_Curves.Count)
                {
                    // Euler angles animate the transform's rotation channels as a quaternion.
                    var b = curve.Binding;
                    var rotation = new CurveBinding
                    {
                        Path = b.Path, ClassId = b.ClassId, Script = b.Script, Hashed = b.Hashed, PathHash = b.PathHash,
                        Attribute = "m_LocalRotation.x",
                    };
                    int ch = BindCurve(rotation, objectValued: false, clip, create);
                    bound.EulerRotation ??= NewMinusOnes(clip.m_Curves.Count);
                    bound.EulerRotation[i] = ch;
                    bound.Float[i] = ch;
                    bound.Float[i + 1] = ch >= 0 ? ch + 1 : -1;
                    bound.Float[i + 2] = ch >= 0 ? ch + 2 : -1;
                    i += 2;
                    continue;
                }
                if (EngineDiscrete(curve))
                {
                    bound.Float[i] = -1;
                    continue;
                }
                int channel = bound.Float[i] = BindCurve(curve.Binding, objectValued: false, clip, create);
                if (!CurvesOnly && channel >= 0 && FloatOwner[channel] is FieldGroup { Discrete: true })
                    (bound.Stepped ??= new bool[clip.m_Curves.Count])[i] = true;
            }
            bound.Object = new int[clip.m_ObjectCurves.Count];
            for (int i = 0; i < clip.m_ObjectCurves.Count; i++)
                bound.Object[i] = CurvesOnly ? -1 : BindCurve(clip.m_ObjectCurves[i].Binding, objectValued: true, clip, create);
            return bound;
        }

        /// <summary>
        /// The pose an additive layer subtracts from a clip, per channel: the clip's additive
        /// reference clip at the reference time, else the clip's first frame. Channels the reference
        /// clip does not animate subtract 0, a scale 1; a missing rotation is the zero quaternion
        /// (see <see cref="ClipSampling.Sample"/>).
        /// </summary>
        internal float[] AdditiveReference(BoundClip bound)
        {
            var clip = bound.Clip;
            var source = clip.m_HasAdditiveReferencePose && clip.m_AdditiveReferencePoseClip != null ? clip.m_AdditiveReferencePoseClip : clip;
            if (bound.Reference != null && bound.ReferenceFloatCount == FloatCount && bound.ReferenceVersion == source.m_Version)
                return bound.Reference;
            var pose = new AnimationPose();
            pose.Reset(FloatCount, ObjectCount);
            // Without a reference clip, the clip's first frame; with one (the clip itself too, as
            // the model importer refers to frames within the clip), that clip at the time.
            if (source == clip && !(clip.m_HasAdditiveReferencePose && clip.m_AdditiveReferencePoseClip != null)) ClipSampling.Sample(bound, clip.StartTime, 1f, pose);
            else if (source == clip) ClipSampling.Sample(bound, clip.StartTime + clip.m_AdditiveReferencePoseTime, 1f, pose);
            else ClipSampling.Sample(Map(source, create: false), source.StartTime + clip.m_AdditiveReferencePoseTime, 1f, pose);
            var reference = new float[FloatCount];
            for (int c = 0; c < FloatCount; c++)
            {
                if (pose.Weight[c] > 0f) reference[c] = pose.Value[c] / pose.Weight[c];
                else if (FloatOwner[c].IsScale) reference[c] = 1f;
            }
            bound.Reference = reference;
            bound.ReferenceFloatCount = FloatCount;
            bound.ReferenceVersion = source.m_Version;
            return reference;
        }

        /// <summary>The bound clips (a player's write-defaults set).</summary>
        internal IEnumerable<BoundClip> BoundClips => m_Clips.Values;

        /// <summary>The first channel of a property already bound ("position", "rotation", "scale"
        /// of a Transform, ...), or -1.</summary>
        internal int ChannelOf(Object target, string key) =>
            m_Index.TryGetValue((target, key), out var g) && !g.IsObject ? g.First : -1;

        Transform m_RootChannelsTransform;
        int m_RootChannelsEpoch = -1;
        int m_RootChannelsGroupCount = -1;
        int m_RootPos = -1, m_RootRot = -1, m_RootEuler = -1;

        /// <summary>Cached (position, rotation, euler) channel indices for a root Transform,
        /// invalidated whenever groups are added or replaced.</summary>
        internal void RootChannels(Transform root, out int pos, out int rot, out int euler)
        {
            if (ReferenceEquals(m_RootChannelsTransform, root) && m_RootChannelsEpoch == ClipEpoch && m_RootChannelsGroupCount == Groups.Count)
            {
                pos = m_RootPos;
                rot = m_RootRot;
                euler = m_RootEuler;
                return;
            }
            m_RootChannelsTransform = root;
            m_RootChannelsEpoch = ClipEpoch;
            m_RootChannelsGroupCount = Groups.Count;
            pos = m_RootPos = ChannelOf(root, "position");
            rot = m_RootRot = ChannelOf(root, "rotation");
            euler = m_RootEuler = ChannelOf(root, "euler");
        }

        Object m_TargetGroupsFor;
        int m_TargetGroupsEpoch = -1;
        int m_TargetGroupsCount = -1;
        PropertyGroup[] m_TargetGroups = Array.Empty<PropertyGroup>();

        /// <summary>Cached groups whose <see cref="PropertyGroup.Target"/> is <paramref name="target"/>
        /// (used for fast root-only writes without scanning every bound group).</summary>
        internal PropertyGroup[] GroupsForTarget(Object target)
        {
            if (ReferenceEquals(m_TargetGroupsFor, target) && m_TargetGroupsEpoch == ClipEpoch && m_TargetGroupsCount == Groups.Count)
                return m_TargetGroups;
            m_TargetGroupsFor = target;
            m_TargetGroupsEpoch = ClipEpoch;
            m_TargetGroupsCount = Groups.Count;
            int found = 0;
            for (int i = 0; i < Groups.Count; i++)
                if (ReferenceEquals(Groups[i].Target, target)) found++;
            if (found == 0)
            {
                m_TargetGroups = Array.Empty<PropertyGroup>();
                return m_TargetGroups;
            }
            var result = new PropertyGroup[found];
            int k = 0;
            for (int i = 0; i < Groups.Count; i++)
                if (ReferenceEquals(Groups[i].Target, target)) result[k++] = Groups[i];
            return m_TargetGroups = result;
        }

        /// <summary>A custom stream property (no object behind it), by name.</summary>
        internal int BindCustom(Object owner, string name)
        {
            var key = (owner, "custom:" + name);
            if (!m_Index.TryGetValue(key, out var group))
            {
                group = new Unbound.Runtime.Playables.CustomGroup(owner);
                Add(group);
                m_Index[key] = group;
            }
            return group.First;
        }

        /// <summary>The channel of one property (a stream handle's binding): its first channel for
        /// multi-channel properties; -1 when the property cannot be animated.</summary>
        internal int BindChannel(CurveBinding binding, bool objectValued) => BindCurve(binding, objectValued, null);

        bool m_HumanCurvesBound;

        /// <summary>Binds every humanoid curve of the root's Animator (body, goals, muscles,
        /// translation DoF) once.</summary>
        internal void BindHumanCurves()
        {
            if (m_HumanCurvesBound) return;
            var names = Unbound.Runtime.Humanoid.HumanClipImport.CurveNames;
            for (int c = Unbound.Runtime.Humanoid.HumanClipImport.RootFirst; c < names.Length; c++)
                BindChannel(CurveBinding.ForType("", names[c], typeof(Animator)), false);
            // An Animator without a human avatar binds none of them; it may get one later.
            m_HumanCurvesBound = HumanChannel(Unbound.Runtime.Humanoid.HumanClipImport.RootFirst) >= 0;
        }

        /// <summary>Writes a humanoid body (RootT, RootQ) to its seven curves' channels in
        /// <paramref name="values"/> and marks them in <paramref name="animated"/> (when given):
        /// a clip's body read whole, or the body a mixer blended as a position and a rotation.</summary>
        internal void SetHumanBody(float[] values, bool[] animated, in Unbound.Runtime.Humanoid.Trs body)
        {
            const int first = Unbound.Runtime.Humanoid.HumanClipImport.RootFirst;
            for (int k = 0; k < 7; k++)
            {
                int c = HumanChannel(first + k);
                if (c < 0 || c >= values.Length) continue;
                values[c] = k switch { 0 => body.t.x, 1 => body.t.y, 2 => body.t.z, 3 => body.q.x, 4 => body.q.y, 5 => body.q.z, _ => body.q.w };
                if (animated != null) animated[c] = true;
            }
        }

        List<int> m_QuaternionStarts = new List<int>();
        int m_QuaternionGroupsSeen;
        HashSet<int> m_OwnParameterChannels;
        AnimatorPlayer m_OwnFedPlayer;
        int m_OwnFedEpoch = -1;
        int m_OwnFedOverride = -1;

        /// <summary>The first channels of the rotation groups (blended as quaternions).</summary>
        internal List<int> QuaternionStarts
        {
            get
            {
                for (; m_QuaternionGroupsSeen < Groups.Count; m_QuaternionGroupsSeen++)
                    if (Groups[m_QuaternionGroupsSeen].IsQuaternion) m_QuaternionStarts.Add(Groups[m_QuaternionGroupsSeen].First);
                return m_QuaternionStarts;
            }
        }

        /// <summary>True when <paramref name="channel"/> belongs to a <see cref="ParameterCurveGroup"/>
        /// owned by the Animator's own controller and fed by at least one clip in
        /// <paramref name="player"/>.</summary>
        internal bool IsControllerFedParameterChannel(AnimatorPlayer player, int channel)
        {
            if (player == null) return false;
            int ov = player.Controller?.OverrideVersion ?? 0;
            if (!ReferenceEquals(player, m_OwnFedPlayer) || m_OwnFedEpoch != ClipEpoch || m_OwnFedOverride != ov)
            {
                m_OwnFedPlayer = player;
                m_OwnFedEpoch = ClipEpoch;
                m_OwnFedOverride = ov;
                m_OwnParameterChannels?.Clear();
                for (int i = 0; i < Groups.Count; i++)
                    if (Groups[i] is ParameterCurveGroup { OwnDriven: true } g && Feeds(player, g.First))
                        (m_OwnParameterChannels ??= new HashSet<int>()).Add(g.First);
            }
            return m_OwnParameterChannels != null && m_OwnParameterChannels.Contains(channel);
        }

        int BindCurve(CurveBinding binding, bool objectValued, AnimationClip clip, bool create = true)
        {
            try
            {
                // Only the Animator and playables bind by the Editor's offered properties (measured there).
                var spec = PropertyBinder.Resolve(Root, PathRoot(), binding, objectValued, clip, offeredOnly: !CurvesOnly, owner: Owner);
                if (spec.Factory == null) return -1;
                if (!m_Index.TryGetValue((spec.Target, spec.Key), out var group))
                {
                    if (!create) return -1;
                    group = spec.Factory();
                    if (group == null) return -1;
                    if (group is ParameterCurveGroup parameter) parameter.Bindings = this;
                    if (group is SkeletonGroup skeleton) Skeleton = skeleton.Skeleton;
                    else group.Transform ??= (spec.Target as Component)?.transform ?? (spec.Target as GameObject)?.transform;
                    Add(group);
                    m_Index[(spec.Target, spec.Key)] = group;
                }
                if (group.IsObject != objectValued) return -1;
                return objectValued ? group.First : group.First + Math.Min(spec.Component, group.Width - 1);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: binding {binding} of clip '{clip?.name}' failed: {e.Message}");
                return -1;
            }
        }

        internal readonly struct TrsWriteEntry
        {
            internal readonly Transform Transform;
            internal readonly int PosFirst;
            internal readonly int RotFirst;
            internal readonly int ScaleFirst;

            internal TrsWriteEntry(Transform transform, int posFirst, int rotFirst, int scaleFirst)
            {
                Transform = transform;
                PosFirst = posFirst;
                RotFirst = rotFirst;
                ScaleFirst = scaleFirst;
            }
        }

        internal sealed class WritePlanData
        {
            internal readonly TrsWriteEntry[] TrsEntries;
            internal readonly PropertyGroup[] OtherGroups;
            internal readonly bool HasReentrantGroups;

            internal WritePlanData(TrsWriteEntry[] trsEntries, PropertyGroup[] otherGroups, bool hasReentrantGroups)
            {
                TrsEntries = trsEntries;
                OtherGroups = otherGroups;
                HasReentrantGroups = hasReentrantGroups;
            }
        }

        WritePlanData m_WritePlan;
        int m_WritePlanEpoch = -1;
        int m_WritePlanGroupCount = -1;

        /// <summary>Cached write plan fusing plain Transform position/rotation/scale groups per bone
        /// so each animated Transform calls MarkChanged() once per frame instead of up to three times.</summary>
        internal WritePlanData GetWritePlan()
        {
            if (m_WritePlan != null && m_WritePlanEpoch == ClipEpoch && m_WritePlanGroupCount == Groups.Count)
                return m_WritePlan;
            m_WritePlanEpoch = ClipEpoch;
            m_WritePlanGroupCount = Groups.Count;
            HashSet<Transform> eulerTransforms = null;
            for (int i = 0; i < Groups.Count; i++)
            {
                if (Groups[i] is TransformEulerGroup eg && eg.Target is Transform et)
                    (eulerTransforms ??= new HashSet<Transform>(ReferenceEqualityComparer.Instance)).Add(et);
            }
            List<TrsWriteEntry> trsList = null;
            Dictionary<Transform, int> trsIndex = null;
            List<PropertyGroup> otherList = null;
            bool hasReentrant = false;
            for (int i = 0; i < Groups.Count; i++)
            {
                var g = Groups[i];
                if ((g is TransformPositionGroup || g is TransformRotationGroup || g is TransformScaleGroup)
                    && !ReferenceEquals(g.Target, null) && g.Target.GetType() == typeof(Transform)
                    && (eulerTransforms == null || !eulerTransforms.Contains((Transform)g.Target)))
                {
                    var t = (Transform)g.Target;
                    trsIndex ??= new Dictionary<Transform, int>(ReferenceEqualityComparer.Instance);
                    trsList ??= new List<TrsWriteEntry>();
                    if (!trsIndex.TryGetValue(t, out int idx))
                    {
                        idx = trsList.Count;
                        trsIndex[t] = idx;
                        trsList.Add(new TrsWriteEntry(t, -1, -1, -1));
                    }
                    var cur = trsList[idx];
                    if (g is TransformPositionGroup) trsList[idx] = new TrsWriteEntry(t, g.First, cur.RotFirst, cur.ScaleFirst);
                    else if (g is TransformRotationGroup) trsList[idx] = new TrsWriteEntry(t, cur.PosFirst, g.First, cur.ScaleFirst);
                    else trsList[idx] = new TrsWriteEntry(t, cur.PosFirst, cur.RotFirst, g.First);
                    continue;
                }
                (otherList ??= new List<PropertyGroup>()).Add(g);
                if (!hasReentrant)
                {
                    bool nonReentrant = (g is TransformEulerGroup && !(g.Target is RectTransform))
                        || g is HumanCurveGroup || g is SkeletonGroup
                        || g is SpriteRendererColorGroup || g is SpriteRendererFlipGroup || g is SortingOrderGroup
                        || g is BlendShapeGroup || g is MaterialPropertyGroup
                        || g is ConstraintPropGroup || g is ParameterCurveGroup
                        || g is Unbound.Runtime.Playables.CustomGroup;
                    if (!nonReentrant || g.Script != null) hasReentrant = true;
                }
            }
            return m_WritePlan = new WritePlanData(
                trsList != null ? trsList.ToArray() : Array.Empty<TrsWriteEntry>(),
                otherList != null ? otherList.ToArray() : Array.Empty<PropertyGroup>(),
                hasReentrant);
        }

        void Add(PropertyGroup group)
        {
            group.IsTransformOrHuman = group.Target is Transform || group is SkeletonGroup || group.HumanCurve >= 0;
            Groups.Add(group);
            if (group.IsObject)
            {
                group.First = ObjectCount++;
                Grow(ref ObjectDefaults, ObjectCount);
                Grow(ref ObjectOwner, ObjectCount);
                ObjectOwner[group.First] = group;
                ObjectDefaults[group.First] = group.ReadObject();
            }
            else
            {
                group.First = FloatCount;
                FloatCount += group.Width;
                Grow(ref Defaults, FloatCount);
                Grow(ref FloatOwner, FloatCount);
                for (int i = 0; i < group.Width; i++) FloatOwner[group.First + i] = group;
                group.Read(Defaults, group.First);
            }
        }

        static void Grow<T>(ref T[] array, int count)
        {
            if (array.Length >= count) return;
            Array.Resize(ref array, Math.Max(count, array.Length * 2));
        }

        /// <summary>Writes the default values of every bound property (Animator.WriteDefaultValues).</summary>
        internal void WriteDefaults()
        {
            foreach (var g in Groups)
            {
                if (!g.Alive) continue;
                try
                {
                    if (g.IsObject) g.WriteObject(ObjectDefaults[g.First]);
                    else g.Write(Defaults, g.First);
                }
                catch (Exception e)
                {
                    Debug.LogException(e);
                }
            }
            Skeleton?.Apply();
        }

        /// <summary>Whether a curve drives the Animator's own parameter (Animator float parameters
        /// animated by clips): as before, any curve of the name bound here while the Animator's own
        /// controller has that float. A channel bound only for a controller playable's parameter
        /// does not count.</summary>
        internal bool AnimatesParameter(Animator animator, string name)
        {
            foreach (var pair in m_Index)
                if (ReferenceEquals(pair.Key.Item1, animator) && pair.Key.Item2 == "param:" + name && pair.Value is ParameterCurveGroup { OwnDriven: true })
                    return true;
            return false;
        }

        /// <summary>Whether the clips of <paramref name="player"/>'s controller (after overrides),
        /// as bound here, feed <paramref name="channel"/>.</summary>
        internal bool Feeds(AnimatorPlayer player, int channel) => Feeds(player.Controller, player.Graph, channel);

        /// <summary>Whether the clips of <paramref name="controller"/> (after overrides), as bound
        /// here, feed <paramref name="channel"/>.</summary>
        internal bool Feeds(RuntimeAnimatorController controller, ControllerGraph graph, int channel)
        {
            if (controller == null || graph == null) return false;
            foreach (var original in graph.Clips)
            {
                var clip = controller.MapClip(original);
                if (clip == null || clip.m_Legacy || !m_Clips.TryGetValue(clip, out var bound)) continue;
                foreach (var ch in bound.Float)
                    if (ch == channel) return true;
            }
            return false;
        }

        /// <summary>The parameter channel of <paramref name="name"/> on <paramref name="animator"/>
        /// bound here, or null.</summary>
        internal ParameterCurveGroup ParameterChannel(Animator animator, string name) =>
            m_Index.TryGetValue((animator, "param:" + name), out var group) ? group as ParameterCurveGroup : null;

        /// <summary>Whether a curve of one of <paramref name="player"/>'s own clips drives its float
        /// parameter <paramref name="name"/> on <paramref name="animator"/> (a controller playable's
        /// IsParameterControlledByCurve). Curves of other playables' clips do not count.</summary>
        internal bool FeedsParameter(AnimatorPlayer player, Animator animator, string name) =>
            m_Index.TryGetValue((animator, "param:" + name), out var group) && group is ParameterCurveGroup parameter
            && parameter.FedIndex(player) >= 0;
    }

    /// <summary>A clip's curves mapped to channels of one AnimationBindings (-1: not bound).</summary>
    internal sealed class BoundClip
    {
        internal AnimationClip Clip;
        internal int Version;
        internal readonly struct ConstantOp
        {
            internal readonly int Channel;
            internal readonly float Value;

            internal ConstantOp(int channel, float value)
            {
                Channel = channel;
                Value = value;
            }
        }

        internal readonly struct Vec3Op
        {
            internal readonly int Ch0, Ch1, Ch2;
            internal readonly float[] Times;
            internal readonly float[] Coeff0, Coeff1, Coeff2;
            internal readonly ClipCurve C0, C1, C2;
            internal readonly int CursorIndex;

            internal Vec3Op(int ch0, int ch1, int ch2, float[] times, float[] coeff0, float[] coeff1, float[] coeff2,
                ClipCurve c0, ClipCurve c1, ClipCurve c2, int cursorIndex)
            {
                Ch0 = ch0; Ch1 = ch1; Ch2 = ch2;
                Times = times;
                Coeff0 = coeff0; Coeff1 = coeff1; Coeff2 = coeff2;
                C0 = c0; C1 = c1; C2 = c2;
                CursorIndex = cursorIndex;
            }
        }

        internal readonly struct QuatOp
        {
            internal readonly int Ch0;
            internal readonly float[] Times;
            internal readonly float[] Coeff0, Coeff1, Coeff2, Coeff3;
            internal readonly ClipCurve C0, C1, C2, C3;
            internal readonly int CursorIndex;

            internal QuatOp(int ch0, float[] times, float[] coeff0, float[] coeff1, float[] coeff2, float[] coeff3,
                ClipCurve c0, ClipCurve c1, ClipCurve c2, ClipCurve c3, int cursorIndex)
            {
                Ch0 = ch0;
                Times = times;
                Coeff0 = coeff0; Coeff1 = coeff1; Coeff2 = coeff2; Coeff3 = coeff3;
                C0 = c0; C1 = c1; C2 = c2; C3 = c3;
                CursorIndex = cursorIndex;
            }
        }

        internal readonly struct ScalarOp
        {
            internal readonly int Channel;
            internal readonly ClipCurve Curve;
            internal readonly KeySegments Segments;
            internal readonly int CursorIndex;
            internal readonly bool Stepped;

            internal ScalarOp(int channel, ClipCurve curve, KeySegments segments, int cursorIndex, bool stepped)
            {
                Channel = channel;
                Curve = curve;
                Segments = segments;
                CursorIndex = cursorIndex;
                Stepped = stepped;
            }
        }

        internal readonly struct GoalConstantOp
        {
            internal readonly int GoalSlot;
            internal readonly float Value;

            internal GoalConstantOp(int goalSlot, float value)
            {
                GoalSlot = goalSlot;
                Value = value;
            }
        }

        internal readonly struct GoalScalarOp
        {
            internal readonly int GoalSlot;
            internal readonly ClipCurve Curve;
            internal readonly KeySegments Segments;
            internal readonly int CursorIndex;
            internal readonly bool Stepped;

            internal GoalScalarOp(int goalSlot, ClipCurve curve, KeySegments segments, int cursorIndex, bool stepped)
            {
                GoalSlot = goalSlot;
                Curve = curve;
                Segments = segments;
                CursorIndex = cursorIndex;
                Stepped = stepped;
            }
        }

        internal sealed class CompiledSamplePlan
        {
            internal readonly ConstantOp[] Constants;
            internal readonly Vec3Op[] Vec3s;
            internal readonly QuatOp[] Quats;
            internal readonly ScalarOp[] Scalars;
            internal readonly GoalConstantOp[] GoalConstants;
            internal readonly GoalScalarOp[] GoalScalars;
            internal readonly int CursorCount;
            internal readonly bool CanUseFastPath;
            internal readonly bool HasDuplicateChannels;

            internal CompiledSamplePlan(ConstantOp[] constants, Vec3Op[] vec3s, QuatOp[] quats, ScalarOp[] scalars,
                GoalConstantOp[] goalConstants, GoalScalarOp[] goalScalars,
                int cursorCount, bool canUseFastPath, bool hasDuplicateChannels)
            {
                Constants = constants;
                Vec3s = vec3s;
                Quats = quats;
                Scalars = scalars;
                GoalConstants = goalConstants;
                GoalScalars = goalScalars;
                CursorCount = cursorCount;
                CanUseFastPath = canUseFastPath;
                HasDuplicateChannels = hasDuplicateChannels;
            }
        }

        CompiledSamplePlan m_SamplePlan;
        int[] m_GoalSamplePlanSlots;
        CompiledSamplePlan m_GoalSamplePlan;

        /// <summary>Pre-packed curve evaluation plan for this (Bindings, Clip) pair: separates constant
        /// curves, merges adjacent same-times Vec3 and Quaternion curves so they share a single
        /// keyframe segment lookup, filters unbound channels out of the hot loop, and optionally
        /// routes humanoid body/IK goal curves to separate goal ops.</summary>
        internal CompiledSamplePlan GetSamplePlan(int[] goalSlots = null)
        {
            if (goalSlots == null)
            {
                if (m_SamplePlan != null) return m_SamplePlan;
                return m_SamplePlan = BuildSamplePlan(null);
            }
            if (m_GoalSamplePlan != null && ReferenceEquals(m_GoalSamplePlanSlots, goalSlots))
                return m_GoalSamplePlan;
            m_GoalSamplePlanSlots = goalSlots;
            return m_GoalSamplePlan = BuildSamplePlan(goalSlots);
        }

        CompiledSamplePlan BuildSamplePlan(int[] goalSlots)
        {
            var curves = Clip.m_Curves;
            int limit = Math.Min(curves.Count, Float.Length);
            List<ConstantOp> constants = null;
            List<Vec3Op> vec3s = null;
            List<QuatOp> quats = null;
            List<ScalarOp> scalars = null;
            List<GoalConstantOp> goalConstants = null;
            List<GoalScalarOp> goalScalars = null;
            var seen = new HashSet<int>();
            bool hasDup = false;
            int cursorCount = 0;

            static CompiledSamplePlan Unsupported() => new CompiledSamplePlan(
                Array.Empty<ConstantOp>(), Array.Empty<Vec3Op>(), Array.Empty<QuatOp>(), Array.Empty<ScalarOp>(),
                Array.Empty<GoalConstantOp>(), Array.Empty<GoalScalarOp>(), 0, false, true);

            for (int i = 0; i < limit; i++)
            {
                var curve = curves[i];
                if (curve.QuaternionStart && i + 3 < curves.Count)
                {
                    if (i + 3 >= limit) return Unsupported();
                    if (goalSlots != null && (goalSlots[i] != NoSlot || goalSlots[i + 1] != NoSlot || goalSlots[i + 2] != NoSlot || goalSlots[i + 3] != NoSlot))
                        return Unsupported();
                    int cx = Float[i], cy = Float[i + 1], cz = Float[i + 2], cw = Float[i + 3];
                    if (cx < 0 || cy < 0 || cz < 0 || cw < 0)
                    {
                        i += 3;
                        continue;
                    }
                    if (cy != cx + 1 || cz != cx + 2 || cw != cx + 3)
                        return Unsupported();
                    if (!seen.Add(cx) || !seen.Add(cy) || !seen.Add(cz) || !seen.Add(cw)) hasDup = true;
                    var c0 = curves[i]; var c1 = curves[i + 1]; var c2 = curves[i + 2]; var c3 = curves[i + 3];
                    var s0 = c0.EnsureSegments(); var s1 = c1.EnsureSegments(); var s2 = c2.EnsureSegments(); var s3 = c3.EnsureSegments();
                    bool shared = KeySegments.SameTimes(s0, s1) && KeySegments.SameTimes(s0, s2) && KeySegments.SameTimes(s0, s3);
                    (quats ??= new List<QuatOp>()).Add(new QuatOp(
                        cx,
                        shared ? s0.m_Times : null,
                        shared ? s0.m_Coefficients : null,
                        shared ? s1.m_Coefficients : null,
                        shared ? s2.m_Coefficients : null,
                        shared ? s3.m_Coefficients : null,
                        c0, c1, c2, c3, cursorCount));
                    cursorCount += 4;
                    i += 3;
                    continue;
                }
                if (curve.EulerStart && EulerRotation != null && i + 2 < curves.Count)
                    return Unsupported();

                int ch = Float[i];
                if (ch < 0) continue;
                int goalSlot = goalSlots != null && i < goalSlots.Length ? goalSlots[i] : NoSlot;
                bool isStepped = Stepped != null && Stepped[i];
                var seg = isStepped ? null : curve.EnsureSegments();

                // Constant curve with ClampForever wrap modes: constant for every finite time.
                if (!isStepped)
                {
                    if (curve.Sampled != null && curve.Sampled.Times == null && curve.Sampled.Samples == null)
                    {
                        if (goalSlot != NoSlot)
                        {
                            (goalConstants ??= new List<GoalConstantOp>()).Add(new GoalConstantOp(goalSlot, curve.Sampled.Constant));
                        }
                        else
                        {
                            if (!seen.Add(ch)) hasDup = true;
                            (constants ??= new List<ConstantOp>()).Add(new ConstantOp(ch, curve.Sampled.Constant));
                        }
                        continue;
                    }
                    if (seg != null && seg.m_AlwaysConstant && curve.Curve != null
                        && curve.Curve.preWrapMode == WrapMode.ClampForever && curve.Curve.postWrapMode == WrapMode.ClampForever)
                    {
                        if (goalSlot != NoSlot)
                        {
                            (goalConstants ??= new List<GoalConstantOp>()).Add(new GoalConstantOp(goalSlot, seg.m_ConstantValue));
                        }
                        else
                        {
                            if (!seen.Add(ch)) hasDup = true;
                            (constants ??= new List<ConstantOp>()).Add(new ConstantOp(ch, seg.m_ConstantValue));
                        }
                        continue;
                    }
                }

                if (goalSlot != NoSlot)
                {
                    (goalScalars ??= new List<GoalScalarOp>()).Add(new GoalScalarOp(goalSlot, curve, seg, cursorCount++, isStepped));
                    continue;
                }

                // Try to batch 3 consecutive non-constant non-goal scalar curves with identical keyframe times (e.g. Position / Scale).
                if (!isStepped && seg != null && seg.m_OwnEvaluation == null && i + 2 < limit
                    && !curves[i + 1].QuaternionStart && !curves[i + 2].QuaternionStart
                    && !(curves[i + 1].EulerStart && EulerRotation != null) && !(curves[i + 2].EulerStart && EulerRotation != null)
                    && (Stepped == null || (!Stepped[i + 1] && !Stepped[i + 2]))
                    && (goalSlots == null || ((i + 1 >= goalSlots.Length || goalSlots[i + 1] == NoSlot) && (i + 2 >= goalSlots.Length || goalSlots[i + 2] == NoSlot)))
                    && Float[i + 1] >= 0 && Float[i + 2] >= 0)
                {
                    var s1 = curves[i + 1].EnsureSegments();
                    var s2 = curves[i + 2].EnsureSegments();
                    if (KeySegments.SameTimes(seg, s1) && KeySegments.SameTimes(seg, s2))
                    {
                        int ch1 = Float[i + 1], ch2 = Float[i + 2];
                        if (!seen.Add(ch) || !seen.Add(ch1) || !seen.Add(ch2)) hasDup = true;
                        (vec3s ??= new List<Vec3Op>()).Add(new Vec3Op(
                            ch, ch1, ch2, seg.m_Times, seg.m_Coefficients, s1.m_Coefficients, s2.m_Coefficients,
                            curve, curves[i + 1], curves[i + 2], cursorCount));
                        cursorCount += 3;
                        i += 2;
                        continue;
                    }
                }

                if (!seen.Add(ch)) hasDup = true;
                (scalars ??= new List<ScalarOp>()).Add(new ScalarOp(ch, curve, seg, cursorCount++, isStepped));
            }

            return new CompiledSamplePlan(
                constants != null ? constants.ToArray() : Array.Empty<ConstantOp>(),
                vec3s != null ? vec3s.ToArray() : Array.Empty<Vec3Op>(),
                quats != null ? quats.ToArray() : Array.Empty<QuatOp>(),
                scalars != null ? scalars.ToArray() : Array.Empty<ScalarOp>(),
                goalConstants != null ? goalConstants.ToArray() : Array.Empty<GoalConstantOp>(),
                goalScalars != null ? goalScalars.ToArray() : Array.Empty<GoalScalarOp>(),
                cursorCount,
                canUseFastPath: true,
                hasDuplicateChannels: hasDup);
        }

        internal int[] Float;
        /// <summary>Per-curve keyframe search hints for sequential playback on this (Bindings, Clip) pair.</summary>
        internal int[] CurveCursors;
        /// <summary>Per-op keyframe search hints for <see cref="CompiledSamplePlan"/>.</summary>
        internal int[] PlanCursors;
        /// <summary>Per-object-curve keyframe search hints.</summary>
        internal int[] ObjectCursors;

        internal enum RootCurveKind : byte { Scalar, Quaternion, Euler }

        internal readonly struct RootCurveEntry
        {
            internal readonly int CurveIndex;
            internal readonly RootCurveKind Kind;
            /// <summary>Target slot for Scalar: 0..2 pos, 3..6 rot, 7..9 euler.</summary>
            internal readonly byte Slot;

            internal RootCurveEntry(int curveIndex, RootCurveKind kind, byte slot)
            {
                CurveIndex = curveIndex;
                Kind = kind;
                Slot = slot;
            }
        }

        int m_RootPos = int.MinValue, m_RootRot = int.MinValue, m_RootEuler = int.MinValue;
        RootCurveEntry[] m_RootCurves;
        internal int[] RootHints;

        /// <summary>The subset of curves in this bound clip that write to the Animator root's
        /// position, rotation, or euler channels, cached per (pos, rot, euler).</summary>
        internal RootCurveEntry[] GetRootCurves(int pos, int rot, int euler)
        {
            if (m_RootCurves != null && m_RootPos == pos && m_RootRot == rot && m_RootEuler == euler)
                return m_RootCurves;
            m_RootPos = pos;
            m_RootRot = rot;
            m_RootEuler = euler;
            var curves = Clip.m_Curves;
            int limit = Math.Min(curves.Count, Float.Length);
            List<RootCurveEntry> found = null;
            for (int i = 0; i < limit; i++)
            {
                var curve = curves[i];
                if (curve.QuaternionStart && i + 3 < limit)
                {
                    int cx = Float[i], cy = Float[i + 1], cz = Float[i + 2], cw = Float[i + 3];
                    if (rot >= 0 && cx >= 0 && cy >= 0 && cz >= 0 && cw >= 0
                        && cx == rot && cy == rot + 1 && cz == rot + 2 && cw == rot + 3)
                    {
                        (found ??= new List<RootCurveEntry>(4)).Add(new RootCurveEntry(i, RootCurveKind.Quaternion, 3));
                    }
                    else if (rot >= 0 && cx >= 0 && cy >= 0 && cz >= 0 && cw >= 0
                        && ((cx >= rot && cx < rot + 4) || (cy >= rot && cy < rot + 4) || (cz >= rot && cz < rot + 4) || (cw >= rot && cw < rot + 4)))
                    {
                        (found ??= new List<RootCurveEntry>(4)).Add(new RootCurveEntry(i, RootCurveKind.Quaternion, 255));
                    }
                    i += 3;
                    continue;
                }
                if (curve.EulerStart && EulerRotation != null && i + 2 < limit)
                {
                    int first = EulerRotation[i];
                    if (rot >= 0 && first == rot)
                        (found ??= new List<RootCurveEntry>(4)).Add(new RootCurveEntry(i, RootCurveKind.Euler, 3));
                    i += 2;
                    continue;
                }
                int ch = Float[i];
                if (ch < 0) continue;
                if (pos >= 0 && ch >= pos && ch < pos + 3)
                    (found ??= new List<RootCurveEntry>(4)).Add(new RootCurveEntry(i, RootCurveKind.Scalar, (byte)(ch - pos)));
                else if (rot >= 0 && ch >= rot && ch < rot + 4)
                    (found ??= new List<RootCurveEntry>(4)).Add(new RootCurveEntry(i, RootCurveKind.Scalar, (byte)(3 + (ch - rot))));
                else if (euler >= 0 && ch >= euler && ch < euler + 3)
                    (found ??= new List<RootCurveEntry>(4)).Add(new RootCurveEntry(i, RootCurveKind.Scalar, (byte)(7 + (ch - euler))));
            }
            m_RootCurves = found != null ? found.ToArray() : Array.Empty<RootCurveEntry>();
            RootHints = m_RootCurves.Length > 0 ? new int[m_RootCurves.Length * 4] : Array.Empty<int>();
            return m_RootCurves;
        }
        /// <summary>Per curve that starts an Euler triple, the first of its rotation's four channels
        /// (-1 elsewhere); null when the clip has none.</summary>
        internal int[] EulerRotation;
        internal int[] Object;
        /// <summary>Per curve, whether it holds its last key's value until the next (a discrete
        /// field's curve under an Animator); null when the clip has none.</summary>
        internal bool[] Stepped;
        /// <summary>The additive reference pose (<see cref="AnimationBindings.AdditiveReference"/>).</summary>
        internal float[] Reference;
        internal int ReferenceFloatCount = -1;
        internal int ReferenceVersion;
        bool[] m_FloatMask;
        bool[] m_ObjectMask;
        int m_MaskFloatCount = -1;
        int m_MaskObjectCount = -1;

        /// <summary>Which channels the clip animates.</summary>
        internal bool[] FloatMask(int floatCount)
        {
            if (m_MaskFloatCount == floatCount) return m_FloatMask;
            m_FloatMask = new bool[floatCount];
            foreach (var ch in Float) if (ch >= 0) m_FloatMask[ch] = true;
            if (EulerRotation != null)
                foreach (var ch in EulerRotation) if (ch >= 0 && ch + 3 < floatCount) m_FloatMask[ch + 3] = true;
            m_MaskFloatCount = floatCount;
            return m_FloatMask;
        }

        int[] m_HumanRest;
        int m_HumanRestFor = -1;

        /// <summary>The channels of the humanoid muscle and translation curves bound in
        /// <paramref name="bindings"/> that the clip has no curve for: what a humanoid clip
        /// leaves at rest (see <see cref="ClipSampling.CompleteHuman"/>; none for a clip without
        /// <see cref="AnimationClip.humanMotion"/>). The body and the IK goals are completed by
        /// their states or streams.</summary>
        internal int[] HumanRest(AnimationBindings bindings)
        {
            if (m_HumanRestFor == bindings.FloatCount) return m_HumanRest;
            const int muscleFirst = Unbound.Runtime.Humanoid.HumanClipImport.MuscleFirst, count = Unbound.Runtime.Humanoid.HumanClipImport.CurveCount;
            var present = Clip.HumanPresent;
            var rest = new List<int>();
            bool whole = Clip.humanMotion;
            for (int curve = muscleFirst; curve < count && whole; curve++)
            {
                if (present[curve]) continue;
                int ch = bindings.HumanChannel(curve);
                if (ch >= 0) rest.Add(ch);
            }
            m_HumanRest = rest.ToArray();
            m_HumanRestFor = bindings.FloatCount;
            return m_HumanRest;
        }

        int[] m_GoalSlots;
        bool m_GoalSlotsMade;

        /// <summary>In <see cref="GoalSlots"/>: a curve that is neither a goal's nor the body's.</summary>
        internal const int NoSlot = -1;
        /// <summary>In <see cref="GoalSlots"/>: the first humanoid body curve (RootT.x); the six
        /// after it (RootT.y to RootQ.w) count down from it.</summary>
        internal const int BodySlot = -2;

        /// <summary>Per curve, the humanoid IK goal curve it writes
        /// (<see cref="Unbound.Runtime.Humanoid.HumanStateGoals.Slot"/>), <see cref="BodySlot"/>
        /// less the body curve's index for a body curve and <see cref="NoSlot"/> for the others;
        /// null when the clip has neither goal nor body curves.</summary>
        internal int[] GoalSlots(AnimationBindings bindings)
        {
            if (m_GoalSlotsMade) return m_GoalSlots;
            m_GoalSlotsMade = true;
            for (int i = 0; i < Float.Length; i++)
            {
                int ch = Float[i];
                var owner = ch >= 0 && ch < bindings.FloatOwner.Length ? bindings.FloatOwner[ch] : null;
                if (owner == null) continue;
                int slot = owner.HumanBody ? BodySlot - (owner.HumanCurve - Unbound.Runtime.Humanoid.HumanClipImport.RootFirst)
                    : Unbound.Runtime.Humanoid.HumanStateGoals.Slot(owner.HumanCurve);
                if (slot == NoSlot) continue;
                if (m_GoalSlots == null)
                {
                    m_GoalSlots = new int[Float.Length];
                    Array.Fill(m_GoalSlots, NoSlot);
                }
                m_GoalSlots[i] = slot;
            }
            return m_GoalSlots;
        }

        internal bool[] ObjectMask(int objectCount)
        {
            if (m_MaskObjectCount == objectCount) return m_ObjectMask;
            m_ObjectMask = new bool[objectCount];
            foreach (var ch in Object) if (ch >= 0) m_ObjectMask[ch] = true;
            m_MaskObjectCount = objectCount;
            return m_ObjectMask;
        }
    }

    /// <summary>
    /// Maps a curve binding to the property it writes, with Unity's semantics per component type:
    /// Transform local position/rotation/Euler angles/scale, RectTransform rect fields, GameObject
    /// activity, enabled flags, sprite renderer color/sprite/flip, canvas group alpha, material
    /// properties of renderers, Animator parameters, and serialized fields of scripts (uGUI's Image,
    /// Text and TextMeshPro included) by reflection.
    /// </summary>
    internal static class PropertyBinder
    {
        internal struct Spec
        {
            internal Object Target;
            internal string Key;
            internal int Component;
            internal Func<PropertyGroup> Factory;
        }

        static readonly HashSet<string> s_Warned = new HashSet<string>();

        internal static Spec Resolve(GameObject root, Transform pathRoot, CurveBinding binding, bool objectValued, AnimationClip clip, bool offeredOnly = false, Animator owner = null)
        {
            var spec = default(Spec);
            if (root == null) return spec;
            if (!objectValued && SkeletonNode(root, owner, binding, out var skeleton, out int node))
            {
                var s = ResolveSkeleton(skeleton, node, binding.Attribute);
                if (s.Factory != null) return s;
            }
            if (binding.Hashed) return ResolveHashed(root, pathRoot, binding, objectValued, clip, offeredOnly, owner);
            var t = binding.Path.Length == 0 ? root.transform : pathRoot.Find(binding.Path);
            if (t == null) return spec; // a missing path is not animated (Unity shows it as missing)
            return Resolve(root, t, binding, binding.Attribute, objectValued, clip, offeredOnly, owner);
        }

        /// <summary>A player clip's binding: the path by its hash below the root, then the
        /// attribute by its hash among the target's properties (Transforms' are named already).</summary>
        static Spec ResolveHashed(GameObject root, Transform pathRoot, CurveBinding binding, bool objectValued, AnimationClip clip, bool offeredOnly, Animator owner)
        {
            var t = binding.PathHash == 0 ? root.transform : HashedBindings.Find(pathRoot, binding.PathHash);
            if (t == null) return default;
            var attribute = binding.Attribute;
            if (attribute.Length == 0)
            {
                attribute = HashedBindings.Attribute(t.m_GameObject, binding, out var component, owner);
                if (attribute == null)
                {
                    Warn($"{clip?.name}: hashed {binding.ClassId}:{binding.AttributeHash}",
                        $"Unbound: animation clip '{clip?.name}' animates a property (class {binding.ClassId}, attribute hash {binding.AttributeHash}) that could not be identified; the curve is ignored.");
                    return default;
                }
                if (component != null)
                {
                    // The matching component's own type (a script found by its fields).
                    var named = CurveBinding.ForType("", attribute, component.GetType());
                    return Resolve(root, t, named, attribute, objectValued, clip, offeredOnly, owner);
                }
                return Resolve(root, t, CurveBinding.ForType("", attribute, typeof(GameObject)), attribute, objectValued, clip, offeredOnly, owner);
            }
            return Resolve(root, t, binding, attribute, objectValued, clip, offeredOnly, owner);
        }

        static Spec Resolve(GameObject root, Transform t, CurveBinding binding, string attribute, bool objectValued, AnimationClip clip, bool offeredOnly, Animator owner)
        {
            var spec = default(Spec);
            var go = t.m_GameObject;
            var type = binding.ResolveType();
            if (type == null)
            {
                Warn($"{clip?.name}: {binding}", binding.ClassId == EngineTypes.MonoBehaviourId
                    ? $"Unbound: animation clip '{clip?.name}' animates a script that could not be found (guid {binding.Script.Guid}); the curve '{binding.Attribute}' is ignored."
                    : $"Unbound: animation clip '{clip?.name}' animates class {binding.ClassId}, which is not supported yet; the curve '{binding.Attribute}' is ignored.");
                return spec;
            }

            if (type == typeof(GameObject))
            {
                if (attribute == "m_IsActive" && !objectValued)
                    return Make(go, "active", 0, () => new GameObjectActiveGroup(go));
                Unsupported(clip, binding);
                return spec;
            }

            // The engine's own lookup: a class that is no component binds nothing.
            // Root-path Animator curves target the evaluating Animator (`owner`) when it lives on
            // `go`, so an earlier Animator on the same GameObject cannot intercept humanoid or
            // parameter curves. Child-path Animator curves still resolve via `go.FindComponent`.
            var component = type == typeof(Animator) && owner != null && ReferenceEquals(go, owner.m_GameObject)
                ? (Component)owner
                : go.FindComponent(type);
            if (component == null) return spec;

            if (objectValued) return ResolveObject(component, binding, clip);

            if (attribute == "m_Enabled")
                return ResolveEnabled(component, binding, clip);

            if (component is Transform transform)
            {
                var s = ResolveTransform(transform, attribute);
                if (s.Factory != null) return s;
            }
            if (attribute.StartsWith("material.", StringComparison.Ordinal) && component is Renderer renderer)
                return ResolveMaterial(renderer, attribute);
            switch (component)
            {
                case SpriteRenderer sr:
                {
                    if (TryComponent(attribute, "m_Color", out int c))
                        return Make(sr, "color", c, () => new SpriteRendererColorGroup(sr));
                    if (TryComponent(attribute, "m_Size", out c))
                        return Make(sr, "size", c, () => new SpriteRendererSizeGroup(sr));
                    if (attribute == "m_FlipX")
                        return Make(sr, "flipX", 0, () => new SpriteRendererFlipGroup(sr, flipY: false));
                    if (attribute == "m_FlipY")
                        return Make(sr, "flipY", 0, () => new SpriteRendererFlipGroup(sr, flipY: true));
                    break;
                }
                case CanvasGroup cg:
                {
                    if (attribute == "m_Alpha")
                        return Make(cg, "alpha", 0, () => new CanvasGroupPropGroup(cg, CanvasGroupPropGroup.Kind.Alpha));
                    if (attribute == "m_Interactable")
                        return Make(cg, "interactable", 0, () => new CanvasGroupPropGroup(cg, CanvasGroupPropGroup.Kind.Interactable));
                    if (attribute == "m_BlocksRaycasts")
                        return Make(cg, "blocksRaycasts", 0, () => new CanvasGroupPropGroup(cg, CanvasGroupPropGroup.Kind.BlocksRaycasts));
                    break;
                }
                case Animator animator:
                {
                    var name = attribute;
                    // Muscle curves (humanoid clips) drive the Animator's human pose.
                    int human = Unbound.Runtime.Humanoid.HumanClipImport.CurveIndex(name);
                    if (human >= 0)
                    {
                        // An Animator without a human takes MotionT/MotionQ and RootT/RootQ as
                        // root motion, not as values to write (Unity 6000.0.71f1,
                        // tests/projects/rootcurves, tests/projects/humanmotionavatar): they bind
                        // nothing and are no unsupported curve.
                        if (!animator.isHuman && ReferenceEquals(go, root)
                            && human < Unbound.Runtime.Humanoid.HumanClipImport.GoalFirst)
                            return spec;
                        if (!animator.isHuman) break;
                        return Make(animator, "human:" + name, 0, () => new HumanCurveGroup(animator, human));
                    }
                    // Clip curves drive float parameters only; int and bool ones keep their
                    // values (measured, tests/projects/modelclips).
                    if (animator.HasFloatParameterNamed(name))
                        return Make(animator, "param:" + name, 0, () => new ParameterCurveGroup(animator, name, ownDriven: true));
                    // On the root Animator, any other non-humanoid float curve (a controller
                    // playable's float parameter, or a custom curve read by animation jobs via
                    // BindStreamProperty) binds a stream channel without mutating non-float
                    // Animator parameters.
                    if (ReferenceEquals(go, root))
                        return Make(animator, "param:" + name, 0, () => new ParameterCurveGroup(animator, name, ownDriven: false) { MadeBy = clip });
                    break;
                }
                case Camera cam:
                {
                    var s = ResolveCamera(cam, attribute);
                    if (s.Factory != null) return s;
                    break;
                }
                case AudioSource audio:
                {
                    var s = ResolveAudioSource(audio, attribute);
                    if (s.Factory != null) return s;
                    break;
                }
                case Light light:
                {
                    var s = ResolveLight(light, attribute);
                    if (s.Factory != null) return s;
                    break;
                }
                case ReflectionProbe probe:
                {
                    if (TryComponent(attribute, "m_BackGroundColor", out int c))
                        return Make(probe, "backgroundColor", c, () => new AccessorGroup(probe, 4, () => probe.backgroundColor, v => probe.backgroundColor = v));
                    break;
                }
            }
            if (component is SkinnedMeshRenderer skinned && attribute.StartsWith("blendShape.", StringComparison.Ordinal))
            {
                // A blend shape's weight, by the shape's name in the renderer's current mesh.
                var shape = attribute.Substring("blendShape.".Length);
                return Make(skinned, "blendShape:" + shape, 0, () => new BlendShapeGroup(skinned, shape));
            }
            if (component is Renderer r2 && attribute == "m_SortingOrder")
                return Make(r2, "sortingOrder", 0, () => new SortingOrderGroup(r2));
            if (component is not MonoBehaviour && component is UnityEngine.Animations.IConstraint constraint)
            {
                if (attribute == "m_Weight")
                    return Make(component, "weight", 0, () => new ConstraintPropGroup(component, constraint, isActive: false));
                if (attribute == "m_Active")
                    return Make(component, "active", 0, () => new ConstraintPropGroup(component, constraint, isActive: true));
            }

            // On the Animator and playables, an engine component's scalar field the Editor does not
            // offer as a float binding animates nothing (measured on 6000.0.71f1: tests/projects/
            // enginediscrete play.*.float, with the offered bindings of tests/projects/animbindings).
            // Array elements, names the type has no field of, unmeasured types and families, the
            // legacy Animation component and SampleAnimation keep the path below.
            if (offeredOnly && Unbound.Runtime.Compat.AnimatableBindingsMeasured && component is not MonoBehaviour && component is not Animator
                && !attribute.Contains("Array.", StringComparison.Ordinal)
                && Unbound.Runtime.EditorHooks.Current.OffersEngineFloat(component.GetType(), attribute) == false
                && FieldChain(component.GetType(), attribute, false) is { } offeredChain
                && !typeof(Object).IsAssignableFrom(offeredChain[offeredChain.Length - 1].FieldType))
                return spec;
            // Scripts (and engine objects whose fields carry the serialized names): by reflection.
            var chain = FieldChain(component.GetType(), attribute, component is MonoBehaviour);
            if (chain != null && !typeof(Object).IsAssignableFrom(chain[chain.Length - 1].FieldType))
            {
                var mb = component as MonoBehaviour;
                return Make(component, "field:" + attribute, 0, () => new FieldGroup(component, chain) { Script = mb });
            }
            Unsupported(clip, binding);
            return spec;
        }

        static Spec ResolveObject(Component component, CurveBinding binding, AnimationClip clip)
        {
            var attribute = binding.Attribute;
            if (component is SpriteRenderer sr && attribute == "m_Sprite")
                return Make(sr, "sprite", 0, () => new SpriteRendererSpriteGroup(sr));
            if (component is Renderer renderer && attribute.StartsWith("m_Materials.Array.data[", StringComparison.Ordinal))
            {
                int close = attribute.IndexOf(']');
                if (close > 0 && int.TryParse(attribute.AsSpan(23, close - 23), out int index))
                    return Make(renderer, "materials:" + index, 0, () => new ObjectAccessorGroup(renderer,
                        () => index < renderer.m_Materials.Length ? renderer.m_Materials[index] : null,
                        o =>
                        {
                            if (index >= renderer.m_Materials.Length) return;
                            var materials = renderer.sharedMaterials;
                            materials[index] = o as Material;
                            renderer.sharedMaterials = materials;
                        }));
            }
            var chain = FieldChain(component.GetType(), attribute, component is MonoBehaviour);
            if (chain != null && typeof(Object).IsAssignableFrom(chain[chain.Length - 1].FieldType))
            {
                var mb = component as MonoBehaviour;
                // A script's field of a type the Editor does not bind keeps its value, with no message.
                if (mb != null && !FieldGroup.BindsObjectField(chain[chain.Length - 1].FieldType)) return default;
                return Make(component, "field:" + attribute, 0, () => new FieldGroup(component, chain) { Script = mb });
            }
            Unsupported(clip, binding);
            return default;
        }

        static Spec ResolveEnabled(Component component, CurveBinding binding, AnimationClip clip)
        {
            switch (component)
            {
                case Behaviour b:
                    return Make(b, "enabled", 0, () => new BehaviourEnabledGroup(b));
                case Renderer r:
                    return Make(r, "enabled", 0, () => new RendererEnabledGroup(r));
                case Collider c:
                    return Make(c, "enabled", 0, () => new ColliderEnabledGroup(c));
            }
            Unsupported(clip, binding);
            return default;
        }

        /// <summary>A transform curve's property and component.</summary>
        static bool TransformAttribute(string attribute, out TransformProperty property, out int component)
        {
            property = TransformProperty.Position;
            if (TryComponent(attribute, "m_LocalPosition", out component)) return true;
            property = TransformProperty.Rotation;
            if (TryComponent(attribute, "m_LocalRotation", out component)) return true;
            property = TransformProperty.Euler;
            if (TryComponent(attribute, "localEulerAnglesRaw", out component) || TryComponent(attribute, "localEulerAngles", out component) ||
                TryComponent(attribute, "localEulerAnglesBaked", out component) || TryComponent(attribute, "m_LocalEulerAnglesHint", out component))
                return true;
            property = TransformProperty.Scale;
            return TryComponent(attribute, "m_LocalScale", out component);
        }

        /// <summary>The binding key of a Transform's property.</summary>
        internal static string TransformKey(TransformProperty property) => property switch
        {
            TransformProperty.Position => "position",
            TransformProperty.Rotation => "rotation",
            TransformProperty.Euler => "euler",
            _ => "scale",
        };

        /// <summary>The property a Transform binding key names.</summary>
        internal static bool TransformPropertyOf(string key, out TransformProperty property)
        {
            switch (key)
            {
                case "position": property = TransformProperty.Position; return true;
                case "rotation": property = TransformProperty.Rotation; return true;
                case "euler": property = TransformProperty.Euler; return true;
                case "scale": property = TransformProperty.Scale; return true;
            }
            property = default;
            return false;
        }

        /// <summary>The binding key of a skeleton node's property (keyed on the Animator).</summary>
        internal static string SkeletonKey(int node, TransformProperty property) => "skeleton:" + node + ":" + TransformKey(property);

        internal static PropertyGroup TransformGroup(Transform t, TransformProperty property) => property switch
        {
            TransformProperty.Position => new TransformPositionGroup(t),
            TransformProperty.Rotation => new TransformRotationGroup(t),
            TransformProperty.Euler => new TransformEulerGroup(t),
            _ => new TransformScaleGroup(t),
        };

        /// <summary>A Transform curve of a path the root's Animator animates as a skeleton node
        /// (an Animator without its transform hierarchy binds every such curve to its skeleton).</summary>
        static bool SkeletonNode(GameObject root, Animator owner, CurveBinding binding, out AnimatorSkeleton skeleton, out int node)
        {
            skeleton = null;
            node = -1;
            if (binding.Hashed ? binding.PathHash == 0 : binding.Path.Length == 0) return false;
            if (!(binding.Type != null ? typeof(Transform).IsAssignableFrom(binding.Type) : binding.ClassId == EngineTypes.TransformId)) return false;
            var animator = owner ?? root.GetComponent<Animator>();
            if (animator == null || !animator.m_NoHierarchy) return false;
            skeleton = animator.Skeleton;
            if (skeleton == null) return false;
            node = skeleton.NodeOfPath(binding.Hashed ? binding.PathHash : HashedBindings.Crc32(binding.Path));
            return node > 0;
        }

        static Spec ResolveSkeleton(AnimatorSkeleton skeleton, int node, string attribute)
        {
            if (!TransformAttribute(attribute, out var property, out int c)) return default;
            return Make(skeleton.Animator, SkeletonKey(node, property), c, () => new SkeletonGroup(skeleton, node, property));
        }

        static Spec ResolveTransform(Transform t, string attribute)
        {
            if (TransformAttribute(attribute, out var property, out int c))
                return Make(t, TransformKey(property), c, () => TransformGroup(t, property));
            if (t is RectTransform rt)
            {
                if (TryComponent(attribute, "m_AnchoredPosition", out c))
                    return Make(rt, "anchoredPosition", c, () => new RectTransformVec2Group(rt, RectTransformVec2Kind.AnchoredPosition));
                if (TryComponent(attribute, "m_SizeDelta", out c))
                    return Make(rt, "sizeDelta", c, () => new RectTransformVec2Group(rt, RectTransformVec2Kind.SizeDelta));
                if (TryComponent(attribute, "m_AnchorMin", out c))
                    return Make(rt, "anchorMin", c, () => new RectTransformVec2Group(rt, RectTransformVec2Kind.AnchorMin));
                if (TryComponent(attribute, "m_AnchorMax", out c))
                    return Make(rt, "anchorMax", c, () => new RectTransformVec2Group(rt, RectTransformVec2Kind.AnchorMax));
                if (TryComponent(attribute, "m_Pivot", out c))
                    return Make(rt, "pivot", c, () => new RectTransformVec2Group(rt, RectTransformVec2Kind.Pivot));
            }
            return default;
        }

        static Spec ResolveCamera(Camera cam, string attribute)
        {
            if (TryComponent(attribute, "m_BackGroundColor", out int c))
                return Make(cam, "backgroundColor", c, () => new AccessorGroup(cam, 4, () => cam.backgroundColor, v => cam.backgroundColor = v));
            switch (attribute)
            {
                case "field of view":
                    return Make(cam, "fieldOfView", 0, () => new AccessorGroup(cam, 1, () => new Vector4(cam.fieldOfView, 0f, 0f, 0f), v => cam.fieldOfView = v.x));
                case "orthographic size":
                    return Make(cam, "orthographicSize", 0, () => new AccessorGroup(cam, 1, () => new Vector4(cam.orthographicSize, 0f, 0f, 0f), v => cam.orthographicSize = v.x));
                case "near clip plane":
                    return Make(cam, "nearClipPlane", 0, () => new AccessorGroup(cam, 1, () => new Vector4(cam.nearClipPlane, 0f, 0f, 0f), v => cam.nearClipPlane = v.x));
                case "far clip plane":
                    return Make(cam, "farClipPlane", 0, () => new AccessorGroup(cam, 1, () => new Vector4(cam.farClipPlane, 0f, 0f, 0f), v => cam.farClipPlane = v.x));
                case "orthographic":
                    return Make(cam, "orthographic", 0, () => new AccessorGroup(cam, 1, () => new Vector4(cam.orthographic ? 1f : 0f, 0f, 0f, 0f), v => cam.orthographic = AnimationBindings.AnimatedBool(v.x)));
                case "m_HDR":
                    return Make(cam, "allowHDR", 0, () => new AccessorGroup(cam, 1, () => new Vector4(cam.allowHDR ? 1f : 0f, 0f, 0f, 0f), v => cam.allowHDR = AnimationBindings.AnimatedBool(v.x)));
                case "m_ForceIntoRT":
                    return Make(cam, "forceIntoRT", 0, () => new AccessorGroup(cam, 1, () => new Vector4(cam.forceIntoRenderTexture ? 1f : 0f, 0f, 0f, 0f), v => cam.forceIntoRenderTexture = AnimationBindings.AnimatedBool(v.x)));
                case "m_OcclusionCulling":
                    return Make(cam, "occlusionCulling", 0, () => new AccessorGroup(cam, 1, () => new Vector4(cam.useOcclusionCulling ? 1f : 0f, 0f, 0f, 0f), v => cam.useOcclusionCulling = AnimationBindings.AnimatedBool(v.x)));
                default:
                    return default;
            }
        }

        static Spec ResolveAudioSource(AudioSource audio, string attribute)
        {
            switch (attribute)
            {
                case "m_Volume":
                    return Make(audio, "volume", 0, () => new AccessorGroup(audio, 1, () => new Vector4(audio.volume, 0f, 0f, 0f), v => audio.volume = v.x));
                case "m_Pitch":
                    return Make(audio, "pitch", 0, () => new AccessorGroup(audio, 1, () => new Vector4(audio.pitch, 0f, 0f, 0f), v => audio.pitch = v.x));
                case "Loop":
                    return Make(audio, "loop", 0, () => new AccessorGroup(audio, 1, () => new Vector4(audio.loop ? 1f : 0f, 0f, 0f, 0f), v => audio.loop = AnimationBindings.AnimatedBool(v.x)));
                case "Mute":
                    return Make(audio, "mute", 0, () => new AccessorGroup(audio, 1, () => new Vector4(audio.mute ? 1f : 0f, 0f, 0f, 0f), v => audio.mute = AnimationBindings.AnimatedBool(v.x)));
                case "Spatialize":
                    return Make(audio, "spatialize", 0, () => new AccessorGroup(audio, 1, () => new Vector4(audio.spatialize ? 1f : 0f, 0f, 0f, 0f), v => audio.spatialize = AnimationBindings.AnimatedBool(v.x)));
                case "SpatializePostEffects":
                    return Make(audio, "spatializePostEffects", 0, () => new AccessorGroup(audio, 1, () => new Vector4(audio.spatializePostEffects ? 1f : 0f, 0f, 0f, 0f), v => audio.spatializePostEffects = AnimationBindings.AnimatedBool(v.x)));
                case "Priority":
                    return Make(audio, "priority", 0, () => new AccessorGroup(audio, 1, () => new Vector4(audio.priority, 0f, 0f, 0f), v => audio.priority = (int)MathF.Floor(v.x + 0.5f)));
                case "DopplerLevel":
                    return Make(audio, "dopplerLevel", 0, () => new AccessorGroup(audio, 1, () => new Vector4(audio.dopplerLevel, 0f, 0f, 0f), v => audio.dopplerLevel = v.x));
                case "MinDistance":
                    return Make(audio, "minDistance", 0, () => new AccessorGroup(audio, 1, () => new Vector4(audio.minDistance, 0f, 0f, 0f), v => audio.minDistance = v.x));
                case "MaxDistance":
                    return Make(audio, "maxDistance", 0, () => new AccessorGroup(audio, 1, () => new Vector4(audio.maxDistance, 0f, 0f, 0f), v => audio.maxDistance = v.x));
                case "Pan2D":
                    return Make(audio, "pan2D", 0, () => new AccessorGroup(audio, 1, () => new Vector4(audio.panStereo, 0f, 0f, 0f), v => audio.panStereo = v.x));
                case "BypassEffects":
                    return Make(audio, "bypassEffects", 0, () => new AccessorGroup(audio, 1, () => new Vector4(audio.bypassEffects ? 1f : 0f, 0f, 0f, 0f), v => audio.bypassEffects = AnimationBindings.AnimatedBool(v.x)));
                case "BypassListenerEffects":
                    return Make(audio, "bypassListenerEffects", 0, () => new AccessorGroup(audio, 1, () => new Vector4(audio.bypassListenerEffects ? 1f : 0f, 0f, 0f, 0f), v => audio.bypassListenerEffects = AnimationBindings.AnimatedBool(v.x)));
                case "BypassReverbZones":
                    return Make(audio, "bypassReverbZones", 0, () => new AccessorGroup(audio, 1, () => new Vector4(audio.bypassReverbZones ? 1f : 0f, 0f, 0f, 0f), v => audio.bypassReverbZones = AnimationBindings.AnimatedBool(v.x)));
                default:
                    return default;
            }
        }

        static Spec ResolveLight(Light light, string attribute)
        {
            switch (attribute)
            {
                case "m_Shadows.m_Strength":
                    return Make(light, "shadowStrength", 0, () => new AccessorGroup(light, 1, () => new Vector4(light.shadowStrength, 0f, 0f, 0f), v => light.shadowStrength = v.x));
                case "m_Shadows.m_Bias":
                    return Make(light, "shadowBias", 0, () => new AccessorGroup(light, 1, () => new Vector4(light.shadowBias, 0f, 0f, 0f), v => light.shadowBias = v.x));
                case "m_Shadows.m_NormalBias":
                    return Make(light, "shadowNormalBias", 0, () => new AccessorGroup(light, 1, () => new Vector4(light.shadowNormalBias, 0f, 0f, 0f), v => light.shadowNormalBias = v.x));
                case "m_Shadows.m_NearPlane":
                    return Make(light, "shadowNearPlane", 0, () => new AccessorGroup(light, 1, () => new Vector4(light.shadowNearPlane, 0f, 0f, 0f), v => light.shadowNearPlane = v.x));
                default:
                    return default;
            }
        }

        /// <summary>`material._Color.r`, `material._Offset.x`, `material._Glossiness`: a material
        /// property of the renderer, written into the renderer's own property block.</summary>
        static Spec ResolveMaterial(Renderer renderer, string attribute)
        {
            var rest = attribute.Substring("material.".Length);
            int c = -1;
            int dot = rest.LastIndexOf('.');
            if (dot > 0 && dot == rest.Length - 2 && ComponentIndex(rest[rest.Length - 1], out int component, out _))
            {
                rest = rest.Substring(0, dot);
                c = component;
            }
            var property = rest;
            int id = Shader.PropertyToID(property);
            if (property.EndsWith("_TexelSize", StringComparison.Ordinal) || property.EndsWith("_HDR", StringComparison.Ordinal))
                Stubs.Ignored("Material property binding texel size and HDR channels",
                    "read as the material holds them, 0 without a value (what the Editor reads for a texture's _TexelSize and _HDR is not measured)");
            // Each channel on its own, into the renderer's property block, as Unity animates
            // materials: a channel's default is the material's value, the block gets only the
            // channels curves drive (the others read as the block has them: 0 when unset; measured).
            if (c < 0)
                return Make(renderer, "material:" + property, 0, () => new MaterialPropertyGroup(renderer, id, -1));
            int channel = c;
            return Make(renderer, "material:" + property + "." + channel, 0, () => new MaterialPropertyGroup(renderer, id, channel));
        }

        static Spec Make(Object target, string key, int component, Func<PropertyGroup> factory) =>
            new Spec { Target = target, Key = key, Component = component, Factory = factory };

        /// <summary>`m_Color.a` against `m_Color` gives component 3.</summary>
        static bool TryComponent(string attribute, string name, out int component)
        {
            component = 0;
            if (attribute.Length != name.Length + 2 || !attribute.StartsWith(name, StringComparison.Ordinal) || attribute[name.Length] != '.')
                return false;
            return ComponentIndex(attribute[name.Length + 1], out component, out _);
        }

        static bool ComponentIndex(char c, out int index, out bool color)
        {
            color = c == 'r' || c == 'g' || c == 'b' || c == 'a';
            switch (c)
            {
                case 'x': case 'r': index = 0; return true;
                case 'y': case 'g': index = 1; return true;
                case 'z': case 'b': index = 2; return true;
                case 'w': case 'a': index = 3; return true;
            }
            index = 0;
            return false;
        }

        /// <summary>The fields a property path walks: serialized fields of scripts, then nested
        /// fields of their structs and classes, down to a number, bool, enum or object reference.</summary>
        internal static FieldInfo[] FieldChain(Type type, string path, bool script)
        {
            if (path.Contains("Array.", StringComparison.Ordinal)) return null;
            var parts = path.Split('.');
            var chain = new FieldInfo[parts.Length];
            var current = type;
            for (int i = 0; i < parts.Length; i++)
            {
                var field = FindField(current, parts[i], script || i > 0);
                if (field == null) return null;
                chain[i] = field;
                current = field.FieldType;
            }
            return FieldGroup.IsAnimatable(current) ? chain : null;
        }

        static FieldInfo FindField(Type type, string name, bool serialized)
        {
            if (serialized && !type.IsPrimitive)
            {
                foreach (var member in SerializationRules.Members(type))
                    if (member.Name == name) return member.Field;
            }
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            for (var t = type; t != null && t != typeof(object); t = t.BaseType)
            {
                var f = t.GetField(name, flags);
                if (f != null && !f.IsInitOnly && !f.IsLiteral) return f;
            }
            return null;
        }

        static void Unsupported(AnimationClip clip, CurveBinding binding) =>
            Warn($"{binding.Type?.FullName}.{binding.Attribute}",
                $"Unbound: animating {binding.Type?.Name ?? $"class {binding.ClassId}"}.{binding.Attribute} is not supported yet (clip '{clip?.name}'); the curve is ignored.");

        static void Warn(string key, string message)
        {
            lock (s_Warned)
            {
                if (!s_Warned.Add(key)) return;
            }
            Debug.LogWarning(message);
        }
    }
}

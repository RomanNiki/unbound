using System;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.VFX;

namespace UnityEditor.VFX
{
    /// <summary>
    /// Editor VFX Graph mesh expression query helpers delegating to <see cref="VFXMeshFunctions"/>
    /// (measured: tests/projects/vfxprof, vfx.expr.mesh.*).
    /// </summary>
    internal partial class VFXExpressionMesh
    {
        public VFXExpressionMesh() { }

        internal static uint GetVertexCount(Mesh mesh) => VFXMeshFunctions.VertexCount(mesh);

        internal static uint GetVertexStride(Mesh mesh, uint channelIndex) => VFXMeshFunctions.VertexStride(mesh, channelIndex);

        internal static uint GetChannelOffset(Mesh mesh, uint channelIndex) => VFXMeshFunctions.ChannelOffset(mesh, channelIndex);

        internal static uint GetChannelInfos(Mesh mesh, uint channelIndex) => VFXMeshFunctions.ChannelInfos(mesh, channelIndex);

        internal static float GetFloat(Mesh mesh, uint vertexOffset, uint channelInfos)
        {
            Span<float> v = stackalloc float[1];
            VFXMeshFunctions.Sample(mesh, vertexOffset, channelInfos, v);
            return v[0];
        }

        internal static Vector2 GetFloat2(Mesh mesh, uint vertexOffset, uint channelInfos)
        {
            Span<float> v = stackalloc float[2];
            VFXMeshFunctions.Sample(mesh, vertexOffset, channelInfos, v);
            return new Vector2(v[0], v[1]);
        }

        internal static Vector3 GetFloat3(Mesh mesh, uint vertexOffset, uint channelInfos)
        {
            Span<float> v = stackalloc float[3];
            VFXMeshFunctions.Sample(mesh, vertexOffset, channelInfos, v);
            return new Vector3(v[0], v[1], v[2]);
        }

        internal static Vector4 GetFloat4(Mesh mesh, uint vertexOffset, uint channelInfos)
        {
            Span<float> v = stackalloc float[4];
            VFXMeshFunctions.Sample(mesh, vertexOffset, channelInfos, v);
            return new Vector4(v[0], v[1], v[2], v[3]);
        }

        internal static Vector4 GetColor(Mesh mesh, uint vertexOffset, uint channelInfos)
        {
            Span<float> v = stackalloc float[4];
            VFXMeshFunctions.SampleColor(mesh, vertexOffset, channelInfos, v);
            return new Vector4(v[0], v[1], v[2], v[3]);
        }

        internal static uint GetIndexFormat(Mesh mesh) => VFXMeshFunctions.IndexFormat(mesh);

        internal static uint GetIndexCount(Mesh mesh) => VFXMeshFunctions.IndexCount(mesh);

        internal static uint GetIndex(Mesh mesh, uint index, uint indexFormat) => VFXMeshFunctions.Index(mesh, index, indexFormat);
    }

    /// <summary>
    /// Editor VFX Graph texture expression helpers (measured: tests/projects/vfxprof, vfx.expr.tex.*).
    /// </summary>
    internal partial class VFXExpressionTexture
    {
        public VFXExpressionTexture() { }

        internal static uint GetTextureFormat(Texture texture)
        {
            if (texture == null) return uint.MaxValue;
            if (texture is Texture2D t2d) return (uint)t2d.format;
            if (texture is Texture3D t3d) return (uint)t3d.format;
            if (texture is Cubemap cm) return (uint)cm.format;
            // Texture2DArray, CubemapArray, RenderTexture (UNorm/SNorm/Depth), and destroyed textures
            // return uint.MaxValue in Unity 6000.0 (measured: tests/projects/vfxprof vfx.expr.tex.extra).
            return uint.MaxValue;
        }
    }

    internal static partial class VisualEffectUtility
    {
        static bool s_RenderBounds;

        public static bool renderBounds
        {
            get => s_RenderBounds;
            set => s_RenderBounds = value;
        }

        static int ValidateExpression(VisualEffect effect, uint expressionIndex, VFXValueType expected, bool anyTexture = false)
        {
            UnityEngine.Object.ThrowIfNullArgument(effect, nameof(effect));
            var data = effect.Data;
            var values = effect.Values;
            if (data == null || values == null || expressionIndex >= (uint)data.ExpressionTypes.Length || data.ValueOffsets[expressionIndex] < 0)
                throw new ArgumentException($"Invalid expression index {expressionIndex}.", nameof(expressionIndex));
            var actual = data.ExpressionTypes[expressionIndex];
            bool ok = anyTexture ? VisualEffectCompiledData.IsTextureType(actual) : actual == expected;
            if (!ok)
                throw new ArgumentException($"Expression {expressionIndex} has type {actual}, expected {expected}.", nameof(expressionIndex));
            return (int)expressionIndex;
        }

        [Unbound.ImplementedIn(Compat.VfxResourceRestFamily)]
        public static bool GetExpressionBool(UnityEngine.VFX.VisualEffect effect, uint expressionIndex)
        {
            if (!Compat.VfxResourceRestMeasured) { Stubs.NotImplemented("UnityEditor.VFX.VisualEffectUtility.GetExpressionBool"); return default; }
            int idx = ValidateExpression(effect, expressionIndex, VFXValueType.Boolean);
            return effect.Values.GetWord(idx) != 0;
        }

        [Unbound.ImplementedIn(Compat.VfxResourceRestFamily)]
        public static int GetExpressionInt(UnityEngine.VFX.VisualEffect effect, uint expressionIndex)
        {
            if (!Compat.VfxResourceRestMeasured) { Stubs.NotImplemented("UnityEditor.VFX.VisualEffectUtility.GetExpressionInt"); return default; }
            int idx = ValidateExpression(effect, expressionIndex, VFXValueType.Int32);
            return unchecked((int)effect.Values.GetWord(idx));
        }

        [Unbound.ImplementedIn(Compat.VfxResourceRestFamily)]
        public static uint GetExpressionUInt(UnityEngine.VFX.VisualEffect effect, uint expressionIndex)
        {
            if (!Compat.VfxResourceRestMeasured) { Stubs.NotImplemented("UnityEditor.VFX.VisualEffectUtility.GetExpressionUInt"); return default; }
            int idx = ValidateExpression(effect, expressionIndex, VFXValueType.Uint32);
            return effect.Values.GetWord(idx);
        }

        [Unbound.ImplementedIn(Compat.VfxResourceRestFamily)]
        public static float GetExpressionFloat(UnityEngine.VFX.VisualEffect effect, uint expressionIndex)
        {
            if (!Compat.VfxResourceRestMeasured) { Stubs.NotImplemented("UnityEditor.VFX.VisualEffectUtility.GetExpressionFloat"); return default; }
            int idx = ValidateExpression(effect, expressionIndex, VFXValueType.Float);
            return effect.Values.GetFloat(idx);
        }

        [Unbound.ImplementedIn(Compat.VfxResourceRestFamily)]
        public static Vector2 GetExpressionVector2(UnityEngine.VFX.VisualEffect effect, uint expressionIndex)
        {
            if (!Compat.VfxResourceRestMeasured) { Stubs.NotImplemented("UnityEditor.VFX.VisualEffectUtility.GetExpressionVector2"); return default; }
            int idx = ValidateExpression(effect, expressionIndex, VFXValueType.Float2);
            return effect.Values.GetVector(idx, 2);
        }

        [Unbound.ImplementedIn(Compat.VfxResourceRestFamily)]
        public static Vector3 GetExpressionVector3(UnityEngine.VFX.VisualEffect effect, uint expressionIndex)
        {
            if (!Compat.VfxResourceRestMeasured) { Stubs.NotImplemented("UnityEditor.VFX.VisualEffectUtility.GetExpressionVector3"); return default; }
            int idx = ValidateExpression(effect, expressionIndex, VFXValueType.Float3);
            return effect.Values.GetVector(idx, 3);
        }

        [Unbound.ImplementedIn(Compat.VfxResourceRestFamily)]
        public static Vector4 GetExpressionVector4(UnityEngine.VFX.VisualEffect effect, uint expressionIndex)
        {
            if (!Compat.VfxResourceRestMeasured) { Stubs.NotImplemented("UnityEditor.VFX.VisualEffectUtility.GetExpressionVector4"); return default; }
            int idx = ValidateExpression(effect, expressionIndex, VFXValueType.Float4);
            return effect.Values.GetVector(idx, 4);
        }

        [Unbound.ImplementedIn(Compat.VfxResourceRestFamily)]
        public static Matrix4x4 GetExpressionMatrix4x4(UnityEngine.VFX.VisualEffect effect, uint expressionIndex)
        {
            if (!Compat.VfxResourceRestMeasured) { Stubs.NotImplemented("UnityEditor.VFX.VisualEffectUtility.GetExpressionMatrix4x4"); return default; }
            int idx = ValidateExpression(effect, expressionIndex, VFXValueType.Matrix4x4);
            return effect.Values.GetMatrix(idx);
        }

        [Unbound.ImplementedIn(Compat.VfxResourceRestFamily)]
        public static Texture GetExpressionTexture(UnityEngine.VFX.VisualEffect effect, uint expressionIndex)
        {
            if (!Compat.VfxResourceRestMeasured) { Stubs.NotImplemented("UnityEditor.VFX.VisualEffectUtility.GetExpressionTexture"); return default; }
            int idx = ValidateExpression(effect, expressionIndex, VFXValueType.Texture2D, anyTexture: true);
            return effect.Values.GetObject(idx) as Texture;
        }

        [Unbound.ImplementedIn(Compat.VfxResourceRestFamily)]
        public static Mesh GetExpressionMesh(UnityEngine.VFX.VisualEffect effect, uint expressionIndex)
        {
            if (!Compat.VfxResourceRestMeasured) { Stubs.NotImplemented("UnityEditor.VFX.VisualEffectUtility.GetExpressionMesh"); return default; }
            int idx = ValidateExpression(effect, expressionIndex, VFXValueType.Mesh);
            return effect.Values.GetObject(idx) as Mesh;
        }

        [Unbound.ImplementedIn(Compat.VfxResourceRestFamily)]
        public static AnimationCurve GetExpressionAnimationCurve(UnityEngine.VFX.VisualEffect effect, uint expressionIndex)
        {
            if (!Compat.VfxResourceRestMeasured) { Stubs.NotImplemented("UnityEditor.VFX.VisualEffectUtility.GetExpressionAnimationCurve"); return default; }
            int idx = ValidateExpression(effect, expressionIndex, VFXValueType.Curve);
            return VisualEffect.Copy(effect.Values.GetObject(idx) as AnimationCurve) ?? new AnimationCurve();
        }

        [Unbound.ImplementedIn(Compat.VfxResourceRestFamily)]
        public static Gradient GetExpressionGradient(UnityEngine.VFX.VisualEffect effect, uint expressionIndex)
        {
            if (!Compat.VfxResourceRestMeasured) { Stubs.NotImplemented("UnityEditor.VFX.VisualEffectUtility.GetExpressionGradient"); return default; }
            int idx = ValidateExpression(effect, expressionIndex, VFXValueType.ColorGradient);
            return VisualEffect.Copy(effect.Values.GetObject(idx) as Gradient) ?? new Gradient();
        }
    }
}

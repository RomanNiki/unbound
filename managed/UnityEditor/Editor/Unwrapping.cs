using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Unbound.Runtime;
using UnityEngine;

namespace UnityEditor
{
    /// <summary>Lightmap UV unwrapping parameters matching Unity 6000.0.71f1
    /// (<c>tests/projects/graphicscore2</c>).</summary>
    public unsafe partial struct UnwrapParam
    {
        public float angleError;
        public float areaError;
        public float hardAngle;
        public float packMargin;
        internal int recollectVertices;

        [Unbound.ImplementedIn(Compat.GraphicsCoreRestFamily)]
        public static void SetDefaults(out UnwrapParam param)
        {
            if (!Compat.GraphicsCoreRestMeasured)
            {
                param = default;
                Stubs.NotImplemented("UnityEditor.UnwrapParam.SetDefaults");
                return;
            }
            param = new UnwrapParam
            {
                angleError = 0.08f,
                areaError = 0.15f,
                hardAngle = 88f,
                packMargin = 4f / 1024f,
                recollectVertices = 0,
            };
        }
    }

    /// <summary>Lightmap UV unwrapping helpers matching Unity 6000.0.71f1
    /// (<c>tests/projects/graphicscore2</c>).</summary>
    public unsafe static partial class Unwrapping
    {
        [Unbound.ImplementedIn(Compat.GraphicsCoreRestFamily)]
        public static Vector2[] GeneratePerTriangleUV(Mesh src)
        {
            if (!Compat.GraphicsCoreRestMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Unwrapping.GeneratePerTriangleUV");
                return Array.Empty<Vector2>();
            }
            UnwrapParam.SetDefaults(out var settings);
            return GeneratePerTriangleUV(src, settings);
        }

        [Unbound.ImplementedIn(Compat.GraphicsCoreRestFamily)]
        public static Vector2[] GeneratePerTriangleUV(Mesh src, UnwrapParam settings)
        {
            if (!Compat.GraphicsCoreRestMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Unwrapping.GeneratePerTriangleUV");
                return Array.Empty<Vector2>();
            }
            if (src == null)
                throw new ArgumentNullException("src");

            using (Mesh.EngineReads())
            {
                src.EnsureModelLoaded();
                var positions = src.m_Vertices;
                if (positions == null || positions.Length == 0)
                    throw new UnityException("You can generate UVs only for meshes with vertices inited.");

                int triIndexCount = 0;
                for (int s = 0; s < src.m_SubMeshes.Count; s++)
                {
                    var sub = src.m_SubMeshes[s];
                    if (sub.Topology == MeshTopology.Triangles)
                        triIndexCount += (sub.Indices.Length / 3) * 3;
                }
                if (triIndexCount == 0)
                    throw new UnityException("You can generate UVs only for meshes with triangles.");

                var indices = new uint[triIndexCount];
                int write = 0;
                for (int s = 0; s < src.m_SubMeshes.Count; s++)
                {
                    var sub = src.m_SubMeshes[s];
                    if (sub.Topology != MeshTopology.Triangles) continue;
                    int usable = (sub.Indices.Length / 3) * 3;
                    int baseVertex = sub.BaseVertex;
                    for (int i = 0; i < usable; i++)
                    {
                        int idx = sub.Indices[i] + baseVertex;
                        if ((uint)idx >= (uint)positions.Length)
                            throw new UnityException($"Triangle index {idx} is out of range for mesh '{src.name}' with {positions.Length} vertices.");
                        indices[write++] = (uint)idx;
                    }
                }

                Vector2[] uv0 = null;
                var rawUv0 = src.m_UVs[0];
                if (rawUv0 != null && rawUv0.Length == positions.Length)
                {
                    uv0 = new Vector2[positions.Length];
                    for (int i = 0; i < positions.Length; i++)
                        uv0[i] = new Vector2(rawUv0[i].x, rawUv0[i].y);
                }

                var result = new Vector2[triIndexCount];
                var unwrapFn = Native.Api.UnwrapPerTriangleUv;
                if (!Native.IsReady || unwrapFn == null)
                {
                    Stubs.Ignored("UnityEditor.Unwrapping.GeneratePerTriangleUV", "native host unavailable");
                    return result;
                }

                NativeBuffer error = default;
                int status;
                fixed (Vector3* pPos = positions)
                fixed (uint* pIdx = indices)
                fixed (Vector2* pUv0 = uv0)
                fixed (Vector2* pOut = result)
                {
                    status = unwrapFn(
                        (float*)pPos,
                        positions.Length,
                        pIdx,
                        triIndexCount,
                        pUv0 != null ? (float*)pUv0 : null,
                        settings.angleError,
                        settings.areaError,
                        settings.hardAngle,
                        settings.packMargin,
                        (float*)pOut,
                        &error);
                }
                try
                {
                    if (status != 0)
                    {
                        string reason = error.Length == 0
                            ? "Unwrapping failed."
                            : System.Text.Encoding.UTF8.GetString(error.Data, (int)error.Length);
                        throw new UnityException(reason);
                    }
                    return result;
                }
                finally
                {
                    Native.Free(error);
                }
            }
        }

        [Unbound.ImplementedIn(Compat.GraphicsCoreRestFamily)]
        public static bool GenerateSecondaryUVSet(Mesh src)
        {
            if (!Compat.GraphicsCoreRestMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Unwrapping.GenerateSecondaryUVSet");
                return false;
            }
            return MeshUtility.SetPerTriangleUV2(src, GeneratePerTriangleUV(src));
        }

        [Unbound.ImplementedIn(Compat.GraphicsCoreRestFamily)]
        public static bool GenerateSecondaryUVSet(Mesh src, UnwrapParam settings)
        {
            if (!Compat.GraphicsCoreRestMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Unwrapping.GenerateSecondaryUVSet");
                return false;
            }
            return MeshUtility.SetPerTriangleUV2(src, GeneratePerTriangleUV(src, settings));
        }
    }
}

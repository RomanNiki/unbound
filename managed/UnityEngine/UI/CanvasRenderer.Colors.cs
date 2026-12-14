using System.Collections.Generic;
using Unbound.Runtime;

namespace UnityEngine
{
    public sealed partial class CanvasRenderer
    {
        Mesh m_PreparedMesh;
        internal int m_MeshVersion;
        int m_PreparedVersion = -1, m_TransparentVersion = -1;
        bool m_MeshAllTransparent;
        Color m_PreparedTint;
        bool m_PreparedLinear;
        static readonly int s_GammaProperty = Shader.PropertyToID("_UIVertexColorAlwaysGammaSpace");
        Matrix4x4 m_PreparedCanvasFromRenderer;

        /// <summary>Whether every vertex of the renderer's own mesh copy is fully transparent,
        /// cached per mesh version (the copy is only replaced in SetMesh / Clear).</summary>
        internal bool IsMeshAllTransparent()
        {
            if (m_TransparentVersion == m_MeshVersion) return m_MeshAllTransparent;
            m_TransparentVersion = m_MeshVersion;
            var mesh = m_Mesh;
            if (mesh.m_DeferredModel && !mesh.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.Color))
            {
                m_MeshAllTransparent = false;
                return false;
            }
            mesh.EnsureModelLoaded();
            var colors = mesh.m_Colors;
            if (colors == null || colors.Length == 0)
            {
                m_MeshAllTransparent = false;
                return false;
            }
            for (int i = 0; i < colors.Length; i++)
            {
                if (colors[i].a != 0)
                {
                    m_MeshAllTransparent = false;
                    return false;
                }
            }
            m_MeshAllTransparent = true;
            return true;
        }

        // Unity batches the renderer/group tint into byte vertex colors. Keeping the source
        // geometry intact lets flag, tint and alpha changes rebuild without repeated conversion.
        internal Mesh PrepareCanvasMesh(Color tint, bool convertToLinear, in Matrix4x4 canvasFromRenderer)
        {
            m_Mesh.EnsureModelLoaded();
            bool geometryChanged = m_PreparedMesh == null || m_PreparedVersion != m_MeshVersion || !m_PreparedCanvasFromRenderer.Equals(canvasFromRenderer);
            if (!geometryChanged && m_PreparedTint.Equals(tint) && m_PreparedLinear == convertToLinear)
                return m_PreparedMesh;
            if (m_PreparedMesh == null)
                using (ObjectRegistry.AsAssets())
                    m_PreparedMesh = new Mesh { name = "CanvasRenderer prepared colors", hideFlags = HideFlags.HideAndDontSave };
            if (geometryChanged)
            {
                m_PreparedMesh.CopyGeometryFrom(m_Mesh, reuseArrays: true);
                // Native batches into root Canvas coordinates, even across overrideSorting.
                // Transform the private snapshot, never the SetMesh source or retained geometry.
                var vertices = m_PreparedMesh.m_Vertices;
                for (int i = 0; i < vertices.Length; i++)
                    vertices[i] = canvasFromRenderer.MultiplyPoint3x4(m_Mesh.m_Vertices[i]);
                m_PreparedMesh.UpdateBounds();
                m_PreparedCanvasFromRenderer = canvasFromRenderer;
            }
            m_PreparedVersion = m_MeshVersion;
            m_PreparedTint = tint;
            m_PreparedLinear = convertToLinear;
            if (convertToLinear) tint = tint.linear;
            int count = m_Mesh.m_Vertices.Length;
            var source = m_Mesh.m_Colors;
            var colors = m_PreparedMesh.m_Colors;
            bool colorsChanged = geometryChanged || colors == null || colors.Length != count;
            if (colors == null || colors.Length != count) colors = new Color32[count];
            for (int i = 0; i < count; i++)
            {
                Color color = source != null && i < source.Length ? (Color)source[i] : Color.white;
                if (convertToLinear) color = color.linear;
                Color32 quantized = QuantizeCanvasColor(color * tint);
                if (!colorsChanged)
                {
                    Color32 prev = colors[i];
                    if (prev.r != quantized.r || prev.g != quantized.g || prev.b != quantized.b || prev.a != quantized.a)
                        colorsChanged = true;
                }
                colors[i] = quantized;
            }
            m_PreparedMesh.m_Colors = colors;
            if (colorsChanged) m_PreparedMesh.m_Dirty = true;
            return m_PreparedMesh;
        }

        static Color32 QuantizeCanvasColor(Color color) => VertexColors.Bytes(color);
    }
}

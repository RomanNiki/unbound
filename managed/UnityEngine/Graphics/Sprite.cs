using System;
using System.Collections.Generic;
using Unbound.Runtime;

namespace UnityEngine
{
    /// <summary>A region of a texture drawn as a quad (or a tight mesh), with a pivot and a scale
    /// (pixels per unit).</summary>
    [global::UnityEngine.@ExcludeFromPresetAttribute] [ClassId(213)]
    public sealed partial class Sprite : Object
    {
        sealed class SpriteState : Unbound.Runtime.ISharedAssetState
        {
            internal Texture2D m_Texture;
            internal Rect m_Rect;
            internal Vector2 m_Pivot;
            internal float m_PixelsPerUnit = 100f;
            internal Vector4 m_Border;
            internal SpriteMeshType m_MeshType = SpriteMeshType.Tight;
            internal uint m_Extrude;
            internal bool m_IsPolygon;
            internal Vector2[] m_Vertices;
            internal Vector2[] m_UV;
            internal ushort[] m_Triangles;
            internal Vector2[][] m_PhysicsShape;
            internal Rect? m_TextureRect;
            internal bool m_GeometryOverridden;
            internal Mesh m_Mesh;
            internal bool m_DrawnWithoutTexture;
            internal Mesh m_ShapeMesh;
            internal GeometryStorage m_ProfilerGeometryStorage;
            internal bool m_ProfilerHasAssetId;
            internal ushort m_ProfilerVertexChannels = DefaultVertexChannels;
            internal int m_ProfilerIndexSlots;
            internal int m_ProfilerBindPoseSlots;
            internal int m_ProfilerBoneSlots;
            internal int m_ProfilerPhysicsShapeSlots;
            internal int m_ProfilerPhysicsPointCount;
            internal int m_ProfilerSecondaryCount;
            internal long m_ProfilerSecondaryNameBytes;
            internal long m_ProfilerSharedGeometryBytes;
            internal (int Vertices, int Indices, int Stride) m_ProfilerCameraGeometry;
            internal SecondarySpriteTexture[] m_SecondaryTextures;
            internal (string Name, string Guid)[] m_SecondaryGuids;
            internal Dictionary<int, object> m_SecondaryProperties;
            internal (string Texture, long FileId)? m_AtlasBinding;
            internal (string Guid, long InternalId)? m_SerializedRenderDataKey;
            internal Rect? m_AtlasRect;
            internal SpritePackingMode m_PackingMode = SpritePackingMode.Tight;
            internal SpritePackingRotation m_PackingRotation;
            internal float m_AtlasScale = 1f;
            internal Texture2D m_SourceTexture;
            internal Vector2[][] m_FallbackOutline;
            internal (string Name, string Guid)[] m_OwnSecondaryGuids;
            internal SecondarySpriteTexture[] m_OwnSecondaryTextures;
            internal bool m_SecondaryBound;
            internal Vector2? m_SerializedTextureRectOffset;
            internal List<ScriptableObject> m_ScriptableObjects;
            internal UnityEngine.U2D.SpriteBone[] m_Bones = Array.Empty<UnityEngine.U2D.SpriteBone>();
            internal BoneWeight[] m_BoneWeights;
            internal Matrix4x4[] m_BindPoses = Array.Empty<Matrix4x4>();
            internal Vector3[] m_Normals;
            internal Vector4[] m_Tangents;
            internal Color32[] m_Colors;
            internal Vector2[][] m_TexCoords;
            internal AssetGuid m_SpriteID;
            internal UnityEngine.U2D.SpriteMeshData m_MeshData;
            internal bool m_TexCoordsWritten;

            internal SpriteState Clone() => (SpriteState)MemberwiseClone();
        }
        readonly SpriteState m_State;

        Sprite() : this(new SpriteState()) { }

        Sprite(SpriteState state) { m_State = state; }

        internal Texture2D m_Texture { get => m_State.m_Texture; set => m_State.m_Texture = value; }
        internal Rect m_Rect { get => m_State.m_Rect; set => m_State.m_Rect = value; }
        internal Vector2 m_Pivot { get => m_State.m_Pivot; set => m_State.m_Pivot = value; }          // pixels from the rect's bottom-left
        internal float m_PixelsPerUnit { get => m_State.m_PixelsPerUnit; set => m_State.m_PixelsPerUnit = value; }
        internal Vector4 m_Border { get => m_State.m_Border; set => m_State.m_Border = value; }         // left, bottom, right, top (pixels)
        internal SpriteMeshType m_MeshType { get => m_State.m_MeshType; set => m_State.m_MeshType = value; }
        internal uint m_Extrude { get => m_State.m_Extrude; set => m_State.m_Extrude = value; }
        /// <summary>Polygon sprite mode: its outline is its mesh's boundary.</summary>
        internal bool m_IsPolygon { get => m_State.m_IsPolygon; set => m_State.m_IsPolygon = value; }
        internal Vector2[] m_Vertices { get => m_State.m_Vertices; set => m_State.m_Vertices = value; }
        internal Vector2[] m_UV { get => m_State.m_UV; set => m_State.m_UV = value; }
        internal ushort[] m_Triangles { get => m_State.m_Triangles; set => m_State.m_Triangles = value; }
        /// <summary>The physics shapes in units from the pivot (made at import).</summary>
        internal Vector2[][] m_PhysicsShape { get => m_State.m_PhysicsShape; set => m_State.m_PhysicsShape = value; }
        /// <summary>The traced bounds of a Tight mesh in texture pixels (else the rect).</summary>
        internal Rect? m_TextureRect { get => m_State.m_TextureRect; set => m_State.m_TextureRect = value; }
        /// <summary>OverrideGeometry replaced the mesh: the bounds follow its vertices.</summary>
        bool m_GeometryOverridden { get => m_State.m_GeometryOverridden; set => m_State.m_GeometryOverridden = value; }
        internal Mesh m_Mesh { get => m_State.m_Mesh; set => m_State.m_Mesh = value; }
        /// <summary>Made without a texture (vector sprites): drawn with its material alone. A
        /// sprite whose texture is missing is not drawn (measured: tests/projects/svgsprites,
        /// tests/projects/spriteassets).</summary>
        internal bool m_DrawnWithoutTexture { get => m_State.m_DrawnWithoutTexture; set => m_State.m_DrawnWithoutTexture = value; }
        /// <summary>The geometry the particle Shape module samples (see ParticleShapeMesh).</summary>
        Mesh m_ShapeMesh { get => m_State.m_ShapeMesh; set => m_State.m_ShapeMesh = value; }
        internal const ushort DefaultVertexChannels =
            (1 << (int)Rendering.VertexAttribute.Position) | (1 << (int)Rendering.VertexAttribute.TexCoord0);
        const int InlineSecondaryNameBytes = 31;

        internal enum GeometryStorage : byte { Unmeasured, Created, Shared }
        GeometryStorage m_ProfilerGeometryStorage { get => m_State.m_ProfilerGeometryStorage; set => m_State.m_ProfilerGeometryStorage = value; }
        bool m_ProfilerHasAssetId { get => m_State.m_ProfilerHasAssetId; set => m_State.m_ProfilerHasAssetId = value; }
        internal ushort m_ProfilerVertexChannels { get => m_State.m_ProfilerVertexChannels; set => m_State.m_ProfilerVertexChannels = value; }
        internal int m_ProfilerIndexSlots { get => m_State.m_ProfilerIndexSlots; set => m_State.m_ProfilerIndexSlots = value; }
        internal int m_ProfilerBindPoseSlots { get => m_State.m_ProfilerBindPoseSlots; set => m_State.m_ProfilerBindPoseSlots = value; }
        internal int m_ProfilerBoneSlots { get => m_State.m_ProfilerBoneSlots; set => m_State.m_ProfilerBoneSlots = value; }
        int m_ProfilerPhysicsShapeSlots { get => m_State.m_ProfilerPhysicsShapeSlots; set => m_State.m_ProfilerPhysicsShapeSlots = value; }
        int m_ProfilerPhysicsPointCount { get => m_State.m_ProfilerPhysicsPointCount; set => m_State.m_ProfilerPhysicsPointCount = value; }
        int m_ProfilerSecondaryCount { get => m_State.m_ProfilerSecondaryCount; set => m_State.m_ProfilerSecondaryCount = value; }
        long m_ProfilerSecondaryNameBytes { get => m_State.m_ProfilerSecondaryNameBytes; set => m_State.m_ProfilerSecondaryNameBytes = value; }
        internal long m_ProfilerSharedGeometryBytes { get => m_State.m_ProfilerSharedGeometryBytes; set => m_State.m_ProfilerSharedGeometryBytes = value; }
        (int Vertices, int Indices, int Stride) m_ProfilerCameraGeometry { get => m_State.m_ProfilerCameraGeometry; set => m_State.m_ProfilerCameraGeometry = value; }
        internal GeometryStorage ProfilerGeometryStorage => m_ProfilerGeometryStorage;
        internal bool ProfilerHasAssetId => m_ProfilerHasAssetId || IsPersistentAsset;
        internal ushort ProfilerVertexChannels => m_ProfilerVertexChannels;
        internal int ProfilerVertexCount => m_Vertices.Length;
        internal int ProfilerIndexSlots => m_ProfilerIndexSlots;
        internal int ProfilerBindPoseSlots => m_ProfilerBindPoseSlots;
        internal int ProfilerBoneSlots => m_ProfilerBoneSlots;
        internal int ProfilerPhysicsShapeSlots => m_ProfilerPhysicsShapeSlots;
        internal int ProfilerPhysicsPointCount => m_ProfilerPhysicsPointCount;
        internal int ProfilerSecondaryCount => m_ProfilerSecondaryCount;
        internal long ProfilerSecondaryNameBytes => m_ProfilerSecondaryNameBytes;
        internal long ProfilerSharedGeometryBytes => m_ProfilerSharedGeometryBytes;
        internal (int Vertices, int Indices, int Stride) ProfilerCameraGeometry => m_ProfilerCameraGeometry;

        internal static void StreamStrides(ushort channels, out int stream0, out int stream1)
        {
            stream0 = 0;
            if ((channels & (1 << (int)Rendering.VertexAttribute.Position)) != 0) stream0 += 12;
            if ((channels & (1 << (int)Rendering.VertexAttribute.Normal)) != 0) stream0 += 12;
            if ((channels & (1 << (int)Rendering.VertexAttribute.Tangent)) != 0) stream0 += 16;

            stream1 = 0;
            if ((channels & (1 << (int)Rendering.VertexAttribute.Color)) != 0) stream1 += 4;
            for (int i = (int)Rendering.VertexAttribute.TexCoord0; i <= (int)Rendering.VertexAttribute.TexCoord7; i++)
                if ((channels & (1 << i)) != 0) stream1 += 8;
            if ((channels & ((1 << (int)Rendering.VertexAttribute.BlendWeight) | (1 << (int)Rendering.VertexAttribute.BlendIndices))) != 0)
                stream1 += 32;
        }

        internal static long SourceVertexPayloadBytes(long vertices, ushort channels)
        {
            if (vertices <= 0) return 0;
            StreamStrides(channels, out int stream0, out int stream1);
            if (stream0 > 0 && stream1 > 0)
                return ((vertices * stream0 + 15) & ~15L) + vertices * stream1;
            return vertices * (stream0 + stream1);
        }

        internal static int VertexStride(ushort channels)
        {
            StreamStrides(channels, out int stream0, out int stream1);
            return stream0 + stream1;
        }

        internal void RecordProfilerBones(int count)
        {
            if (m_ProfilerGeometryStorage != GeometryStorage.Unmeasured)
                m_ProfilerBoneSlots = Math.Max(m_ProfilerBoneSlots, count);
        }

        internal void ResetImportedProfilerStorage()
        {
            if (!Compat.SpriteGeometryMemoryMeasured)
            {
                m_ProfilerGeometryStorage = GeometryStorage.Unmeasured;
                return;
            }
            m_ProfilerGeometryStorage = GeometryStorage.Created;
            m_ProfilerSharedGeometryBytes = 0;
            m_ProfilerIndexSlots = m_Triangles.Length;
            m_ProfilerBindPoseSlots = m_BindPoses.Length;
            m_ProfilerBoneSlots = m_Bones.Length;
        }

        void SetProfilerPhysicsShapes(Vector2[][] shapes, bool preserveOuterSlots)
        {
            int count = shapes?.Length ?? 0;
            int points = 0;
            if (shapes != null)
                for (int i = 0; i < shapes.Length; i++)
                    if (shapes[i] != null) points += shapes[i].Length;
            m_ProfilerPhysicsShapeSlots = preserveOuterSlots ? Math.Max(m_ProfilerPhysicsShapeSlots, count) : count;
            m_ProfilerPhysicsPointCount = points;
        }

        static long ImportedSecondaryNameBytes((string Name, string Guid)[] textures)
        {
            if (textures == null) return 0;
            long total = 0;
            for (int i = 0; i < textures.Length; i++)
            {
                var name = textures[i].Name;
                if (string.IsNullOrEmpty(name)) continue;
                int bytes = System.Text.Encoding.UTF8.GetByteCount(name);
                if (bytes > InlineSecondaryNameBytes) total += 2L * (bytes + 1);
            }
            return total;
        }
        /// <summary>The secondary textures (an imported sprite's are loaded when first asked for).</summary>
        SecondarySpriteTexture[] m_SecondaryTextures { get => m_State.m_SecondaryTextures; set => m_State.m_SecondaryTextures = value; }
        (string Name, string Guid)[] m_SecondaryGuids { get => m_State.m_SecondaryGuids; set => m_State.m_SecondaryGuids = value; }
        System.Collections.Generic.Dictionary<int, object> m_SecondaryProperties { get => m_State.m_SecondaryProperties; set => m_State.m_SecondaryProperties = value; }
        /// <summary>The imported sprite's place in the Play-mode atlas set (its texture's GUID and
        /// file id), when a packed atlas holds it (see U2D/SpriteAtlasPacking.cs).</summary>
        internal (string Texture, long FileId)? m_AtlasBinding { get => m_State.m_AtlasBinding; set => m_State.m_AtlasBinding = value; }
        /// <summary>The sprite's serialized `m_RenderDataKey` (`(GUID, internalID)`) used to bind
        /// against AssetBundle `SpriteAtlas.m_RenderDataMap` entries.</summary>
        internal (string Guid, long InternalId)? m_SerializedRenderDataKey { get => m_State.m_SerializedRenderDataKey; set => m_State.m_SerializedRenderDataKey = value; }
        /// <summary>Drawn from a packed atlas's page: its texture rect there.</summary>
        Rect? m_AtlasRect { get => m_State.m_AtlasRect; set => m_State.m_AtlasRect = value; }
        /// <summary>Tight outside any atlas, whatever the mesh type (matches the Unity 6000.0.71f1
        /// Editor, tests/projects/toolapis spriteCreate, generated and PSD sprites).</summary>
        SpritePackingMode m_PackingMode { get => m_State.m_PackingMode; set => m_State.m_PackingMode = value; }
        SpritePackingRotation m_PackingRotation { get => m_State.m_PackingRotation; set => m_State.m_PackingRotation = value; }
        float m_AtlasScale { get => m_State.m_AtlasScale; set => m_State.m_AtlasScale = value; }

        /// <summary>A copy sharing the texture (what Instantiate and SpriteAtlas.GetSprite give).</summary>
        internal Object CloneObject()
        {
            var copy = new Sprite(m_State.Clone());
            copy.m_Mesh = null;
            // The copy builds its own data access view: writing through it must not change this one.
            copy.m_MeshData = null;
            // Its own scriptable object list (measured: adding to a copy leaves the original).
            if (m_ScriptableObjects != null) copy.m_ScriptableObjects = new List<ScriptableObject>(m_ScriptableObjects);
            copy.m_ProfilerHasAssetId = m_ProfilerHasAssetId || IsPersistentAsset;
            copy.m_ProfilerGeometryStorage = ProfilerGeometryStorage == GeometryStorage.Unmeasured
                ? GeometryStorage.Unmeasured : GeometryStorage.Created;
            if (copy.m_ProfilerGeometryStorage == GeometryStorage.Created)
            {
                copy.m_ProfilerSharedGeometryBytes = 0;
                copy.m_ProfilerIndexSlots = m_Triangles.Length;
                copy.m_ProfilerBindPoseSlots = m_BindPoses.Length;
                copy.m_ProfilerBoneSlots = m_Bones.Length;
                copy.SetProfilerPhysicsShapes(m_PhysicsShape, preserveOuterSlots: false);
                copy.m_ProfilerCameraGeometry = default;
                RetainSharedGeometry();
            }
            return copy;
        }

        public static Sprite Create(Texture2D texture, Rect rect, Vector2 pivot, [Internal.DefaultValue("100.0f")] float pixelsPerUnit,
            [Internal.DefaultValue("0")] uint extrude, [Internal.DefaultValue("SpriteMeshType.Tight")] SpriteMeshType meshType,
            [Internal.DefaultValue("Vector4.zero")] Vector4 border, [Internal.DefaultValue("false")] bool generateFallbackPhysicsShape)
        {
            if (texture == null) return null;
            if (rect.xMax > texture.width + 0.001f || rect.yMax > texture.height + 0.001f || rect.x < 0 || rect.y < 0)
            {
                Debug.LogError($"Could not create sprite ({rect.x}, {rect.y}, {rect.width}, {rect.height}) from a {texture.width}x{texture.height} texture.");
                return null;
            }
            if (pixelsPerUnit <= 0) pixelsPerUnit = 100f;
            var sprite = new Sprite
            {
                m_Texture = texture,
                m_Rect = rect,
                m_Pivot = new Vector2(pivot.x * rect.width, pivot.y * rect.height),
                m_PixelsPerUnit = pixelsPerUnit,
                m_Border = border,
                m_MeshType = meshType,
                m_Extrude = extrude,
                m_Name = texture.name,
                m_ProfilerGeometryStorage = Compat.SpriteGeometryMemoryMeasured
                    ? GeometryStorage.Created : GeometryStorage.Unmeasured,
            };
            sprite.BuildGeometry();
            // A Tight rect under 32 pixels on a side stays a quad: nothing to trace for its mesh.
            bool tight = meshType == SpriteMeshType.Tight && rect.width >= TightMinimumSide && rect.height >= TightMinimumSide;
            if (tight || generateFallbackPhysicsShape) sprite.Trace(tight, generateFallbackPhysicsShape);
            if (sprite.m_ProfilerGeometryStorage != GeometryStorage.Unmeasured)
            {
                sprite.m_ProfilerIndexSlots = sprite.m_Triangles.Length;
                sprite.SetProfilerPhysicsShapes(sprite.m_PhysicsShape, preserveOuterSlots: false);
            }
            return sprite;
        }

        /// <summary>A Tight sprite's rect needs this many pixels on both sides to get a traced mesh
        /// (`TIGHT_MINIMUM_SIDE` in crates/unbound-assets/src/sprite_mesh.rs; matches the Unity
        /// 6000.0.71f1 Editor, tests/projects/spriteoutlines).</summary>
        const float TightMinimumSide = 32f;

        /// <summary>The texture an imported sprite was made from (its page replaces m_Texture when an
        /// atlas packs it); null for sprites made otherwise.</summary>
        internal Texture2D m_SourceTexture { get => m_State.m_SourceTexture; set => m_State.m_SourceTexture = value; }
        /// <summary>The outline colliders take when the sprite has no physics shape, once traced
        /// from an imported texture's import.</summary>
        Vector2[][] m_FallbackOutline { get => m_State.m_FallbackOutline; set => m_State.m_FallbackOutline = value; }

        sealed class GeometryJson
        {
            public SpriteMeshJson Mesh { get; set; }
            public float[] TextureRect { get; set; }
            public float[][][] Physics { get; set; }
        }

        sealed class SpriteMeshJson
        {
            public float[][] Vertices { get; set; }
            public float[][] Uv { get; set; }
            public int[] Triangles { get; set; }
        }

        /// <summary>The texels a trace of <paramref name="rect"/> reads: an imported texture whose
        /// texels are still the import's by its GUID, else the texture's CPU texels within the rect
        /// (widened to whole texels): also those a script wrote but did not apply yet, and those of
        /// a texture made non-readable by Apply (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/spriteoutlines). Null without a texture (the sprite stays a quad).</summary>
        internal static Dictionary<string, object> TexelSource(Texture2D texture, Rect rect)
        {
            if (texture == null || !Native.IsReady) return null;
            if (texture.TexelsAsImported) return new Dictionary<string, object> { ["guid"] = texture.m_AssetGuid };
            int width = texture.width, height = texture.height;
            int x0 = Math.Clamp((int)MathF.Floor(rect.x), 0, width), y0 = Math.Clamp((int)MathF.Floor(rect.y), 0, height);
            int x1 = Math.Clamp((int)MathF.Ceiling(rect.x + rect.width), x0, width), y1 = Math.Clamp((int)MathF.Ceiling(rect.y + rect.height), y0, height);
            var texels = texture.EngineTexels32Window(x0, y0, x1 - x0, y1 - y0);
            var bytes = new byte[texels.Length * 4];
            for (int i = 0; i < texels.Length; i++)
            {
                bytes[i * 4] = texels[i].r; bytes[i * 4 + 1] = texels[i].g; bytes[i * 4 + 2] = texels[i].b; bytes[i * 4 + 3] = texels[i].a;
            }
            return new Dictionary<string, object>
            {
                ["rgba"] = Convert.ToBase64String(bytes), ["width"] = width, ["height"] = height,
                ["window"] = new[] { x0, y0, x1 - x0, y1 - y0 },
            };
        }

        /// <summary>Traces the texture as the importer does: the Tight mesh and the fallback
        /// physics shape (matches the Unity 6000.0.71f1 Editor's Sprite.Create,
        /// tests/projects/spriteoutlines).</summary>
        void Trace(bool tight, bool physics)
        {
            var request = TexelSource(m_Texture, m_Rect);
            if (request == null) return;
            var geometry = TraceRequest(request, tight, physics);
            if (geometry == null) return;
            if (tight && geometry.Mesh?.Triangles is { Length: > 0 } triangles)
            {
                m_Vertices = Array.ConvertAll(geometry.Mesh.Vertices, v => new Vector2(v[0], v[1]));
                m_UV = Array.ConvertAll(geometry.Mesh.Uv, v => new Vector2(v[0], v[1]));
                m_Triangles = Array.ConvertAll(triangles, i => (ushort)i);
                var t = geometry.TextureRect;
                m_TextureRect = new Rect(t[0], t[1], t[2], t[3]);
            }
            if (physics) m_PhysicsShape = Paths(geometry.Physics);
        }

        /// <summary>The pivot as a fraction of the rect (zero along an empty side).</summary>
        internal float[] NormalizedPivot() =>
            new[] { m_Rect.width > 0 ? m_Pivot.x / m_Rect.width : 0f, m_Rect.height > 0 ? m_Pivot.y / m_Rect.height : 0f };

        GeometryJson TraceRequest(Dictionary<string, object> request, bool tight, bool physics)
        {
            try
            {
                string reqJson = SerializeTraceRequest(request, m_Rect, NormalizedPivot(), m_PixelsPerUnit, m_Extrude, tight, physics);
                string respJson = Native.Call("sprite-geometry", reqJson);
                return ParseGeometryJson(respJson);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: the texture of sprite {m_Name} could not be traced: {e.Message}");
                return null;
            }
        }

        static string SerializeTraceRequest(
            Dictionary<string, object> source, Rect rect, float[] pivot, float pixelsPerUnit, uint extrude, bool tight, bool physics)
        {
            using var ms = new System.IO.MemoryStream();
            using (var w = new System.Text.Json.Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                if (source.TryGetValue("guid", out var guidObj) && guidObj is string guid)
                    w.WriteString("guid", guid);
                if (source.TryGetValue("rgba", out var rgbaObj) && rgbaObj is string rgba)
                    w.WriteString("rgba", rgba);
                if (source.TryGetValue("width", out var widthObj) && widthObj is int width)
                    w.WriteNumber("width", width);
                if (source.TryGetValue("height", out var heightObj) && heightObj is int height)
                    w.WriteNumber("height", height);
                if (source.TryGetValue("window", out var winObj) && winObj is int[] win)
                {
                    w.WriteStartArray("window");
                    for (int i = 0; i < win.Length; i++) w.WriteNumberValue(win[i]);
                    w.WriteEndArray();
                }
                w.WriteStartArray("rect");
                w.WriteNumberValue(rect.x);
                w.WriteNumberValue(rect.y);
                w.WriteNumberValue(rect.width);
                w.WriteNumberValue(rect.height);
                w.WriteEndArray();
                w.WriteStartArray("pivot");
                w.WriteNumberValue(pivot[0]);
                w.WriteNumberValue(pivot[1]);
                w.WriteEndArray();
                w.WriteNumber("pixelsPerUnit", pixelsPerUnit);
                w.WriteNumber("extrude", extrude);
                w.WriteBoolean("tight", tight);
                w.WriteBoolean("physics", physics);
                w.WriteEndObject();
            }
            return System.Text.Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }

        static GeometryJson ParseGeometryJson(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
            var res = new GeometryJson();
            if (root.TryGetProperty("mesh", out var meshEl) && meshEl.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                var mesh = new SpriteMeshJson();
                if (meshEl.TryGetProperty("vertices", out var vertsEl) && vertsEl.ValueKind == System.Text.Json.JsonValueKind.Array)
                    mesh.Vertices = ReadFloat2Array(vertsEl);
                if (meshEl.TryGetProperty("uv", out var uvEl) && uvEl.ValueKind == System.Text.Json.JsonValueKind.Array)
                    mesh.Uv = ReadFloat2Array(uvEl);
                if (meshEl.TryGetProperty("triangles", out var trisEl) && trisEl.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    var tris = new int[trisEl.GetArrayLength()];
                    int idx = 0;
                    foreach (var t in trisEl.EnumerateArray()) tris[idx++] = t.GetInt32();
                    mesh.Triangles = tris;
                }
                res.Mesh = mesh;
            }
            if (root.TryGetProperty("textureRect", out var trEl) && trEl.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                var tr = new float[trEl.GetArrayLength()];
                int idx = 0;
                foreach (var v in trEl.EnumerateArray()) tr[idx++] = v.GetSingle();
                res.TextureRect = tr;
            }
            if (root.TryGetProperty("physics", out var physEl) && physEl.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                var paths = new float[physEl.GetArrayLength()][][];
                int pi = 0;
                foreach (var pathEl in physEl.EnumerateArray())
                    paths[pi++] = ReadFloat2Array(pathEl);
                res.Physics = paths;
            }
            return res;
        }

        static float[][] ReadFloat2Array(System.Text.Json.JsonElement arrEl)
        {
            var result = new float[arrEl.GetArrayLength()][];
            int i = 0;
            foreach (var item in arrEl.EnumerateArray())
            {
                var pair = new float[item.GetArrayLength()];
                int j = 0;
                foreach (var n in item.EnumerateArray()) pair[j++] = n.GetSingle();
                result[i++] = pair;
            }
            return result;
        }

        static Vector2[][] Paths(float[][][] paths)
        {
            if (paths == null || paths.Length == 0) return null;
            return Array.ConvertAll(paths, p => Array.ConvertAll(p, v => new Vector2(v[0], v[1])));
        }

        /// <summary>How many collider outlines were traced (a trace reads the texture's texels).</summary>
        internal static int s_ColliderOutlineTraces;

        /// <summary>The outlines a PolygonCollider2D or a sprite tile's collider takes: the physics
        /// shape, else the outline traced as a generated physics shape would be (also for Full Rect
        /// sprites: matches the Unity 6000.0.71f1 Editor, tests/projects/spriteoutlines); empty when
        /// the texture cannot be traced.</summary>
        internal Vector2[][] ColliderOutline()
        {
            if (m_PhysicsShape is { Length: > 0 }) return m_PhysicsShape;
            var texture = m_SourceTexture ?? m_Texture;
            // Kept only while nothing rewrote the texels it was traced from.
            bool imported = texture != null && texture.TexelsAsImported;
            if (m_FallbackOutline != null && imported) return m_FallbackOutline;
            s_ColliderOutlineTraces++;
            var request = TexelSource(texture, m_Rect);
            var geometry = request == null ? null : TraceRequest(request, false, true);
            var outline = Paths(geometry?.Physics) ?? Array.Empty<Vector2[]>();
            m_FallbackOutline = imported ? outline : null;
            return outline;
        }

        public static Sprite Create(Texture2D texture, Rect rect, Vector2 pivot, float pixelsPerUnit, uint extrude, SpriteMeshType meshType,
            Vector4 border, bool generateFallbackPhysicsShape, SecondarySpriteTexture[] secondaryTextures)
        {
            var sprite = Create(texture, rect, pivot, pixelsPerUnit, extrude, meshType, border, generateFallbackPhysicsShape);
            if (sprite != null && secondaryTextures != null && secondaryTextures.Length > 0)
            {
                sprite.m_SecondaryTextures = (SecondarySpriteTexture[])secondaryTextures.Clone();
                sprite.m_ProfilerSecondaryCount = secondaryTextures.Length;
                sprite.m_ProfilerSecondaryNameBytes = 0;
            }
            return sprite;
        }

        public static Sprite Create(Texture2D texture, Rect rect, Vector2 pivot, float pixelsPerUnit, uint extrude, SpriteMeshType meshType, Vector4 border) =>
            Create(texture, rect, pivot, pixelsPerUnit, extrude, meshType, border, false);

        public static Sprite Create(Texture2D texture, Rect rect, Vector2 pivot, float pixelsPerUnit, uint extrude, SpriteMeshType meshType) =>
            Create(texture, rect, pivot, pixelsPerUnit, extrude, meshType, Vector4.zero, false);

        public static Sprite Create(Texture2D texture, Rect rect, Vector2 pivot, float pixelsPerUnit, uint extrude) =>
            Create(texture, rect, pivot, pixelsPerUnit, extrude, SpriteMeshType.Tight, Vector4.zero, false);

        public static Sprite Create(Texture2D texture, Rect rect, Vector2 pivot, float pixelsPerUnit) =>
            Create(texture, rect, pivot, pixelsPerUnit, 0, SpriteMeshType.Tight, Vector4.zero, false);

        public static Sprite Create(Texture2D texture, Rect rect, Vector2 pivot) =>
            Create(texture, rect, pivot, 100f, 0, SpriteMeshType.Tight, Vector4.zero, false);

        /// <summary>A Tight sprite with a rect, a normalized pivot and an optional texture but no
        /// geometry yet (OverrideGeometry gives it some), as the SVG importer makes its sprites.
        /// A pixels per unit of 0 or less keeps the sprite's default (Unbound's 100; unmeasured).</summary>
        internal static Sprite Create(Rect rect, Vector2 pivot, float pixelsToUnits, Texture2D texture) => new Sprite
        {
            m_Texture = texture,
            m_Rect = rect,
            m_Pivot = new Vector2(pivot.x * rect.width, pivot.y * rect.height),
            m_PixelsPerUnit = pixelsToUnits > 0 ? pixelsToUnits : 100f,
            m_MeshType = SpriteMeshType.Tight,
            m_DrawnWithoutTexture = texture == null,
            m_Vertices = Array.Empty<Vector2>(),
            m_UV = Array.Empty<Vector2>(),
            m_Triangles = Array.Empty<ushort>(),
        };

        internal static Sprite Create(Rect rect, Vector2 pivot, float pixelsToUnits) => Create(rect, pivot, pixelsToUnits, null);

        /// <summary>A sprite of an imported texture, from its import definition: the Tight mesh
        /// (vertices in units from the pivot, uvs, triangles; null for a quad), the texture rect
        /// and the physics shapes (units from the pivot) the importer made.</summary>
        internal static Sprite FromImport(Texture2D texture, string name, Rect rect, Vector2 normalizedPivot, Vector4 border, float pixelsPerUnit, int meshType,
            Vector2[] meshVertices, Vector2[] meshUv, ushort[] meshTriangles, Rect? textureRect, Vector2[][] physicsShape)
        {
            Sprite sprite;
            using (ObjectRegistry.AsAssets())
                sprite = new Sprite { IsPersistentAsset = true };
            sprite.m_Texture = texture;
            sprite.m_SourceTexture = texture;
            sprite.m_Name = name;
            sprite.m_Rect = rect;
            sprite.m_Pivot = new Vector2(normalizedPivot.x * rect.width, normalizedPivot.y * rect.height);
            sprite.m_Border = border;
            sprite.m_PixelsPerUnit = pixelsPerUnit > 0 ? pixelsPerUnit : 100f;
            sprite.m_MeshType = (SpriteMeshType)meshType;
            sprite.m_TextureRect = textureRect;
            sprite.m_PhysicsShape = physicsShape;
            if (meshVertices != null && meshVertices.Length > 0 && meshTriangles != null && meshTriangles.Length > 0)
            {
                sprite.m_Vertices = meshVertices;
                sprite.m_UV = meshUv;
                sprite.m_Triangles = meshTriangles;
            }
            else
                sprite.BuildGeometry();
            sprite.m_ProfilerHasAssetId = true;
            if (Compat.SpriteGeometryMemoryMeasured)
            {
                sprite.m_ProfilerGeometryStorage = GeometryStorage.Created;
                sprite.m_ProfilerIndexSlots = sprite.m_Triangles.Length;
                sprite.SetProfilerPhysicsShapes(sprite.m_PhysicsShape, preserveOuterSlots: false);
            }
            return sprite;
        }

        /// <summary>The rect's corners in units relative to the pivot.</summary>
        Vector2[] QuadCorners()
        {
            Vector2 ToVertex(Vector2 px) => new Vector2((px.x - m_Pivot.x) / m_PixelsPerUnit, (px.y - m_Pivot.y) / m_PixelsPerUnit);
            return new[]
            {
                ToVertex(new Vector2(0, m_Rect.height)), ToVertex(new Vector2(m_Rect.width, m_Rect.height)),
                ToVertex(new Vector2(0, 0)), ToVertex(new Vector2(m_Rect.width, 0)),
            };
        }

        /// <summary>Vertices in units relative to the pivot, uvs in the texture, two triangles per
        /// quad. (Tight meshes of imported sprites come from the importer; see FromImport.)</summary>
        void BuildGeometry()
        {
            float w = m_Texture != null ? m_Texture.width : 1f;
            float h = m_Texture != null ? m_Texture.height : 1f;
            Vector2 ToVertex(Vector2 px) => new Vector2((px.x - m_Pivot.x) / m_PixelsPerUnit, (px.y - m_Pivot.y) / m_PixelsPerUnit);
            Vector2 ToUv(Vector2 px) => new Vector2((m_Rect.x + px.x) / w, (m_Rect.y + px.y) / h);
            var corners = new[]
            {
                new Vector2(0, m_Rect.height), new Vector2(m_Rect.width, m_Rect.height),
                new Vector2(0, 0), new Vector2(m_Rect.width, 0),
            };
            m_Vertices = new Vector2[4];
            m_UV = new Vector2[4];
            for (int i = 0; i < 4; i++)
            {
                m_Vertices[i] = ToVertex(corners[i]);
                m_UV[i] = ToUv(corners[i]);
            }
            // The Editor's quad triangle order (measured: tests/projects/spriteimport).
            m_Triangles = new ushort[] { 0, 1, 2, 2, 1, 3 };
        }

        /// <summary>An imported sprite's secondary textures, by shader property name and texture GUID.</summary>
        internal void SetImportedSecondaryTextures((string Name, string Guid)[] textures)
        {
            m_SecondaryGuids = textures;
            m_ProfilerSecondaryCount = textures?.Length ?? 0;
            m_ProfilerSecondaryNameBytes = ImportedSecondaryNameBytes(textures);
        }

        /// <summary>Assigns secondary textures directly (e.g. from <c>TextureGenerator.GenerateTexture</c>),
        /// preserving entry order, duplicates and null textures and normalizing null names to <c>""</c>
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/urp2dprefabsecondary).</summary>
        internal void SetSecondaryTextures(SecondarySpriteTexture[] textures)
        {
            m_SecondaryGuids = null;
            m_OwnSecondaryTextures = null;
            m_OwnSecondaryGuids = null;
            m_SecondaryBound = false;
            m_SecondaryProperties = null;
            if (textures == null || textures.Length == 0)
            {
                m_SecondaryTextures = null;
                m_ProfilerSecondaryCount = 0;
                m_ProfilerSecondaryNameBytes = 0;
                return;
            }
            var copy = new SecondarySpriteTexture[textures.Length];
            for (int i = 0; i < textures.Length; i++)
                copy[i] = new SecondarySpriteTexture { name = textures[i].name ?? "", texture = textures[i].texture };
            m_SecondaryTextures = copy;
            m_ProfilerSecondaryCount = copy.Length;
            m_ProfilerSecondaryNameBytes = 0;
        }

        SecondarySpriteTexture[] SecondaryTextures
        {
            get
            {
                if (m_SecondaryTextures == null && m_SecondaryGuids != null)
                {
                    var list = new System.Collections.Generic.List<SecondarySpriteTexture>();
                    foreach (var (name, guid) in m_SecondaryGuids)
                        list.Add(new SecondarySpriteTexture { name = name, texture = AssetDatabaseRuntime.LoadMain(guid, typeof(Texture2D)) as Texture2D });
                    m_SecondaryTextures = list.ToArray();
                    m_SecondaryGuids = null;
                }
                return m_SecondaryTextures;
            }
        }

        public int GetSecondaryTextureCount() => SecondaryTextures?.Length ?? 0;

        public int GetSecondaryTextures(SecondarySpriteTexture[] secondaryTexture)
        {
            if (secondaryTexture == null) throw new ArgumentNullException(nameof(secondaryTexture));
            var own = SecondaryTextures;
            if (own == null) return 0;
            int n = Math.Min(own.Length, secondaryTexture.Length);
            Array.Copy(own, secondaryTexture, n);
            return n;
        }

        internal Texture2D GetSecondaryTexture(int index)
        {
            var own = SecondaryTextures;
            return own != null && index >= 0 && index < own.Length ? own[index].texture : null;
        }

        /// <summary>The secondary textures as per-draw properties (null when there are none): a
        /// sprite renderer binds them over its material and property block (measured:
        /// tests/projects/resources secondary_textures).</summary>
        internal System.Collections.Generic.Dictionary<int, object> SecondaryProperties()
        {
            var own = SecondaryTextures;
            if (own == null || own.Length == 0) return null;
            if (m_SecondaryProperties != null) return m_SecondaryProperties;
            m_SecondaryProperties = new System.Collections.Generic.Dictionary<int, object>();
            foreach (var t in own)
                if (!string.IsNullOrEmpty(t.name) && t.texture != null) m_SecondaryProperties[Shader.PropertyToID(t.name)] = t.texture;
            return m_SecondaryProperties;
        }

        public Bounds bounds
        {
            get
            {
                var min = new Vector2(float.MaxValue, float.MaxValue);
                var max = new Vector2(float.MinValue, float.MinValue);
                // The rect's, also for a Tight mesh (measured: tests/projects/spriteimport).
                foreach (var v in m_GeometryOverridden ? m_Vertices : QuadCorners())
                {
                    min = Vector2.Min(min, v);
                    max = Vector2.Max(max, v);
                }
                // 0.2 deep, as Unity reports sprite bounds.
                var b = new Bounds();
                b.SetMinMax(new Vector3(min.x, min.y, -0.1f), new Vector3(max.x, max.y, 0.1f));
                return b;
            }
        }

        public Rect rect => m_Rect;
        /// <summary>The rect, or a Tight mesh's traced bounds (measured: tests/projects/spriteimport);
        /// in a packed atlas its place on the page, also for tightly packed sprites (measured:
        /// tests/projects/spriteatlas).</summary>
        public Rect textureRect => m_AtlasRect ?? m_TextureRect ?? m_Rect;
        public Vector2 textureRectOffset => m_SerializedTextureRectOffset ?? (m_TextureRect is Rect t ? new Vector2(t.x - m_Rect.x, t.y - m_Rect.y) : Vector2.zero);
        public Texture2D texture => m_Texture;
        [Unbound.EditorFaithful("alpha-split textures are made for ETC1 Android builds only, never in the Editor")]
        public Texture2D associatedAlphaSplitTexture => null;
        public Vector2 pivot => m_Pivot;
        public float pixelsPerUnit => m_PixelsPerUnit;
        /// <summary>A variant atlas's scale for the clones it gives (measured: tests/projects/spriteatlas).</summary>
        public float spriteAtlasTextureScale => m_AtlasScale;
        public Vector4 border => m_Border;
        public bool packed => m_AtlasRect != null;
        public SpritePackingMode packingMode => m_PackingMode;
        public SpritePackingRotation packingRotation => m_PackingRotation;

        /// <summary>Draws the sprite from a packed atlas's page: its texture rect and UV transform
        /// (pixels per unit, offset) there, in a page of `uvSize` (a variant's scaled page keeps its
        /// master's rects and UVs, with its `scale`); the UVs follow, mirrored as the packer flipped
        /// the sprite (Unity 6000.0.71f1, tests/projects/spriteatlas). When <paramref name="reportAsPacked"/>
        /// is false (explicit V1 packing outside Play-mode packing modes, tests/projects/spriteatlaspack),
        /// the clone binds its texture to the packed page while `packed` remains false and
        /// `spriteAtlasTextureScale` remains 1.</summary>
        internal void BindAtlas(Texture2D page, Rect atlasRect, Vector4 uvTransform, SpritePackingMode mode, SpritePackingRotation rotation,
            Vector2 uvSize, float scale, bool reportAsPacked = true)
        {
            m_Texture = page;
            if (!reportAsPacked)
            {
                m_AtlasRect = null;
                m_AtlasScale = 1f;
                return;
            }
            m_AtlasRect = atlasRect;
            m_PackingMode = mode;
            m_PackingRotation = rotation;
            m_AtlasScale = scale;
            float w = uvSize.x, h = uvSize.y;
            var offset = textureRectOffset;
            // The mirror lines: the atlas rect's far edges from the sprite's pivot.
            float pivotX = m_Rect.width > 0 ? m_Pivot.x / m_Rect.width : 0f;
            float pivotY = m_Rect.height > 0 ? m_Pivot.y / m_Rect.height : 0f;
            float farX = uvTransform.y - m_Rect.width * pivotX + atlasRect.width + offset.x;
            float farY = uvTransform.w - m_Rect.height * pivotY + atlasRect.height + offset.y;
            float farU = farX / w, nearU = (farX - atlasRect.width) / w;
            float farV = farY / h, nearV = (farY - atlasRect.height) / h;
            bool flipX = rotation == SpritePackingRotation.FlipHorizontal || rotation == SpritePackingRotation.Rotate180;
            bool flipY = rotation == SpritePackingRotation.FlipVertical || rotation == SpritePackingRotation.Rotate180;
            m_UV = new Vector2[m_Vertices.Length];
            for (int i = 0; i < m_Vertices.Length; i++)
            {
                float u = (m_Vertices[i].x * uvTransform.x + uvTransform.y) / w;
                float v = (m_Vertices[i].y * uvTransform.z + uvTransform.w) / h;
                if (flipX) u = farU - u + nearU;
                if (flipY) v = farV - v + nearV;
                m_UV[i] = new Vector2(u, v);
            }
            m_Mesh = null;
            m_ShapeMesh = null;
        }

        /// <summary>The sprite's own secondary textures, kept when an atlas page's replace them.</summary>
        (string Name, string Guid)[] m_OwnSecondaryGuids { get => m_State.m_OwnSecondaryGuids; set => m_State.m_OwnSecondaryGuids = value; }
        SecondarySpriteTexture[] m_OwnSecondaryTextures { get => m_State.m_OwnSecondaryTextures; set => m_State.m_OwnSecondaryTextures = value; }
        bool m_SecondaryBound { get => m_State.m_SecondaryBound; set => m_State.m_SecondaryBound = value; }

        /// <summary>The sprite's secondary textures of the <paramref name="packed"/> properties
        /// replaced by its atlas page's secondary pages (<paramref name="pageOf"/>), the others its
        /// own; each bind starts again from its own, and none packed restores them. Textures the
        /// pages replace are not loaded.</summary>
        internal void BindAtlasSecondary(IReadOnlyList<string> packed, Func<string, Texture2D> pageOf)
        {
            if (!m_SecondaryBound)
            {
                if (packed.Count == 0) return;
                m_OwnSecondaryGuids = m_SecondaryGuids;
                m_OwnSecondaryTextures = m_SecondaryTextures;
                m_SecondaryBound = true;
            }
            m_SecondaryProperties = null;
            if (packed.Count == 0)
            {
                m_SecondaryTextures = m_OwnSecondaryTextures;
                m_SecondaryGuids = m_OwnSecondaryGuids;
                return;
            }
            int count = m_OwnSecondaryTextures?.Length ?? m_OwnSecondaryGuids?.Length ?? 0;
            if (count == 0)
            {
                // AssetBundle sprites packed into a SpriteAtlas store secondary textures only in
                // the atlas's `m_RenderDataMap` entry, with an empty own secondary array.
                var fromAtlas = new SecondarySpriteTexture[packed.Count];
                for (int i = 0; i < packed.Count; i++)
                    fromAtlas[i] = new SecondarySpriteTexture { name = packed[i], texture = pageOf(packed[i]) };
                m_SecondaryTextures = fromAtlas;
                m_SecondaryGuids = null;
                return;
            }
            var bound = new SecondarySpriteTexture[count];
            for (int i = 0; i < count; i++)
            {
                string name = m_OwnSecondaryTextures != null ? m_OwnSecondaryTextures[i].name : m_OwnSecondaryGuids[i].Name;
                Texture2D page = null;
                foreach (var property in packed)
                    if (property == name) { page = pageOf(name); break; }
                Texture2D texture = page;
                if (texture == null)
                    texture = m_OwnSecondaryTextures != null
                        ? m_OwnSecondaryTextures[i].texture
                        : AssetDatabaseRuntime.LoadMain(m_OwnSecondaryGuids[i].Guid, typeof(Texture2D)) as Texture2D;
                bound[i] = new SecondarySpriteTexture { name = name, texture = texture };
            }
            m_SecondaryTextures = bound;
            m_SecondaryGuids = null;
        }

        /// <summary>The texture size the sprite's rects are in: a variant atlas's scaled page keeps
        /// its master's rects (measured: tests/projects/spriteatlas).</summary>
        internal Vector2 RectSpace
        {
            get
            {
                var t = m_Texture;
                return t == null ? Vector2.one : new Vector2(t.width / m_AtlasScale, t.height / m_AtlasScale);
            }
        }

        /// <summary>The sprite's rect where it is drawn from: in a packed atlas, the rect placed as
        /// its texture rect is (the rect itself otherwise).</summary>
        internal Rect DrawnRect
        {
            get
            {
                if (m_AtlasRect is not Rect t) return m_Rect;
                var offset = textureRectOffset;
                return new Rect(t.x - offset.x, t.y - offset.y, m_Rect.width, m_Rect.height);
            }
        }

        /// <summary>Mirrors UVs within the drawn rect as the packer flipped the sprite (UVs made
        /// for the unflipped drawn rect, as sliced and tiled geometry makes them).</summary>
        internal void MirrorPackedUVs(Vector2[] uvs)
        {
            bool flipX = m_PackingRotation == SpritePackingRotation.FlipHorizontal || m_PackingRotation == SpritePackingRotation.Rotate180;
            bool flipY = m_PackingRotation == SpritePackingRotation.FlipVertical || m_PackingRotation == SpritePackingRotation.Rotate180;
            if (m_AtlasRect == null || !(flipX || flipY)) return;
            var r = DrawnRect;
            var space = RectSpace;
            float sumU = (2f * r.x + r.width) / space.x, sumV = (2f * r.y + r.height) / space.y;
            for (int i = 0; i < uvs.Length; i++)
            {
                if (flipX) uvs[i].x = sumU - uvs[i].x;
                if (flipY) uvs[i].y = sumV - uvs[i].y;
            }
        }

        /// <summary>A sprite of an atlas that binds late, before the atlas is registered: no texture
        /// (measured: tests/projects/spriteatlas).</summary>
        internal void UnbindTexture()
        {
            m_Texture = null;
            // Without a texture the UVs are zero (as for Sprites saved without one).
            m_UV = new Vector2[m_Vertices.Length];
            m_Mesh = null;
            m_ShapeMesh = null;
        }
        public Vector2[] vertices => (Vector2[])m_Vertices.Clone();
        public ushort[] triangles => (ushort[])m_Triangles.Clone();
        public Vector2[] uv => (Vector2[])m_UV.Clone();

        public int GetPhysicsShapeCount() => m_PhysicsShape?.Length ?? 0;

        public int GetPhysicsShapePointCount(int shapeIdx) => m_PhysicsShape != null && shapeIdx < m_PhysicsShape.Length ? m_PhysicsShape[shapeIdx].Length : 0;

        public int GetPhysicsShape(int shapeIdx, System.Collections.Generic.List<Vector2> physicsShape)
        {
            physicsShape.Clear();
            if (m_PhysicsShape == null || shapeIdx >= m_PhysicsShape.Length) return 0;
            physicsShape.AddRange(m_PhysicsShape[shapeIdx]);
            return physicsShape.Count;
        }

        /// <summary>Replaces the physics shape: points in rect space (Rect.zero to the rect's size,
        /// values outside it allowed), moved to units from the pivot (the 6000.0 Scripting API); no
        /// paths clear it (colliders then take the traced outline).</summary>
        public void OverridePhysicsShape(System.Collections.Generic.IList<Vector2[]> physicsShapes)
        {
            // Every path is checked before any replaces the shape (tests/projects/spriteoutlines).
            if (physicsShapes == null) throw new ArgumentNullException(nameof(physicsShapes));
            for (int i = 0; i < physicsShapes.Count; i++)
            {
                if (physicsShapes[i] == null) throw new ArgumentNullException("physicsShape", $"Physics Shape at {i} is null.");
                if (physicsShapes[i].Length < 3) throw new ArgumentException($"Physics Shape at {i} has less than 3 vertices ({physicsShapes[i].Length}).");
            }
            var shapes = new Vector2[physicsShapes.Count][];
            for (int i = 0; i < shapes.Length; i++)
                shapes[i] = Array.ConvertAll(physicsShapes[i], p => new Vector2((p.x - m_Pivot.x) / m_PixelsPerUnit, (p.y - m_Pivot.y) / m_PixelsPerUnit));
            m_PhysicsShape = shapes;
            if (m_ProfilerGeometryStorage != GeometryStorage.Unmeasured)
                SetProfilerPhysicsShapes(shapes, preserveOuterSlots: true);
        }

        public void OverrideGeometry(Vector2[] vertices, ushort[] triangles)
        {
            foreach (var vertex in vertices)
                if (vertex.x < 0f || vertex.y < 0f || vertex.x > m_Rect.width || vertex.y > m_Rect.height)
                {
                    Debug.LogError(FormattableString.Invariant($"Invalid vertex array. Some vertices are outside of the Sprite rectangle: ({m_Rect.width:F6}, {m_Rect.height:F6})."));
                    return;
                }
            if (ProfilerGeometryStorage != GeometryStorage.Unmeasured)
                RetainSharedGeometry();
            m_Vertices = new Vector2[vertices.Length];
            m_UV = new Vector2[vertices.Length];
            for (int i = 0; i < vertices.Length; i++)
            {
                // Overridden vertices are in pixels within the rect; without a texture the UVs
                // stay zero (measured: tests/projects/svgsprites, tests/projects/spriteassets).
                m_Vertices[i] = new Vector2((vertices[i].x - m_Pivot.x) / m_PixelsPerUnit, (vertices[i].y - m_Pivot.y) / m_PixelsPerUnit);
                if (m_Texture != null)
                    m_UV[i] = new Vector2((m_Rect.x + vertices[i].x) / m_Texture.width, (m_Rect.y + vertices[i].y) / m_Texture.height);
            }
            // The other per-vertex channels described the old vertices; they are dropped (Unbound's
            // choice, unmeasured: the SVG importer overrides only empty sprites).
            m_Normals = null;
            m_Tangents = null;
            m_Colors = null;
            m_BoneWeights = null;
            m_TexCoords = null;
            // A new data access view is made when next asked for. Freeing the old one releases its
            // safety handle: slices taken from it throw instead of reading freed memory.
            m_MeshData?.Free();
            m_MeshData = null;
            m_Triangles = (ushort[])triangles.Clone();
            if (ProfilerGeometryStorage != GeometryStorage.Unmeasured)
            {
                m_ProfilerVertexChannels = DefaultVertexChannels;
                m_ProfilerIndexSlots = Math.Max(m_ProfilerIndexSlots, m_Triangles.Length);
            }
            m_GeometryOverridden = true;
            m_Mesh = null;
            m_ShapeMesh = null;
        }

        internal static readonly Vector3 DefaultVertexNormal = new Vector3(0f, 0f, -1f);
        internal static readonly Vector4 DefaultVertexTangent = new Vector4(1f, 0f, 0f, -1f);

        /// <summary>The normal and tangent a sprite renderer gives every vertex: the sprite's own
        /// channel when it has one, else the sprite default — normal towards the camera and tangent
        /// along +x with negative handedness (measured: tests/projects/resources sprite.attributes).</summary>
        internal static void SpriteVertexFrames(Mesh mesh, int count, Vector3[] normals = null, Vector4[] tangents = null)
        {
            if (normals != null && normals.Length == count)
                mesh.normals = normals;
            else
            {
                var defaultNormals = new Vector3[count];
                Array.Fill(defaultNormals, DefaultVertexNormal);
                mesh.AdoptNormals(defaultNormals);
            }
            if (tangents != null && tangents.Length == count)
                mesh.tangents = tangents;
            else
            {
                var defaultTangents = new Vector4[count];
                Array.Fill(defaultTangents, DefaultVertexTangent);
                mesh.AdoptTangents(defaultTangents);
            }
        }

        /// <summary>A mesh of the sprite's geometry for the renderer (shared by every renderer of it).</summary>
        internal Mesh RenderMesh()
        {
            if (m_Mesh != null) return m_Mesh;
            var mesh = GeometryMesh("Sprite " + m_Name, colors: true);
            SpriteVertexFrames(mesh, mesh.m_Vertices.Length, m_Normals, m_Tangents);
            m_Mesh = mesh;
            return mesh;
        }

        /// <summary>The sprite's geometry as the particle Shape module's Sprite and SpriteRenderer
        /// shapes sample it: no normals (particles leave along +z) and no colours (6000.0.71f1,
        /// tests/projects/particlemeshshape sprite/*; a sprite with its own colour channel is
        /// unmeasured and also gives none). It is never drawn, so it is marked as sent:
        /// the shape's sampling tables stay built.</summary>
        internal Mesh ParticleShapeMesh()
        {
            if (m_ShapeMesh == null)
            {
                m_ShapeMesh = GeometryMesh("Sprite shape " + m_Name, colors: false);
                m_ShapeMesh.m_Dirty = false;
            }
            RetainSharedGeometry();
            return m_ShapeMesh;
        }

        internal void RetainSharedGeometry()
        {
            if (ProfilerGeometryStorage == GeometryStorage.Created)
            {
                m_ProfilerSharedGeometryBytes = MemorySizes.SpriteSharedGeometryOverhead(
                    m_Vertices.Length, m_ProfilerVertexChannels, m_Triangles.Length);
                m_ProfilerGeometryStorage = GeometryStorage.Shared;
            }
        }

        /// <summary>A visible Simple renderer or Sprite-mode mask retains its sprite's camera
        /// geometry even if no draw is issued (Unity 6000.0.71f1, tests/projects/spritememory).</summary>
        internal static void RetainVisibleGeometry(Renderer renderer)
        {
            Sprite sprite = renderer switch
            {
                SpriteRenderer { drawMode: SpriteDrawMode.Simple } draw => draw.sprite,
                SpriteMask { maskSource: SpriteMask.MaskSource.Sprite } mask => mask.sprite,
                _ => null,
            };
            if (sprite == null || sprite.ProfilerGeometryStorage == GeometryStorage.Unmeasured) return;
            sprite.RetainSharedGeometry();
            sprite.m_ProfilerCameraGeometry = (sprite.m_Vertices.Length, sprite.m_Triangles.Length,
                VertexStride(sprite.m_ProfilerVertexChannels));
        }

        /// <summary>A mesh of the sprite's vertices (units from the pivot), UVs (channel 0) and
        /// triangles; with `colors`, the sprite's vertex colours when it has them (a sprite renderer
        /// multiplies them in, as measured in tests/projects/spriteassets).</summary>
        Mesh GeometryMesh(string name, bool colors)
        {
            var mesh = new Mesh { name = name };
            var positions = new Vector3[m_Vertices.Length];
            for (int i = 0; i < positions.Length; i++) positions[i] = m_Vertices[i];
            mesh.vertices = positions;
            mesh.uv = m_UV;
            if (colors && m_Colors != null && m_Colors.Length == positions.Length) mesh.colors32 = m_Colors;
            if (m_TexCoords != null)
                for (int channel = 1; channel < m_TexCoords.Length; channel++)
                    if (m_TexCoords[channel] != null && m_TexCoords[channel].Length == positions.Length)
                        mesh.SetUVs(channel, m_TexCoords[channel]);
            var tris = new int[m_Triangles.Length];
            for (int i = 0; i < tris.Length; i++) tris[i] = m_Triangles[i];
            mesh.triangles = tris;
            return mesh;
        }
    }

    /// <summary>A texture a sprite brings besides its main one, bound to a shader property.</summary>
    [global::System.Serializable] public partial struct SecondarySpriteTexture
    {
        public string name;
        public Texture2D texture;
    }

    /// <summary>The sprite geometry functions UI code uses (UnityEngine.Sprites.DataUtility).</summary>
    namespace Sprites
    {
        public sealed partial class DataUtility
        {
            /// <summary>Without a texture the inner and outer UVs are the unit square (measured for a
            /// late-binding sprite before its atlas registers: tests/projects/spriteatlas).</summary>
            static readonly Vector4 s_NoTexture = new Vector4(0f, 0f, 1f, 1f);

            public static Vector4 GetInnerUV(Sprite sprite)
            {
                var t = sprite.texture;
                if (t == null) return s_NoTexture;
                var (w, h) = (sprite.RectSpace.x, sprite.RectSpace.y);
                var r = sprite.DrawnRect;
                var b = sprite.border;
                return new Vector4((r.x + b.x) / w, (r.y + b.y) / h, (r.xMax - b.z) / w, (r.yMax - b.w) / h);
            }

            /// <summary>The texture rect in its texture: a Tight sprite's trimmed rect, a packed
            /// sprite's place on its page (Unity 6000.0.71f1, tests/projects/spriteatlas).</summary>
            public static Vector4 GetOuterUV(Sprite sprite)
            {
                var t = sprite.texture;
                if (t == null) return s_NoTexture;
                var (w, h) = (sprite.RectSpace.x, sprite.RectSpace.y);
                var r = sprite.textureRect;
                return new Vector4(r.x / w, r.y / h, r.xMax / w, r.yMax / h);
            }

            /// <summary>The texture rect inset from the rect: left, bottom, right, top (Unity
            /// 6000.0.71f1, tests/projects/spriteatlas: a trimmed Tight sprite, packed or not).</summary>
            public static Vector4 GetPadding(Sprite sprite)
            {
                var r = sprite.rect;
                var t = sprite.textureRect;
                var offset = sprite.textureRectOffset;
                return new Vector4(offset.x, offset.y, r.width - t.width - offset.x, r.height - t.height - offset.y);
            }

            public static Vector2 GetMinSize(Sprite sprite) => new Vector2(sprite.border.x + sprite.border.z, sprite.border.y + sprite.border.w);
        }
    }
}

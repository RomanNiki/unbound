using System;
using System.Collections.Generic;
using System.Globalization;
using Unbound.Runtime;
using UnityEngine.U2D;

namespace UnityEngine
{
    public sealed partial class Sprite
    {
        // The authored offset is independent of the original rectangle, e.g. trimmed meshes.
        internal Vector2? m_SerializedTextureRectOffset { get => m_State.m_SerializedTextureRectOffset; set => m_State.m_SerializedTextureRectOffset = value; }

        internal static void ValidateSerialized(YNode body) => ReadSpriteData(body);

        /// <summary>A saved Sprite's data, read and checked before any of it is adopted.</summary>
        sealed class SavedSprite
        {
            internal Rect Rect, TextureRect;
            internal Vector2 Pivot, Offset;
            internal Vector4 Border, Transform;
            internal float Ppu;
            internal Vector2[] Vertices;
            internal ushort[] Triangles;
            internal SpriteRenderGeometry.Attributes Attributes;
            internal Vector2[][] Shapes;
            internal SpriteBone[] Bones;
            internal Matrix4x4[] BindPoses;
            /// <summary>Null: the Sprite was saved without a texture (one that was never an asset).</summary>
            internal ObjectRef Texture;
            internal (string Name, ObjectRef Texture)[] Secondary;
            internal int Settings;
            internal uint Extrude;
            internal bool IsPolygon;
            internal ObjectRef[] ScriptableObjects;
            internal (string Guid, long InternalId)? RenderDataKey;
            internal string[] AtlasTags;
            internal ObjectRef SpriteAtlas;
        }

        /// <summary>Parses a Unity `pair&lt;GUID, SInt64&gt;` (`m_RenderDataKey` / `m_RenderDataMap[*].first`)
        /// from either YAML scalar-key or binary `data[0..3]` struct form.</summary>
        internal static bool TryReadRenderDataKey(YNode node, out (string Guid, long InternalId) key)
        {
            key = default;
            if (node == null || node.Kind != YKind.Map) return false;
            var first = node.Get("first");
            var second = node.Get("second");
            if (first == null || second == null) return false;
            string guid = null;
            if (first.Kind == YKind.Scalar && !string.IsNullOrEmpty(first.Scalar))
            {
                guid = first.Scalar.Trim().ToLowerInvariant();
            }
            else if (first.Kind == YKind.Map)
            {
                var d0 = first.Get("data[0]");
                var d1 = first.Get("data[1]");
                var d2 = first.Get("data[2]");
                var d3 = first.Get("data[3]");
                if (d0 != null && d1 != null && d2 != null && d3 != null
                    && uint.TryParse(d0.Scalar, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint w0)
                    && uint.TryParse(d1.Scalar, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint w1)
                    && uint.TryParse(d2.Scalar, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint w2)
                    && uint.TryParse(d3.Scalar, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint w3))
                {
                    guid = string.Create(CultureInfo.InvariantCulture, $"{w0:x8}{w1:x8}{w2:x8}{w3:x8}");
                }
            }
            if (string.IsNullOrEmpty(guid)) return false;
            if (!long.TryParse(second.Scalar, NumberStyles.Integer, CultureInfo.InvariantCulture, out long internalId))
                return false;
            key = (guid, internalId);
            return true;
        }

        /// <summary>settingsRaw bits a saved Sprite's own render data has.</summary>
        const int MeshTypeSetting = 64, OwnTexCoordsSetting = 128;

        static SavedSprite ReadSpriteData(YNode body)
        {
            // Validate everything before adopting any data. ObjectGraphBuilder removes a failed
            // Sprite, including references already made to its placeholder; it never draws a quad.
            // A Sprite saved from a SpriteAtlas member keeps the atlas and its packed render data
            // (m_AtlasRD) beside its own; the Editor draws and reports it from m_RD, unpacked.
            if (body.Get("serializedVersion") != null)
            {
                int spriteVersion = Integer(body, "serializedVersion");
                if (spriteVersion != 1 && spriteVersion != 2)
                    throw new NotSupportedException($"Sprite serializedVersion {spriteVersion}, expected 1 or 2");
            }
            if (!string.IsNullOrEmpty(body.Str("m_AtlasName")))
                throw new NotSupportedException("legacy Sprite Packer atlas representations are not supported (the Unity 6000 Editor's Sprite Packer modes no longer pack sprites by tag)");
            // Earlier Editors saved no scriptable objects field.
            var scriptableObjects = body.Get("m_ScriptableObjects") != null
                ? Array.ConvertAll(Sequence(body, "m_ScriptableObjects"), o => o.AsRef()) : Array.Empty<ObjectRef>();
            var rd = Need(body, "m_RD");
            int rdVersion = Integer(rd, "serializedVersion");
            if (rdVersion != 2 && rdVersion != 3)
                throw new NotSupportedException($"Sprite serializedVersion {rdVersion}, expected 2 or 3");
            foreach (var key in rd.Keys)
                if (!RenderKeys.Contains(key) || (key == "m_SourceSkin" && rdVersion != 2))
                    throw new NotSupportedException($"unfamiliar Sprite render-data field `{key}`");
            // settingsRaw: bit 0 packed, bit 1 tight packing, bits 2-5 the packing rotation, bit 6
            // the mesh type, bit 7 the stored texture coordinates are the sprite's own (set through
            // SetVertexAttribute). m_RD of a saved Sprite is never packed: only its m_AtlasRD is, also
            // for split-alpha and downscaled variant atlases (measured, tests/projects/spriteassets).
            int settings = Integer(rd, "settingsRaw");
            if ((settings & ~(MeshTypeSetting | OwnTexCoordsSetting)) != 0)
                throw new NotSupportedException($"packed, rotated or unfamiliar Sprite settingsRaw {settings}: the Editor saves a Sprite's own render data unpacked");
            if (rd.Get("alphaTexture") != null && !Ref(rd, "alphaTexture").IsNull)
                throw new NotSupportedException("split alpha textures in a Sprite's own render data are not supported (the Editor keeps them in m_AtlasRD)");
            if (rd.Get("downscaleMultiplier") != null && Number(rd, "downscaleMultiplier") != 1f)
                throw new NotSupportedException("downscaled Sprite render data is not supported (the Editor keeps a variant atlas's scale in m_AtlasRD)");
            var rect = Rectangle(Need(body, "m_Rect"));
            var pivot = V2(Need(body, "m_Pivot"));
            var border = V4(Need(body, "m_Border"));
            float ppu = Number(body, "m_PixelsToUnits");
            if (ppu <= 0 || rect.width <= 0 || rect.height <= 0)
                throw new FormatException("Sprite rect and pixels per unit must be positive");
            var textureRect = Rectangle(Need(rd, "textureRect"));
            var offset = V2(Need(rd, "textureRectOffset"));
            var transform = V4(Need(rd, "uvTransform"));
            if (transform.x != ppu || transform.z != ppu)
                throw new NotSupportedException("unfamiliar Sprite UV scale");
            var vd = Need(rd, "m_VertexData");
            // Version 2 (earlier Editors) has the same layout.
            int vdVersion = Integer(vd, "serializedVersion");
            if (vdVersion != 2 && vdVersion != 3) throw new NotSupportedException($"Sprite vertex data serializedVersion {vdVersion}");
            foreach (var key in vd.Keys)
                if (key != "serializedVersion" && key != "m_VertexCount" && key != "m_Channels"
                    && key != "m_DataSize" && key != "_typelessdata")
                    throw new NotSupportedException($"unfamiliar Sprite vertex-data field `{key}`");
            int count = Integer(vd, "m_VertexCount");
            var channels = new List<(int Stream, int Offset, int Format, int Dimension)>();
            foreach (var channel in Sequence(vd, "m_Channels"))
                channels.Add((Integer(channel, "stream"), Integer(channel, "offset"), Integer(channel, "format"), Integer(channel, "dimension")));
            var data = Bytes(vd, "_typelessdata");
            if (data.Length != Integer(vd, "m_DataSize")) throw new FormatException("Sprite vertex byte count does not match m_DataSize");
            var attributes = SpriteRenderGeometry.SavedAttributes(count, data, channels);
            if (rdVersion == 2 && rd.Get("m_SourceSkin") != null)
            {
                var sourceSkin = Sequence(rd, "m_SourceSkin");
                if (sourceSkin.Length != 0)
                {
                    if (sourceSkin.Length != count)
                        throw new FormatException($"Sprite m_SourceSkin has {sourceSkin.Length} entries for {count} vertices");
                    if (attributes.Weights != null)
                        throw new NotSupportedException("Sprite v2 render data defines both vertex blend channels and m_SourceSkin");
                    attributes.Weights = SourceSkin(sourceSkin);
                }
            }
            var vertices = SpriteRenderGeometry.Positions(count, data, channels);
            var submeshes = Sequence(rd, "m_SubMeshes");
            if (submeshes.Length != 1) throw new NotSupportedException($"Sprite has {submeshes.Length} submeshes");
            var sub = submeshes[0];
            Version(sub, 2);
            if (Integer(sub, "topology") != 0 || Integer(sub, "baseVertex") != 0)
                throw new NotSupportedException("Sprite requires a triangle submesh with no base vertex");
            if (Integer(sub, "firstVertex") != 0 || Integer(sub, "vertexCount") != count)
                throw new NotSupportedException("Sprite submesh uses an unfamiliar vertex range");
            var triangles = SpriteRenderGeometry.Indices(Bytes(rd, "m_IndexBuffer"), Integer(sub, "firstByte"), Integer(sub, "indexCount"), count);
            var shapes = new List<Vector2[]>();
            if (body.Get("m_PhysicsShape") != null)
            {
                foreach (var shape in Sequence(body, "m_PhysicsShape"))
                {
                    if (shape.Kind != YKind.Seq) throw new FormatException("Sprite physics shape is not a sequence");
                    var points = new Vector2[shape.Count];
                    for (int i = 0; i < points.Length; i++) points[i] = V2(shape.Items[i]);
                    shapes.Add(points);
                }
            }
            // Earlier Editors saved no bones, bind poses, scriptable objects or secondary textures fields.
            var bones = body.Get("m_Bones") != null ? Bones(Sequence(body, "m_Bones")) : Array.Empty<SpriteBone>();
            var bindPoses = rd.Get("m_Bindpose") != null ? Array.ConvertAll(Sequence(rd, "m_Bindpose"), Matrix) : Array.Empty<Matrix4x4>();
            var secondary = rd.Get("secondaryTextures") != null
                ? Array.ConvertAll(Sequence(rd, "secondaryTextures"), t => (t.Str("name"), Ref(t, "texture")))
                : Array.Empty<(string, ObjectRef)>();
            (string Guid, long InternalId)? renderDataKey = TryReadRenderDataKey(body.Get("m_RenderDataKey"), out var parsedKey)
                ? parsedKey
                : null;
            string[] atlasTags = Array.Empty<string>();
            if (body.Get("m_AtlasTags") is YNode tagsNode && tagsNode.Kind == YKind.Seq && tagsNode.Count > 0)
            {
                var tagList = new List<string>(tagsNode.Count);
                foreach (var item in tagsNode.Items)
                    if (!string.IsNullOrEmpty(item?.Scalar)) tagList.Add(item.Scalar);
                if (tagList.Count > 0) atlasTags = tagList.ToArray();
            }
            var spriteAtlasRef = body.Get("m_SpriteAtlas") != null ? Ref(body, "m_SpriteAtlas") : default;
            return new SavedSprite
            {
                Rect = rect, Pivot = pivot, Border = border, Ppu = ppu, TextureRect = textureRect, Offset = offset,
                Transform = transform, Vertices = vertices, Triangles = triangles, Attributes = attributes,
                Shapes = shapes.ToArray(), Bones = bones, BindPoses = bindPoses, Texture = Ref(rd, "texture"),
                Secondary = secondary, Settings = settings,
                Extrude = body.Get("m_Extrude") != null ? checked((uint)Integer(body, "m_Extrude")) : 0u,
                IsPolygon = body.Get("m_IsPolygon") != null && Integer(body, "m_IsPolygon") != 0,
                ScriptableObjects = scriptableObjects,
                RenderDataKey = renderDataKey,
                AtlasTags = atlasTags,
                SpriteAtlas = spriteAtlasRef,
            };
        }

        internal void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            var data = ReadSpriteData(body);
            Texture2D texture = null;
            if (!data.Texture.IsNull)
            {
                texture = resolver.Resolve(data.Texture, typeof(Texture2D)) as Texture2D;
                if (texture == null)
                    throw new NotSupportedException($"Sprite texture {data.Texture} did not resolve to a Texture2D");
            }
            var rect = data.Rect;
            var textureRect = data.TextureRect;
            bool isAtlasBacked = texture == null && (data.RenderDataKey != null || !data.SpriteAtlas.IsNull || data.AtlasTags.Length > 0);
            if (!isAtlasBacked && (textureRect.width <= 0 || textureRect.height <= 0))
                throw new NotSupportedException("Sprite texture rectangle is empty");
            if (texture != null && (rect.x < 0 || rect.y < 0 || rect.xMax > texture.width || rect.yMax > texture.height
                || textureRect.x < 0 || textureRect.y < 0 || textureRect.xMax > texture.width || textureRect.yMax > texture.height))
                throw new NotSupportedException("Sprite rectangles lie outside the referenced texture");
            var secondary = new SecondarySpriteTexture[data.Secondary.Length];
            for (int i = 0; i < secondary.Length; i++)
            {
                var (name, reference) = data.Secondary[i];
                var t = reference.IsNull ? null : resolver.Resolve(reference, typeof(Texture2D)) as Texture2D;
                if (!reference.IsNull && t == null)
                    throw new NotSupportedException($"Sprite secondary texture {reference} did not resolve to a Texture2D");
                secondary[i] = new SecondarySpriteTexture { name = name, texture = t };
            }
            // The UVs map the positions through uvTransform into the texture, unless the stored ones
            // are the sprite's own (settingsRaw bit 7) or there is no texture: then they are the
            // stored ones, zero for an ordinary save (measured: tests/projects/spriteassets).
            var uv = data.Attributes.Uv;
            foreach (var stored in uv)
                if (!float.IsFinite(stored.x) || !float.IsFinite(stored.y)) throw new FormatException("Sprite UV is not finite");
            if (texture != null && (data.Settings & OwnTexCoordsSetting) == 0)
                for (int i = 0; i < uv.Length; i++)
                {
                    uv[i] = new Vector2((data.Vertices[i].x * data.Transform.x + data.Transform.y) / texture.width,
                        (data.Vertices[i].y * data.Transform.z + data.Transform.w) / texture.height);
                    if (!float.IsFinite(uv[i].x) || !float.IsFinite(uv[i].y)) throw new FormatException("Sprite UV is not finite");
                }
            m_Texture = texture;
            m_Rect = rect;
            m_Pivot = new Vector2(data.Pivot.x * rect.width, data.Pivot.y * rect.height);
            m_PixelsPerUnit = data.Ppu;
            m_Border = data.Border;
            m_MeshType = (SpriteMeshType)((data.Settings >> 6) & 1);
            m_Extrude = data.Extrude;
            m_IsPolygon = data.IsPolygon;
            m_TextureRect = textureRect;
            m_SerializedTextureRectOffset = data.Offset;
            m_Vertices = data.Vertices;
            m_UV = uv;
            m_Triangles = data.Triangles;
            m_PhysicsShape = data.Shapes;
            m_Bones = data.Bones;
            m_BindPoses = data.BindPoses;
            m_BoneWeights = data.Attributes.Weights;
            m_Normals = data.Attributes.Normals;
            m_Tangents = data.Attributes.Tangents;
            m_Colors = data.Attributes.Colors;
            m_TexCoords = data.Attributes.TexCoords;
            // A reference that resolves to no scriptable object reads as null.
            m_ScriptableObjects = data.ScriptableObjects.Length == 0 ? null : new List<ScriptableObject>(Array.ConvertAll(data.ScriptableObjects,
                o => o.IsNull ? null : resolver.Resolve(o, typeof(ScriptableObject)) as ScriptableObject));
            m_SecondaryTextures = secondary.Length != 0 ? secondary : null;
            m_SecondaryGuids = null;
            m_OwnSecondaryTextures = null;
            m_OwnSecondaryGuids = null;
            m_SecondaryBound = false;
            m_SecondaryProperties = null;
            m_SerializedRenderDataKey = data.RenderDataKey;
            m_MeshData = null;
            m_Mesh = null;

            // AssetBundle sprites packed into a SpriteAtlas store their page texture and atlas rect
            // in the SpriteAtlas's `m_RenderDataMap`: bind directly when `m_SpriteAtlas` is present
            // (deferring to `SpriteAtlas.ReadSerialized` if the referenced atlas has not yet
            // deserialized), otherwise register for late binding via `SpriteAtlasManager.atlasRequested`.
            if (texture == null && data.RenderDataKey is { } rdKey)
            {
                bool bound = false;
                bool pendingDirectAtlas = false;
                if (!data.SpriteAtlas.IsNull && resolver != null
                    && resolver.Resolve(data.SpriteAtlas, typeof(SpriteAtlas)) is SpriteAtlas directAtlas)
                {
                    if (directAtlas.HasSerializedRenderData)
                        bound = directAtlas.TryBindSerializedSprite(this, rdKey);
                    else
                        pendingDirectAtlas = true;
                }
                if (!bound && !pendingDirectAtlas && data.AtlasTags.Length > 0)
                    SpriteAtlasPacking.BindOrQueueSerializedSprite(this, rdKey, data.AtlasTags);
            }
        }

        static SpriteBone[] Bones(YNode[] items)
        {
            var bones = new SpriteBone[items.Length];
            for (int i = 0; i < bones.Length; i++)
            {
                var b = items[i];
                var position = Need(b, "position");
                var rotation = Need(b, "rotation");
                int parent = Integer(b, "parentId");
                bones[i] = new SpriteBone
                {
                    name = b.Str("name"),
                    guid = b.Str("guid"),
                    position = new Vector3(Number(position, "x"), Number(position, "y"), Number(position, "z")),
                    rotation = new Quaternion(Number(rotation, "x"), Number(rotation, "y"), Number(rotation, "z"), Number(rotation, "w")),
                    length = Number(b, "length"),
                    parentId = parent,
                    color = PackedColor(Need(b, "color")),
                };
            }
            return bones;
        }

        /// <summary>A ColorRGBA32 field: serializedVersion 2, rgba = r | g &lt;&lt; 8 | b &lt;&lt; 16 | a &lt;&lt; 24.</summary>
        static Color32 PackedColor(YNode node)
        {
            Version(node, 2);
            uint rgba = uint.Parse(Scalar(node, "rgba"), NumberStyles.Integer, CultureInfo.InvariantCulture);
            return new Color32((byte)rgba, (byte)(rgba >> 8), (byte)(rgba >> 16), (byte)(rgba >> 24));
        }

        static Matrix4x4 Matrix(YNode node)
        {
            var m = new Matrix4x4();
            for (int row = 0; row < 4; row++)
                for (int column = 0; column < 4; column++)
                    m[row, column] = Number(node, MatrixKeys[row * 4 + column]);
            return m;
        }

        static readonly string[] MatrixKeys =
        {
            "e00", "e01", "e02", "e03", "e10", "e11", "e12", "e13", "e20", "e21", "e22", "e23", "e30", "e31", "e32", "e33",
        };

        static BoneWeight[] SourceSkin(YNode[] items)
        {
            var weights = new BoneWeight[items.Length];
            for (int i = 0; i < items.Length; i++)
            {
                var w = items[i];
                weights[i] = new BoneWeight
                {
                    weight0 = Number(w, "weight[0]"),
                    weight1 = Number(w, "weight[1]"),
                    weight2 = Number(w, "weight[2]"),
                    weight3 = Number(w, "weight[3]"),
                    boneIndex0 = Integer(w, "boneIndex[0]"),
                    boneIndex1 = Integer(w, "boneIndex[1]"),
                    boneIndex2 = Integer(w, "boneIndex[2]"),
                    boneIndex3 = Integer(w, "boneIndex[3]"),
                };
            }
            return weights;
        }

        static readonly HashSet<string> RenderKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            "serializedVersion", "texture", "alphaTexture", "secondaryTextures", "m_SubMeshes", "m_IndexBuffer",
            "m_VertexData", "m_Bindpose", "m_SourceSkin", "textureRect", "textureRectOffset", "atlasRectOffset",
            "settingsRaw", "uvTransform", "downscaleMultiplier",
        };

        static YNode Need(YNode node, string key) => node?.Get(key) ?? throw new FormatException($"Sprite has no `{key}`");
        static string Scalar(YNode node, string key) => Need(node, key) is var n && n.Kind == YKind.Scalar
            ? n.AsString() : throw new FormatException($"Sprite `{key}` is not a scalar");
        static float Number(YNode node, string key)
        {
            float value = float.Parse(Scalar(node, key), NumberStyles.Float, CultureInfo.InvariantCulture);
            return float.IsFinite(value) ? value : throw new FormatException($"Sprite `{key}` is not finite");
        }
        static int Integer(YNode node, string key) => int.Parse(Scalar(node, key), NumberStyles.Integer, CultureInfo.InvariantCulture);
        static byte[] Bytes(YNode node, string key) => Need(node, key) is var n && n.Kind == YKind.Scalar
            ? (n.RawBytes ?? Convert.FromHexString(n.AsString()))
            : throw new FormatException($"Sprite `{key}` is not a scalar");
        static Vector2 V2(YNode node) => new Vector2(Number(node, "x"), Number(node, "y"));
        static Vector4 V4(YNode node) => new Vector4(Number(node, "x"), Number(node, "y"), Number(node, "z"), Number(node, "w"));
        static Rect Rectangle(YNode node)
        {
            Version(node, 2);
            return new Rect(Number(node, "x"), Number(node, "y"), Number(node, "width"), Number(node, "height"));
        }
        static ObjectRef Ref(YNode node, string key)
        {
            var reference = Need(node, key);
            long.Parse(Scalar(reference, "fileID"), NumberStyles.Integer, CultureInfo.InvariantCulture);
            return reference.AsRef();
        }
        static YNode[] Sequence(YNode node, string key) => Need(node, key) is var n && n.Kind == YKind.Seq
            ? n.Items : throw new FormatException($"Sprite `{key}` is not a sequence");
        static void Version(YNode node, int expected)
        {
            int actual = Integer(node, "serializedVersion");
            if (actual != expected) throw new NotSupportedException($"Sprite serializedVersion {actual}, expected {expected}");
        }
    }
}

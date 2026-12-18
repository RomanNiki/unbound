using System;
using System.Collections.Generic;
using System.Text.Json;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Unbound.Runtime
{
    /// <summary>The objects imported assets give: a texture and its sprites, ...</summary>
    internal static class AssetImporters
    {
        internal const long Texture2DFileId = 2800000;
        internal const long CubemapFileId = 8900000;
        internal const long Texture3DFileId = 11700000;
        internal const long Texture2DArrayFileId = 18700000;

        static AssetImporters()
        {
            AssetDatabaseRuntime.Importers["texture"] = ImportTexture;
            AssetDatabaseRuntime.Importers["audio"] = AudioClipImporter.Import;
            AssetDatabaseRuntime.Importers["text"] = ImportText;
            AssetDatabaseRuntime.Importers["video"] = ImportVideo;
            AssetDatabaseRuntime.Importers["shader"] = ImportShader;
            AssetDatabaseRuntime.Importers["compute"] = ComputeShaderImporter.Import;
            AssetDatabaseRuntime.Importers["raytrace"] = info =>
            {
                var shader = UnityEngine.Rendering.RayTracingShader.Create(System.IO.Path.GetFileNameWithoutExtension(info.Path));
                var file = new LoadedFile { MainObject = shader };
                file.Objects[Compat.RayTracingShaderFileId] = shader;
                return file;
            };
            AssetDatabaseRuntime.Importers["script"] = ImportScript;
            AssetDatabaseRuntime.Importers["scene"] = ImportScene;
            FontImporter.Register();
            Unbound.UIElements.UiImporters.Register();
            // Files Unity imports as DefaultAsset (unrecognized/unclaimed extensions, extensionless
            // files, .rsp/.modulecompilationtrigger, StreamingAssets/WebGLTemplates/WebPlayerTemplates,
            // precompiled plugins, and folders; matches the Unity 6000.0.71f1 Editor,
            // tests/projects/defaultasset).
            AssetDatabaseRuntime.Importers["unknown"] = ImportDefault;
            AssetDatabaseRuntime.Importers["plugin"] = ImportPlugin;
            AssetDatabaseRuntime.Importers["folder"] = ImportFolder;
        }

        internal const long TextAssetFileId = 4900000;
        internal const long ShaderFileId = 4800000;
        internal const long MonoScriptFileId = 11500000;
        internal const long VideoClipFileId = 32900000;

        /// <summary>A video file: its VideoClip (fileID 32900000), probed through ffprobe, its sRGB
        /// flag from the importer settings.</summary>
        static LoadedFile ImportVideo(AssetDatabaseRuntime.AssetInfo info)
        {
            var clip = UnityEngine.Video.VideoClip.Probe(info.File, info.Path, info.Guid);
            var file = new LoadedFile { MainObject = clip };
            file.Objects[VideoClipFileId] = clip;
            return file;
        }

        /// <summary>A text file: its TextAsset; a package.json (PackageManifestImporter) its
        /// PackageManifest at that class's file ID.</summary>
        static LoadedFile ImportText(AssetDatabaseRuntime.AssetInfo info)
        {
            TextAsset asset;
            string name = System.IO.Path.GetFileNameWithoutExtension(info.Path);
            long size = new System.IO.FileInfo(info.File).Length;
            bool manifest = !ProjectInfo.IsAndroidPlayer && EditorHooks.Current.ImporterOf(info.Path) == "PackageManifestImporter";
            // Every import starts with OnPreprocessAsset (Editor only).
            if (!ProjectInfo.IsAndroidPlayer)
                EditorHooks.Current.EnsureAssetPreprocessed(info.Path, "text", info.Guid);
            using (ObjectRegistry.AsAssets())
            {
                asset = manifest ? (TextAsset)EditorHooks.Current.CreatePackageManifest(info.File, name, size) : new TextAsset(info.File, name, size);
                asset.IsPersistentAsset = true;
                // Imported, so not editable (matches the Unity 6000.0.71f1 Editor, tests/projects/toolapis imported.text).
                asset.hideFlags = HideFlags.NotEditable;
            }
            var file = new LoadedFile { MainObject = asset };
            file.Objects[manifest ? SceneConstants.PackageManifestFileId : TextAssetFileId] = asset;
            return file;
        }

        /// <summary>A folder: its DefaultAsset, named after the full folder name (dots kept).</summary>
        static LoadedFile ImportFolder(AssetDatabaseRuntime.AssetInfo info) =>
            Placeholder(EditorHooks.Current.CreateDefaultAsset(System.IO.Path.GetFileName(info.Path.TrimEnd('/')), HideFlags.NotEditable));

        /// <summary>A DefaultImporter file: its DefaultAsset, named after the file without its last
        /// extension, with HideFlags.NotEditable (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/defaultasset).</summary>
        static LoadedFile ImportDefault(AssetDatabaseRuntime.AssetInfo info) =>
            Placeholder(EditorHooks.Current.CreateDefaultAsset(System.IO.Path.GetFileNameWithoutExtension(info.Path), HideFlags.NotEditable));

        /// <summary>A plug-in (file or folder): its DefaultAsset with HideFlags.None, named after it
        /// without its extension, except a managed assembly's, which has no name; a managed
        /// assembly's behaviour and scriptable object classes are script sub-assets beside it, at
        /// their classes' file IDs (matches the Unity 6000.0.71f1 Editor, tests/projects/defaultasset
        /// asset.plugin.* and dllScripts.*).</summary>
        static LoadedFile ImportPlugin(AssetDatabaseRuntime.AssetInfo info)
        {
            var scripts = GameDomain.PluginScriptAssets(info.Guid);
            bool managed = scripts != null || info.Managed;
            var file = Placeholder(EditorHooks.Current.CreateDefaultAsset(managed ? "" : System.IO.Path.GetFileNameWithoutExtension(info.Path.TrimEnd('/')), HideFlags.None));
            if (scripts != null)
                foreach (var (fileId, type) in scripts)
                {
                    var scriptObj = EditorHooks.Current.CreateMonoScriptForPluginClass(type, info.Guid, fileId);
                    if (scriptObj != null) file.Objects[fileId] = scriptObj;
                }
            // Measured with plug-ins the Editor loads; which scripts one it does not load has is not.
            file.ScriptsUnknown = scripts == null && info.Managed;
            return file;
        }

        /// <summary>A scene file as the Editor's asset database has it: a SceneAsset named after
        /// the file with HideFlags.NotEditable; its contents load through the scene manager.</summary>
        static LoadedFile ImportScene(AssetDatabaseRuntime.AssetInfo info) =>
            Placeholder(EditorHooks.Current.CreateSceneAsset(System.IO.Path.GetFileNameWithoutExtension(info.Path), HideFlags.NotEditable));

        /// <summary>A file of one object standing in for the asset, at the file ID such objects have.</summary>
        static LoadedFile Placeholder(UnityEngine.Object main)
        {
            var file = new LoadedFile { MainObject = main };
            if (main != null) file.Objects[SceneConstants.DefaultAssetFileId] = main;
            return file;
        }

        static LoadedFile ImportScript(AssetDatabaseRuntime.AssetInfo info)
        {
            var script = EditorHooks.Current.CreateMonoScript(info.File, System.IO.Path.GetFileNameWithoutExtension(info.Path), new System.IO.FileInfo(info.File).Length, info.Guid, MonoScriptFileId);
            var file = new LoadedFile { MainObject = script };
            if (script != null) file.Objects[MonoScriptFileId] = script;
            return file;
        }

        /// <summary>A project shader: its declared name, queue and properties (the renderer reads its
        /// render states from the source itself). The queue kept here is the source's first `Queue`
        /// text, the fallback <see cref="Shader.renderQueue"/> answers while the selected
        /// SubShader's declared tag is not known.</summary>
        static LoadedFile ImportShader(AssetDatabaseRuntime.AssetInfo info)
        {
            if (!ProjectInfo.IsAndroidPlayer && Compat.AssetPostprocessorParityMeasured)
                EditorHooks.Current.EnsureAssetPreprocessed(info.Path, "shader", info.Guid);
            Shader shader;
            using (ObjectRegistry.AsAssets())
                shader = Shader.Create("", 2000);
            ApplyShaderImport(shader, info);
            shader.IsPersistentAsset = true;
            Shader.Register(shader);
            var file = new LoadedFile { MainObject = shader };
            file.Objects[ShaderFileId] = shader;
            if (info.Path.EndsWith(".shadergraph", StringComparison.OrdinalIgnoreCase))
                file.Objects[-6465566751694194690] = shader;
            return file;
        }

        static void ApplyShaderImport(Shader shader, AssetDatabaseRuntime.AssetInfo info)
        {
            var bytes = System.IO.File.ReadAllBytes(info.File);
            var source = new System.IO.StreamReader(new System.IO.MemoryStream(bytes), System.Text.Encoding.UTF8, true).ReadToEnd();
            var declared = ShaderLab.Name(source);
            var name = declared ?? System.IO.Path.GetFileNameWithoutExtension(info.Path);
            if (info.Path.EndsWith(".shadergraph", StringComparison.OrdinalIgnoreCase) && declared == null)
            {
                if (!name.Contains('/'))
                    name = "Shader Graphs/" + name;
                source = ShaderLab.SynthesizeFromShaderGraph(name, source);
                declared = name;
            }
            shader.m_Name = name;
            shader.m_RenderQueue = ShaderLab.Queue(source);
            shader.m_PassState = ShaderLab.ParsePassState(source);
            // The renderer knows a project shader by its content key: each file draws its own
            // source when several declare one name (tests/projects/shadernames).
            shader.m_SourceKey = declared != null ? Shader.ContentKey(declared, bytes) : null;
            shader.m_AssetFile = info.File;
            shader.m_Properties.Clear();
            shader.m_Properties.AddRange(ShaderLab.Properties(source, out bool layoutKnown));
            shader.m_CustomEditor = null;
            shader.m_PipelineEditors.Clear();
            ShaderLab.Editors(source, shader);
            shader.m_Fallback = ShaderLab.Fallback(source);
            shader.m_FallbackParsed = true;
            shader.m_DefaultTextures.Clear();
            shader.m_NonModifiableTextures.Clear();
            shader.m_ImporterTextures = ImporterTextures(info);
            shader.m_QueueFromSource = false;
            shader.ResetCachedMessages();
            shader.PropertiesChanged(layoutKnown && declared != null);
        }

        internal static bool ReloadShader(Shader shader, string guid)
        {
            if (!AssetDatabaseRuntime.TryInfo(guid, out var info)) return false;
            if (info == null || string.IsNullOrEmpty(info.File) || !System.IO.File.Exists(info.File)) return false;
            var oldName = shader.m_Name;
            ApplyShaderImport(shader, info);
            shader.ResetRuntimeState();
            shader.SetHideFlagsQuietly(HideFlags.None);
            if (!string.Equals(oldName, shader.m_Name, StringComparison.Ordinal))
                Shader.Register(shader);
            return true;
        }

        /// <summary>The textures a shader's .meta gives its materials: the ShaderImporter's
        /// defaultTextures (new materials start with them) and nonModifiableTextures (every
        /// material has them), each a list of one-entry maps from a property name to a texture.</summary>
        static List<(string, ObjectRef, bool)> ImporterTextures(AssetDatabaseRuntime.AssetInfo info)
        {
            List<YDocument> docs;
            try { docs = Native.LoadDocuments("meta:" + info.Guid); }
            catch (InvalidOperationException) { return null; }
            if (docs.Count == 0 || docs[0].TypeName != "ShaderImporter") return null;
            List<(string, ObjectRef, bool)> textures = null;
            foreach (var (key, nonModifiable) in new[] { ("defaultTextures", false), ("nonModifiableTextures", true) })
                foreach (var entry in docs[0].Body.Get(key)?.Seq() ?? Array.Empty<YNode>())
                {
                    if (entry.Kind != YKind.Map) continue;
                    for (int i = 0; i < entry.Keys.Length; i++)
                    {
                        var reference = entry.Values[i].AsRef();
                        if (!reference.IsNull && reference.Guid != null) (textures ??= new List<(string, ObjectRef, bool)>()).Add((entry.Keys[i], reference, nonModifiable));
                    }
                }
            return textures;
        }

        internal static void EnsureRegistered() { }

        sealed class SpriteJson
        {
            public long FileId { get; set; }
            public string Name { get; set; }
            /// <summary>The .meta's spriteID (the GUID of the sprite's Sprite Editor rect).</summary>
            public string SpriteId { get; set; }
            public float[] Rect { get; set; }
            public float[] Pivot { get; set; }
            public float[] Border { get; set; }
            public float PixelsPerUnit { get; set; }
            public int MeshType { get; set; }
            /// <summary>Polygon sprite mode.</summary>
            public bool Polygon { get; set; }
            public MeshJson Mesh { get; set; }
            public float[] TextureRectBounds { get; set; }
            public float[][][] Physics { get; set; }
            public float[][] Vertices { get; set; }
            public int[] Indices { get; set; }
            public List<WeightJson> Weights { get; set; }
            public List<BoneJson> Bones { get; set; }
            public List<SecondaryJson> SecondaryTextures { get; set; }
        }

        sealed class MeshJson
        {
            public float[][] Vertices { get; set; }
            public float[][] Uv { get; set; }
            public int[] Triangles { get; set; }
        }

        sealed class SecondaryJson
        {
            public string Name { get; set; }
            public string Guid { get; set; }
        }

        sealed class WeightJson
        {
            public float[] Weights { get; set; }
            public int[] Bones { get; set; }
        }

        sealed class BoneJson
        {
            public string Name { get; set; }
            public string Guid { get; set; }
            public float[] Position { get; set; }
            public float[] Rotation { get; set; }
            public float Length { get; set; }
            public int ParentId { get; set; }
            public uint Color { get; set; }
        }

        /// <summary>The authored mesh and skin of an imported sprite, when it has them.</summary>
        static void ImportSkin(Sprite sprite, SpriteJson s)
        {
            var vertices = s.Vertices == null ? null : Array.ConvertAll(s.Vertices, v => new Vector2(v[0], v[1]));
            var triangles = s.Indices == null ? null : Array.ConvertAll(s.Indices, i => (ushort)i);
            var weights = s.Weights == null || s.Weights.Count == 0 ? null : s.Weights.ConvertAll(w => new BoneWeight
            {
                weight0 = w.Weights[0], weight1 = w.Weights[1], weight2 = w.Weights[2], weight3 = w.Weights[3],
                boneIndex0 = w.Bones[0], boneIndex1 = w.Bones[1], boneIndex2 = w.Bones[2], boneIndex3 = w.Bones[3],
            }).ToArray();
            var bones = s.Bones == null ? null : s.Bones.ConvertAll(b => new UnityEngine.U2D.SpriteBone
            {
                name = b.Name,
                guid = b.Guid,
                position = new Vector3(b.Position[0], b.Position[1], b.Position[2]),
                rotation = new Quaternion(b.Rotation[0], b.Rotation[1], b.Rotation[2], b.Rotation[3]),
                length = b.Length,
                parentId = b.ParentId,
                color = new Color32((byte)b.Color, (byte)(b.Color >> 8), (byte)(b.Color >> 16), (byte)(b.Color >> 24)),
            }).ToArray();
            sprite.SetImportedMesh(vertices, triangles, weights, bones);
        }

        sealed class SpritesJson
        {
            public string Name { get; set; }
            public List<SpriteJson> Sprites { get; set; }
        }

        static readonly JsonSerializerOptions s_Json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        internal static string TextureImportFailureMessage(int status) =>
            status == Native.ImportTextureGitLfsPointer
                ? "file is an unpulled Git LFS pointer (run 'git lfs pull')"
                : "the texture could not be imported";

        static LoadedFile ImportTexture(AssetDatabaseRuntime.AssetInfo info)
        {
            var name = System.IO.Path.GetFileNameWithoutExtension(info.Path);
            if (!ProjectInfo.IsStandalonePlayer)
                EditorHooks.Current.EnsureAssetPreprocessed(info.Path, "texture", info.Guid);
            // Imported again in place: under the loaded texture's handle.
            ulong handle = AssetDatabaseRuntime.TextureImportHandle(info.Guid);
            int importStatus = Native.ImportTextureStatus(handle, info.Guid, out var imported);
            if (importStatus != 0)
                throw new InvalidOperationException(TextureImportFailureMessage(importStatus));
            Texture made = null;
            var sprites = new List<Sprite>();
            try { return MakeTexture(info, name, handle, imported, ref made, sprites); }
            catch when (made != null && AssetDatabaseRuntime.LentTextureHandle(info.Guid, handle))
            {
                // A failed import gives the loaded texture's handle back: destroying what it made
                // does not release it.
                made.m_NativeHandle = 0;
                foreach (var sprite in sprites) Object.DestroyImmediate(sprite, true);
                Object.DestroyImmediate(made, true);
                throw;
            }
        }

        /// <summary>The objects of a texture file's import under <paramref name="handle"/>
        /// (<paramref name="made"/> and <paramref name="sprites"/> hold them as they are made).</summary>
        static LoadedFile MakeTexture(AssetDatabaseRuntime.AssetInfo info, string name, ulong handle, in ImportedTextureInfo imported, ref Texture made, List<Sprite> sprites)
        {
            if (imported.Dimension == 4)
            {
                var cube = Cubemap.FromImport(handle, info.Guid, name, imported);
                made = cube;
                var cubeFile = new LoadedFile { MainObject = cube };
                cubeFile.Objects[CubemapFileId] = cube;
                if (!ProjectInfo.IsStandalonePlayer)
                    EditorHooks.Current.PostprocessCubemap(info.Path, cube);
                return cubeFile;
            }
            if (imported.Dimension == 5 || imported.Dimension == 3)
            {
                // The Texture2DArray and Texture3D shapes: one object of the shape's class.
                Texture layered = imported.Dimension == 5
                    ? Texture2DArray.FromImport(handle, info.Guid, name, imported)
                    : Texture3D.FromImport(handle, info.Guid, name, imported);
                made = layered;
                var layeredFile = new LoadedFile { MainObject = layered };
                layeredFile.Objects[imported.Dimension == 5 ? Texture2DArrayFileId : Texture3DFileId] = layered;
                if (layered is Texture2DArray array)
                    EditorHooks.Current.PostprocessTexture2DArray(info.Path, array);
                else if (layered is Texture3D volume)
                    EditorHooks.Current.PostprocessTexture3D(info.Path, volume);
                return layeredFile;
            }
            var texture = Texture2D.FromImport(handle, info.Guid, name, imported);
            made = texture;
            var file = new LoadedFile { MainObject = texture };
            file.Objects[Texture2DFileId] = texture;
            if (imported.SpriteCount > 0)
                foreach (var (fileId, sprite) in ImportedSprites(texture, info.Guid, name))
                {
                    file.Objects[fileId] = sprite;
                    sprites.Add(sprite);
                    // The binding is Play mode's even where the texture's import is an earlier one.
                    using (Unbound.Runtime.Log.PlayModeStep())
                        UnityEngine.U2D.SpriteAtlasPacking.Apply(sprite, info.Guid, fileId);
                }
            if (!ProjectInfo.IsStandalonePlayer)
                EditorHooks.Current.PostprocessTexture(info.Path, texture, sprites.ToArray());
            return file;
        }

        /// <summary>The sprites the native import made for a texture (its asset GUID, or another
        /// texture key), by file id; unnamed ones take <paramref name="name"/>.</summary>
        internal static List<(long FileId, Sprite Sprite)> ImportedSprites(Texture2D texture, string key, string name)
        {
            var req = "{\"guid\":\"" + JsonEncodedText.Encode(key ?? "") + "\"}";
            var json = Native.Call("texture-sprites", req);
            if (ProjectInfo.IsIosPlayer)
                return ParseImportedSpritesAot(texture, name, json);
            var sprites = JsonSerializer.Deserialize<SpritesJson>(json, s_Json);
            var result = new List<(long, Sprite)>(sprites.Sprites.Count);
            foreach (var s in sprites.Sprites)
            {
                var sprite = Sprite.FromImport(texture, string.IsNullOrEmpty(s.Name) ? name : s.Name,
                    new Rect(s.Rect[0], s.Rect[1], s.Rect[2], s.Rect[3]),
                    new Vector2(s.Pivot[0], s.Pivot[1]),
                    new Vector4(s.Border[0], s.Border[1], s.Border[2], s.Border[3]),
                    s.PixelsPerUnit, s.MeshType, Points(s.Mesh?.Vertices), Points(s.Mesh?.Uv),
                    s.Mesh?.Triangles == null ? null : Array.ConvertAll(s.Mesh.Triangles, i => (ushort)i),
                    s.TextureRectBounds is { Length: 4 } t ? new Rect(t[0], t[1], t[2], t[3]) : (Rect?)null,
                    Paths(s.Physics));
                ImportSkin(sprite, s);
                if (!string.IsNullOrEmpty(s.SpriteId)) sprite.m_SpriteID = new AssetGuid(s.SpriteId);
                sprite.m_IsPolygon = s.Polygon;
                if (s.SecondaryTextures != null && s.SecondaryTextures.Count > 0)
                    sprite.SetImportedSecondaryTextures(s.SecondaryTextures.ConvertAll(t => (t.Name, t.Guid)).ToArray());
                result.Add((s.FileId, sprite));
            }
            return result;
        }

        internal static List<(long FileId, Sprite Sprite)> ParseImportedSpritesAot(Texture2D texture, string fallbackName, string json)
        {
            var result = new List<(long, Sprite)>();
            if (string.IsNullOrEmpty(json)) return result;
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("sprites", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return result;
            foreach (var s in arr.EnumerateArray())
            {
                long fileId = s.TryGetProperty("fileId", out var fid) && fid.TryGetInt64(out var fv) ? fv : 21300000;
                string sName = s.TryGetProperty("name", out var n) ? n.GetString() : null;
                float rx = 0, ry = 0, rw = texture.width, rh = texture.height;
                if (s.TryGetProperty("rect", out var r) && r.ValueKind == JsonValueKind.Array && r.GetArrayLength() >= 4)
                {
                    rx = r[0].GetSingle(); ry = r[1].GetSingle(); rw = r[2].GetSingle(); rh = r[3].GetSingle();
                }
                float px = 0.5f, py = 0.5f;
                if (s.TryGetProperty("pivot", out var p) && p.ValueKind == JsonValueKind.Array && p.GetArrayLength() >= 2)
                {
                    px = p[0].GetSingle(); py = p[1].GetSingle();
                }
                float bx = 0, by = 0, bz = 0, bw = 0;
                if (s.TryGetProperty("border", out var b) && b.ValueKind == JsonValueKind.Array && b.GetArrayLength() >= 4)
                {
                    bx = b[0].GetSingle(); by = b[1].GetSingle(); bz = b[2].GetSingle(); bw = b[3].GetSingle();
                }
                float ppu = s.TryGetProperty("pixelsPerUnit", out var pp) && pp.TryGetSingle(out var ppv) ? ppv : 100f;
                int meshType = s.TryGetProperty("meshType", out var mt) && mt.TryGetInt32(out var mtv) ? mtv : 0;
                var sprite = Sprite.FromImport(
                    texture,
                    string.IsNullOrEmpty(sName) ? fallbackName : sName,
                    new Rect(rx, ry, rw, rh),
                    new Vector2(px, py),
                    new Vector4(bx, by, bz, bw),
                    ppu,
                    meshType,
                    null,
                    null,
                    null,
                    null,
                    null);
                result.Add((fileId, sprite));
            }
            return result;
        }

        static Vector2[] Points(float[][] points) => points == null ? null : Array.ConvertAll(points, p => new Vector2(p[0], p[1]));

        static Vector2[][] Paths(float[][][] paths)
        {
            if (paths == null || paths.Length == 0) return null;
            var result = new Vector2[paths.Length][];
            for (int i = 0; i < paths.Length; i++)
            {
                result[i] = new Vector2[paths[i].Length];
                for (int j = 0; j < paths[i].Length; j++) result[i][j] = new Vector2(paths[i][j][0], paths[i][j][1]);
            }
            return result;
        }
    }

    /// <summary>Objects of Unity's built-in resource files, made by Unbound.</summary>
    internal static class BuiltinObjects
    {
        /// <summary>file id → class id, by built-in GUID.</summary>
        internal static readonly Dictionary<long, int> ExtraClasses = new Dictionary<long, int>();
        internal static readonly Dictionary<long, int> DefaultClasses = new Dictionary<long, int>();
        static readonly Dictionary<(string, long), Object> s_Objects = new Dictionary<(string, long), Object>();

        /// <summary>The built-in file an object loaded from (its GUID) and its file id there, if it
        /// is a built-in one.</summary>
        internal static bool TryGetLocation(Object obj, out string guid, out long fileId)
        {
            foreach (var entry in s_Objects)
            {
                if (!ReferenceEquals(entry.Value, obj)) continue;
                (guid, fileId) = entry.Key;
                return true;
            }
            guid = null;
            fileId = 0;
            return false;
        }

        /// <summary>A mesh of a serialized file (Unity's built-in meshes), read by the renderer's
        /// side; null when it cannot be read.</summary>
        internal static Mesh SerializedMesh(string guid, long fileId)
        {
            if (!Native.IsReady || ProjectInfo.IsStandalonePlayer) return null;
            try
            {
                var root = System.Text.Json.JsonDocument.Parse(Native.Call("mesh-object", System.Text.Json.JsonSerializer.Serialize(new { guid, fileId }))).RootElement;
                float[] Floats(System.Text.Json.JsonElement e)
                {
                    var a = new float[e.GetArrayLength()];
                    int i = 0;
                    foreach (var x in e.EnumerateArray()) a[i++] = x.GetSingle();
                    return a;
                }
                var p = Floats(root.GetProperty("positions"));
                int count = p.Length / 3;
                var mesh = new Mesh { name = root.GetProperty("name").GetString() ?? "" };
                var vertices = new Vector3[count];
                for (int i = 0; i < count; i++) vertices[i] = new Vector3(p[i * 3], p[i * 3 + 1], p[i * 3 + 2]);
                mesh.vertices = vertices;
                mesh.UpdateBounds();
                var n = Floats(root.GetProperty("normals"));
                if (n.Length == count * 3)
                {
                    var normals = new Vector3[count];
                    for (int i = 0; i < count; i++) normals[i] = new Vector3(n[i * 3], n[i * 3 + 1], n[i * 3 + 2]);
                    mesh.normals = normals;
                }
                var t = Floats(root.GetProperty("tangents"));
                if (t.Length == count * 4)
                {
                    var tangents = new Vector4[count];
                    for (int i = 0; i < count; i++) tangents[i] = new Vector4(t[i * 4], t[i * 4 + 1], t[i * 4 + 2], t[i * 4 + 3]);
                    mesh.tangents = tangents;
                }
                var c = Floats(root.GetProperty("colors"));
                if (c.Length == count * 4)
                {
                    var colors = new Color[count];
                    for (int i = 0; i < count; i++) colors[i] = new Color(c[i * 4], c[i * 4 + 1], c[i * 4 + 2], c[i * 4 + 3]);
                    mesh.colors = colors;
                }
                int channel = 0;
                foreach (var uvElement in root.GetProperty("uvs").EnumerateArray())
                {
                    var u = Floats(uvElement);
                    if (u.Length == count * 2)
                    {
                        var uvs = new List<Vector2>(count);
                        for (int i = 0; i < count; i++) uvs.Add(new Vector2(u[i * 2], u[i * 2 + 1]));
                        mesh.SetUVs(channel, uvs);
                    }
                    channel++;
                }
                if (root.TryGetProperty("boneWeights", out var bwElement) && root.TryGetProperty("boneIndices", out var biElement))
                {
                    var bw = Floats(bwElement);
                    if (bw.Length == count * 4 && biElement.GetArrayLength() == count * 4)
                    {
                        var bi = new int[count * 4];
                        int bIdx = 0;
                        foreach (var x in biElement.EnumerateArray()) bi[bIdx++] = x.GetInt32();
                        var weights = new BoneWeight[count];
                        for (int i = 0; i < count; i++)
                        {
                            int p4 = i * 4;
                            weights[i] = new BoneWeight
                            {
                                weight0 = bw[p4], weight1 = bw[p4 + 1], weight2 = bw[p4 + 2], weight3 = bw[p4 + 3],
                                boneIndex0 = bi[p4], boneIndex1 = bi[p4 + 1], boneIndex2 = bi[p4 + 2], boneIndex3 = bi[p4 + 3],
                            };
                        }
                        mesh.boneWeights = weights;
                    }
                }
                var indexElement = root.GetProperty("indices");
                var indices = new int[indexElement.GetArrayLength()];
                int k = 0;
                foreach (var x in indexElement.EnumerateArray()) indices[k++] = x.GetInt32();
                var submeshes = root.GetProperty("submeshes");
                mesh.subMeshCount = Math.Max(1, submeshes.GetArrayLength());
                int sub = 0;
                foreach (var s in submeshes.EnumerateArray())
                {
                    int first = Math.Clamp(s[0].GetInt32(), 0, indices.Length);
                    int length = Math.Clamp(s[1].GetInt32(), 0, indices.Length - first);
                    int baseVertex = s[2].GetInt32();
                    var part = new int[length];
                    if (length > 0) Array.Copy(indices, first, part, 0, length);
                    mesh.SetIndices(part, (MeshTopology)s[3].GetInt32(), sub++, true, baseVertex);
                }
                // As stored: the primitives are readable, the icosphere, icosahedron and pyramid
                // are not (tests/projects/builtinresources).
                mesh.AdoptReadability(root);
                return mesh;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: built-in mesh {fileId} could not be read ({e.Message}); a generated one stands in.");
                return null;
            }
        }

        internal static Object Get(string guid, long fileId, string name)
        {
            guid = guid.ToLowerInvariant();
            if (s_Objects.TryGetValue((guid, fileId), out var cached) && cached) return cached;
            bool extra = guid == BuiltinShaders.ExtraGuid;
            var classes = extra ? ExtraClasses : DefaultClasses;
            classes.TryGetValue(fileId, out var classId);
            Object obj;
            using (ObjectRegistry.AsAssets())
            {
                switch (classId)
                {
                    case 48:
                        obj = BuiltinShaders.ByName(name);
                        break;
                    case 128:
                        obj = BuiltinFonts.Get(name);
                        break;
                    case 21:
                    {
                        obj = BuiltinFonts.Get(name);
                        if (obj != null) break;
                        // From its record, not its shader's defaults (Default-Skybox stores the
                        // simple sun disk, its shader's default is the high-quality one:
                        // tests/projects/lightingdatanan sun.png, builtinresources state rows); one
                        // that cannot be read is not made.
                        obj = BuiltinSpriteData.LoadMaterial(guid, fileId, name);
                        if (obj == null) return null;
                        break;
                    }
                    case 28:
                        // The font's texture is the dynamic font's own; every other built-in
                        // texture is the install's (an error names one that cannot be read).
                        obj = BuiltinFonts.Get(name) ?? BuiltinSpriteData.LoadTexture(guid, fileId, name);
                        if (obj == null) return null;
                        break;
                    case 43:
                        // The install's own mesh, else a generated primitive.
                        obj = SerializedMesh(guid, fileId) ?? BuiltinMeshes.Create(name);
                        if (obj == null) goto default;
                        break;
                    case 89:
                        obj = Cubemap.FromSerialized(guid, fileId);
                        if (obj == null) return null;
                        break;
                    case EngineTypes.MonoScriptId:
                        // The engine's script objects: no text, the engine class they name.
                        obj = EditorHooks.Current.CreateMonoScriptFromBytes(Array.Empty<byte>(), name, guid, fileId);
                        break;
                    case 213:
                        // The built-in uGUI sprites: the install's records, with their own texture
                        // reference, rect, pivot, pixels per unit, border and mesh.
                        obj = BuiltinSpriteData.LoadSprite(guid, fileId, name);
                        if (obj == null) return null;
                        break;
                    case 114 when guid == BuiltinShaders.DefaultGuid && BuiltinGuiSkin.IsSkin(fileId):
                        // The GameSkin of `unity default resources`, which GUI.skin starts as.
                        obj = BuiltinGuiSkin.Skin;
                        break;
                    default:
                        Debug.LogWarning($"Unbound: built-in resource '{name}' (class {classId}) is not available.");
                        return null;
                }
            }
            if (obj != null)
            {
                obj.IsPersistentAsset = true;
                s_Objects[(guid, fileId)] = obj;
                AssetDatabaseRuntime.Builtin(obj, guid, fileId);
            }
            return obj;
        }

        /// <summary>The built-in Sprites-Default material (`unity_builtin_extra`, file 10754), the
        /// material of a sprite renderer added by a script.</summary>
        internal static Material SpritesDefault
        {
            get
            {
                // Without the shader (no Unity install) the renderer stays without a material.
                if (Shader.Find("Sprites/Default") == null) return null;
                ExtraClasses.TryAdd(SpritesDefaultFileId, 21);
                return Get(BuiltinShaders.ExtraGuid, SpritesDefaultFileId, "Sprites-Default") as Material;
            }
        }

        const long SpritesDefaultFileId = 10754;

        /// <summary>The material of a sprite, tilemap or sprite shape renderer added by a script:
        /// the render pipeline's default 2D material (URP's Sprite-Unlit-Default, whichever renderer
        /// the cameras use), else Sprites-Default (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/vertexcolors *.defaultmaterials). A renderer read from a scene or prefab
        /// keeps Sprites-Default until its own materials replace it: the pipeline is not asked.</summary>
        internal static Material Default2D
        {
            get
            {
                if (ComponentFactory.IsDeserializing) return SpritesDefault;
                var pipeline = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline;
                var material = pipeline != null ? pipeline.default2DMaterial : null;
                return material != null ? material : SpritesDefault;
            }
        }

        /// <summary>The built-in Sprites-Mask material (`unity_builtin_extra`, file 10758), the
        /// material of a sprite mask added by a script.</summary>
        internal static Material SpritesMask
        {
            get
            {
                if (Shader.Find("Sprites/Mask") == null) return null;
                ExtraClasses.TryAdd(SpritesMaskFileId, 21);
                return Get(BuiltinShaders.ExtraGuid, SpritesMaskFileId, "Sprites-Mask") as Material;
            }
        }

        const long SpritesMaskFileId = 10758;

        /// <summary>The built-in Default-Terrain-Standard material (`unity_builtin_extra`, file
        /// 10652), a terrain's material template when it has none.</summary>
        internal static Material DefaultTerrainMaterial
        {
            get
            {
                if (Shader.Find("Nature/Terrain/Standard") == null) return null;
                ExtraClasses.TryAdd(DefaultTerrainFileId, 21);
                return Get(BuiltinShaders.ExtraGuid, DefaultTerrainFileId, "Default-Terrain-Standard") as Material;
            }
        }

        const long DefaultTerrainFileId = 10652;

        /// <summary>The built-in Default-Checker-Gray texture (`unity_builtin_extra`, file 10309):
        /// what a terrain without terrain layers shows.</summary>
        internal static Texture2D DefaultCheckerGray
        {
            get
            {
                ExtraClasses.TryAdd(DefaultCheckerGrayFileId, 28);
                return Get(BuiltinShaders.ExtraGuid, DefaultCheckerGrayFileId, "Default-Checker-Gray") as Texture2D;
            }
        }

        const long DefaultCheckerGrayFileId = 10309;
    }
}

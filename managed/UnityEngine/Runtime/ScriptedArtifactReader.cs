using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Unbound.Runtime
{
    /// <summary>
    /// Runtime deserializer for binary + YAML <c>SICO</c> (and Deflate-compressed <c>SICZ</c>)
    /// artifacts produced by <c>ScriptedImporter</c>s. Shared between the Editor's scripted-importer
    /// artifact cache and standalone desktop players so scripted assets containing GameObject
    /// hierarchies, Sprites, Texture2Ds, Meshes, Materials, and ScriptableObjects (e.g.
    /// <c>PSDImporter</c> <c>.psb</c> characters) load without shipping <c>UnityEditor</c>.
    /// </summary>
    internal static class ScriptedArtifactReader
    {
        internal const uint PayloadMagic = 0x4F434953; // "SICO"
        internal const uint CompressedPayloadMagic = 0x5A434953; // "SICZ"
        internal const int PayloadVersion = 4;

        internal enum ObjectKind : byte
        {
            Shader = 1,
            ComputeShader = 2,
            RayTracingShader = 3,
            Texture2D = 4,
            Sprite = 5,
            Mesh = 6,
            SpeedTreeWindAsset = 7,
            SpeedTreeOutputData = 8,
            Material = 9,
            TextAsset = 10,
            ScriptableObject = 11,
        }

        internal enum BuiltinRefKind : byte
        {
            ShaderByName = 1,
            DefaultTexture = 2,
        }

        internal enum EncodedRefKind : byte
        {
            Null = 0,
            Internal = 1,
            External = 2,
            BuiltinShader = 3,
            DefaultTexture = 4,
        }

        internal readonly struct DecodedRef
        {
            internal readonly EncodedRefKind Kind;
            internal readonly long FileId;
            internal readonly string Str;

            internal DecodedRef(EncodedRefKind kind, long fileId, string str)
            {
                Kind = kind;
                FileId = fileId;
                Str = str;
            }

            internal Object Resolve(Dictionary<long, Object> internalObjects, Type expected)
            {
                switch (Kind)
                {
                    case EncodedRefKind.Null: return null;
                    case EncodedRefKind.Internal:
                        return internalObjects.TryGetValue(FileId, out var local) ? local : null;
                    case EncodedRefKind.External:
                        return AssetDatabaseRuntime.Load(Str, FileId, expected ?? typeof(Object));
                    case EncodedRefKind.BuiltinShader:
                        return Shader.Find(Str);
                    case EncodedRefKind.DefaultTexture:
                        return ResolveBuiltin(BuiltinRefKind.DefaultTexture, Str);
                    default:
                        return null;
                }
            }
        }

        /// <summary>Optional Editor hook to record restored generated shader file paths.</summary>
        internal static Action<Shader, string> RememberGeneratedShaderFile;

        /// <summary>Optional Editor hook to restore <c>SpeedTreeImporterOutputData</c> objects.
        /// When null (standalone players), the record is skipped cleanly in the stream.</summary>
        internal static Func<BinaryReader, string, HideFlags, Action<Action<Dictionary<long, Object>>>, Object> ReadSpeedTreeOutput;

        internal static string DefaultTextureName(Texture t)
        {
            if (ReferenceEquals(t, Texture2D.whiteTexture)) return "white";
            if (ReferenceEquals(t, Texture2D.blackTexture)) return "black";
            if (ReferenceEquals(t, Texture2D.grayTexture)) return "gray";
            if (ReferenceEquals(t, Texture2D.linearGrayTexture)) return "linearGray";
            if (ReferenceEquals(t, Texture2D.redTexture)) return "red";
            if (ReferenceEquals(t, Texture2D.normalTexture)) return "normal";
            return null;
        }

        internal static Texture2D ResolveDefaultTexture(string key) => key switch
        {
            "white" => Texture2D.whiteTexture,
            "black" => Texture2D.blackTexture,
            "gray" => Texture2D.grayTexture,
            "linearGray" => Texture2D.linearGrayTexture,
            "linearGrey" => Texture2D.linearGrayTexture,
            "red" => Texture2D.redTexture,
            "normal" => Texture2D.normalTexture,
            _ => null,
        };

        internal static Object ResolveBuiltin(BuiltinRefKind kind, string key) => kind switch
        {
            BuiltinRefKind.ShaderByName => Shader.Find(key),
            BuiltinRefKind.DefaultTexture => ResolveDefaultTexture(key),
            _ => null,
        };

        /// <summary>Wraps a raw <c>SICO</c> payload in a <c>SICZ</c> Deflate envelope if compression
        /// reduces size; otherwise returns the original payload unchanged.</summary>
        internal static byte[] CompressPayload(byte[] rawPayload)
        {
            if (rawPayload == null || rawPayload.Length < 64)
                return rawPayload;
            using var ms = new MemoryStream(rawPayload.Length / 2);
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                bw.Write(CompressedPayloadMagic);
            using (var deflate = new DeflateStream(ms, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
                deflate.Write(rawPayload, 0, rawPayload.Length);
            return ms.Length < rawPayload.Length ? ms.ToArray() : rawPayload;
        }

        /// <summary>Maximum allowed decompressed size for a <c>SICZ</c> payload (512 MiB),
        /// matching the bounds enforced on <c>UTZ1</c> / <c>UDOC</c> envelopes.</summary>
        internal const int MaxDecompressedSiczBytes = 512 * 1024 * 1024;

        static bool TryUnwrapPayload(byte[] payload, out byte[] raw, out string error) =>
            TryUnwrapPayload(payload, MaxDecompressedSiczBytes, out raw, out error);

        internal static bool TryUnwrapPayload(byte[] payload, int maxDecompressedBytes, out byte[] raw, out string error)
        {
            raw = null;
            error = null;
            if (payload == null || payload.Length < 16)
            {
                error = "truncated payload";
                return false;
            }
            uint magic = BitConverter.ToUInt32(payload, 0);
            if (magic == PayloadMagic)
            {
                raw = payload;
                return true;
            }
            if (magic != CompressedPayloadMagic)
            {
                error = "bad payload magic";
                return false;
            }
            try
            {
                using var src = new MemoryStream(payload, 4, payload.Length - 4, writable: false);
                using var deflate = new DeflateStream(src, CompressionMode.Decompress);
                using var dst = new MemoryStream();
                var buffer = new byte[65536];
                int total = 0;
                int read;
                while ((read = deflate.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (read > maxDecompressedBytes - total)
                    {
                        error = $"SICZ decompressed payload exceeds limit ({maxDecompressedBytes} bytes)";
                        return false;
                    }
                    dst.Write(buffer, 0, read);
                    total += read;
                }
                raw = dst.ToArray();
                if (raw.Length < 16)
                {
                    error = "truncated decompressed payload";
                    return false;
                }
                return true;
            }
            catch (Exception e)
            {
                error = $"decompressing SICZ payload failed: {e.Message}";
                return false;
            }
        }

        sealed class PendingSprite
        {
            internal Sprite Target;
            internal Sprite.ArtifactCacheData Data;
            internal DecodedRef TextureRef;
            internal (string Name, DecodedRef TexRef)[] SecondaryTextures;
            internal (string Name, DecodedRef TexRef)[] OwnSecondaryTextures;
            internal DecodedRef[] ScriptableObjectRefs;
        }

        sealed class PendingShader
        {
            internal Shader Target;
            internal List<(string Name, DecodedRef TexRef)> DefaultTextures;
            internal List<(string Name, DecodedRef TexRef)> NonModifiableTextures;
        }

        sealed class PendingMaterial
        {
            internal Material Target;
            internal string Yaml;
        }

        sealed class PendingScriptableObject
        {
            internal ScriptableObject Target;
            internal string Yaml;
        }

        internal static bool TryDeserialize(
            byte[] payload,
            string assetPath,
            string guid,
            out LoadedFile file,
            out string error,
            Action<LoadedFile> publish = null)
        {
            file = null;
            error = null;
            if (!TryUnwrapPayload(payload, out var rawPayload, out error))
                return false;

            var createdObjects = new List<Object>();
            try
            {
                using var outer = new MemoryStream(rawPayload, writable: false);
                using var fr = new BinaryReader(outer, Encoding.UTF8);
                if (fr.ReadUInt32() != PayloadMagic) { error = "bad payload magic"; return false; }
                if (fr.ReadInt32() != PayloadVersion) { error = "payload version mismatch"; return false; }
                long mainFileId = fr.ReadInt64();
                string mainObjectName = fr.ReadString();
                int builtinCount = fr.ReadInt32();
                if (builtinCount < 0 || builtinCount > 10000) { error = "invalid builtin count"; return false; }
                var builtins = new Dictionary<long, Object>(builtinCount);
                for (int i = 0; i < builtinCount; i++)
                {
                    long sid = fr.ReadInt64();
                    var kind = (BuiltinRefKind)fr.ReadByte();
                    string key = fr.ReadString();
                    var resolved = ResolveBuiltin(kind, key);
                    if (resolved == null)
                    {
                        error = $"unresolved builtin {kind} '{key}'";
                        return false;
                    }
                    builtins[sid] = resolved;
                }
                int bodyLen = fr.ReadInt32();
                if (bodyLen < 0 || bodyLen > outer.Length - outer.Position) { error = "invalid body length"; return false; }
                var bodyBytes = fr.ReadBytes(bodyLen);

                var result = new LoadedFile { Guid = guid, Path = assetPath, UnknownFileIds = true };
                var pendingSprites = new List<PendingSprite>();
                var pendingShaders = new List<PendingShader>();
                var pendingCustomResolvers = new List<Action<Dictionary<long, Object>>>();
                var pendingMaterials = new List<PendingMaterial>();
                var pendingScriptableObjects = new List<PendingScriptableObject>();
                var objectMeta = new List<(long FileId, HideFlags Flags)>();

                string hierarchyYaml;
                var hierarchyFlags = new List<(long FileId, HideFlags Flags)>();

                using (var bodyStream = new MemoryStream(bodyBytes, writable: false))
                using (var br = new BinaryReader(bodyStream, Encoding.UTF8))
                {
                    int standaloneCount = br.ReadInt32();
                    if (standaloneCount < 0 || standaloneCount > 100000) { error = "invalid standalone count"; return false; }
                    for (int i = 0; i < standaloneCount; i++)
                    {
                        var kind = (ObjectKind)br.ReadByte();
                        long fileId = br.ReadInt64();
                        string name = br.ReadString();
                        var flags = (HideFlags)br.ReadUInt32();
                        objectMeta.Add((fileId, flags));

                        Object obj = null;
                        switch (kind)
                        {
                            case ObjectKind.Shader:
                                obj = ReadShader(br, name, flags, pendingShaders);
                                break;
                            case ObjectKind.ComputeShader:
                                obj = ReadComputeShader(br, name, flags);
                                break;
                            case ObjectKind.RayTracingShader:
                                using (ObjectRegistry.AsAssets())
                                {
                                    var rt = RayTracingShader.Create(name);
                                    rt.hideFlags = flags;
                                    rt.IsPersistentAsset = true;
                                    obj = rt;
                                }
                                break;
                            case ObjectKind.Texture2D:
                                obj = ReadTexture2D(br, name, flags);
                                break;
                            case ObjectKind.Sprite:
                                obj = ReadSpriteShell(br, name, flags, pendingSprites);
                                break;
                            case ObjectKind.Mesh:
                                obj = ReadMesh(br, name, flags);
                                break;
                            case ObjectKind.SpeedTreeWindAsset:
                                obj = ReadSpeedTreeWind(br, name, flags);
                                break;
                            case ObjectKind.SpeedTreeOutputData:
                                if (ReadSpeedTreeOutput != null)
                                {
                                    obj = ReadSpeedTreeOutput(br, name, flags, pendingCustomResolvers.Add);
                                }
                                else
                                {
                                    SkipSpeedTreeOutput(br);
                                    continue;
                                }
                                break;
                            case ObjectKind.Material:
                            {
                                string yaml = br.ReadString();
                                var mat = Material.CreateShellForArtifactCache(name, flags);
                                pendingMaterials.Add(new PendingMaterial { Target = mat, Yaml = yaml });
                                obj = mat;
                                break;
                            }
                            case ObjectKind.TextAsset:
                            {
                                int len = ReadCheckedCount(br, 1, int.MaxValue);
                                var bytes = br.ReadBytes(len);
                                if (bytes.Length != len) throw new EndOfStreamException();
                                using (ObjectRegistry.AsAssets())
                                {
                                    var ta = new TextAsset { m_Name = name, IsPersistentAsset = true, m_Bytes = bytes };
                                    ta.SetHideFlagsQuietly(flags);
                                    obj = ta;
                                }
                                break;
                            }
                            case ObjectKind.ScriptableObject:
                            {
                                string typeFullName = br.ReadString();
                                string asmName = br.ReadString();
                                string yaml = br.ReadString();
                                var soType = ResolveType(typeFullName, asmName);
                                if (soType == null && !EditorHooks.IsEditorLoaded && fileId != mainFileId)
                                {
                                    // Skip Editor-only metadata sub-assets (e.g. importer state
                                    // ScriptableObjects from *.Editor assemblies) in standalone players.
                                    continue;
                                }
                                if (soType == null || soType.IsAbstract || !typeof(ScriptableObject).IsAssignableFrom(soType))
                                {
                                    error = $"could not resolve ScriptableObject type {typeFullName}, {asmName}";
                                    DestroyAll(createdObjects);
                                    return false;
                                }
                                ScriptableObject so;
                                using (ObjectRegistry.AsAssets())
                                {
                                    so = (ScriptableObject)ObjectConstruction.CreateWithBacking(soType);
                                    so.m_Name = name;
                                    so.hideFlags = flags;
                                    so.IsPersistentAsset = true;
                                }
                                pendingScriptableObjects.Add(new PendingScriptableObject { Target = so, Yaml = yaml });
                                obj = so;
                                break;
                            }
                            default:
                                error = $"unknown object kind {(byte)kind}";
                                DestroyAll(createdObjects);
                                return false;
                        }
                        if (obj == null)
                        {
                            error = $"failed to restore {kind} '{name}'";
                            DestroyAll(createdObjects);
                            return false;
                        }
                        createdObjects.Add(obj);
                        result.Objects[fileId] = obj;
                    }

                    hierarchyYaml = br.ReadString();
                    int hCount = br.ReadInt32();
                    if (hCount < 0 || hCount > 100000) { error = "invalid hierarchy count"; DestroyAll(createdObjects); return false; }
                    for (int i = 0; i < hCount; i++)
                    {
                        long hid = br.ReadInt64();
                        var hf = (HideFlags)br.ReadUInt32();
                        hierarchyFlags.Add((hid, hf));
                    }
                }

                // Pass 2: Build GameObject hierarchies with all Pass-1 objects + builtins visible in file.Objects.
                if (!string.IsNullOrEmpty(hierarchyYaml))
                {
                    var docs = ParseYamlDocuments(hierarchyYaml);
                    var built = ObjectGraphBuilder.Build(docs, assetPath, guid, ObjectGraphBuilder.Kind.PrefabAsset, null, f =>
                    {
                        foreach (var kv in result.Objects) f.Objects[kv.Key] = kv.Value;
                        foreach (var kv in builtins) f.Objects[kv.Key] = kv.Value;
                    });
                    foreach (var kv in built.Objects)
                    {
                        if (builtins.ContainsKey(kv.Key)) continue;
                        if (!result.Objects.ContainsKey(kv.Key))
                        {
                            result.Objects[kv.Key] = kv.Value;
                            if (kv.Value != null) createdObjects.Add(kv.Value);
                        }
                    }
                }

                if (mainFileId != 0)
                {
                    if (!result.Objects.TryGetValue(mainFileId, out var mainObj) || mainObj == null)
                    {
                        error = $"main object fileId {mainFileId} missing after restore";
                        DestroyAll(createdObjects);
                        return false;
                    }
                    result.MainObject = mainObj;
                    if (!string.IsNullOrEmpty(mainObjectName))
                        mainObj.m_Name = mainObjectName;
                }

                // Publish created object shells before resolving external references so cyclic
                // cross-asset references resolve to the restored objects.
                publish?.Invoke(result);

                // Temporarily expose synthetic builtins in result.Objects during Pass 3 reference resolution.
                foreach (var kv in builtins) result.Objects[kv.Key] = kv.Value;
                try
                {
                    // Pass 3a: Sprites
                    foreach (var ps in pendingSprites)
                    {
                        ps.Data.Texture = ps.TextureRef.Resolve(result.Objects, typeof(Texture2D)) as Texture2D;
                        if (ps.SecondaryTextures != null)
                        {
                            ps.Data.SecondaryTextures = new SecondarySpriteTexture[ps.SecondaryTextures.Length];
                            for (int i = 0; i < ps.SecondaryTextures.Length; i++)
                                ps.Data.SecondaryTextures[i] = new SecondarySpriteTexture
                                {
                                    name = ps.SecondaryTextures[i].Name,
                                    texture = ps.SecondaryTextures[i].TexRef.Resolve(result.Objects, typeof(Texture2D)) as Texture2D,
                                };
                        }
                        if (ps.OwnSecondaryTextures != null)
                        {
                            ps.Data.OwnSecondaryTextures = new SecondarySpriteTexture[ps.OwnSecondaryTextures.Length];
                            for (int i = 0; i < ps.OwnSecondaryTextures.Length; i++)
                                ps.Data.OwnSecondaryTextures[i] = new SecondarySpriteTexture
                                {
                                    name = ps.OwnSecondaryTextures[i].Name,
                                    texture = ps.OwnSecondaryTextures[i].TexRef.Resolve(result.Objects, typeof(Texture2D)) as Texture2D,
                                };
                        }
                        if (ps.ScriptableObjectRefs != null)
                        {
                            ps.Data.ScriptableObjects = new List<ScriptableObject>(ps.ScriptableObjectRefs.Length);
                            foreach (var sr in ps.ScriptableObjectRefs)
                                ps.Data.ScriptableObjects.Add(sr.Resolve(result.Objects, typeof(ScriptableObject)) as ScriptableObject);
                        }
                        ps.Target.PopulateFromArtifactCache(ps.Data);
                    }

                    // Pass 3b: Shader textures
                    foreach (var psh in pendingShaders)
                    {
                        foreach (var (name, texRef) in psh.DefaultTextures)
                            if (texRef.Resolve(result.Objects, typeof(Texture)) is Texture t)
                                psh.Target.m_DefaultTextures[name] = t;
                        foreach (var (name, texRef) in psh.NonModifiableTextures)
                            if (texRef.Resolve(result.Objects, typeof(Texture)) is Texture t)
                                psh.Target.m_NonModifiableTextures[name] = t;
                    }

                    // Pass 3c: Custom Editor-registered resolvers (e.g. SpeedTreeImporterOutputData)
                    foreach (var resolve in pendingCustomResolvers)
                        resolve(result.Objects);

                    // Pass 3d: Materials
                    foreach (var pm in pendingMaterials)
                    {
                        var docs = ParseYamlDocuments(pm.Yaml);
                        if (docs.Count != 1)
                        {
                            error = $"invalid material document count ({docs.Count})";
                            DestroyAll(createdObjects);
                            return false;
                        }
                        pm.Target.ReadFromArtifactCache(docs[0].Body, result);
                    }

                    // Pass 3e: ScriptableObjects
                    var reader = new YamlReader(result);
                    foreach (var pso in pendingScriptableObjects)
                    {
                        var docs = ParseYamlDocuments(pso.Yaml);
                        if (docs.Count != 1)
                        {
                            error = $"invalid ScriptableObject document count ({docs.Count})";
                            DestroyAll(createdObjects);
                            return false;
                        }
                        reader.ReadScriptObject(pso.Target, docs[0].Body);
                    }
                }
                finally
                {
                    foreach (var sid in builtins.Keys) result.Objects.Remove(sid);
                }

                // Invoke Awake/OnEnable on restored ScriptableObjects inside RunAssetLoadCallbacks so
                // runtime tables (e.g. StyleSheet.SetupReferences) initialize faithfully without
                // marking loaded assets dirty.
                if (pendingScriptableObjects.Count > 0)
                {
                    EditorHooks.Current.RunAssetLoadCallbacks(result.Objects.Values, () =>
                    {
                        foreach (var pso in pendingScriptableObjects)
                            pso.Target.RunCreationCallbacks();
                    });
                }

                // Restore exact hideFlags quietly (without GameObject propagation) and clear dirty flags.
                foreach (var (fid, fl) in objectMeta)
                {
                    if (result.Objects.TryGetValue(fid, out var o) && o != null)
                    {
                        o.SetHideFlagsQuietly(fl);
                        EditorHooks.Current.ClearDirty(o);
                    }
                }
                foreach (var (fid, fl) in hierarchyFlags)
                {
                    if (result.Objects.TryGetValue(fid, out var o) && o != null)
                    {
                        o.SetHideFlagsQuietly(fl);
                        EditorHooks.Current.ClearDirty(o);
                    }
                }

                file = result;
                return true;
            }
            catch (Exception e)
            {
                DestroyAll(createdObjects);
                error = $"{e.GetType().Name}: {e.Message}";
                return false;
            }
        }

        internal static List<YDocument> ParseYamlDocuments(string yaml)
        {
            var result = new List<YDocument>();
            foreach (var d in UnityYamlText.Parse(yaml))
            {
                result.Add(new YDocument
                {
                    FileId = d.FileId,
                    ClassId = d.ClassId,
                    TypeName = d.ClassName,
                    Body = d.Body != null ? d.Body.ToNode() : YNode.Null,
                });
            }
            return result;
        }

        static void DestroyAll(List<Object> created)
        {
            for (int i = created.Count - 1; i >= 0; i--)
            {
                var o = created[i];
                if (o == null || o is Component) continue;
                try { Object.DestroyImmediate(o, true); }
                catch (Exception) { }
            }
        }

        static Type ResolveType(string fullName, string assemblyName)
        {
            if (string.IsNullOrEmpty(fullName)) return null;
            if (!string.IsNullOrEmpty(assemblyName))
            {
                if (assemblyName == typeof(Object).Assembly.GetName().Name
                    || assemblyName == EditorHooks.Current.EditorAssembly?.GetName().Name)
                {
                    var engineType = EditorHooks.FindEngineOrEditorType(fullName);
                    if (engineType != null) return engineType;
                }
                if (GameDomain.Find(assemblyName) is { } gameAsm)
                {
                    var gameType = gameAsm.GetType(fullName, throwOnError: false);
                    if (gameType != null) return gameType;
                }
                foreach (var loaded in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (GameDomain.IsStaleCollectible(loaded)) continue;
                    if (loaded.GetName().Name == assemblyName && loaded.GetType(fullName, throwOnError: false) is { } found)
                        return found;
                }
            }
            return EditorHooks.FindEngineOrEditorType(fullName)
                ?? GameDomain.FindTypeByName(fullName);
        }

        internal static bool IsSafeFileName(string fileName) =>
            !string.IsNullOrEmpty(fileName)
            && Path.GetFileName(fileName) == fileName
            && fileName != "."
            && fileName != ".."
            && !fileName.Contains("..")
            && fileName.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

        internal static void WriteTextAtomically(string path, string content)
        {
            string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(tmp, content);
                File.Move(tmp, path, overwrite: true);
                tmp = null;
            }
            finally
            {
                if (tmp != null)
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); }
                    catch (Exception) { }
                }
            }
        }

        internal static DecodedRef ReadBinaryRef(BinaryReader r)
        {
            var kind = (EncodedRefKind)r.ReadByte();
            switch (kind)
            {
                case EncodedRefKind.Null:
                    return new DecodedRef(EncodedRefKind.Null, 0, null);
                case EncodedRefKind.Internal:
                    return new DecodedRef(EncodedRefKind.Internal, r.ReadInt64(), null);
                case EncodedRefKind.External:
                {
                    string guid = r.ReadString();
                    long fileId = r.ReadInt64();
                    return new DecodedRef(EncodedRefKind.External, fileId, guid);
                }
                case EncodedRefKind.BuiltinShader:
                    return new DecodedRef(EncodedRefKind.BuiltinShader, 0, r.ReadString());
                case EncodedRefKind.DefaultTexture:
                    return new DecodedRef(EncodedRefKind.DefaultTexture, 0, r.ReadString());
                default:
                    throw new InvalidDataException($"Unknown encoded reference kind {(byte)kind}");
            }
        }

        static Shader ReadShader(BinaryReader r, string name, HideFlags flags, List<PendingShader> pending)
        {
            int renderQueue = r.ReadInt32();
            int maximumLod = r.ReadInt32();
            string sourceKey = r.ReadString();
            string genFileName = r.ReadString();
            string genText = r.ReadString();
            string customEditor = r.ReadString();
            int pipeCount = ReadCheckedCount(r, 2);
            var pipeEditors = new List<(string, string)>(pipeCount);
            for (int i = 0; i < pipeCount; i++) pipeEditors.Add((r.ReadString(), r.ReadString()));
            bool hasFallback = r.ReadBoolean();
            string fallback = hasFallback ? r.ReadString() : null;
            bool fallbackParsed = r.ReadBoolean();
            bool? sourceInstancing = ReadNullableBool(r);
            bool? sourceTangentChannel = ReadNullableBool(r);
            int propCount = ReadCheckedCount(r, 40);
            var props = new List<ShaderPropertyInfo>(propCount);
            for (int i = 0; i < propCount; i++)
            {
                var p = new ShaderPropertyInfo
                {
                    Name = r.ReadString(),
                    Description = r.ReadString(),
                    Type = (ShaderPropertyType)r.ReadInt32(),
                    DefaultValue = ReadVector4(r),
                    DefaultTexture = r.ReadString(),
                    Dimension = (TextureDimension)r.ReadInt32(),
                    Range = ReadVector2(r),
                    Flags = (ShaderPropertyFlags)r.ReadInt32(),
                };
                int attrCount = ReadCheckedCount(r, 1);
                if (attrCount > 0)
                {
                    p.Attributes = new string[attrCount];
                    for (int a = 0; a < attrCount; a++) p.Attributes[a] = r.ReadString();
                }
                props.Add(p);
            }
            int defTexCount = ReadCheckedCount(r, 2);
            var defTex = new List<(string, DecodedRef)>(defTexCount);
            for (int i = 0; i < defTexCount; i++) defTex.Add((r.ReadString(), ReadBinaryRef(r)));
            int nonModCount = ReadCheckedCount(r, 2);
            var nonMod = new List<(string, DecodedRef)>(nonModCount);
            for (int i = 0; i < nonModCount; i++) nonMod.Add((r.ReadString(), ReadBinaryRef(r)));

            string assetFile = null;
            if (!string.IsNullOrEmpty(genFileName))
            {
                if (!IsSafeFileName(genFileName))
                    throw new InvalidDataException($"Invalid generated shader filename '{genFileName}'");
                var genDir = ProjectInfo.UnboundPath("GeneratedShaders");
                Directory.CreateDirectory(genDir);
                assetFile = Path.Combine(genDir, genFileName);
                if (!File.Exists(assetFile))
                    WriteTextAtomically(assetFile, genText);
            }

            Shader shader;
            using (ObjectRegistry.AsAssets())
            {
                shader = Shader.Create(name, renderQueue);
                shader.SetHideFlagsQuietly(flags);
                shader.IsPersistentAsset = true;
            }
            shader.maximumLOD = maximumLod;
            shader.m_SourceKey = string.IsNullOrEmpty(sourceKey) ? null : sourceKey;
            if (!string.IsNullOrEmpty(assetFile)) RememberGeneratedShaderFile?.Invoke(shader, assetFile);
            shader.m_CustomEditor = string.IsNullOrEmpty(customEditor) ? null : customEditor;
            shader.m_PipelineEditors.AddRange(pipeEditors);
            shader.m_Fallback = fallback;
            shader.m_FallbackParsed = fallbackParsed;
            shader.m_SourceInstancing = sourceInstancing;
            shader.m_SourceTangentChannel = sourceTangentChannel;
            shader.m_Properties.Clear();
            shader.m_Properties.AddRange(props);
            shader.PropertiesChanged();
            Shader.Register(shader);
            if (defTex.Count > 0 || nonMod.Count > 0)
                pending.Add(new PendingShader { Target = shader, DefaultTextures = defTex, NonModifiableTextures = nonMod });
            return shader;
        }

        static ComputeShader ReadComputeShader(BinaryReader r, string name, HideFlags flags)
        {
            string fileName = r.ReadString();
            string text = r.ReadString();
            if (!IsSafeFileName(fileName))
                throw new InvalidDataException($"Invalid generated compute shader filename '{fileName}'");
            var genDir = ProjectInfo.UnboundPath("GeneratedShaders");
            Directory.CreateDirectory(genDir);
            var full = Path.Combine(genDir, fileName);
            if (!File.Exists(full))
                WriteTextAtomically(full, text);
            using (ObjectRegistry.AsAssets())
            {
                var cs = ComputeShader.FromFile(full, name, text);
                cs.SetHideFlagsQuietly(flags);
                cs.IsPersistentAsset = true;
                return cs;
            }
        }

        static Texture2D ReadTexture2D(BinaryReader r, string name, HideFlags flags)
        {
            var d = new Texture2D.ArtifactCacheData
            {
                Storage = (Texture2D.ArtifactPixelStorage)r.ReadByte(),
                Width = r.ReadInt32(),
                Height = r.ReadInt32(),
                MipCount = r.ReadInt32(),
                Format = (TextureFormat)r.ReadInt32(),
                SourceFormat = (TextureFormat)r.ReadInt32(),
                SourceMips = r.ReadInt32(),
                Linear = r.ReadBoolean(),
                IsReadable = r.ReadBoolean(),
                UsageMode = r.ReadInt32(),
                AlphaIsTransparency = r.ReadBoolean(),
                IgnoreMipmapLimit = r.ReadBoolean(),
                MipmapLimitGroupName = r.ReadString(),
                FilterMode = (FilterMode)r.ReadInt32(),
                WrapU = (TextureWrapMode)r.ReadInt32(),
                WrapV = (TextureWrapMode)r.ReadInt32(),
                WrapW = (TextureWrapMode)r.ReadInt32(),
                AnisoLevel = r.ReadInt32(),
                MipMapBias = r.ReadSingle(),
            };
            if (d.Storage == Texture2D.ArtifactPixelStorage.HdrFloat)
            {
                int mipLevels = ReadCheckedCount(r, 4, 64);
                d.HdrMips = new Color[mipLevels][];
                for (int m = 0; m < mipLevels; m++)
                {
                    int count = ReadCheckedCount(r, 16, int.MaxValue / 16);
                    var arr = new Color[count];
                    if (count > 0)
                    {
                        var bytes = r.ReadBytes(count * 16);
                        if (bytes.Length != count * 16) return null;
                        MemoryMarshal.Cast<byte, Color>(bytes).CopyTo(arr);
                    }
                    d.HdrMips[m] = arr;
                }
            }
            else
            {
                int byteLen = ReadCheckedCount(r, 1, int.MaxValue);
                var bytes = r.ReadBytes(byteLen);
                if (bytes.Length != byteLen) return null;
                d.Bytes = bytes;
            }
            return Texture2D.RestoreFromArtifactCache(name, flags, d);
        }

        static Sprite ReadSpriteShell(BinaryReader r, string name, HideFlags flags, List<PendingSprite> pending)
        {
            var texRef = ReadBinaryRef(r);
            var d = new Sprite.ArtifactCacheData
            {
                Rect = ReadRect(r),
                Pivot = ReadVector2(r),
                PixelsPerUnit = r.ReadSingle(),
                Border = ReadVector4(r),
                MeshType = (SpriteMeshType)r.ReadInt32(),
                Extrude = r.ReadUInt32(),
                IsPolygon = r.ReadBoolean(),
                Vertices = ReadVector2Array(r),
                UV = ReadVector2Array(r),
                Triangles = ReadUShortArray(r),
            };
            int physLen = ReadNullableCheckedCount(r, 4);
            if (physLen >= 0)
            {
                d.PhysicsShape = new Vector2[physLen][];
                for (int i = 0; i < physLen; i++) d.PhysicsShape[i] = ReadVector2Array(r);
            }
            if (r.ReadBoolean()) d.TextureRect = ReadRect(r);
            d.GeometryOverridden = r.ReadBoolean();
            d.DrawnWithoutTexture = r.ReadBoolean();
            if (r.ReadBoolean()) d.SerializedTextureRectOffset = ReadVector2(r);
            var guidStr = r.ReadString();
            d.SpriteID = string.IsNullOrEmpty(guidStr) ? default : new AssetGuid(guidStr);
            int boneCount = ReadCheckedCount(r, 42);
            var bones = boneCount > 0 ? new UnityEngine.U2D.SpriteBone[boneCount] : Array.Empty<UnityEngine.U2D.SpriteBone>();
            for (int i = 0; i < boneCount; i++)
            {
                bones[i] = new UnityEngine.U2D.SpriteBone
                {
                    name = r.ReadString(),
                    guid = r.ReadString(),
                    position = ReadVector3(r),
                    rotation = ReadQuaternion(r),
                    length = r.ReadSingle(),
                    parentId = r.ReadInt32(),
                    color = new Color32(r.ReadByte(), r.ReadByte(), r.ReadByte(), r.ReadByte()),
                };
            }
            d.Bones = bones;
            d.BoneWeights = ReadBoneWeightArray(r);
            d.BindPoses = ReadMatrixArray(r) ?? Array.Empty<Matrix4x4>();
            d.Normals = ReadVector3Array(r);
            d.Tangents = ReadVector4Array(r);
            d.Colors = ReadColor32Array(r);
            int tcCount = ReadNullableCheckedCount(r, 4);
            if (tcCount >= 0)
            {
                d.TexCoords = new Vector2[tcCount][];
                for (int i = 0; i < tcCount; i++) d.TexCoords[i] = ReadVector2Array(r);
            }
            d.TexCoordsWritten = r.ReadBoolean();
            var secTex = ReadSecondaryTextures(r);
            d.SecondaryGuids = ReadSecondaryGuids(r);
            var ownSecTex = ReadSecondaryTextures(r);
            d.OwnSecondaryGuids = ReadSecondaryGuids(r);
            d.SecondaryBound = r.ReadBoolean();
            int soCount = ReadNullableCheckedCount(r, 1);
            DecodedRef[] soRefs = null;
            if (soCount >= 0)
            {
                soRefs = new DecodedRef[soCount];
                for (int i = 0; i < soCount; i++) soRefs[i] = ReadBinaryRef(r);
            }
            d.PackingMode = (SpritePackingMode)r.ReadInt32();
            d.PackingRotation = (SpritePackingRotation)r.ReadInt32();
            d.AtlasScale = r.ReadSingle();

            var shell = Sprite.CreateShellForArtifactCache(name, flags);
            pending.Add(new PendingSprite
            {
                Target = shell,
                Data = d,
                TextureRef = texRef,
                SecondaryTextures = secTex,
                OwnSecondaryTextures = ownSecTex,
                ScriptableObjectRefs = soRefs,
            });
            return shell;
        }

        static (string Name, DecodedRef TexRef)[] ReadSecondaryTextures(BinaryReader r)
        {
            int n = ReadNullableCheckedCount(r, 2);
            if (n < 0) return null;
            var arr = new (string, DecodedRef)[n];
            for (int i = 0; i < n; i++) arr[i] = (r.ReadString(), ReadBinaryRef(r));
            return arr;
        }

        static (string Name, string Guid)[] ReadSecondaryGuids(BinaryReader r)
        {
            int n = ReadNullableCheckedCount(r, 2);
            if (n < 0) return null;
            var arr = new (string, string)[n];
            for (int i = 0; i < n; i++) arr[i] = (r.ReadString(), r.ReadString());
            return arr;
        }

        static Mesh ReadMesh(BinaryReader r, string name, HideFlags flags)
        {
            bool isReadable = r.ReadBoolean();
            var indexFormat = (IndexFormat)r.ReadInt32();
            var bounds = ReadBounds(r);
            var vertices = ReadVector3Array(r) ?? Array.Empty<Vector3>();
            var normals = ReadVector3Array(r);
            var tangents = ReadVector4Array(r);
            var colors = ReadColor32Array(r);
            var uvs = new Vector4[8][];
            var uvDims = new int[8];
            for (int c = 0; c < 8; c++)
            {
                uvDims[c] = r.ReadInt32();
                uvs[c] = ReadVector4Array(r);
            }
            int metricLen = ReadCheckedCount(r, 4, 64);
            var metrics = new float[metricLen];
            for (int i = 0; i < metricLen; i++) metrics[i] = r.ReadSingle();
            var boneWeights = ReadBoneWeightArray(r);
            var bindposes = ReadMatrixArray(r);
            int subMeshCount = ReadCheckedCount(r, 44);
            var subMeshes = new List<Mesh.SubMesh>(subMeshCount);
            for (int i = 0; i < subMeshCount; i++)
            {
                subMeshes.Add(new Mesh.SubMesh
                {
                    Topology = (MeshTopology)r.ReadInt32(),
                    BaseVertex = r.ReadInt32(),
                    IndexStart = r.ReadInt32(),
                    Bounds = ReadBounds(r),
                    FirstVertex = r.ReadInt32(),
                    VertexCount = r.ReadInt32(),
                    Indices = ReadIntArray(r) ?? Array.Empty<int>(),
                });
            }

            Mesh mesh;
            using (ObjectRegistry.AsAssets())
            {
                mesh = new Mesh
                {
                    m_Name = name,
                    IsPersistentAsset = true,
                    indexFormat = indexFormat,
                };
                mesh.SetHideFlagsQuietly(flags);
            }
            mesh.m_Vertices = vertices;
            mesh.m_Normals = normals;
            mesh.m_Tangents = tangents;
            mesh.m_Colors = colors;
            for (int c = 0; c < 8; c++)
            {
                mesh.m_UVs[c] = uvs[c];
                mesh.m_UVDimensions[c] = uvDims[c];
            }
            int copyMetrics = Math.Min(metrics.Length, mesh.m_UVMetrics.Length);
            Array.Copy(metrics, mesh.m_UVMetrics, copyMetrics);
            mesh.m_BoneWeights = boneWeights;
            if (bindposes != null && bindposes.Length > 0) mesh.bindposes = bindposes;
            mesh.m_SubMeshes.Clear();
            mesh.m_SubMeshes.AddRange(subMeshes);
            int blendCount = ReadCheckedCount(r, 5);
            for (int b = 0; b < blendCount; b++)
            {
                string bname = r.ReadString();
                int frames = ReadCheckedCount(r, 16);
                for (int f = 0; f < frames; f++)
                {
                    float weight = r.ReadSingle();
                    var dv = ReadVector3Array(r);
                    var dn = ReadVector3Array(r);
                    var dt = ReadVector3Array(r);
                    mesh.AddBlendShapeFrame(bname, weight, dv, dn, dt);
                }
            }
            int layoutLen = ReadNullableCheckedCount(r, 16, 64);
            VertexAttributeDescriptor[] layout = null;
            if (layoutLen >= 0)
            {
                layout = new VertexAttributeDescriptor[layoutLen];
                for (int i = 0; i < layoutLen; i++)
                    layout[i] = new VertexAttributeDescriptor((VertexAttribute)r.ReadInt32(), (VertexAttributeFormat)r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
            }
            bool hasPos = r.ReadBoolean();
            var boneNameHashes = ReadBlittableArray<uint>(r);
            uint rootBoneHash = r.ReadUInt32();
            int compression = r.ReadInt32();
            int packedCount = ReadCheckedCount(r, 28, 64);
            (int, VertexAttributeDescriptor, int, byte[])[] packedChannels = null;
            if (packedCount > 0)
            {
                packedChannels = new (int, VertexAttributeDescriptor, int, byte[])[packedCount];
                for (int i = 0; i < packedCount; i++)
                {
                    int slot = r.ReadInt32();
                    var desc = new VertexAttributeDescriptor((VertexAttribute)r.ReadInt32(), (VertexAttributeFormat)r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
                    int count = r.ReadInt32();
                    int blen = ReadCheckedCount(r, 1, int.MaxValue);
                    var bytes = r.ReadBytes(blen);
                    if (bytes.Length != blen) throw new EndOfStreamException();
                    packedChannels[i] = (slot, desc, count, bytes);
                }
            }
            mesh.RestoreExtraMetadata(layout, hasPos, boneNameHashes, rootBoneHash, compression, packedChannels);
            mesh.bounds = bounds;
            mesh.m_Dirty = true;
            mesh.m_PositionsVersion++;
            mesh.m_IndicesVersion++;
            if (!isReadable) mesh.UploadMeshData(true);
            return mesh;
        }

        static SpeedTreeWindAsset ReadSpeedTreeWind(BinaryReader r, string name, HideFlags flags)
        {
            int version = r.ReadInt32();
            int len = ReadCheckedCount(r, 1);
            var bytes = r.ReadBytes(len);
            if (bytes.Length != len) return null;
            return SpeedTreeWindAsset.RestoreFromArtifactCache(name, flags, version, bytes);
        }

        static void SkipSpeedTreeOutput(BinaryReader r)
        {
            _ = ReadBinaryRef(r);
            int matCount = ReadCheckedCount(r, 3);
            for (int i = 0; i < matCount; i++)
            {
                _ = ReadBinaryRef(r);
                _ = r.ReadString();
                _ = r.ReadBoolean();
            }
            int lodMapCount = ReadCheckedCount(r, 8);
            for (int i = 0; i < lodMapCount; i++)
            {
                _ = r.ReadInt32();
                int cnt = ReadCheckedCount(r, 4);
                for (int j = 0; j < cnt; j++) _ = r.ReadInt32();
            }
            int nameMapCount = ReadCheckedCount(r, 5);
            for (int i = 0; i < nameMapCount; i++) { _ = r.ReadString(); _ = r.ReadInt32(); }
            int idCount = ReadCheckedCount(r, 2);
            for (int i = 0; i < idCount; i++) { _ = r.ReadString(); _ = r.ReadString(); }
            int cfgLen = ReadCheckedCount(r, 1);
            if (r.ReadBytes(cfgLen).Length != cfgLen) throw new EndOfStreamException();
            _ = r.ReadBoolean();
            _ = r.ReadBoolean();
            _ = r.ReadBoolean();
            _ = r.ReadBoolean();
        }

        // ------------------------------------------------------------------ Binary primitive helpers

        internal static bool? ReadNullableBool(BinaryReader r) => r.ReadByte() switch { 1 => false, 2 => true, _ => null };
        internal static Vector2 ReadVector2(BinaryReader r) => new Vector2(r.ReadSingle(), r.ReadSingle());
        internal static Vector3 ReadVector3(BinaryReader r) => new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        internal static Vector4 ReadVector4(BinaryReader r) => new Vector4(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        internal static Quaternion ReadQuaternion(BinaryReader r) => new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        internal static Rect ReadRect(BinaryReader r) => new Rect(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        internal static Bounds ReadBounds(BinaryReader r) => new Bounds(ReadVector3(r), ReadVector3(r));

        internal static int ReadCheckedCount(BinaryReader r, int minBytesPerItem = 1, int maxCount = 10_000_000)
        {
            int n = r.ReadInt32();
            if (n < 0 || n > maxCount)
                throw new InvalidDataException($"Invalid stream count {n}");
            long remaining = r.BaseStream.Length - r.BaseStream.Position;
            if ((long)n * Math.Max(1, minBytesPerItem) > remaining)
                throw new InvalidDataException($"Stream count {n} exceeds remaining {remaining} bytes");
            return n;
        }

        internal static int ReadNullableCheckedCount(BinaryReader r, int minBytesPerItem = 1, int maxCount = 10_000_000)
        {
            int n = r.ReadInt32();
            if (n < 0) return -1;
            if (n > maxCount)
                throw new InvalidDataException($"Invalid stream count {n}");
            long remaining = r.BaseStream.Length - r.BaseStream.Position;
            if ((long)n * Math.Max(1, minBytesPerItem) > remaining)
                throw new InvalidDataException($"Stream count {n} exceeds remaining {remaining} bytes");
            return n;
        }

        internal static unsafe T[] ReadBlittableArray<T>(BinaryReader r) where T : unmanaged
        {
            int n = r.ReadInt32();
            if (n < 0) return null;
            if (n == 0) return Array.Empty<T>();
            long byteLen = (long)n * sizeof(T);
            if (byteLen > int.MaxValue || byteLen > r.BaseStream.Length - r.BaseStream.Position)
                throw new InvalidDataException($"Invalid array length {n}");
            var bytes = r.ReadBytes((int)byteLen);
            if (bytes.Length != byteLen) throw new EndOfStreamException();
            var arr = new T[n];
            MemoryMarshal.Cast<byte, T>(bytes).CopyTo(arr);
            return arr;
        }

        internal static Vector2[] ReadVector2Array(BinaryReader r) => ReadBlittableArray<Vector2>(r);
        internal static Vector3[] ReadVector3Array(BinaryReader r) => ReadBlittableArray<Vector3>(r);
        internal static Vector4[] ReadVector4Array(BinaryReader r) => ReadBlittableArray<Vector4>(r);
        internal static Color32[] ReadColor32Array(BinaryReader r) => ReadBlittableArray<Color32>(r);
        internal static ushort[] ReadUShortArray(BinaryReader r) => ReadBlittableArray<ushort>(r);
        internal static int[] ReadIntArray(BinaryReader r) => ReadBlittableArray<int>(r);
        internal static BoneWeight[] ReadBoneWeightArray(BinaryReader r) => ReadBlittableArray<BoneWeight>(r);
        internal static Matrix4x4[] ReadMatrixArray(BinaryReader r) => ReadBlittableArray<Matrix4x4>(r);
    }
}

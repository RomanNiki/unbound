using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.SpeedTree.Importer;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Unbound.Runtime
{
    /// <summary>
    /// Lossless binary + YAML serializer for the object graph produced by a <c>ScriptedImporter</c>.
    /// Any unsupported object type, unsupported component type, or unlocatable live object reference
    /// causes <see cref="TrySerialize"/> to return false with a diagnostic reason so the caller can
    /// safely skip caching that specific asset without producing a partial or broken object graph.
    /// </summary>
    internal static class ScriptedArtifactObjectCodec
    {
        const uint PayloadMagic = 0x4F434953; // "SICO"
        internal const int PayloadVersion = 4;

        enum ObjectKind : byte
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

        enum BuiltinRefKind : byte
        {
            ShaderByName = 1,
            DefaultTexture = 2,
        }

        enum EncodedRefKind : byte
        {
            Null = 0,
            Internal = 1,
            External = 2,
            BuiltinShader = 3,
            DefaultTexture = 4,
        }

        sealed class RefEncoder
        {
            readonly Dictionary<Object, long> m_InternalIds;
            readonly HashSet<long> m_UsedFileIds;
            readonly string m_SelfGuid;
            readonly Dictionary<Object, long> m_BuiltinIds = new Dictionary<Object, long>(ReferenceEqualityComparer.Instance);
            internal readonly List<(long SyntheticId, BuiltinRefKind Kind, string Key)> Builtins = new List<(long, BuiltinRefKind, string)>();
            internal readonly HashSet<string> ExternalGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long m_NextSynthetic = -1L;
            internal string Error;

            internal RefEncoder(Dictionary<Object, long> internalIds, string selfGuid)
            {
                m_InternalIds = internalIds;
                m_SelfGuid = selfGuid;
                m_UsedFileIds = new HashSet<long>(internalIds.Values);
            }

            void RecordExternalGuid(string guid)
            {
                if (!string.IsNullOrEmpty(guid) && !UnityYamlWriter.Writer.IsBuiltinGuid(guid))
                    ExternalGuids.Add(guid.ToLowerInvariant());
            }

            long AllocateSynthetic(Object o, BuiltinRefKind kind, string key)
            {
                if (m_BuiltinIds.TryGetValue(o, out var existing)) return existing;
                while (m_UsedFileIds.Contains(m_NextSynthetic)) m_NextSynthetic--;
                long id = m_NextSynthetic--;
                m_UsedFileIds.Add(id);
                m_BuiltinIds[o] = id;
                Builtins.Add((id, kind, key));
                return id;
            }

            internal string FormatYamlRef(Object o)
            {
                if (o == null) return "{fileID: 0}";
                if (m_InternalIds.TryGetValue(o, out var local))
                    return $"{{fileID: {local}}}";
                if (o is MonoScript ms && !string.IsNullOrEmpty(ms.m_Guid))
                {
                    RecordExternalGuid(ms.m_Guid);
                    int refType = UnityYamlWriter.Writer.IsBuiltinGuid(ms.m_Guid) ? 0 : 3;
                    return $"{{fileID: {ms.SerializedFileId}, guid: {ms.m_Guid}, type: {refType}}}";
                }
                if (AssetDatabaseRuntime.TryGetLocation(o, out var guid, out var fileId))
                {
                    if (string.Equals(guid, m_SelfGuid, StringComparison.OrdinalIgnoreCase))
                    {
                        Error ??= $"internal object '{o.name}' ({o.GetType().FullName}) missing from file table";
                        return UnityYamlWriter.Writer.UnlocatedReference;
                    }
                    RecordExternalGuid(guid);
                    int refType = UnityYamlWriter.Writer.IsBuiltinGuid(guid) ? 0 : 3;
                    if (refType != 0 && Native.IsReady)
                    {
                        try
                        {
                            var kind = AssetDatabaseRuntime.Info(guid)?.Kind;
                            if (kind is "yaml" or "prefab") refType = 2;
                        }
                        catch (Exception) { }
                    }
                    return $"{{fileID: {fileId}, guid: {guid}, type: {refType}}}";
                }
                if (o is Shader shader && !string.IsNullOrEmpty(shader.m_Name))
                {
                    long sid = AllocateSynthetic(shader, BuiltinRefKind.ShaderByName, shader.m_Name);
                    return $"{{fileID: {sid}}}";
                }
                if (o is Texture2D tex && DefaultTextureName(tex) is { } dtName)
                {
                    long sid = AllocateSynthetic(tex, BuiltinRefKind.DefaultTexture, dtName);
                    return $"{{fileID: {sid}}}";
                }
                Error ??= $"unlocatable object reference to {o.GetType().FullName} '{o.name}'";
                return UnityYamlWriter.Writer.UnlocatedReference;
            }

            internal YText FormatYTextRef(Object o)
            {
                var raw = FormatYamlRef(o);
                var map = YText.Map(flow: true);
                map.Raw = raw;
                return map;
            }

            internal void WriteBinaryRef(BinaryWriter w, Object o)
            {
                if (o == null)
                {
                    w.Write((byte)EncodedRefKind.Null);
                    return;
                }
                if (m_InternalIds.TryGetValue(o, out var local))
                {
                    w.Write((byte)EncodedRefKind.Internal);
                    w.Write(local);
                    return;
                }
                if (AssetDatabaseRuntime.TryGetLocation(o, out var guid, out var fileId))
                {
                    if (string.Equals(guid, m_SelfGuid, StringComparison.OrdinalIgnoreCase))
                    {
                        Error ??= $"internal object '{o.name}' ({o.GetType().FullName}) missing from file table";
                        w.Write((byte)EncodedRefKind.Null);
                        return;
                    }
                    RecordExternalGuid(guid);
                    w.Write((byte)EncodedRefKind.External);
                    w.Write(guid);
                    w.Write(fileId);
                    return;
                }
                if (o is Shader shader && !string.IsNullOrEmpty(shader.m_Name))
                {
                    w.Write((byte)EncodedRefKind.BuiltinShader);
                    w.Write(shader.m_Name);
                    return;
                }
                if (o is Texture2D tex && DefaultTextureName(tex) is { } dtName)
                {
                    w.Write((byte)EncodedRefKind.DefaultTexture);
                    w.Write(dtName);
                    return;
                }
                Error ??= $"unlocatable binary reference to {o.GetType().FullName} '{o.name}'";
                w.Write((byte)EncodedRefKind.Null);
            }
        }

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

        static Object ResolveBuiltin(BuiltinRefKind kind, string key) => kind switch
        {
            BuiltinRefKind.ShaderByName => Shader.Find(key),
            BuiltinRefKind.DefaultTexture => ResolveDefaultTexture(key),
            _ => null,
        };

        readonly struct DecodedRef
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

        static DecodedRef ReadBinaryRef(BinaryReader r)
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

        internal static bool TrySerialize(
            LoadedFile file,
            string assetPath,
            string guid,
            out byte[] payload,
            out HashSet<string> externalGuids,
            out string skipReason)
        {
            payload = null;
            externalGuids = null;
            skipReason = null;
            if (file == null)
            {
                skipReason = "null file";
                return false;
            }

            var objectToId = new Dictionary<Object, long>(file.Objects.Count, ReferenceEqualityComparer.Instance);
            var hierarchyObjects = new HashSet<Object>(ReferenceEqualityComparer.Instance);
            var roots = new List<GameObject>();
            var standalone = new List<(long FileId, Object Obj)>();

            foreach (var pair in file.Objects)
            {
                if (pair.Value == null) continue;
                objectToId[pair.Value] = pair.Key;
            }

            // Collect GameObject hierarchy roots (those without a parent GameObject in file.Objects).
            foreach (var pair in file.Objects)
            {
                if (pair.Value is not GameObject go) continue;
                var parent = go.transform?.parent;
                if (parent != null && objectToId.ContainsKey(parent.gameObject)) continue;
                roots.Add(go);
                foreach (var t in go.GetComponentsInChildren<Transform>(true))
                {
                    hierarchyObjects.Add(t.gameObject);
                    foreach (var c in t.gameObject.GetComponents<Component>())
                        if (c != null) hierarchyObjects.Add(c);
                }
            }

            // Every object in every root hierarchy must have a file ID and a supported writer.
            foreach (var ho in hierarchyObjects)
            {
                if (!objectToId.ContainsKey(ho))
                {
                    skipReason = $"hierarchy object {ho.GetType().FullName} '{ho.name}' has no file id";
                    return false;
                }
                if (ho is Component comp)
                {
                    if (comp is MonoBehaviour)
                    {
                        if (MonoScript.FromType(comp.GetType()) == null)
                        {
                            skipReason = $"MonoBehaviour {comp.GetType().FullName} has no project script GUID";
                            return false;
                        }
                    }
                    else if (!ImportedPrefabDocuments.Writable(comp.GetType()))
                    {
                        skipReason = $"unsupported component type {comp.GetType().FullName}";
                        return false;
                    }
                }
            }

            foreach (var pair in file.Objects)
            {
                if (pair.Value == null || hierarchyObjects.Contains(pair.Value)) continue;
                standalone.Add((pair.Key, pair.Value));
            }
            standalone.Sort((a, b) => a.FileId.CompareTo(b.FileId));

            long mainFileId = 0;
            if (file.MainObject != null && !objectToId.TryGetValue(file.MainObject, out mainFileId))
            {
                skipReason = $"main object {file.MainObject.GetType().FullName} missing from file table";
                return false;
            }

            var encoder = new RefEncoder(objectToId, guid);

            using var bodyStream = new MemoryStream(4096);
            using (var bw = new BinaryWriter(bodyStream, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(standalone.Count);
                foreach (var (fileId, obj) in standalone)
                {
                    if (!TryWriteStandaloneObject(bw, fileId, obj, objectToId, encoder, out skipReason))
                        return false;
                    if (encoder.Error != null)
                    {
                        skipReason = encoder.Error;
                        return false;
                    }
                }

                // Write GameObject hierarchies using ImportedPrefabDocuments YAML format with our
                // unified internal/external/builtin reference resolver.
                string hierarchyYaml = "";
                if (roots.Count > 0)
                {
                    var sb = new StringBuilder(ImportedPrefabDocuments.YamlHeader);
                    foreach (var root in roots)
                    {
                        foreach (var t in root.GetComponentsInChildren<Transform>(true))
                        {
                            var go = t.gameObject;
                            if (!TryAppendHierarchyDocument(sb, go, objectToId[go], objectToId, encoder, out skipReason))
                                return false;
                            foreach (var c in go.GetComponents<Component>())
                            {
                                if (c == null) continue;
                                if (!TryAppendHierarchyDocument(sb, c, objectToId[c], objectToId, encoder, out skipReason))
                                    return false;
                            }
                        }
                    }
                    if (encoder.Error != null)
                    {
                        skipReason = encoder.Error;
                        return false;
                    }
                    hierarchyYaml = sb.ToString();
                }
                bw.Write(hierarchyYaml);

                // Record exact hideFlags and names for every hierarchy object so NotEditable/custom flags round-trip faithfully.
                bw.Write(hierarchyObjects.Count);
                foreach (var ho in hierarchyObjects)
                {
                    bw.Write(objectToId[ho]);
                    bw.Write((uint)ho.HideFlagsNoThrow);
                }
            }

            using var finalStream = new MemoryStream((int)bodyStream.Length + 256);
            using (var fw = new BinaryWriter(finalStream, Encoding.UTF8, leaveOpen: true))
            {
                fw.Write(PayloadMagic);
                fw.Write(PayloadVersion);
                fw.Write(mainFileId);
                fw.Write(file.MainObject?.m_Name ?? "");
                fw.Write(encoder.Builtins.Count);
                foreach (var (sid, kind, key) in encoder.Builtins)
                {
                    fw.Write(sid);
                    fw.Write((byte)kind);
                    fw.Write(key ?? "");
                }
                var bodyBytes = bodyStream.ToArray();
                fw.Write(bodyBytes.Length);
                fw.Write(bodyBytes);
            }
            payload = finalStream.ToArray();
            externalGuids = encoder.ExternalGuids;
            return true;
        }

        static bool TryAppendHierarchyDocument(StringBuilder sb, Object o, long id, Dictionary<Object, long> ids, RefEncoder encoder, out string skipReason)
        {
            skipReason = null;
            var w = new UnityYamlWriter.Writer(sb, ids, null, encoder.FormatYamlRef, null);
            try
            {
                if (o is GameObject go)
                {
                    sb.Append("--- !u!1 &").Append(id).Append("\nGameObject:\n");
                    w.Int("m_ObjectHideFlags", (uint)go.HideFlagsNoThrow);
                    w.Line(1, "m_CorrespondingSourceObject", "{fileID: 0}");
                    w.Line(1, "m_PrefabInstance", "{fileID: 0}");
                    w.Line(1, "m_PrefabAsset", "{fileID: 0}");
                    w.Int("serializedVersion", 6);
                    w.Key("m_Component", 1);
                    foreach (var component in go.GetComponents<Component>())
                        if (component != null)
                            w.Item("component", "{fileID: " + (ids.TryGetValue(component, out var cid) ? cid : 0) + "}", 1);
                    w.Int("m_Layer", go.m_Layer);
                    w.String("m_Name", go.m_Name);
                    w.String("m_TagString", go.m_Tag);
                    w.Line(1, "m_Icon", "{fileID: 0}");
                    w.Int("m_NavMeshLayer", go.m_NavMeshLayer);
                    w.Int("m_StaticEditorFlags", go.m_StaticEditorFlags);
                    w.Bool("m_IsActive", go.m_IsActive);
                    return true;
                }
                var c = (Component)o;
                if (c is MonoBehaviour)
                {
                    sb.Append("--- !u!114 &").Append(id).Append("\nMonoBehaviour:\n");
                    w.ScriptBody(c);
                    return true;
                }
                int classId = EngineTypes.EngineClassIdOf(c.GetType());
                sb.Append("--- !u!").Append(classId).Append(" &").Append(id).Append('\n').Append(c.GetType().Name).Append(":\n");
                w.Int("m_ObjectHideFlags", (uint)c.HideFlagsNoThrow);
                w.Line(1, "m_CorrespondingSourceObject", "{fileID: 0}");
                w.Line(1, "m_PrefabInstance", "{fileID: 0}");
                w.Line(1, "m_PrefabAsset", "{fileID: 0}");
                w.Ref("m_GameObject", c.gameObject);
                c.WriteSerialized(w);
                return true;
            }
            catch (NotSupportedException e)
            {
                skipReason = $"{o.GetType().FullName}: {e.Message}";
                return false;
            }
        }

        static bool TryWriteStandaloneObject(BinaryWriter w, long fileId, Object obj, Dictionary<Object, long> ids, RefEncoder encoder, out string skipReason)
        {
            skipReason = null;
            switch (obj)
            {
                case Shader shader:
                    return TryWriteShader(w, fileId, shader, encoder, out skipReason);
                case ComputeShader compute:
                    return TryWriteComputeShader(w, fileId, compute, out skipReason);
                case RayTracingShader rt:
                    w.Write((byte)ObjectKind.RayTracingShader);
                    w.Write(fileId);
                    w.Write(rt.m_Name ?? "");
                    w.Write((uint)rt.HideFlagsNoThrow);
                    return true;
                case Texture2D tex:
                    return TryWriteTexture2D(w, fileId, tex, out skipReason);
                case Sprite sprite:
                    WriteSprite(w, fileId, sprite, encoder);
                    return true;
                case Mesh mesh:
                    return TryWriteMesh(w, fileId, mesh, out skipReason);
                case SpeedTreeWindAsset wind:
                    return TryWriteSpeedTreeWind(w, fileId, wind, out skipReason);
                case SpeedTreeImporterOutputData stOut:
                    WriteSpeedTreeOutputData(w, fileId, stOut, encoder);
                    return true;
                case Material mat:
                    return TryWriteMaterial(w, fileId, mat, encoder, out skipReason);
                case TextAsset textAsset when textAsset.GetType() == typeof(TextAsset):
                    w.Write((byte)ObjectKind.TextAsset);
                    w.Write(fileId);
                    w.Write(textAsset.m_Name ?? "");
                    w.Write((uint)textAsset.HideFlagsNoThrow);
                    var rawText = textAsset.m_Bytes ?? Array.Empty<byte>();
                    w.Write(rawText.Length);
                    w.Write(rawText);
                    return true;
                case ScriptableObject so:
                    return TryWriteScriptableObject(w, fileId, so, ids, encoder, out skipReason);
                default:
                    skipReason = $"unsupported object type {obj.GetType().FullName}";
                    return false;
            }
        }

        static string EnsureTrailingSeparator(string dir) =>
            string.IsNullOrEmpty(dir) || dir.EndsWith(Path.DirectorySeparatorChar) || dir.EndsWith(Path.AltDirectorySeparatorChar)
                ? dir
                : dir + Path.DirectorySeparatorChar;

        static bool IsSafeFileName(string fileName) =>
            !string.IsNullOrEmpty(fileName)
            && Path.GetFileName(fileName) == fileName
            && fileName != "."
            && fileName != ".."
            && !fileName.Contains("..")
            && fileName.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

        static void WriteTextAtomically(string path, string content)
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

        static bool TryWriteShader(BinaryWriter w, long fileId, Shader shader, RefEncoder encoder, out string skipReason)
        {
            skipReason = null;
            shader.ImportedTextures();
            string genFileName = "";
            string genText = "";
            var genFile = GeneratedShaders.FileOf(shader);
            if (!string.IsNullOrEmpty(genFile))
            {
                var genDir = EnsureTrailingSeparator(Path.GetFullPath(ProjectInfo.UnboundPath("GeneratedShaders")));
                var full = Path.GetFullPath(genFile);
                if (!full.StartsWith(genDir, StringComparison.Ordinal) || !File.Exists(full))
                {
                    skipReason = $"shader file '{genFile}' outside GeneratedShaders or missing";
                    return false;
                }
                genFileName = Path.GetFileName(full);
                genText = File.ReadAllText(full);
            }
            w.Write((byte)ObjectKind.Shader);
            w.Write(fileId);
            w.Write(shader.m_Name ?? "");
            w.Write((uint)shader.HideFlagsNoThrow);
            w.Write(shader.m_RenderQueue);
            w.Write(shader.maximumLOD);
            w.Write(shader.m_SourceKey ?? "");
            w.Write(genFileName);
            w.Write(genText);
            w.Write(shader.m_CustomEditor ?? "");
            w.Write(shader.m_PipelineEditors.Count);
            foreach (var (ed, pipe) in shader.m_PipelineEditors)
            {
                w.Write(ed ?? "");
                w.Write(pipe ?? "");
            }
            w.Write(shader.m_Fallback != null);
            if (shader.m_Fallback != null) w.Write(shader.m_Fallback);
            w.Write(shader.m_FallbackParsed);
            WriteNullableBool(w, shader.m_SourceInstancing);
            WriteNullableBool(w, shader.m_SourceTangentChannel);
            w.Write(shader.m_Properties.Count);
            foreach (var p in shader.m_Properties)
            {
                w.Write(p.Name ?? "");
                w.Write(p.Description ?? "");
                w.Write((int)p.Type);
                WriteVector4(w, p.DefaultValue);
                w.Write(p.DefaultTexture ?? "");
                w.Write((int)p.Dimension);
                WriteVector2(w, p.Range);
                w.Write((int)p.Flags);
                var attrs = p.Attributes ?? Array.Empty<string>();
                w.Write(attrs.Length);
                foreach (var a in attrs) w.Write(a ?? "");
            }
            w.Write(shader.m_DefaultTextures.Count);
            foreach (var kv in shader.m_DefaultTextures)
            {
                w.Write(kv.Key);
                encoder.WriteBinaryRef(w, kv.Value);
            }
            w.Write(shader.m_NonModifiableTextures.Count);
            foreach (var kv in shader.m_NonModifiableTextures)
            {
                w.Write(kv.Key);
                encoder.WriteBinaryRef(w, kv.Value);
            }
            return true;
        }

        static bool TryWriteComputeShader(BinaryWriter w, long fileId, ComputeShader compute, out string skipReason)
        {
            skipReason = null;
            if (string.IsNullOrEmpty(compute.m_File) || !File.Exists(compute.m_File))
            {
                skipReason = "compute shader has no backing file";
                return false;
            }
            var genDir = EnsureTrailingSeparator(Path.GetFullPath(ProjectInfo.UnboundPath("GeneratedShaders")));
            var full = Path.GetFullPath(compute.m_File);
            if (!full.StartsWith(genDir, StringComparison.Ordinal))
            {
                skipReason = $"compute shader file '{compute.m_File}' outside GeneratedShaders";
                return false;
            }
            w.Write((byte)ObjectKind.ComputeShader);
            w.Write(fileId);
            w.Write(compute.m_Name ?? "");
            w.Write((uint)compute.HideFlagsNoThrow);
            w.Write(Path.GetFileName(full));
            w.Write(File.ReadAllText(full));
            return true;
        }

        static bool TryWriteTexture2D(BinaryWriter w, long fileId, Texture2D tex, out string skipReason)
        {
            if (!tex.TryCaptureForArtifactCache(out var d, out skipReason))
                return false;
            w.Write((byte)ObjectKind.Texture2D);
            w.Write(fileId);
            w.Write(tex.m_Name ?? "");
            w.Write((uint)tex.HideFlagsNoThrow);
            w.Write((byte)d.Storage);
            w.Write(d.Width);
            w.Write(d.Height);
            w.Write(d.MipCount);
            w.Write((int)d.Format);
            w.Write((int)d.SourceFormat);
            w.Write(d.SourceMips);
            w.Write(d.Linear);
            w.Write(d.IsReadable);
            w.Write(d.UsageMode);
            w.Write(d.AlphaIsTransparency);
            w.Write(d.IgnoreMipmapLimit);
            w.Write(d.MipmapLimitGroupName ?? "");
            w.Write((int)d.FilterMode);
            w.Write((int)d.WrapU);
            w.Write((int)d.WrapV);
            w.Write((int)d.WrapW);
            w.Write(d.AnisoLevel);
            w.Write(d.MipMapBias);
            if (d.Storage == Texture2D.ArtifactPixelStorage.HdrFloat)
            {
                var levels = d.HdrMips ?? Array.Empty<Color[]>();
                w.Write(levels.Length);
                foreach (var lvl in levels)
                {
                    w.Write(lvl.Length);
                    if (lvl.Length > 0)
                        w.Write(MemoryMarshal.AsBytes(lvl.AsSpan()));
                }
            }
            else
            {
                var bytes = d.Bytes ?? Array.Empty<byte>();
                w.Write(bytes.Length);
                w.Write(bytes);
            }
            return true;
        }

        static void WriteSprite(BinaryWriter w, long fileId, Sprite sprite, RefEncoder encoder)
        {
            var d = sprite.CaptureForArtifactCache();
            w.Write((byte)ObjectKind.Sprite);
            w.Write(fileId);
            w.Write(sprite.m_Name ?? "");
            w.Write((uint)sprite.HideFlagsNoThrow);
            encoder.WriteBinaryRef(w, d.Texture);
            WriteRect(w, d.Rect);
            WriteVector2(w, d.Pivot);
            w.Write(d.PixelsPerUnit);
            WriteVector4(w, d.Border);
            w.Write((int)d.MeshType);
            w.Write(d.Extrude);
            w.Write(d.IsPolygon);
            WriteVector2Array(w, d.Vertices);
            WriteVector2Array(w, d.UV);
            WriteUShortArray(w, d.Triangles);
            if (d.PhysicsShape == null) w.Write(-1);
            else
            {
                w.Write(d.PhysicsShape.Length);
                foreach (var path in d.PhysicsShape) WriteVector2Array(w, path);
            }
            w.Write(d.TextureRect.HasValue);
            if (d.TextureRect.HasValue) WriteRect(w, d.TextureRect.Value);
            w.Write(d.GeometryOverridden);
            w.Write(d.DrawnWithoutTexture);
            w.Write(d.SerializedTextureRectOffset.HasValue);
            if (d.SerializedTextureRectOffset.HasValue) WriteVector2(w, d.SerializedTextureRectOffset.Value);
            w.Write(d.SpriteID.ToString());
            var bones = d.Bones ?? Array.Empty<UnityEngine.U2D.SpriteBone>();
            w.Write(bones.Length);
            foreach (var b in bones)
            {
                w.Write(b.name ?? "");
                w.Write(b.guid ?? "");
                WriteVector3(w, b.position);
                WriteQuaternion(w, b.rotation);
                w.Write(b.length);
                w.Write(b.parentId);
                w.Write(b.color.r); w.Write(b.color.g); w.Write(b.color.b); w.Write(b.color.a);
            }
            WriteBoneWeightArray(w, d.BoneWeights);
            WriteMatrixArray(w, d.BindPoses);
            WriteVector3Array(w, d.Normals);
            WriteVector4Array(w, d.Tangents);
            WriteColor32Array(w, d.Colors);
            if (d.TexCoords == null) w.Write(-1);
            else
            {
                w.Write(d.TexCoords.Length);
                foreach (var ch in d.TexCoords) WriteVector2Array(w, ch);
            }
            w.Write(d.TexCoordsWritten);
            WriteSecondaryTextures(w, d.SecondaryTextures, encoder);
            WriteSecondaryGuids(w, d.SecondaryGuids);
            WriteSecondaryTextures(w, d.OwnSecondaryTextures, encoder);
            WriteSecondaryGuids(w, d.OwnSecondaryGuids);
            w.Write(d.SecondaryBound);
            if (d.ScriptableObjects == null) w.Write(-1);
            else
            {
                w.Write(d.ScriptableObjects.Count);
                foreach (var so in d.ScriptableObjects) encoder.WriteBinaryRef(w, so);
            }
            w.Write((int)d.PackingMode);
            w.Write((int)d.PackingRotation);
            w.Write(d.AtlasScale);
        }

        static void WriteSecondaryTextures(BinaryWriter w, SecondarySpriteTexture[] arr, RefEncoder encoder)
        {
            if (arr == null) { w.Write(-1); return; }
            w.Write(arr.Length);
            foreach (var s in arr)
            {
                w.Write(s.name ?? "");
                encoder.WriteBinaryRef(w, s.texture);
            }
        }

        static void WriteSecondaryGuids(BinaryWriter w, (string Name, string Guid)[] arr)
        {
            if (arr == null) { w.Write(-1); return; }
            w.Write(arr.Length);
            foreach (var (n, g) in arr)
            {
                w.Write(n ?? "");
                w.Write(g ?? "");
            }
        }

        static bool TryWriteMesh(BinaryWriter w, long fileId, Mesh mesh, out string skipReason)
        {
            if (!mesh.PrepareForArtifactCache(out skipReason))
                return false;
            using var engineRead = Mesh.EngineReads();
            w.Write((byte)ObjectKind.Mesh);
            w.Write(fileId);
            w.Write(mesh.m_Name ?? "");
            w.Write((uint)mesh.HideFlagsNoThrow);
            w.Write(mesh.isReadable);
            w.Write((int)mesh.indexFormat);
            WriteBounds(w, mesh.bounds);
            WriteVector3Array(w, mesh.m_Vertices);
            WriteVector3Array(w, mesh.m_Normals);
            WriteVector4Array(w, mesh.m_Tangents);
            WriteColor32Array(w, mesh.m_Colors);
            for (int c = 0; c < 8; c++)
            {
                w.Write(mesh.m_UVDimensions[c]);
                WriteVector4Array(w, mesh.m_UVs[c]);
            }
            w.Write(mesh.m_UVMetrics.Length);
            foreach (var m in mesh.m_UVMetrics) w.Write(m);
            WriteBoneWeightArray(w, mesh.m_BoneWeights);
            WriteMatrixArray(w, mesh.bindposes);
            w.Write(mesh.m_SubMeshes.Count);
            foreach (var sm in mesh.m_SubMeshes)
            {
                w.Write((int)sm.Topology);
                w.Write(sm.BaseVertex);
                w.Write(sm.IndexStart);
                WriteBounds(w, sm.Bounds);
                w.Write(sm.FirstVertex);
                w.Write(sm.VertexCount);
                WriteIntArray(w, sm.Indices);
            }
            int blendCount = mesh.blendShapeCount;
            w.Write(blendCount);
            if (blendCount > 0)
            {
                int vcount = mesh.m_Vertices?.Length ?? 0;
                var dv = new Vector3[vcount];
                var dn = new Vector3[vcount];
                var dt = new Vector3[vcount];
                for (int b = 0; b < blendCount; b++)
                {
                    w.Write(mesh.GetBlendShapeName(b) ?? "");
                    int frames = mesh.GetBlendShapeFrameCount(b);
                    w.Write(frames);
                    for (int f = 0; f < frames; f++)
                    {
                        w.Write(mesh.GetBlendShapeFrameWeight(b, f));
                        mesh.GetBlendShapeFrameVertices(b, f, dv, dn, dt);
                        WriteVector3Array(w, dv);
                        WriteVector3Array(w, dn);
                        WriteVector3Array(w, dt);
                    }
                }
            }
            mesh.CaptureExtraMetadata(out var layout, out bool hasPos, out var boneNameHashes, out uint rootBoneHash, out var compression, out var packedChannels);
            if (layout == null) w.Write(-1);
            else
            {
                w.Write(layout.Length);
                foreach (var d in layout)
                {
                    w.Write((int)d.attribute);
                    w.Write((int)d.format);
                    w.Write(d.dimension);
                    w.Write(d.stream);
                }
            }
            w.Write(hasPos);
            WriteBlittableArray(w, boneNameHashes);
            w.Write(rootBoneHash);
            w.Write((int)compression);
            if (packedChannels == null) w.Write(0);
            else
            {
                w.Write(packedChannels.Length);
                foreach (var (slot, desc, count, bytes) in packedChannels)
                {
                    w.Write(slot);
                    w.Write((int)desc.attribute);
                    w.Write((int)desc.format);
                    w.Write(desc.dimension);
                    w.Write(desc.stream);
                    w.Write(count);
                    w.Write(bytes.Length);
                    w.Write(bytes);
                }
            }
            return true;
        }

        static bool TryWriteSpeedTreeWind(BinaryWriter w, long fileId, SpeedTreeWindAsset wind, out string skipReason)
        {
            skipReason = null;
            if (!wind.TryCaptureConfig9Bytes(out int version, out var bytes))
            {
                skipReason = "SpeedTree8 wind asset is not cached";
                return false;
            }
            w.Write((byte)ObjectKind.SpeedTreeWindAsset);
            w.Write(fileId);
            w.Write(wind.m_Name ?? "");
            w.Write((uint)wind.HideFlagsNoThrow);
            w.Write(version);
            w.Write(bytes.Length);
            w.Write(bytes);
            return true;
        }

        static unsafe void WriteSpeedTreeOutputData(BinaryWriter w, long fileId, SpeedTreeImporterOutputData data, RefEncoder encoder)
        {
            w.Write((byte)ObjectKind.SpeedTreeOutputData);
            w.Write(fileId);
            w.Write(data.m_Name ?? "");
            w.Write((uint)data.HideFlagsNoThrow);
            encoder.WriteBinaryRef(w, data.mainObject);
            var lm = data.lodMaterials ?? new LODMaterials();
            w.Write(lm.materials.Count);
            foreach (var mi in lm.materials)
            {
                encoder.WriteBinaryRef(w, mi?.material);
                w.Write(mi?.defaultName ?? "");
                w.Write(mi?.exported ?? false);
            }
            w.Write(lm.lodToMaterials.Count);
            foreach (var kv in lm.lodToMaterials)
            {
                w.Write(kv.Key);
                w.Write(kv.Value.Count);
                foreach (var idx in kv.Value) w.Write(idx);
            }
            w.Write(lm.matNameToIndex.Count);
            foreach (var kv in lm.matNameToIndex)
            {
                w.Write(kv.Key ?? "");
                w.Write(kv.Value);
            }
            var matIds = data.materialsIdentifiers ?? new List<AssetIdentifier>();
            w.Write(matIds.Count);
            foreach (var id in matIds)
            {
                w.Write(id?.type ?? "");
                w.Write(id?.name ?? "");
            }
            int cfgSize = sizeof(SpeedTreeWindConfig9);
            var cfgBytes = new byte[cfgSize];
            var cfg = data.m_WindConfig;
            fixed (byte* dst = cfgBytes)
                Buffer.MemoryCopy(&cfg, dst, cfgSize, cfgSize);
            w.Write(cfgBytes.Length);
            w.Write(cfgBytes);
            w.Write(data.hasEmbeddedMaterials);
            w.Write(data.hasAlphaClipThreshold);
            w.Write(data.hasTransmissionScale);
            w.Write(data.hasBillboard);
        }

        static bool TryWriteMaterial(BinaryWriter w, long fileId, Material mat, RefEncoder encoder, out string skipReason)
        {
            skipReason = null;
            if (mat.HasUncacheableRuntimeState)
            {
                skipReason = $"material '{mat.name}' has runtime-only buffer/array/matrix properties";
                return false;
            }
            var body = MaterialTypeTree.FileBody(mat, encoder.FormatYTextRef, includeVariantFields: true);
            if (encoder.Error != null)
            {
                skipReason = encoder.Error;
                return false;
            }
            var doc = new YTextDocument { Header = $"--- !u!21 &{fileId}", ClassId = 21, FileId = fileId, ClassName = "Material", Body = body };
            var yaml = UnityYamlText.Write(new List<YTextDocument> { doc });
            w.Write((byte)ObjectKind.Material);
            w.Write(fileId);
            w.Write(mat.m_Name ?? "");
            w.Write((uint)mat.HideFlagsNoThrow);
            w.Write(yaml);
            return true;
        }

        static bool IsSupportedScriptableObjectType(Type type) =>
            !EditorHooks.IsEngineOrEditorAssembly(type.Assembly)
            || type == typeof(UnityEngine.UIElements.StyleSheet)
            || type == typeof(UnityEngine.UIElements.ThemeStyleSheet)
            || type == typeof(UnityEngine.UIElements.VectorImage);

        static bool TryWriteScriptableObject(BinaryWriter w, long fileId, ScriptableObject so, Dictionary<Object, long> ids, RefEncoder encoder, out string skipReason)
        {
            skipReason = null;
            var type = so.GetType();
            if (type.IsGenericType || type.ContainsGenericParameters)
            {
                skipReason = $"generic ScriptableObject {type.FullName}";
                return false;
            }
            if (!IsSupportedScriptableObjectType(type))
            {
                skipReason = $"unsupported engine ScriptableObject {type.FullName}";
                return false;
            }
            var sb = new StringBuilder();
            var writer = new UnityYamlWriter.Writer(sb, ids, null, encoder.FormatYamlRef, null);
            try
            {
                sb.Append("--- !u!114 &").Append(fileId).Append("\nMonoBehaviour:\n");
                writer.Int("m_ObjectHideFlags", (uint)so.HideFlagsNoThrow);
                writer.Line(1, "m_CorrespondingSourceObject", "{fileID: 0}");
                writer.Line(1, "m_PrefabInstance", "{fileID: 0}");
                writer.Line(1, "m_PrefabAsset", "{fileID: 0}");
                writer.Line(1, "m_GameObject", "{fileID: 0}");
                writer.Line(1, "m_Enabled", "1");
                writer.Line(1, "m_EditorHideFlags", "0");
                writer.Line(1, "m_Script", "{fileID: 0}");
                writer.String("m_Name", so.m_Name ?? "");
                writer.Line(1, "m_EditorClassIdentifier", "");
                if (so is ISerializationCallbackReceiver receiver)
                {
                    try { receiver.OnBeforeSerialize(); }
                    catch (Exception e) { Debug.LogException(e); }
                }
                writer.Fields(so, type, 1);
                writer.References(1);
            }
            catch (NotSupportedException e)
            {
                skipReason = $"{type.FullName}: {e.Message}";
                return false;
            }
            if (encoder.Error != null)
            {
                skipReason = encoder.Error;
                return false;
            }
            w.Write((byte)ObjectKind.ScriptableObject);
            w.Write(fileId);
            w.Write(so.m_Name ?? "");
            w.Write((uint)so.HideFlagsNoThrow);
            w.Write(type.FullName ?? "");
            w.Write(type.Assembly.GetName().Name ?? "");
            w.Write(sb.ToString());
            return true;
        }

        // ------------------------------------------------------------------ Deserialization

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

        sealed class PendingSpeedTreeOutput
        {
            internal SpeedTreeImporterOutputData Target;
            internal DecodedRef MainObjectRef;
            internal List<(DecodedRef MatRef, string DefaultName, bool Exported)> Materials;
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

        internal static bool TryDeserialize(byte[] payload, string assetPath, string guid, out LoadedFile file, out string error)
        {
            file = null;
            error = null;
            if (payload == null || payload.Length < 16)
            {
                error = "truncated payload";
                return false;
            }
            var createdObjects = new List<Object>();
            try
            {
                using var outer = new MemoryStream(payload, writable: false);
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
                var pendingSpeedTreeOutputs = new List<PendingSpeedTreeOutput>();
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
                                obj = ReadSpeedTreeOutputShell(br, name, flags, pendingSpeedTreeOutputs);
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
                    var docs = EditStartupDomainReload.ParseYamlDocuments(hierarchyYaml);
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

                    // Pass 3c: SpeedTreeImporterOutputData
                    foreach (var pst in pendingSpeedTreeOutputs)
                    {
                        pst.Target.mainObject = pst.MainObjectRef.Resolve(result.Objects, typeof(GameObject)) as GameObject;
                        pst.Target.lodMaterials.materials.Clear();
                        foreach (var (mref, defName, exported) in pst.Materials)
                        {
                            pst.Target.lodMaterials.materials.Add(new MaterialInfo
                            {
                                material = mref.Resolve(result.Objects, typeof(Material)) as Material,
                                defaultName = defName,
                                exported = exported,
                            });
                        }
                    }

                    // Pass 3d: Materials
                    foreach (var pm in pendingMaterials)
                    {
                        var docs = EditStartupDomainReload.ParseYamlDocuments(pm.Yaml);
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
                        var docs = EditStartupDomainReload.ParseYamlDocuments(pso.Yaml);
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

                // Invoke Awake/OnEnable on restored ScriptableObjects inside LoadCallbacks so
                // runtime tables (e.g. StyleSheet.SetupReferences) initialize faithfully without
                // marking loaded assets dirty.
                if (pendingScriptableObjects.Count > 0)
                {
                    EditorUtility.LoadCallbacks(result.Objects.Values, () =>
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
                        EditorUtility.ClearDirty(o);
                    }
                }
                foreach (var (fid, fl) in hierarchyFlags)
                {
                    if (result.Objects.TryGetValue(fid, out var o) && o != null)
                    {
                        o.SetHideFlagsQuietly(fl);
                        EditorUtility.ClearDirty(o);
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
                    || assemblyName == typeof(UnityEditor.Editor).Assembly.GetName().Name)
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
            if (!string.IsNullOrEmpty(assetFile)) GeneratedShaders.RememberFile(shader, assetFile);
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

        static unsafe SpeedTreeImporterOutputData ReadSpeedTreeOutputShell(BinaryReader r, string name, HideFlags flags, List<PendingSpeedTreeOutput> pending)
        {
            var mainRef = ReadBinaryRef(r);
            int matCount = ReadCheckedCount(r, 3);
            var mats = new List<(DecodedRef, string, bool)>(matCount);
            for (int i = 0; i < matCount; i++)
                mats.Add((ReadBinaryRef(r), r.ReadString(), r.ReadBoolean()));
            int lodMapCount = ReadCheckedCount(r, 8);
            var lodMap = new Dictionary<int, List<int>>(lodMapCount);
            for (int i = 0; i < lodMapCount; i++)
            {
                int key = r.ReadInt32();
                int cnt = ReadCheckedCount(r, 4);
                var list = new List<int>(cnt);
                for (int j = 0; j < cnt; j++) list.Add(r.ReadInt32());
                lodMap[key] = list;
            }
            int nameMapCount = ReadCheckedCount(r, 5);
            var nameMap = new Dictionary<string, int>(nameMapCount);
            for (int i = 0; i < nameMapCount; i++) nameMap[r.ReadString()] = r.ReadInt32();
            int idCount = ReadCheckedCount(r, 2);
            var matIds = new List<AssetIdentifier>(idCount);
            for (int i = 0; i < idCount; i++)
                matIds.Add(new AssetIdentifier(typeof(Material), "x") { type = r.ReadString(), name = r.ReadString() });
            int cfgLen = ReadCheckedCount(r, 1);
            var cfgBytes = r.ReadBytes(cfgLen);
            if (cfgBytes.Length != sizeof(SpeedTreeWindConfig9)) return null;
            SpeedTreeWindConfig9 cfg = default;
            fixed (byte* src = cfgBytes)
                Buffer.MemoryCopy(src, &cfg, sizeof(SpeedTreeWindConfig9), sizeof(SpeedTreeWindConfig9));
            bool hasEmbedded = r.ReadBoolean();
            bool hasAlpha = r.ReadBoolean();
            bool hasTrans = r.ReadBoolean();
            bool hasBillboard = r.ReadBoolean();

            SpeedTreeImporterOutputData data;
            using (ObjectRegistry.AsAssets())
            {
                data = ScriptableObject.CreateInstance<SpeedTreeImporterOutputData>();
                data.m_Name = name;
                data.SetHideFlagsQuietly(flags);
                data.IsPersistentAsset = true;
            }
            data.lodMaterials.lodToMaterials = lodMap;
            data.lodMaterials.matNameToIndex = nameMap;
            data.materialsIdentifiers = matIds;
            data.m_WindConfig = cfg;
            data.hasEmbeddedMaterials = hasEmbedded;
            data.hasAlphaClipThreshold = hasAlpha;
            data.hasTransmissionScale = hasTrans;
            data.hasBillboard = hasBillboard;

            pending.Add(new PendingSpeedTreeOutput
            {
                Target = data,
                MainObjectRef = mainRef,
                Materials = mats,
            });
            return data;
        }

        // ------------------------------------------------------------------ Binary primitive helpers

        static void WriteNullableBool(BinaryWriter w, bool? v) => w.Write(v.HasValue ? (byte)(v.Value ? 2 : 1) : (byte)0);
        static bool? ReadNullableBool(BinaryReader r) => r.ReadByte() switch { 1 => false, 2 => true, _ => null };

        static void WriteVector2(BinaryWriter w, Vector2 v) { w.Write(v.x); w.Write(v.y); }
        static Vector2 ReadVector2(BinaryReader r) => new Vector2(r.ReadSingle(), r.ReadSingle());
        static void WriteVector3(BinaryWriter w, Vector3 v) { w.Write(v.x); w.Write(v.y); w.Write(v.z); }
        static Vector3 ReadVector3(BinaryReader r) => new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        static void WriteVector4(BinaryWriter w, Vector4 v) { w.Write(v.x); w.Write(v.y); w.Write(v.z); w.Write(v.w); }
        static Vector4 ReadVector4(BinaryReader r) => new Vector4(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        static void WriteQuaternion(BinaryWriter w, Quaternion q) { w.Write(q.x); w.Write(q.y); w.Write(q.z); w.Write(q.w); }
        static Quaternion ReadQuaternion(BinaryReader r) => new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        static void WriteRect(BinaryWriter w, Rect rc) { w.Write(rc.x); w.Write(rc.y); w.Write(rc.width); w.Write(rc.height); }
        static Rect ReadRect(BinaryReader r) => new Rect(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        static void WriteBounds(BinaryWriter w, Bounds b) { WriteVector3(w, b.center); WriteVector3(w, b.size); }
        static Bounds ReadBounds(BinaryReader r) => new Bounds(ReadVector3(r), ReadVector3(r));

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

        internal static void WriteBlittableArray<T>(BinaryWriter w, T[] arr) where T : unmanaged
        {
            if (arr == null) { w.Write(-1); return; }
            w.Write(arr.Length);
            if (arr.Length > 0) w.Write(MemoryMarshal.AsBytes(arr.AsSpan()));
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

        static void WriteVector2Array(BinaryWriter w, Vector2[] a) => WriteBlittableArray(w, a);
        static Vector2[] ReadVector2Array(BinaryReader r) => ReadBlittableArray<Vector2>(r);
        static void WriteVector3Array(BinaryWriter w, Vector3[] a) => WriteBlittableArray(w, a);
        static Vector3[] ReadVector3Array(BinaryReader r) => ReadBlittableArray<Vector3>(r);
        static void WriteVector4Array(BinaryWriter w, Vector4[] a) => WriteBlittableArray(w, a);
        static Vector4[] ReadVector4Array(BinaryReader r) => ReadBlittableArray<Vector4>(r);
        static void WriteColor32Array(BinaryWriter w, Color32[] a) => WriteBlittableArray(w, a);
        static Color32[] ReadColor32Array(BinaryReader r) => ReadBlittableArray<Color32>(r);
        static void WriteUShortArray(BinaryWriter w, ushort[] a) => WriteBlittableArray(w, a);
        static ushort[] ReadUShortArray(BinaryReader r) => ReadBlittableArray<ushort>(r);
        static void WriteIntArray(BinaryWriter w, int[] a) => WriteBlittableArray(w, a);
        static int[] ReadIntArray(BinaryReader r) => ReadBlittableArray<int>(r);
        static void WriteBoneWeightArray(BinaryWriter w, BoneWeight[] a) => WriteBlittableArray(w, a);
        static BoneWeight[] ReadBoneWeightArray(BinaryReader r) => ReadBlittableArray<BoneWeight>(r);
        static void WriteMatrixArray(BinaryWriter w, Matrix4x4[] a) => WriteBlittableArray(w, a);
        static Matrix4x4[] ReadMatrixArray(BinaryReader r) => ReadBlittableArray<Matrix4x4>(r);
    }
}

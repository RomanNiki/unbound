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
using static Unbound.Runtime.ScriptedArtifactReader;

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
        internal const int PayloadVersion = ScriptedArtifactReader.PayloadVersion;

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

        internal static string DefaultTextureName(Texture t) => ScriptedArtifactReader.DefaultTextureName(t);

        internal static Texture2D ResolveDefaultTexture(string key) => ScriptedArtifactReader.ResolveDefaultTexture(key);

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

        internal static bool TryDeserialize(byte[] payload, string assetPath, string guid, out LoadedFile file, out string error) =>
            ScriptedArtifactReader.TryDeserialize(payload, assetPath, guid, out file, out error);

        internal static unsafe Object ReadSpeedTreeOutputShell(
            BinaryReader r,
            string name,
            HideFlags flags,
            Action<Action<Dictionary<long, Object>>> addResolver)
        {
            var mainRef = ReadBinaryRef(r);
            int matCount = ReadCheckedCount(r, 3);
            var mats = new List<(DecodedRef MatRef, string DefaultName, bool Exported)>(matCount);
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

            addResolver(objects =>
            {
                data.mainObject = mainRef.Resolve(objects, typeof(GameObject)) as GameObject;
                data.lodMaterials.materials.Clear();
                foreach (var (mref, defName, exported) in mats)
                {
                    data.lodMaterials.materials.Add(new MaterialInfo
                    {
                        material = mref.Resolve(objects, typeof(Material)) as Material,
                        defaultName = defName,
                        exported = exported,
                    });
                }
            });
            return data;
        }

        // ------------------------------------------------------------------ Binary primitive helpers

        static void WriteNullableBool(BinaryWriter w, bool? v) => w.Write(v.HasValue ? (byte)(v.Value ? 2 : 1) : (byte)0);

        static void WriteVector2(BinaryWriter w, Vector2 v) { w.Write(v.x); w.Write(v.y); }
        static void WriteVector3(BinaryWriter w, Vector3 v) { w.Write(v.x); w.Write(v.y); w.Write(v.z); }
        static void WriteVector4(BinaryWriter w, Vector4 v) { w.Write(v.x); w.Write(v.y); w.Write(v.z); w.Write(v.w); }
        static void WriteQuaternion(BinaryWriter w, Quaternion q) { w.Write(q.x); w.Write(q.y); w.Write(q.z); w.Write(q.w); }
        static void WriteRect(BinaryWriter w, Rect rc) { w.Write(rc.x); w.Write(rc.y); w.Write(rc.width); w.Write(rc.height); }
        static void WriteBounds(BinaryWriter w, Bounds b) { WriteVector3(w, b.center); WriteVector3(w, b.size); }

        internal static int ReadCheckedCount(BinaryReader r, int minBytesPerItem = 1, int maxCount = 10_000_000) =>
            ScriptedArtifactReader.ReadCheckedCount(r, minBytesPerItem, maxCount);

        internal static int ReadNullableCheckedCount(BinaryReader r, int minBytesPerItem = 1, int maxCount = 10_000_000) =>
            ScriptedArtifactReader.ReadNullableCheckedCount(r, minBytesPerItem, maxCount);

        internal static void WriteBlittableArray<T>(BinaryWriter w, T[] arr) where T : unmanaged
        {
            if (arr == null) { w.Write(-1); return; }
            w.Write(arr.Length);
            if (arr.Length > 0) w.Write(MemoryMarshal.AsBytes(arr.AsSpan()));
        }

        internal static T[] ReadBlittableArray<T>(BinaryReader r) where T : unmanaged =>
            ScriptedArtifactReader.ReadBlittableArray<T>(r);

        static void WriteVector2Array(BinaryWriter w, Vector2[] a) => WriteBlittableArray(w, a);
        static void WriteVector3Array(BinaryWriter w, Vector3[] a) => WriteBlittableArray(w, a);
        static void WriteVector4Array(BinaryWriter w, Vector4[] a) => WriteBlittableArray(w, a);
        static void WriteColor32Array(BinaryWriter w, Color32[] a) => WriteBlittableArray(w, a);
        static void WriteUShortArray(BinaryWriter w, ushort[] a) => WriteBlittableArray(w, a);
        static void WriteIntArray(BinaryWriter w, int[] a) => WriteBlittableArray(w, a);
        static void WriteBoneWeightArray(BinaryWriter w, BoneWeight[] a) => WriteBlittableArray(w, a);
        static void WriteMatrixArray(BinaryWriter w, Matrix4x4[] a) => WriteBlittableArray(w, a);
    }
}

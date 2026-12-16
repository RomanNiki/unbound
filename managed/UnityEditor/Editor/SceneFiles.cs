using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Unbound.Runtime
{
    /// <summary>
    /// Writes an open scene to its file as the Unity 6000.0.71f1 Editor saves it
    /// (tests/projects/scenesave): every object is one document, ordered by file id; the settings
    /// documents come first (file ids 1 to 4) and SceneRoots last. An object read from the scene
    /// keeps its file id, and its document starts from the one the file has, so whatever Unbound does
    /// not model stays as written and only the fields Unbound writes change (its GameObject's
    /// components, names, flags, its Transform, the serialized fields of its scripts, the fields of
    /// the engine components that declare a writer). A new object gets a new file id (the Editor's
    /// are random per session; a GameObject's components follow it) that it keeps from then on, and
    /// starts from the document the release writes for a new object of its class
    /// (tests/projects/scenesave defaults.unity). Documents of the file Unbound made no object of
    /// (a missing script, a class Unbound does not load) are kept while their GameObject lives.
    /// Prefab instances keep their PrefabInstance document: the instance's engine components and
    /// GameObjects record each written field that differs from their source prefab's as a
    /// modification (as the Editor's own setters record them), its scripts only after
    /// PrefabUtility.RecordPrefabInstancePropertyModifications (measured: a script change alone is
    /// not saved); components and GameObjects added to an instance are listed in m_AddedComponents
    /// and m_AddedGameObjects (the file's entries kept, a new one after the prefab's objects) and
    /// written on stripped documents of their GameObject or parent Transform. In a prefab file new
    /// stand-ins and added components take random ids (prefab-nested).
    /// </summary>
    internal static class SceneFiles
    {
        const int OcclusionCullingSettingsId = 29, RenderSettingsId = 104, LightmapSettingsId = 157, NavMeshSettingsId = 196;
        const int MonoBehaviourId = 114, SceneRootsId = 1660057539;
        /// <summary>SceneRoots' file id: the largest, so it is the last document.</summary>
        const long SceneRootsFileId = long.MaxValue;

        /// <summary>Whether a path names an asset file of the project: relative, under Assets/ or
        /// a package folder inside the project's Packages/ (an embedded package), no <c>..</c>,
        /// with the extension.</summary>
        internal static bool IsAssetPath(string path, string extension)
        {
            var p = ProjectRelative(path).Replace('\\', '/');
            var parts = p.Split('/');
            if (Array.IndexOf(parts, "..") >= 0 || !p.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) return false;
            if (p.StartsWith("Assets/", StringComparison.Ordinal)) return true;
            return parts.Length > 2 && parts[0] == "Packages" && Directory.Exists(Path.Combine(ProjectInfo.ProjectPath, "Packages", parts[1]));
        }

        /// <summary>A path inside the project made relative to it (others are returned as given).</summary>
        internal static string ProjectRelative(string path)
        {
            if (!Path.IsPathRooted(path)) return path;
            var full = Path.GetFullPath(path);
            var relative = MakeProjectRelative(full, Path.GetFullPath(ProjectInfo.ProjectPath));
            return ReferenceEquals(relative, full) ? path : relative;
        }

        internal static string MakeProjectRelative(
            string fullPath,
            string projectPath,
            bool? ignoreCase = null,
            bool? normalizeBackslashes = null)
        {
            bool normalize = normalizeBackslashes ?? OperatingSystem.IsWindows();
            var project = (normalize ? projectPath.Replace('\\', '/') : projectPath).TrimEnd('/') + "/";
            var full = normalize ? fullPath.Replace('\\', '/') : fullPath;
            var comparison = (ignoreCase ?? OperatingSystem.IsWindows())
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            return full.StartsWith(project, comparison) ? full.Substring(project.Length) : fullPath;
        }

        /// <summary>Replaces a file's text whole: written beside it, then moved over it, so a failed
        /// write leaves the file as it was.</summary>
        internal static void WriteFile(string file, string text)
        {
            // A linked file is written where it links to; the temporary file's leading dot keeps the
            // Editor's asset database from importing it.
            if (File.Exists(file) && new FileInfo(file).ResolveLinkTarget(true) is FileSystemInfo target) file = target.FullName;
            bool bytesChanged = !File.Exists(file) || !AssetFiles.Unchanged(File.ReadAllText(file), text);
            var temporary = Path.Combine(Path.GetDirectoryName(file), "." + Path.GetFileName(file) + ".unbound-save");
            try
            {
                File.WriteAllText(temporary, text);
                File.Move(temporary, file, overwrite: true);
                if (!file.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                    AssetDatabaseRuntime.BumpPrefabAssetRevision();
                UnityEditor.ProjectImports.Wrote(file);
                // The Editor imports what it saves (and flushes deferred Transform dirtying when bytes changed).
                UnityEditor.SessionImports.ImportedFile(file, bytesChanged);
            }
            catch
            {
                try { File.Delete(temporary); } catch (IOException) { }
                throw;
            }
        }

        /// <summary>The most recent write/save failure reason (cleared at the start of each Write/Save).</summary>
        internal static string LastWriteError;

        /// <summary>The scene's file text; null (with an error logged) when a part of it cannot be written.</summary>
        internal static string Write(SceneData scene)
        {
            LastWriteError = null;
            return new SceneWriter(WriteTarget.Of(scene)).Write();
        }

        /// <summary>A prefab asset's file text (its hierarchy from <paramref name="target"/>'s root);
        /// null (with an error logged) when a part of it cannot be written.</summary>
        internal static string Write(WriteTarget target)
        {
            LastWriteError = null;
            return new SceneWriter(target).Write();
        }

        /// <summary>What a hierarchy is written as: a scene's file, or a prefab asset's (one root).</summary>
        internal sealed class WriteTarget
        {
            /// <summary>The project path of the file the hierarchy was read from ("" for none).</summary>
            internal string Path;
            /// <summary>The file ids of the objects (those of the file, and those given by saves).</summary>
            internal Dictionary<Object, long> FileIds;
            internal Dictionary<Object, long> StrippedIds;
            internal List<GameObject> Roots;
            /// <summary>The scene written; null for a prefab.</summary>
            internal SceneData Scene;
            internal bool Prefab => Scene == null;
            /// <summary>Instances whose live objects are written as plain objects (an in-session
            /// deleted prefab's live scene objects saved as a new regular prefab).</summary>
            internal HashSet<PrefabInstanceData> FlattenInstances;
            /// <summary>True when a prefab's contents are being replaced wholesale, so unclaimed
            /// prior PrefabInstance documents in the existing file are not kept.</summary>
            internal bool ReplaceAll;
            /// <summary>Prior PrefabInstance file IDs explicitly removed/unlinked in this save.</summary>
            internal HashSet<long> GoneInstances;
            /// <summary>Populated by <see cref="Write"/> with the stripped document file IDs actually
            /// emitted for instance objects in this write pass.</summary>
            internal Dictionary<Object, long> WrittenStrippedIds;

            internal static WriteTarget Of(SceneData scene) => new WriteTarget
            {
                Path = scene.Path, FileIds = scene.FileIds, StrippedIds = scene.StrippedIds, Roots = scene.Roots, Scene = scene,
            };
        }

        /// <summary>Whether the scene can be saved to the path at all (it is loaded, the path names a
        /// scene asset); the reason is logged when not.</summary>
        internal static bool CanSave(SceneData scene, string path)
        {
            LastWriteError = null;
            if (ProjectInfo.ReadOnly)
            {
                LastWriteError = $"Unbound: {path} is not saved: the project is read-only.";
                Debug.LogError(LastWriteError);
                return false;
            }
            if (!scene.IsLoaded)
            {
                LastWriteError = $"Unbound: {path} is not saved: the scene is not loaded.";
                Debug.LogError(LastWriteError);
                return false;
            }
            if (!IsAssetPath(path, ".unity"))
            {
                LastWriteError = $"Unbound: {path} is not saved: a scene is saved under Assets/ (or an embedded package) with the .unity extension.";
                Debug.LogError(LastWriteError);
                return false;
            }
            return true;
        }

        /// <summary>Writes the scene to <paramref name="path"/>, with a new .meta when the file is
        /// new; false, with the reason logged, when it cannot be written.</summary>
        internal static bool Save(SceneData scene, string path)
        {
            if (!CanSave(scene, path)) return false;
            path = ProjectRelative(path);
            string text;
            try { text = Write(scene); }
            catch (NotSupportedException e)
            {
                LastWriteError = $"Unbound: {path} is not saved: {e.Message}";
                Debug.LogError(LastWriteError);
                return false;
            }
            if (text == null) return false;
            try
            {
                var file = Path.Combine(ProjectInfo.ProjectPath, path);
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                WriteFile(file, text);
                UnityEditor.AssetDatabase.ImportWritten(path);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                LastWriteError = $"Unbound: {path} is not saved: {e.Message}";
                Debug.LogError(LastWriteError);
                return false;
            }
            // A save takes the instances' Transform changes (scenesave modification-timing save.after).
            PrefabRecordTiming.SceneSaved();
            if (string.Equals(ProjectRelative(scene.Path), path, StringComparison.Ordinal))
                CapturePrefabBaselines(scene);
            return true;
        }

        /// <summary>The release's documents for new objects: a new scene's settings, and each class's
        /// document as a new component of a GameObject named after the class.</summary>
        internal static class Defaults
        {
            static List<YTextDocument> s_Documents;
            static Dictionary<string, YTextDocument> s_ByClass;

            static void Load()
            {
                if (s_Documents != null) return;
                if (!Compat.NewObjectDocumentsMeasured)
                    throw new NotSupportedException("Unbound has no measured documents of new objects for this Unity release, so it cannot save its scenes");
                using var stream = typeof(SceneFiles).Assembly.GetManifestResourceStream($"Unbound.default-documents-{Compat.DefaultFamily}.unity")
                    ?? throw new InvalidOperationException("the measured documents of new objects are missing from the engine");
                using var reader = new StreamReader(stream);
                s_Documents = UnityYamlText.Parse(reader.ReadToEnd());
                s_ByClass = new Dictionary<string, YTextDocument>(StringComparer.Ordinal);
                var byId = new Dictionary<long, YTextDocument>();
                foreach (var d in s_Documents) byId[d.FileId] = d;
                // A class's document is the one on the GameObject named after it (others there were
                // added as its requirements).
                foreach (var d in s_Documents)
                {
                    if (d.ClassId != EngineTypes.GameObjectId) continue;
                    var name = d.Body.Get("m_Name")?.Text ?? "";
                    var components = d.Body.Get("m_Component");
                    if (name == "UnityEngine.GameObject") s_ByClass["GameObject"] = d;
                    if (components == null) continue;
                    foreach (var item in components.Items)
                    {
                        var id = ParseFileId(item.Get("component"));
                        if (!byId.TryGetValue(id, out var c)) continue;
                        if (name.EndsWith("." + c.ClassName, StringComparison.Ordinal) || !s_ByClass.ContainsKey(c.ClassName))
                            s_ByClass[c.ClassName] = c;
                    }
                }
            }

            /// <summary>A copy of the new-object document of the class (null: none measured).</summary>
            internal static YText Body(string className)
            {
                Load();
                return s_ByClass.TryGetValue(className, out var d) ? d.Body.Clone() : null;
            }

            /// <summary>A new scene's settings document of the class.</summary>
            internal static YTextDocument Settings(int classId)
            {
                Load();
                foreach (var d in s_Documents)
                    if (d.ClassId == classId) return new YTextDocument { Header = d.Header, ClassId = d.ClassId, FileId = d.FileId, ClassName = d.ClassName, Body = d.Body.Clone() };
                throw new NotSupportedException($"no measured {classId} document");
            }
        }

        internal static long ParseFileId(YText reference)
        {
            if (reference == null) return 0;
            var id = reference.Get("fileID");
            return id != null && long.TryParse(id.Text, out var v) ? v : 0;
        }

        static YText Raw(string raw) => YText.Scalar(raw);

        /// <summary>A flow map as the writer gives it (references, vectors).</summary>
        internal static YText FlowValue(string raw)
        {
            if (TryParseSimpleFlowMap(raw, out var fast)) return fast;
            var doc = UnityYamlText.Parse("--- !u!1 &1\nX:\n  v: " + raw + "\n");
            return doc[0].Body.Get("v");
        }

        static bool TryParseSimpleFlowMap(string raw, out YText result)
        {
            result = null;
            if (string.IsNullOrEmpty(raw) || raw.Length < 2 || raw[0] != '{' || raw[raw.Length - 1] != '}') return false;
            var map = YText.Map(flow: true);
            map.Raw = raw;
            int i = 1;
            int end = raw.Length - 1;
            while (i < end)
            {
                while (i < end && raw[i] == ' ') i++;
                if (i >= end) break;
                int keyStart = i;
                while (i < end)
                {
                    char c = raw[i];
                    if (c == ':') break;
                    if (c == '\'' || c == '"' || c == '{' || c == '}' || c == '[' || c == ']' || c == '\n' || c == '\r' || c == ',')
                        return false;
                    i++;
                }
                if (i >= end || raw[i] != ':') return false;
                int keyEnd = i;
                while (keyEnd > keyStart && raw[keyEnd - 1] == ' ') keyEnd--;
                if (keyEnd == keyStart) return false;
                string key = raw.Substring(keyStart, keyEnd - keyStart);
                i++; // skip ':'
                while (i < end && raw[i] == ' ') i++;
                int valStart = i;
                while (i < end)
                {
                    char c = raw[i];
                    if (c == ',') break;
                    if (c == '\'' || c == '"' || c == '{' || c == '}' || c == '[' || c == ']' || c == '\n' || c == '\r' || c == ':')
                        return false;
                    i++;
                }
                int valEnd = i;
                while (valEnd > valStart && raw[valEnd - 1] == ' ') valEnd--;
                map.Add(key, YText.Scalar(raw.Substring(valStart, valEnd - valStart)));
                if (i < end && raw[i] == ',') i++;
            }
            result = map;
            return true;
        }

        // ------------------------------------------------------------ prefab baseline fingerprints

        struct Fingerprint128
        {
            const ulong Offset1 = 14695981039346656037UL;
            const ulong Prime1 = 1099511628211UL;
            const ulong Offset2 = 0x9e3779b97f4a7c15UL;
            const ulong Prime2 = 0xbf58476d1ce4e5b9UL;

            internal ulong H1;
            internal ulong H2;

            internal static Fingerprint128 Create() => new Fingerprint128 { H1 = Offset1, H2 = Offset2 };

            internal void AddU64(ulong v)
            {
                H1 = (H1 ^ v) * Prime1;
                H2 = ((H2 ^ (v + 0x9e3779b97f4a7c15UL)) * Prime2);
                H2 ^= H2 >> 29;
            }

            internal void AddInt(int v) => AddU64((ulong)(uint)v);
            internal void AddLong(long v) => AddU64((ulong)v);
            internal void AddBool(bool v) => AddU64(v ? 1UL : 0UL);
            internal void AddFloat(float v) => AddU64((ulong)(uint)BitConverter.SingleToInt32Bits(v));

            internal void AddVector3(Vector3 v)
            {
                AddFloat(v.x);
                AddFloat(v.y);
                AddFloat(v.z);
            }

            internal void AddQuaternion(Quaternion q)
            {
                AddFloat(q.x);
                AddFloat(q.y);
                AddFloat(q.z);
                AddFloat(q.w);
            }

            internal void AddString(string s)
            {
                if (s == null) { AddU64(0x7fffffffffffffffUL); return; }
                AddInt(s.Length);
                for (int i = 0; i < s.Length; i++) AddU64(s[i]);
            }

            internal void AddStringOrdinalIgnoreCase(string s)
            {
                if (s == null) { AddU64(0x7fffffffffffffffUL); return; }
                AddInt(s.Length);
                for (int i = 0; i < s.Length; i++) AddU64(char.ToLowerInvariant(s[i]));
            }

            internal void AddRef(Object o)
            {
                // Lifetime-aware Unity null check so destroying a referenced asset/object invalidates the fingerprint.
                AddInt(o != null ? o.m_InstanceID : 0);
            }

            internal void AddObjectRef(ObjectRef r)
            {
                AddLong(r.FileId);
                AddStringOrdinalIgnoreCase(r.Guid);
                AddInt(r.Type);
            }
        }

        static bool TryReadFileSignature(string relativePath, out string fullPath, out long length, out long writeTicks)
        {
            fullPath = null;
            length = 0;
            writeTicks = 0;
            if (string.IsNullOrEmpty(relativePath) || string.IsNullOrEmpty(ProjectInfo.ProjectPath)) return false;
            try
            {
                var path = Path.Combine(ProjectInfo.ProjectPath, relativePath);
                if (!File.Exists(path)) return false;
                var info = new FileInfo(path);
                if (info.ResolveLinkTarget(true) is FileInfo target) info = target;
                fullPath = info.FullName;
                length = info.Length;
                writeTicks = info.LastWriteTimeUtc.Ticks;
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        internal static void CapturePrefabBaselines(SceneData scene)
        {
            if (scene == null || string.IsNullOrEmpty(scene.Path)) return;
            if (!TryReadFileSignature(scene.Path, out var fullPath, out var length, out var writeTicks))
            {
                scene.BaselineFilePath = null;
                return;
            }
            scene.BaselineFilePath = fullPath;
            scene.BaselineFileLength = length;
            scene.BaselineFileWriteTicks = writeTicks;
            long assetRev = AssetDatabaseRuntime.PrefabAssetRevision;
            var seen = new HashSet<PrefabInstanceData>(ReferenceEqualityComparer.Instance);
            StringBuilder scratch = null;
            Dictionary<Object, long> emptyIds = null;
            void WalkRoots(Transform t)
            {
                var go = t.gameObject;
                if (!Saved(go)) return;
                var link = PrefabLinks.Of(go);
                if (link?.Instance is PrefabInstanceData data && data.FileId != 0 && !data.Edited && seen.Add(data))
                {
                    if (TryComputeInstanceFingerprint(data, go, flatten: null, requireAllSourcesUnloaded: false, ref scratch, ref emptyIds, out var h1, out var h2))
                    {
                        data.HasBaselineFingerprint = true;
                        data.BaselineHash1 = h1;
                        data.BaselineHash2 = h2;
                        data.BaselineAssetRevision = assetRev;
                    }
                    else
                    {
                        data.HasBaselineFingerprint = false;
                    }
                }
                for (int i = 0; i < t.childCount; i++) WalkRoots(t.GetChild(i));
            }
            foreach (var root in scene.Roots)
                if (root != null) WalkRoots(root.transform);
        }

        internal static bool TryComputePrefabInstanceFingerprintForTests(
            PrefabInstanceData data,
            GameObject root,
            bool requireAllSourcesUnloaded,
            out ulong h1,
            out ulong h2)
        {
            StringBuilder scratch = null;
            Dictionary<Object, long> emptyIds = null;
            return TryComputeInstanceFingerprint(data, root, flatten: null, requireAllSourcesUnloaded, ref scratch, ref emptyIds, out h1, out h2);
        }

        static string FingerprintRefId(Object target) =>
            target != null ? target.m_InstanceID.ToString(System.Globalization.CultureInfo.InvariantCulture) : "0";

        static bool TryComputeInstanceFingerprint(
            PrefabInstanceData data,
            GameObject root,
            HashSet<PrefabInstanceData> flatten,
            bool requireAllSourcesUnloaded,
            ref StringBuilder scratch,
            ref Dictionary<Object, long> emptyIds,
            out ulong h1,
            out ulong h2)
        {
            h1 = 0;
            h2 = 0;
            if (data == null || root == null) return false;
            HashSet<string> checkedGuids = null;
            bool CheckUnloaded(string guid)
            {
                if (!requireAllSourcesUnloaded || string.IsNullOrEmpty(guid)) return true;
                checkedGuids ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!checkedGuids.Add(guid)) return true;
                return !AssetDatabaseRuntime.IsLoaded(guid);
            }
            if (!CheckUnloaded(data.SourceGuid)) return false;

            var fp = Fingerprint128.Create();
            fp.AddStringOrdinalIgnoreCase(data.SourceGuid);
            fp.AddInt(data.RemovedGameObjectRefs.Count);
            for (int i = 0; i < data.RemovedGameObjectRefs.Count; i++)
                fp.AddObjectRef(data.RemovedGameObjectRefs[i]);
            fp.AddInt(data.ConflictDroppedSources?.Count ?? 0);

            PrefabLink ActiveLink(Object o) =>
                PrefabLinks.Of(o) is PrefabLink l && l.Instance != null
                && (flatten == null || !flatten.Contains(l.Instance))
                    ? l : null;

            var localScratch = scratch;
            var localEmptyIds = emptyIds;

            bool Walk(Transform t)
            {
                var go = t.gameObject;
                var goLink = ActiveLink(go);
                if (goLink == null || !ReferenceEquals(goLink.Instance, data)) return true;
                if (!CheckUnloaded(goLink.SourceGuid)) return false;

                fp.AddU64(0x11111111UL);
                fp.AddLong(goLink.SourceFileId);
                fp.AddStringOrdinalIgnoreCase(goLink.SourceGuid);
                // Exact non-structural fields of WriteGameObject:
                fp.AddInt(go.m_Layer);
                fp.AddString(go.m_Name);
                fp.AddString(go.m_Tag);
                fp.AddU64(go.m_NavMeshLayer);
                fp.AddU64(go.m_StaticEditorFlags);
                fp.AddBool(go.m_IsActive);

                var comps = go.m_Components;
                int savedIdx = 0;
                for (int i = 0; i < comps.Count; i++)
                {
                    var c = comps[i];
                    if (c == null || c.m_Destroyed || !Saved(c)) continue;
                    var cLink = ActiveLink(c);
                    if (cLink != null && ReferenceEquals(cLink.Instance, data))
                    {
                        if (!CheckUnloaded(cLink.SourceGuid)) return false;
                        fp.AddU64(0x22222222UL);
                        fp.AddInt(savedIdx);
                        fp.AddLong(cLink.SourceFileId);
                        fp.AddStringOrdinalIgnoreCase(cLink.SourceGuid);
                        if (!HashComponentFields(ref fp, c, ref localScratch, ref localEmptyIds)) return false;
                    }
                    else
                    {
                        // Added unlinked component: hash identity and slot position so add/remove/reorder invalidates baseline.
                        fp.AddU64(0x33333333UL);
                        fp.AddInt(savedIdx);
                        fp.AddInt(c.m_InstanceID);
                    }
                    savedIdx++;
                }
                fp.AddInt(savedIdx);

                int childSavedIdx = 0;
                for (int i = 0; i < t.childCount; i++)
                {
                    var child = t.GetChild(i);
                    var childGo = child.gameObject;
                    if (!Saved(childGo)) continue;
                    var childLink = ActiveLink(childGo);
                    if (childLink != null && ReferenceEquals(childLink.Instance, data))
                    {
                        fp.AddU64(0x44444444UL);
                        fp.AddInt(childSavedIdx);
                        if (!Walk(child)) return false;
                    }
                    else
                    {
                        // Added child GameObject or nested other PrefabInstance.
                        fp.AddU64(0x55555555UL);
                        fp.AddInt(childSavedIdx);
                        fp.AddInt(child.m_InstanceID);
                        fp.AddLong(childLink?.Instance?.FileId ?? 0);
                    }
                    childSavedIdx++;
                }
                fp.AddInt(childSavedIdx);
                return true;
            }

            bool ok = Walk(root.transform);
            scratch = localScratch;
            emptyIds = localEmptyIds;
            if (!ok) return false;
            h1 = fp.H1;
            h2 = fp.H2;
            return true;
        }

        static bool HashComponentFields(ref Fingerprint128 fp, Component c, ref StringBuilder scratch, ref Dictionary<Object, long> emptyIds)
        {
            if (c is MonoBehaviour mb)
            {
                bool considered = !mb.IsPersistentAsset ? PrefabInstances.Considered(mb) : true;
                fp.AddBool(considered);
                if (!considered) return true;
                // Considered MonoBehaviour: fall back to full diff path when saving so script changes are always exact.
                return false;
            }
            var type = c.GetType();
            fp.AddInt(type.MetadataToken);
            if (type == typeof(Transform))
            {
                var tr = (Transform)c;
                fp.AddQuaternion(tr.m_LocalRotation);
                fp.AddVector3(tr.m_LocalPosition);
                fp.AddVector3(tr.m_LocalScale);
                fp.AddBool(tr.m_ConstrainProportionsScale);
                fp.AddVector3(tr.m_LocalEulerAnglesHint);
                return true;
            }
            if (type == typeof(MeshFilter))
            {
                fp.AddRef(((MeshFilter)c).m_Mesh);
                return true;
            }
            if (type == typeof(MeshRenderer))
            {
                var mr = (MeshRenderer)c;
                fp.AddBool(mr.m_Enabled);
                fp.AddInt((int)mr.m_CastShadows);
                fp.AddBool(mr.m_ReceiveShadows);
                fp.AddInt((int)mr.motionVectorGenerationMode);
                fp.AddInt((int)mr.lightProbeUsage);
                fp.AddInt((int)mr.reflectionProbeUsage);
                fp.AddInt((int)mr.rayTracingMode);
                fp.AddBool(mr.rayTracingAccelerationStructureBuildFlagsOverride);
                fp.AddInt((int)mr.rayTracingAccelerationStructureBuildFlags);
                fp.AddU64(mr.renderingLayerMask);
                var mats = mr.m_Materials;
                fp.AddInt(mats.Length);
                for (int i = 0; i < mats.Length; i++) fp.AddRef(mats[i]);
                fp.AddRef(mr.probeAnchor);
                fp.AddInt(mr.m_SortingLayerID);
                fp.AddInt(mr.m_SortingOrder);
                fp.AddFloat(mr.scaleInLightmap);
                fp.AddInt((int)mr.receiveGI);
                fp.AddBool(mr.m_PreserveUVs);
                fp.AddInt(mr.m_MinimumChartSize);
                fp.AddFloat(mr.m_AutoUVMaxDistance);
                fp.AddFloat(mr.m_AutoUVMaxAngle);
                fp.AddBool(mr.m_IgnoreNormalsForChartDetection);
                fp.AddBool(mr.stitchLightmapSeams);
                fp.AddObjectRef(mr.m_LightmapParameters);
                return true;
            }
            if (type == typeof(LODGroup))
            {
                var lod = (LODGroup)c;
                fp.AddVector3(lod.m_LocalReferencePoint);
                fp.AddFloat(lod.m_Size);
                fp.AddInt((int)lod.m_FadeMode);
                fp.AddBool(lod.m_AnimateCrossFading);
                fp.AddBool(lod.m_LastLODIsBillboard);
                var lods = lod.m_LODs;
                fp.AddInt(lods.Length);
                for (int i = 0; i < lods.Length; i++)
                {
                    fp.AddFloat(lods[i].screenRelativeTransitionHeight);
                    fp.AddFloat(lods[i].fadeTransitionWidth);
                    var rs = lods[i].renderers;
                    int rLen = rs?.Length ?? 0;
                    fp.AddInt(rLen);
                    for (int j = 0; j < rLen; j++) fp.AddRef(rs[j]);
                }
                fp.AddBool(lod.m_Enabled);
                return true;
            }
            if (!Writable(type))
            {
                var en = Enabled(c);
                fp.AddInt(en == null ? 0 : en.Value ? 1 : 2);
                return true;
            }
            // All other writable component types (ParticleSystem, Light, Camera, Collider, RectTransform,
            // SkinnedMeshRenderer, AudioSource, Animator, Canvas, etc.): hash WriteSerialized output directly
            // into a single reused StringBuilder using instance-ID references (no AssetDatabaseRuntime.Load).
            scratch ??= new StringBuilder(512);
            emptyIds ??= new Dictionary<Object, long>(ReferenceEqualityComparer.Instance);
            scratch.Clear();
            c.WriteSerialized(new UnityYamlWriter.Writer(scratch, emptyIds, null, FingerprintRefId, null));
            fp.AddInt(scratch.Length);
            for (int i = 0; i < scratch.Length; i++) fp.AddU64(scratch[i]);
            return true;
        }

        /// <summary>The body a writer gives, as a YAML tree.</summary>
        internal static YText Body(Action<UnityYamlWriter.Writer> write, Dictionary<Object, long> ids, AssetDatabaseRuntime.Locations locations,
            Func<Object, string> references = null)
        {
            var sb = new StringBuilder("--- !u!1 &1\nX:\n");
            int start = sb.Length;
            write(new UnityYamlWriter.Writer(sb, ids, null, references, locations));
            if (sb.Length == start) return YText.Map();
            return UnityYamlText.Parse(sb.ToString())[0].Body;
        }

        static bool IsUnlocated(YText v) => v.Kind == YKind.Map && v.Flow && v.Raw == UnityYamlWriter.Writer.UnlocatedReference;

        static bool IsReference(YText v) => v != null && v.Kind == YKind.Map && v.Flow && v.Get("fileID") != null;

        /// <summary>A written value whose references to assets Unbound cannot name (built-in or
        /// imported objects it has no location of) are taken from the file's value at the same
        /// place, else written as none; <paramref name="unlocated"/> counts the latter. Unchanged
        /// scalars and flow maps preserve their original file formatting (e.g. line wrapping).</summary>
        internal static YText Resolve(YText written, YText old, ref int unlocated)
        {
            if (IsUnlocated(written))
            {
                if (IsReference(old) && !IsUnlocated(old)) return old;
                unlocated++;
                return FlowValue("{fileID: 0}");
            }
            if (old != null && (written.Kind == YKind.Scalar || (written.Kind == YKind.Map && written.Flow)) && SameYamlValue(old, written))
                return old;
            if (written.Kind == YKind.Seq)
                for (int i = 0; i < written.Items.Count; i++)
                    written.Items[i] = Resolve(written.Items[i], OldItem(written.Items[i], old, i), ref unlocated);
            else if (written.Kind == YKind.Map && !written.Flow)
                for (int i = 0; i < written.Keys.Count; i++)
                    written.Values[i] = Resolve(written.Values[i], old?.Kind == YKind.Map ? old.Get(written.Keys[i]) : null, ref unlocated);
            return written;
        }

        /// <summary>The file's item standing where a written one does: of a list of one-entry maps (a
        /// material's property lists) the one of the same key, else the one at the same index.</summary>
        static YText OldItem(YText item, YText old, int index)
        {
            if (old == null || old.Kind != YKind.Seq) return null;
            if (item.Kind == YKind.Map && !item.Flow && item.Keys.Count == 1)
            {
                foreach (var candidate in old.Items)
                    if (candidate.Kind == YKind.Map && candidate.Keys.Count == 1 && candidate.Keys[0] == item.Keys[0]) return candidate;
                return null;
            }
            return index < old.Items.Count ? old.Items[index] : null;
        }

        /// <summary>Puts <paramref name="written"/>'s entries into <paramref name="body"/>: a block map
        /// both have is merged, any other value replaced; a key the body lacks goes after the
        /// previous written key.</summary>
        internal static void Overlay(YText body, YText written)
        {
            int unlocated = 0;
            Overlay(body, written, ref unlocated);
        }

        /// <summary>Whether two YAML nodes hold the same parsed value (ignoring line-wrapping and
        /// quoting style differences) so unchanged properties keep their original file formatting
        /// when overlaid on save.</summary>
        static bool SameYamlValue(YText a, YText b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null || a.Kind != b.Kind) return false;
            switch (a.Kind)
            {
                case YKind.Scalar:
                    return string.Equals(a.Raw, b.Raw, StringComparison.Ordinal)
                        || string.Equals(a.Text, b.Text, StringComparison.Ordinal);
                case YKind.Map:
                    if (a.Keys.Count != b.Keys.Count) return false;
                    for (int i = 0; i < a.Keys.Count; i++)
                    {
                        if (!string.Equals(a.Keys[i], b.Keys[i], StringComparison.Ordinal)
                            || !SameYamlValue(a.Values[i], b.Values[i]))
                            return false;
                    }
                    return true;
                case YKind.Seq:
                    if (a.Items.Count != b.Items.Count) return false;
                    for (int i = 0; i < a.Items.Count; i++)
                        if (!SameYamlValue(a.Items[i], b.Items[i])) return false;
                    return true;
                default:
                    return false;
            }
        }

        internal static void Overlay(YText body, YText written, ref int unlocated)
        {
            int insertAt = 0;
            for (int i = 0; i < written.Keys.Count; i++)
            {
                var key = written.Keys[i];
                var value = written.Values[i];
                int at = body.Keys.IndexOf(key);
                if (at < 0)
                {
                    body.Keys.Insert(insertAt, key);
                    body.Values.Insert(insertAt, Resolve(value, null, ref unlocated));
                    insertAt++;
                    continue;
                }
                var old = body.Values[at];
                if (old.Kind == YKind.Map && !old.Flow && value.Kind == YKind.Map && !value.Flow && value.Keys.Count > 0) Overlay(old, value, ref unlocated);
                else
                {
                    var resolved = Resolve(value, old, ref unlocated);
                    if (!SameYamlValue(old, resolved)) body.Values[at] = resolved;
                }
                insertAt = at + 1;
            }
        }

        /// <summary>Whether the class itself declares its writer (a derived class reads fields its
        /// base's writer does not write).</summary>
        internal static bool Writable(Type type) => ImportedPrefabDocuments.Writable(type);

        /// <summary>The fields of a GameObject's document after its header.</summary>
        internal static void WriteGameObject(UnityYamlWriter.Writer w, GameObject go, IEnumerable<long> components)
        {
            w.Int("serializedVersion", 6);
            w.Key("m_Component", 1);
            int count = 0;
            foreach (var id in components)
            {
                w.Item("component", "{fileID: " + id.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}", 1);
                count++;
            }
            if (count == 0) w.Line(1, "m_Component", "[]");
            w.Int("m_Layer", go.m_Layer);
            w.String("m_Name", go.m_Name);
            w.String("m_TagString", go.m_Tag);
            if (go.m_Icon != null)
                Stubs.Ignored("SceneFiles.WriteGameObject(m_Icon)", "GameObject.m_Icon is not serialized when writing scenes or prefabs (writes {fileID: 0})");
            w.Line(1, "m_Icon", "{fileID: 0}");
            w.Int("m_NavMeshLayer", go.m_NavMeshLayer);
            w.Int("m_StaticEditorFlags", go.m_StaticEditorFlags);
            w.Bool("m_IsActive", go.m_IsActive);
        }

        /// <summary>The enabled state a component's document stores (null: it has none).</summary>
        internal static bool? Enabled(Component c) => c switch
        {
            Behaviour b => b.m_Enabled,
            Renderer r => r.m_Enabled,
            Collider col => col.m_Enabled,
            _ => null,
        };

        sealed class SceneWriter
        {
            readonly WriteTarget m_Target;
            SortedDictionary<long, YTextDocument> m_Out = new SortedDictionary<long, YTextDocument>();
            readonly Dictionary<long, YTextDocument> m_Source = new Dictionary<long, YTextDocument>();
            // O(1) index of stripped source documents by (m_PrefabInstance fileId, m_CorrespondingSourceObject fileId, lowercased guid or null).
            readonly Dictionary<(long PiId, long SourceFileId, string SourceGuid), long> m_SourceStripped = new Dictionary<(long, long, string), long>();
            HashSet<long> m_LoadedInstanceIds;
            /// <summary>The file ids of every object written (Unbound's and the file's).</summary>
            readonly Dictionary<Object, long> m_Ids = new Dictionary<Object, long>(ReferenceEqualityComparer.Instance);
            readonly HashSet<long> m_Used = new HashSet<long>();
            /// <summary>The file ids the scene's objects had when they were read or last saved.</summary>
            readonly HashSet<long> m_Known = new HashSet<long>();
            readonly Dictionary<long, Object> m_KnownObjects = new Dictionary<long, Object>();
            /// <summary>The documents of embedded objects written this pass.</summary>
            readonly HashSet<long> m_Embedded = new HashSet<long>();
            readonly Dictionary<long, string> m_KeptEmbeddedClasses = new Dictionary<long, string>();
            readonly HashSet<long> m_LiveGameObjects = new HashSet<long>();
            readonly Dictionary<PrefabInstanceData, InstanceState> m_Instances = new Dictionary<PrefabInstanceData, InstanceState>();
            readonly HashSet<PrefabInstanceData> m_FileInstances = new HashSet<PrefabInstanceData>(ReferenceEqualityComparer.Instance);
            readonly ValueReferences m_ValueRefs = new ValueReferences();
            readonly Dictionary<Object, Dictionary<string, YText>> m_SourceFlattened = new Dictionary<Object, Dictionary<string, YText>>(ReferenceEqualityComparer.Instance);
            readonly SortedSet<string> m_KeptAsRead = new SortedSet<string>(StringComparer.Ordinal);
            readonly SortedSet<string> m_Unwritten = new SortedSet<string>(StringComparer.Ordinal);
            readonly AssetDatabaseRuntime.Locations m_Locations = new AssetDatabaseRuntime.Locations();
            bool m_BaselineFileValid;
            StringBuilder m_FingerprintScratch;
            Dictionary<Object, long> m_FingerprintEmptyIds;
            int m_UnlocatedCount;
            /// <summary>Ids for the first pass of objects whose ids come after it.</summary>
            long m_Provisional;

            sealed class InstanceState
            {
                internal YTextDocument Document;
                internal PrefabInstanceData Data;
                /// <summary>Its topmost GameObject.</summary>
                internal GameObject Root;
                /// <summary>Its modification list is written from the stored modifications.</summary>
                internal bool Rebuild;
                /// <summary>True when the instance matched its load/save baseline fingerprint with
                /// all source prefabs unloaded, so its source PrefabInstance document is kept verbatim.</summary>
                internal bool Unchanged;
                internal Func<Object, Object> ToSource;
                internal Dictionary<long, HashSet<string>> StoredByTarget;
                internal readonly List<(long Target, string Path, YText Value, YText Reference)> Changes = new List<(long, string, YText, YText)>();
                /// <summary>Components added to the instance's GameObjects: the source GameObject, the
                /// component's id and whether it comes after every component of the prefab's.</summary>
                internal readonly List<(long SourceGameObject, long Added, bool Last)> AddedComponents = new List<(long, long, bool)>();
                /// <summary>GameObjects added under the instance's objects: the source Transform of
                /// their parent, their Transform's id and whether they come after every child of the
                /// prefab's.</summary>
                internal readonly List<(long SourceTransform, long Added, bool Last)> AddedGameObjects = new List<(long, long, bool)>();

                internal HashSet<string> StoredPathsFor(long targetFileId)
                {
                    if (StoredByTarget == null)
                    {
                        StoredByTarget = new Dictionary<long, HashSet<string>>();
                        foreach (var m in Data.Stored)
                        {
                            if (m.Target.IsNull) continue;
                            if (!StoredByTarget.TryGetValue(m.Target.FileId, out var set))
                                StoredByTarget[m.Target.FileId] = set = new HashSet<string>(StringComparer.Ordinal);
                            set.Add(m.Path);
                        }
                    }
                    return StoredByTarget.TryGetValue(targetFileId, out var paths) ? paths : null;
                }
            }

            internal SceneWriter(WriteTarget target)
            {
                m_Target = target;
            }

            internal string Write()
            {
                ReadSource();
                m_BaselineFileValid = !m_Target.Prefab && !m_Target.ReplaceAll && m_Target.Scene != null
                    && !string.IsNullOrEmpty(m_Target.Scene.BaselineFilePath)
                    && TryReadFileSignature(m_Target.Path, out var curPath, out var curLen, out var curTicks)
                    && string.Equals(curPath, m_Target.Scene.BaselineFilePath, StringComparison.Ordinal)
                    && curLen == m_Target.Scene.BaselineFileLength
                    && curTicks == m_Target.Scene.BaselineFileWriteTicks;
                foreach (var pair in m_Target.FileIds)
                {
                    if (pair.Key is null) continue;
                    m_Known.Add(pair.Value);
                    m_KnownObjects[pair.Value] = pair.Key;
                    // An object no longer saved (DontSave) is referenced as none, as a new one is; an
                    // object outside the hierarchy (an embedded Mesh) is the file's only while the
                    // file holds its document (a save that dropped it, nothing referencing it, made
                    // it one made by script again).
                    bool ofFile = pair.Key is GameObject || pair.Key is Component || m_Source.ContainsKey(pair.Value);
                    if (pair.Key != null && Saved(pair.Key) && ofFile) { m_Ids[pair.Key] = pair.Value; m_Used.Add(pair.Value); }
                }
                foreach (var id in m_Source.Keys) m_Used.Add(id);
                foreach (var id in m_Target.StrippedIds.Values) m_Used.Add(id);
                if (!m_Target.Prefab)
                {
                    m_Used.Add(SceneRootsFileId);
                    for (long id = 1; id <= 4; id++) m_Used.Add(id);
                }

                var roots = new List<GameObject>();
                foreach (var root in m_Target.Roots)
                    if (root != null && Saved(root)) roots.Add(root);
                // File ids first: references between objects need them all. The objects of prefab
                // instances that the written documents reference are known once they are written:
                // a lightweight recording pass finds them, their stand-ins get ids, then the write pass emits.
                foreach (var root in roots) AssignIds(root.transform);
                m_Recording = true;
                RecordPass(roots);
                m_Recording = false;
                foreach (var root in roots) InstanceIds(root.transform);
                Pass(roots);
                if (m_Unwritten.Count > 0)
                {
                    LastWriteError = $"Unbound: {DisplayPath} is not saved: Unbound cannot write {string.Join(", ", m_Unwritten)} yet.";
                    Debug.LogError(LastWriteError);
                    return null;
                }
                if (m_UnlocatedCount > 0)
                    Debug.LogWarning($"Unbound: {DisplayPath} is saved with {m_UnlocatedCount} references to assets Unbound cannot name (built-in or imported objects it has no location of) written as none.");
                if (m_KeptAsRead.Count > 0)
                    Debug.LogWarning($"Unbound: {DisplayPath} is saved with its {string.Join(", ", m_KeptAsRead)} objects as they were read: Unbound does not write their fields yet, so changes to them are not saved.");
                // The ids the objects have now are theirs from now on (the Editor's saved copy and
                // later saves agree, tests/projects/scenesave BaseCopy).
                foreach (var pair in m_Ids)
                    if (pair.Key != null) m_Target.FileIds[pair.Key] = pair.Value;
                foreach (var pair in m_NewInstances) pair.Key.FileId = pair.Value;
                var writtenStripped = new Dictionary<Object, long>(ReferenceEqualityComparer.Instance);
                foreach (var o in m_Stands)
                    if (o != null && m_Ids.TryGetValue(o, out var sid) && m_Out.TryGetValue(sid, out var doc) && doc.Stripped())
                        writtenStripped[o] = sid;
                m_Target.WrittenStrippedIds = writtenStripped;
                var docs = m_Target.Prefab ? PrefabOrder(m_Out.Values) : new List<YTextDocument>(m_Out.Values);
                return UnityYamlText.Write(docs);
            }

            /// <summary>A prefab's documents in the Editor's order: its GameObjects by file id, each
            /// followed by its components in its component order, then each PrefabInstance by file id
            /// immediately followed by its own stripped documents by file id (a stripped GameObject
            /// followed by the non-stripped components on it), then the rest by file id
            /// (tests/projects/scenesave prefab-nested Outer.prefab, RichVariant.prefab;
            /// tests/projects/prefabstructuralsaves).</summary>
            static List<YTextDocument> PrefabOrder(IEnumerable<YTextDocument> written)
            {
                var byId = new SortedDictionary<long, YTextDocument>();
                foreach (var d in written) byId[d.FileId] = d;
                var ordered = new List<YTextDocument>(byId.Count);
                var placed = new HashSet<long>();
                foreach (var d in byId.Values)
                {
                    if (d.ClassId != EngineTypes.GameObjectId || d.Stripped()) continue;
                    ordered.Add(d);
                    placed.Add(d.FileId);
                    foreach (var item in d.Body.Get("m_Component")?.Items ?? new List<YText>())
                    {
                        long id = ParseFileId(item.Get("component"));
                        if (byId.TryGetValue(id, out var c) && placed.Add(id)) ordered.Add(c);
                    }
                }
                var onStripped = new Dictionary<long, List<YTextDocument>>();
                foreach (var d in byId.Values)
                {
                    if (placed.Contains(d.FileId) || d.Stripped() || d.ClassId == EngineTypes.PrefabInstanceId) continue;
                    long owner = ParseFileId(d.Body.Get("m_GameObject"));
                    if (owner != 0 && byId.TryGetValue(owner, out var go) && go.ClassId == EngineTypes.GameObjectId && go.Stripped())
                    {
                        if (!onStripped.TryGetValue(owner, out var list)) onStripped[owner] = list = new List<YTextDocument>();
                        list.Add(d);
                        placed.Add(d.FileId);
                    }
                }
                var strippedByInstance = new Dictionary<long, List<YTextDocument>>();
                foreach (var d in byId.Values)
                {
                    if (placed.Contains(d.FileId) || !d.Stripped()) continue;
                    long pi = ParseFileId(d.Body.Get("m_PrefabInstance"));
                    if (pi != 0 && byId.TryGetValue(pi, out var piDoc) && piDoc.ClassId == EngineTypes.PrefabInstanceId)
                    {
                        if (!strippedByInstance.TryGetValue(pi, out var list)) strippedByInstance[pi] = list = new List<YTextDocument>();
                        list.Add(d);
                    }
                }
                foreach (var d in byId.Values)
                {
                    if (d.ClassId != EngineTypes.PrefabInstanceId || !placed.Add(d.FileId)) continue;
                    ordered.Add(d);
                    if (strippedByInstance.TryGetValue(d.FileId, out var strippedDocs))
                    {
                        foreach (var sd in strippedDocs)
                        {
                            if (!placed.Add(sd.FileId)) continue;
                            ordered.Add(sd);
                            if (onStripped.TryGetValue(sd.FileId, out var on)) ordered.AddRange(on);
                        }
                    }
                }
                foreach (var d in byId.Values)
                {
                    if (!placed.Add(d.FileId)) continue;
                    ordered.Add(d);
                    if (onStripped.TryGetValue(d.FileId, out var on)) ordered.AddRange(on);
                }
                return ordered;
            }

            /// <summary>First pass: discovers every prefab-instance object referenced by written
            /// documents so <see cref="InstanceIds"/> assigns their stripped stand-in IDs before
            /// <see cref="Pass"/> emits the final documents. Skips prefab-instance diffing and
            /// pruning work that never feeds <see cref="m_Referenced"/>.</summary>
            void RecordPass(List<GameObject> roots)
            {
                var seenInstances = new HashSet<PrefabInstanceData>(ReferenceEqualityComparer.Instance);
                void WalkRecord(Transform t)
                {
                    var go = t.gameObject;
                    var link = Link(go);
                    var components = LiveComponents(go);
                    if (link == null)
                    {
                        foreach (var c in components) RecordComponent(c);
                    }
                    else
                    {
                        var data = link.Instance;
                        if (seenInstances.Add(data) && data.ReferenceObjects.Count > 0)
                        {
                            long id = InstanceFileId(data);
                            bool rebuild = data.Edited || id == 0 || !m_Source.TryGetValue(id, out var doc) || doc.ClassId != EngineTypes.PrefabInstanceId;
                            if (rebuild)
                            {
                                foreach (var referenced in data.ReferenceObjects.Values)
                                    if (referenced != null) Record(referenced);
                            }
                        }
                        foreach (var c in components)
                            if (Link(c) == null) RecordComponent(c);
                    }
                    for (int i = 0; i < t.childCount; i++)
                    {
                        var child = t.GetChild(i);
                        if (Saved(child.gameObject)) WalkRecord(child);
                    }
                }
                foreach (var root in roots) WalkRecord(root.transform);
                if (!m_Target.Prefab && RenderSettings.InEffectFor(m_Target.Scene))
                    RecordWriter(RenderSettings.WriteSerialized);
                // Embedded objects in m_Source that NativeDocuments writes may also reference instance objects.
                foreach (var d in m_Source.Values)
                {
                    if (d.Stripped()) continue;
                    if (!m_KnownObjects.TryGetValue(d.FileId, out var known)) continue;
                    if (known == null || known is GameObject || known is Component || !Saved(known)) continue;
                    int unlocated = 0;
                    NativeDocuments.Write(Clone(d), known, m_Ids, m_Locations, ref unlocated, Record);
                }
            }

            void RecordComponent(Component c)
            {
                if (c is MonoBehaviour)
                {
                    RecordWriter(w => w.ScriptBody(c));
                    return;
                }
                var type = c.GetType();
                if (Writable(type)) RecordWriter(c.WriteSerialized);
            }

            void RecordWriter(Action<UnityYamlWriter.Writer> write)
            {
                m_FingerprintScratch ??= new StringBuilder(512);
                m_FingerprintScratch.Clear();
                write(new UnityYamlWriter.Writer(m_FingerprintScratch, m_Ids, null, Record, m_Locations));
            }

            /// <summary>Writes every document once (the state of a pass starts empty).</summary>
            void Pass(List<GameObject> roots)
            {
                m_Out = new SortedDictionary<long, YTextDocument>();
                m_LiveGameObjects.Clear();
                m_Instances.Clear();
                m_KeptAsRead.Clear();
                m_Unwritten.Clear();
                m_Embedded.Clear();
                m_KeptEmbeddedClasses.Clear();
                m_UnlocatedCount = 0;
                foreach (var root in roots) WriteHierarchy(root.transform);
                if (!m_Target.Prefab) Settings();
                Instances();
                KeepUnclaimed();
                if (!m_Target.Prefab) SceneRoots(roots);
                StrippedForReferences();
                PruneUnreferenced();
            }

            /// <summary>Drops the stripped documents nothing written references (as an instance's
            /// stand-in for an added component goes once the component is applied to the prefab,
            /// tests/projects/scenesave BaseApplied), and so the embedded objects (unmeasured: the
            /// Editor saves what the scene's objects reference); one referenced by another kept one
            /// stays.</summary>
            void PruneUnreferenced()
            {
                bool hasPrunable = m_Embedded.Count > 0;
                if (!hasPrunable)
                {
                    foreach (var d in m_Out.Values)
                    {
                        if (d.Stripped()) { hasPrunable = true; break; }
                    }
                }
                if (!hasPrunable)
                {
                    foreach (var pair in m_KeptEmbeddedClasses)
                        if (m_Out.ContainsKey(pair.Key)) m_KeptAsRead.Add(pair.Value);
                    return;
                }
                while (true)
                {
                    var referenced = new HashSet<long>();
                    void Walk(YText v)
                    {
                        switch (v.Kind)
                        {
                            case YKind.Map when v.Flow:
                                if (v.Get("guid") == null) referenced.Add(ParseFileId(v));
                                break;
                            case YKind.Map:
                                foreach (var child in v.Values) Walk(child);
                                break;
                            case YKind.Seq:
                                foreach (var child in v.Items) Walk(child);
                                break;
                        }
                    }
                    foreach (var d in m_Out.Values) Walk(d.Body);
                    var unused = new List<long>();
                    foreach (var d in m_Out.Values)
                        if ((d.Stripped() || m_Embedded.Contains(d.FileId)) && !referenced.Contains(d.FileId)) unused.Add(d.FileId);
                    if (unused.Count == 0) break;
                    foreach (var id in unused)
                    {
                        m_Out.Remove(id);
                    }
                }
                foreach (var pair in m_KeptEmbeddedClasses)
                    if (m_Out.ContainsKey(pair.Key)) m_KeptAsRead.Add(pair.Value);
            }

            /// <summary>While the first pass runs: the objects of prefab instances written
            /// documents reference.</summary>
            bool m_Recording;
            readonly HashSet<Object> m_Referenced = new HashSet<Object>(ReferenceEqualityComparer.Instance);

            string Record(Object o)
            {
                if (m_Recording && Link(o) != null) m_Referenced.Add(o);
                // An object made by script (a Mesh, a Material) that a scene object references is
                // embedded in the scene by the Editor; Unbound does not embed new objects yet.
                // Objects marked DontSave are written as none, as the Editor writes them.
                if (!o.IsPersistentAsset && !m_Ids.ContainsKey(o) && o is not GameObject && o is not Component && Saved(o))
                    m_Unwritten.Add($"{o.GetType().Name} objects made by script that the scene references (the Editor embeds them in the scene)");
                return null;
            }

            /// <summary>A written body, references noted while recording.</summary>
            YText Written(Action<UnityYamlWriter.Writer> write) => Body(write, m_Ids, m_Locations, Record);

            string DisplayPath => m_Target.Path.Length > 0 ? m_Target.Path : "the untitled scene";

            void ReadSource()
            {
                if (m_Target.Path.Length == 0) return;
                var file = Path.Combine(ProjectInfo.ProjectPath, m_Target.Path);
                if (!File.Exists(file)) return;
                foreach (var d in UnityYamlText.Parse(File.ReadAllText(file)))
                {
                    m_Source[d.FileId] = d;
                    if (d.Stripped())
                    {
                        var piNode = d.Body.Get("m_PrefabInstance");
                        if (piNode == null) continue;
                        long piId = ParseFileId(piNode);
                        if (piId == 0) continue;
                        var srcNode = d.Body.Get("m_CorrespondingSourceObject");
                        long srcFileId = ParseFileId(srcNode);
                        var docGuid = srcNode?.Get("guid")?.Text;
                        string guidKey = docGuid?.ToLowerInvariant();
                        m_SourceStripped.TryAdd((piId, srcFileId, guidKey), d.FileId);
                    }
                }
            }

            // ------------------------------------------------------------ ids

            static readonly System.Random s_Random = new System.Random();

            /// <summary>A new GameObject's file id and the ids after it for its components (the
            /// Editor's are random below 2^31 in a scene; in a prefab each object's is random,
            /// tests/projects/scenesave Made.prefab).</summary>
            long NewIds(int count)
            {
                if (m_Target.Prefab)
                {
                    if (count != 0) throw new InvalidOperationException("a prefab's new objects get one id each");
                    while (true)
                    {
                        long id = s_Random.NextInt64(1, long.MaxValue);
                        if (m_Used.Add(id)) return id;
                    }
                }
                while (true)
                {
                    long first = s_Random.NextInt64(1, int.MaxValue - count - 1);
                    bool free = true;
                    for (int i = 0; i <= count && free; i++) free = !m_Used.Contains(first + i);
                    if (!free) continue;
                    for (int i = 0; i <= count; i++) m_Used.Add(first + i);
                    return first;
                }
            }

            /// <summary>The first free file id after <paramref name="id"/>.</summary>
            long After(long id)
            {
                while (m_Used.Contains(++id)) { }
                m_Used.Add(id);
                return id;
            }

            /// <summary>Whether stripped document <paramref name="d"/> matches <paramref name="link"/>
            /// (same PrefabInstance, source file ID, and source GUID, or a synthetic empty stripped
            /// placeholder without m_PrefabInstance).</summary>
            bool StrippedMatches(YTextDocument d, PrefabLink link, bool allowEmptyBody)
            {
                if (!d.Stripped()) return false;
                var piNode = d.Body.Get("m_PrefabInstance");
                if (piNode == null) return allowEmptyBody;
                long piId = InstanceFileId(link.Instance);
                if (piId == 0 || ParseFileId(piNode) != piId) return false;
                var srcNode = d.Body.Get("m_CorrespondingSourceObject");
                if (ParseFileId(srcNode) != link.SourceFileId) return false;
                var docGuid = srcNode?.Get("guid")?.Text ?? link.Instance.SourceGuid;
                var linkGuid = link.SourceGuid ?? link.Instance.SourceGuid;
                return string.Equals(docGuid, linkGuid, StringComparison.OrdinalIgnoreCase);
            }

            /// <summary>The file's stripped document of the instance's object (0: none).</summary>
            long FileStripped(PrefabLink link)
            {
                long piId = InstanceFileId(link.Instance);
                if (piId == 0 || m_SourceStripped.Count == 0) return 0;
                var linkGuid = link.SourceGuid ?? link.Instance.SourceGuid;
                string linkGuidLower = linkGuid?.ToLowerInvariant();
                if (linkGuidLower != null && m_SourceStripped.TryGetValue((piId, link.SourceFileId, linkGuidLower), out long matched))
                    return matched;
                if (string.Equals(link.Instance.SourceGuid, linkGuid, StringComparison.OrdinalIgnoreCase)
                    && m_SourceStripped.TryGetValue((piId, link.SourceFileId, null), out long implicitMatched))
                    return implicitMatched;
                return 0;
            }

            PrefabLink Link(Object o) =>
                PrefabLinks.Of(o) is PrefabLink link && link.Instance != null
                && (m_Target.FlattenInstances == null || !m_Target.FlattenInstances.Contains(link.Instance))
                    ? link : null;

            /// <summary>The instances that get their first PrefabInstance document this save, with its id.</summary>
            readonly Dictionary<PrefabInstanceData, long> m_NewInstances = new Dictionary<PrefabInstanceData, long>();

            long InstanceFileId(PrefabInstanceData data) =>
                data.FileId != 0 ? data.FileId : m_NewInstances.TryGetValue(data, out var id) ? id : 0;

            void AssignIds(Transform t)
            {
                var go = t.gameObject;
                var link = Link(go);
                var components = LiveComponents(go);
                if (link == null && m_Target.Prefab)
                {
                    if (!m_Ids.ContainsKey(go)) m_Ids[go] = NewIds(0);
                    foreach (var c in components) if (!m_Ids.ContainsKey(c)) m_Ids[c] = NewIds(0);
                }
                else if (link == null)
                {
                    int fresh = 0;
                    foreach (var c in components) if (!m_Ids.ContainsKey(c)) fresh++;
                    if (!m_Ids.ContainsKey(go))
                    {
                        long first = NewIds(fresh);
                        m_Ids[go] = first;
                        foreach (var c in components) if (!m_Ids.ContainsKey(c)) m_Ids[c] = ++first;
                    }
                    else if (fresh > 0)
                    {
                        long first = NewIds(fresh - 1);
                        foreach (var c in components) if (!m_Ids.ContainsKey(c)) m_Ids[c] = first++;
                    }
                }
                else
                {
                    m_FileInstances.Add(link.Instance);
                    // A new instance gets its PrefabInstance's file id now (its stand-ins' ids follow it).
                    if (InstanceFileId(link.Instance) == 0) m_NewInstances[link.Instance] = NewIds(0);
                    // A component added to an instance's GameObject is the scene's own object; a new
                    // one gets its id after the first pass (InstanceIds).
                    foreach (var c in components)
                        if (Link(c) == null && !m_Ids.ContainsKey(c)) m_Ids[c] = --m_Provisional;
                }
                for (int i = 0; i < t.childCount; i++)
                    if (Saved(t.GetChild(i).gameObject)) AssignIds(t.GetChild(i));
            }

            /// <summary>
            /// The ids of an instance's objects that need documents: a stripped stand-in for each one
            /// written documents reference, for the GameObject of a component added to it and for
            /// the GameObject of a referenced script; an added component's own. The file's stand-ins
            /// keep theirs; new ones take the ids after the PrefabInstance's, in hierarchy order (a
            /// GameObject, its components, then its children; measured for one instance:
            /// tests/projects/scenesave, its root and script referenced, a component added to a child).
            /// </summary>
            void InstanceIds(Transform t)
            {
                var go = t.gameObject;
                var link = Link(go);
                if (link != null)
                {
                    var components = LiveComponents(go);
                    bool needed = m_Referenced.Contains(go);
                    foreach (var c in components)
                        if (Link(c) == null || (c is MonoBehaviour && m_Referenced.Contains(c))) needed = true;
                    if (needed) Stand(go, link);
                    foreach (var c in components)
                    {
                        var componentLink = Link(c);
                        if (componentLink == null)
                        {
                            if (m_Ids[c] < 0) m_Ids[c] = InstanceObjectId(link);
                        }
                        else if (m_Referenced.Contains(c)) Stand(c, componentLink);
                    }
                    // A GameObject (or nested PrefabInstance) added under the object hangs from the
                    // stand-in of its Transform; a nested PrefabInstance root Transform also needs its
                    // own stand-in so the outer instance's m_AddedGameObjects can reference it.
                    for (int i = 0; i < t.childCount; i++)
                    {
                        var child = t.GetChild(i);
                        if (!Saved(child.gameObject)) continue;
                        var childLink = Link(child.gameObject);
                        bool nestedOther = Compat.PrefabStructuralSavesMeasured && childLink != null && childLink.Instance != link.Instance;
                        if (childLink == null || nestedOther)
                        {
                            if (Link(t) is PrefabLink transformLink) Stand(t, transformLink);
                            if (nestedOther && Link(child) is PrefabLink childTransformLink) Stand(child, childTransformLink);
                        }
                    }
                }
                for (int i = 0; i < t.childCount; i++)
                    if (Saved(t.GetChild(i).gameObject)) InstanceIds(t.GetChild(i));
            }

            /// <summary>The id of the stripped document standing for an instance's object.</summary>
            void Stand(Object o, PrefabLink link)
            {
                long id = 0;
                if (m_Ids.TryGetValue(o, out var existing) && existing > 0
                    && m_Source.TryGetValue(existing, out var existingDoc) && StrippedMatches(existingDoc, link, allowEmptyBody: true))
                    id = existing;
                if (id == 0) id = FileStripped(link);
                if (id == 0 && !m_Target.StrippedIds.TryGetValue(o, out id)) id = InstanceObjectId(link);
                m_Target.StrippedIds[o] = id;
                m_Used.Add(id);
                m_Ids[o] = id;
                m_Stands.Add(o);
            }

            /// <summary>A new id for an instance's stand-in or added component: in a scene the ids after
            /// the PrefabInstance's (tests/projects/scenesave Base), in a prefab a random one each
            /// (prefab-nested Outer.prefab).</summary>
            long InstanceObjectId(PrefabLink link) => m_Target.Prefab ? NewIds(0) : After(InstanceFileId(link.Instance));

            /// <summary>The instance objects that have stripped documents this save.</summary>
            readonly HashSet<Object> m_Stands = new HashSet<Object>(ReferenceEqualityComparer.Instance);

            /// <summary>The GameObject's components that are saved (live, not HideFlags.DontSave).</summary>
            static List<Component> LiveComponents(GameObject go)
            {
                var list = new List<Component>(go.m_Components.Count);
                foreach (var c in go.m_Components) if (c != null && !c.m_Destroyed && Saved(c)) list.Add(c);
                return list;
            }

            // ------------------------------------------------------------ objects

            YTextDocument Document(Object o, long id, int classId, string className, YText body)
            {
                var doc = new YTextDocument
                {
                    Header = $"--- !u!{classId} &{id}",
                    ClassId = classId,
                    FileId = id,
                    ClassName = className,
                    Body = body,
                };
                m_Out[id] = doc;
                return doc;
            }

            /// <summary>The document a written object starts from: the file's (when it is the same
            /// object's) or a new object's of its class.</summary>
            YText Base(long id, int classId, string className)
            {
                if (m_Known.Contains(id) && m_Source.TryGetValue(id, out var source) && source.ClassId == classId && !source.Stripped())
                    return source.Body.Clone();
                return className == null ? null : Defaults.Body(className);
            }

            void WriteHierarchy(Transform t)
            {
                var go = t.gameObject;
                var link = Link(go);
                var components = LiveComponents(go);
                if (link == null)
                {
                    long goId = m_Ids[go];
                    m_LiveGameObjects.Add(goId);
                    var body = Base(goId, EngineTypes.GameObjectId, "GameObject") ?? throw new InvalidOperationException("no GameObject document");
                    Overlay(body, Written(w => WriteGameObject(w, go, ComponentIds(goId, components))), ref m_UnlocatedCount);
                    Document(go, goId, EngineTypes.GameObjectId, "GameObject", body);
                    foreach (var c in components) WriteComponent(c, go);
                }
                else
                {
                    var state = Instance(link.Instance, go);
                    if (state != null)
                    {
                        if (state.Unchanged)
                        {
                            // Untouched PrefabInstance: its own PrefabInstance document is kept verbatim
                            // from m_Source, while any unlinked added components still write their own documents.
                            for (int i = 0; i < components.Count; i++)
                            {
                                var c = components[i];
                                if (Link(c) == null) WriteComponent(c, go);
                            }
                        }
                        else
                        {
                            Modifications(state, go, link);
                            for (int i = 0; i < components.Count; i++)
                            {
                                var c = components[i];
                                var componentLink = Link(c);
                                if (componentLink == null)
                                {
                                    bool last = true;
                                    for (int j = i + 1; j < components.Count; j++)
                                        if (Link(components[j]) != null) last = false;
                                    AddedComponent(state, c, go, link, last);
                                }
                                else Modifications(state, c, componentLink);
                            }
                        }
                    }
                }
                for (int i = 0; i < t.childCount; i++)
                {
                    var child = t.GetChild(i);
                    if (!Saved(child.gameObject)) continue;
                    // A GameObject or nested PrefabInstance added under an instance's object: listed by
                    // the instance under its parent's source Transform (matches the Unity 6000.0.71f1
                    // Editor, tests/projects/scenesave prefab-nested Outer.prefab, RichVariant.prefab;
                    // tests/projects/prefabstructuralsaves).
                    var childLink = Link(child.gameObject);
                    bool nestedOther = Compat.PrefabStructuralSavesMeasured && childLink != null && childLink.Instance != link?.Instance;
                    if (link != null && (childLink == null || nestedOther) && Link(t) is PrefabLink transformLink && Instance(link.Instance, go) is InstanceState owner && !owner.Unchanged)
                    {
                        bool last = true;
                        for (int j = i + 1; j < t.childCount; j++)
                            if (Link(t.GetChild(j).gameObject)?.Instance == link.Instance) last = false;
                        long addedId = m_Ids.TryGetValue(child, out var cid) ? cid : 0;
                        owner.AddedGameObjects.Add((transformLink.SourceFileId, addedId, last));
                    }
                    WriteHierarchy(child);
                }
            }

            /// <summary>The GameObject's m_Component list: its components in order, with the file's
            /// entries for components Unbound did not load kept after the one before them.</summary>
            IEnumerable<long> ComponentIds(long goId, List<Component> components)
            {
                var ids = new List<long>(components.Count);
                foreach (var c in components) ids.Add(m_Ids[c]);
                if (!m_Known.Contains(goId) || !m_Source.TryGetValue(goId, out var source)) return ids;
                long previous = 0;
                foreach (var item in source.Body.Get("m_Component")?.Items ?? new List<YText>())
                {
                    long id = ParseFileId(item.Get("component"));
                    if (!m_Known.Contains(id) && m_Source.ContainsKey(id))
                    {
                        int at = previous == 0 ? 0 : ids.IndexOf(previous) + 1;
                        ids.Insert(Math.Max(0, at), id);
                    }
                    previous = id;
                }
                return ids;
            }

            void WriteComponent(Component c, GameObject go)
            {
                long id = m_Ids[c];
                var type = c.GetType();
                if (c is MonoBehaviour)
                {
                    var written = Resolve(Written(w => w.ScriptBody(c)), Base(id, MonoBehaviourId, null), ref m_UnlocatedCount);
                    Document(c, id, MonoBehaviourId, "MonoBehaviour", written);
                    return;
                }
                int classId = EngineTypes.EngineClassIdOf(type);
                var className = type.Name;
                var body = Base(id, classId, className);
                if (body == null)
                {
                    m_Unwritten.Add($"new {className} components");
                    return;
                }
                // An instance's GameObject gets its stand-in's id after the first pass.
                long goId = m_Ids.TryGetValue(go, out var known) ? known : 0;
                body.Set("m_GameObject", FlowValue("{fileID: " + goId.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}"));
                if (Enabled(c) is bool enabled && body.Get("m_Enabled") != null) body.Set("m_Enabled", Raw(enabled ? "1" : "0"));
                if (Writable(type)) Overlay(body, Written(c.WriteSerialized), ref m_UnlocatedCount);
                else if (HasFields(body))
                {
                    // A new one would be saved with the release's defaults whatever was set on it.
                    if (!m_Known.Contains(id))
                    {
                        m_Unwritten.Add($"new {className} components");
                        return;
                    }
                    m_KeptAsRead.Add(className);
                }
                Document(c, id, classId, className, body);
            }

            /// <summary>The document fields every component has (no state of its class).</summary>
            static readonly HashSet<string> s_ComponentHeader = new HashSet<string>(StringComparer.Ordinal)
            {
                "m_ObjectHideFlags", "m_CorrespondingSourceObject", "m_PrefabInstance", "m_PrefabAsset", "m_GameObject", "m_Enabled",
            };

            static bool HasFields(YText body)
            {
                foreach (var key in body.Keys) if (!s_ComponentHeader.Contains(key)) return true;
                return false;
            }

            // ------------------------------------------------------------ prefab instances

            InstanceState Instance(PrefabInstanceData data, GameObject root)
            {
                if (m_Instances.TryGetValue(data, out var state)) return state;
                long id = InstanceFileId(data);
                if (id != 0 && m_Source.TryGetValue(id, out var doc) && doc.ClassId == EngineTypes.PrefabInstanceId)
                {
                    bool unchanged = m_BaselineFileValid && !data.Edited && data.HasBaselineFingerprint
                        && data.BaselineAssetRevision == AssetDatabaseRuntime.PrefabAssetRevision
                        && TryComputeInstanceFingerprint(data, root, m_Target.FlattenInstances, requireAllSourcesUnloaded: true,
                            ref m_FingerprintScratch, ref m_FingerprintEmptyIds, out var h1, out var h2)
                        && h1 == data.BaselineHash1 && h2 == data.BaselineHash2;
                    state = new InstanceState { Document = Clone(doc), Rebuild = data.Edited, Unchanged = unchanged };
                }
                else
                    state = new InstanceState { Document = NewInstanceDocument(data, id, root), Rebuild = true };
                state.Data = data;
                state.Root = root;
                m_Instances[data] = state;
                return state;
            }

            /// <summary>A new instance's PrefabInstance document, as the Editor writes one
            /// (tests/projects/scenesave ApiConverted, WritesFinal): its parent, no removed or added
            /// objects, its prefab.</summary>
            YTextDocument NewInstanceDocument(PrefabInstanceData data, long id, GameObject root)
            {
                var parent = root.transform.parent;
                var modification = YText.Map();
                modification.Add("serializedVersion", Raw("3"));
                modification.Add("m_TransformParent", FlowValue("{fileID: " + (parent != null && m_Ids.TryGetValue(parent, out var parentId) ? parentId : 0) + "}"));
                modification.Add("m_Modifications", YText.Seq(flow: true));
                foreach (var key in new[] { "m_RemovedComponents", "m_RemovedGameObjects", "m_AddedGameObjects", "m_AddedComponents" })
                    modification.Add(key, YText.Seq(flow: true));
                var body = YText.Map();
                body.Add("m_ObjectHideFlags", Raw("0"));
                body.Add("serializedVersion", Raw("2"));
                body.Add("m_Modification", modification);
                body.Add("m_SourcePrefab", FlowValue($"{{fileID: 100100000, guid: {data.SourceGuid}, type: 3}}"));
                return new YTextDocument
                {
                    Header = $"--- !u!{EngineTypes.PrefabInstanceId} &{id}", ClassId = EngineTypes.PrefabInstanceId, FileId = id,
                    ClassName = "PrefabInstance", Body = body,
                };
            }

            /// <summary>The modification list of an instance whose stored modifications changed (or a
            /// new one): the stored ones in their order, each as the file had it when it did.</summary>
            void RebuildModifications(InstanceState state, YText list)
            {
                var data = state.Data;
                var file = new Dictionary<(long, string), YText>();
                foreach (var m in list.Items)
                    file.TryAdd((ParseFileId(m.Get("target")), m.Get("propertyPath")?.Text ?? ""), m);
                list.Items.Clear();
                foreach (var stored in data.Stored)
                {
                    if (file.TryGetValue((stored.Target.FileId, stored.Path), out var kept))
                    {
                        list.Items.Add(kept.Clone());
                        continue;
                    }
                    var entry = YText.Map();
                    entry.Add("target", FlowValue(UnityYamlWriter.Writer.ReferenceText(stored.Target.Guid == null
                        ? new ObjectRef(stored.Target.FileId, data.SourceGuid, 3) : stored.Target)));
                    entry.Add("propertyPath", Raw(UnityYamlWriter.Scalar(stored.Path)));
                    entry.Add("value", Raw(UnityYamlWriter.Scalar(stored.Value ?? "")));
                    YText reference;
                    if (data.ReferenceObjects.TryGetValue((stored.Target.FileId, stored.Path), out var referenced))
                        reference = FlowValue(new UnityYamlWriter.Writer(new StringBuilder(), m_Ids, null, Record, m_Locations).ReferenceText(referenced));
                    else reference = FlowValue(UnityYamlWriter.Writer.ReferenceText(stored.Reference));
                    if (IsUnlocated(reference)) reference = FlowValue("{fileID: 0}");
                    entry.Add("objectReference", reference);
                    list.Items.Add(entry);
                }
                list.Flow = list.Items.Count == 0;
            }

            static YTextDocument Clone(YTextDocument d) =>
                new YTextDocument { Header = d.Header, ClassId = d.ClassId, FileId = d.FileId, ClassName = d.ClassName, Body = d.Body.Clone() };

            /// <summary>Records the written fields of an instance's object that differ from its
            /// source's as modifications (scripts only once their changes were recorded).</summary>
            void Modifications(InstanceState state, Object o, PrefabLink link)
            {
                bool script = o is MonoBehaviour;
                // A script's values count as the queries count them (PrefabInstances.Considered); a
                // prefab asset's own (a variant's objects) count as they are when the asset is
                // written, with no record and whether or not they are dirty (matches the Unity
                // 6000.0.71f1 Editor, tests/projects/scenesave prefab-dirty-saves variant.file: the
                // script marked dirty; variantRoot.file: the root alone; variantApi.file:
                // SavePrefabAsset, nothing marked). A prefab whose nested or base prefab was written
                // in the session is not written again (PrefabAssets.RefreshDependents), so a value
                // its source changed since never reaches its file as an override.
                if (script && !o.IsPersistentAsset && !PrefabInstances.Considered(o)) return;
                if (o is Component c && !script && !Writable(c.GetType()) && Enabled(c) == null) return;
                var source = PrefabLinks.Source(o);
                if (source == null) return;
                // A stored modification takes the value the object has now, also one back at its
                // source's (measured: tests/projects/scenesave prefab-writes sceneSave, the root's
                // position after RevertPrefabInstance).
                var stored = state.StoredPathsFor(link.SourceFileId);
                if (stored == null && SameFieldsFast(state, o, source)) return;
                // Compare instance fields (remapping only internal references of this PrefabInstance
                // to their counterparts in the immediate source prefab) against the source object's
                // unremapped fields. Do not remap the source object through nested prefab links, or
                // unchanged internal references inside nested prefabs (such as SkinnedMeshRenderer
                // bone transforms) compare unequal and emit spurious overrides.
                if (!m_SourceFlattened.TryGetValue(source, out var before))
                {
                    var original = PrefabValues.Fields(source, null, m_ValueRefs);
                    before = new Dictionary<string, YText>(StringComparer.Ordinal);
                    foreach (var (path, value) in PrefabValues.Flatten(original)) before[path] = value;
                    m_SourceFlattened[source] = before;
                }
                var toSource = state.ToSource ??= PrefabInstances.ToSource(state.Data);
                var current = PrefabValues.Fields(o, toSource, m_ValueRefs);
                Dictionary<string, YText> liveByPath = null;
                foreach (var (path, value) in PrefabValues.Flatten(current))
                {
                    if ((stored == null || !stored.Contains(path)) && before.TryGetValue(path, out var was) && PrefabValues.Same(was, value)) continue;
                    if (value.Kind == YKind.Map)
                    {
                        liveByPath ??= PrefabValues.ByPath(PrefabValues.Flatten(PrefabValues.Fields(o, null, m_ValueRefs)));
                        var liveRef = liveByPath.TryGetValue(path, out var lr) ? lr : value;
                        state.Changes.Add((link.SourceFileId, path, null, FormatModificationReference(liveRef, m_ValueRefs)));
                    }
                    else
                    {
                        state.Changes.Add((link.SourceFileId, path, value, null));
                    }
                }
            }

            static bool SameFloat(float a, float b) => BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);

            static bool SameVec3(Vector3 a, Vector3 b) => SameFloat(a.x, b.x) && SameFloat(a.y, b.y) && SameFloat(a.z, b.z);

            static bool SameQuat(Quaternion a, Quaternion b) => SameFloat(a.x, b.x) && SameFloat(a.y, b.y) && SameFloat(a.z, b.z) && SameFloat(a.w, b.w);

            bool SameRef(InstanceState state, Object a, Object b)
            {
                bool aNull = a == null;
                bool bNull = b == null;
                if (aNull || bNull) return aNull == bNull;
                if (ReferenceEquals(a, b)) return true;
                var la = Link(a);
                if (la == null || !ReferenceEquals(la.Instance, state.Data)) return false;
                var aSource = PrefabLinks.Source(a);
                return aSource != null && ReferenceEquals(aSource, b);
            }

            /// <summary>Zero-allocation exact equality check for the most frequent scene object types
            /// when there are no stored modifications for the target; returns false on any difference
            /// or uncovered type so the full YAML diff handles it.</summary>
            bool SameFieldsFast(InstanceState state, Object o, Object source)
            {
                if (o.GetType() != source.GetType()) return false;
                if (o is GameObject go)
                {
                    var s = (GameObject)source;
                    return go.m_Layer == s.m_Layer
                        && go.m_Name == s.m_Name
                        && go.m_Tag == s.m_Tag
                        && go.m_NavMeshLayer == s.m_NavMeshLayer
                        && go.m_StaticEditorFlags == s.m_StaticEditorFlags
                        && go.m_IsActive == s.m_IsActive;
                }
                if (o is Component c)
                {
                    var type = c.GetType();
                    if (type == typeof(Transform))
                    {
                        var t = (Transform)c;
                        var s = (Transform)source;
                        return SameQuat(t.m_LocalRotation, s.m_LocalRotation)
                            && SameVec3(t.m_LocalPosition, s.m_LocalPosition)
                            && SameVec3(t.m_LocalScale, s.m_LocalScale)
                            && t.m_ConstrainProportionsScale == s.m_ConstrainProportionsScale
                            && SameVec3(t.m_LocalEulerAnglesHint, s.m_LocalEulerAnglesHint);
                    }
                    if (type == typeof(MeshFilter))
                    {
                        return SameRef(state, ((MeshFilter)c).m_Mesh, ((MeshFilter)source).m_Mesh);
                    }
                    if (type == typeof(MeshRenderer))
                    {
                        var mr = (MeshRenderer)c;
                        var s = (MeshRenderer)source;
                        if (mr.m_Enabled != s.m_Enabled
                            || mr.m_CastShadows != s.m_CastShadows
                            || mr.m_ReceiveShadows != s.m_ReceiveShadows
                            || mr.motionVectorGenerationMode != s.motionVectorGenerationMode
                            || mr.lightProbeUsage != s.lightProbeUsage
                            || mr.reflectionProbeUsage != s.reflectionProbeUsage
                            || mr.rayTracingMode != s.rayTracingMode
                            || mr.rayTracingAccelerationStructureBuildFlagsOverride != s.rayTracingAccelerationStructureBuildFlagsOverride
                            || mr.rayTracingAccelerationStructureBuildFlags != s.rayTracingAccelerationStructureBuildFlags
                            || mr.renderingLayerMask != s.renderingLayerMask
                            || mr.m_SortingLayerID != s.m_SortingLayerID
                            || mr.m_SortingOrder != s.m_SortingOrder
                            || !SameFloat(mr.scaleInLightmap, s.scaleInLightmap)
                            || mr.receiveGI != s.receiveGI
                            || mr.m_PreserveUVs != s.m_PreserveUVs
                            || mr.m_MinimumChartSize != s.m_MinimumChartSize
                            || !SameFloat(mr.m_AutoUVMaxDistance, s.m_AutoUVMaxDistance)
                            || !SameFloat(mr.m_AutoUVMaxAngle, s.m_AutoUVMaxAngle)
                            || mr.m_IgnoreNormalsForChartDetection != s.m_IgnoreNormalsForChartDetection
                            || mr.stitchLightmapSeams != s.stitchLightmapSeams
                            || mr.m_LightmapParameters.FileId != s.m_LightmapParameters.FileId
                            || mr.m_LightmapParameters.Type != s.m_LightmapParameters.Type
                            || !string.Equals(mr.m_LightmapParameters.Guid, s.m_LightmapParameters.Guid, StringComparison.OrdinalIgnoreCase)
                            || !SameRef(state, mr.probeAnchor, s.probeAnchor)
                            || mr.m_Materials.Length != s.m_Materials.Length)
                            return false;
                        for (int i = 0; i < mr.m_Materials.Length; i++)
                            if (!SameRef(state, mr.m_Materials[i], s.m_Materials[i])) return false;
                        return true;
                    }
                    if (type == typeof(LODGroup))
                    {
                        var lod = (LODGroup)c;
                        var s = (LODGroup)source;
                        if (!SameVec3(lod.m_LocalReferencePoint, s.m_LocalReferencePoint)
                            || !SameFloat(lod.m_Size, s.m_Size)
                            || lod.m_FadeMode != s.m_FadeMode
                            || lod.m_AnimateCrossFading != s.m_AnimateCrossFading
                            || lod.m_LastLODIsBillboard != s.m_LastLODIsBillboard
                            || lod.m_Enabled != s.m_Enabled
                            || lod.m_LODs.Length != s.m_LODs.Length)
                            return false;
                        for (int i = 0; i < lod.m_LODs.Length; i++)
                        {
                            if (!SameFloat(lod.m_LODs[i].screenRelativeTransitionHeight, s.m_LODs[i].screenRelativeTransitionHeight)
                                || !SameFloat(lod.m_LODs[i].fadeTransitionWidth, s.m_LODs[i].fadeTransitionWidth))
                                return false;
                            var r1 = lod.m_LODs[i].renderers ?? Array.Empty<Renderer>();
                            var r2 = s.m_LODs[i].renderers ?? Array.Empty<Renderer>();
                            if (r1.Length != r2.Length) return false;
                            for (int j = 0; j < r1.Length; j++)
                                if (!SameRef(state, r1[j], r2[j])) return false;
                        }
                        return true;
                    }
                    if (c is not MonoBehaviour && !Writable(type))
                    {
                        return Enabled(c) == Enabled((Component)source);
                    }
                }
                return false;
            }

            /// <summary>Formats an overridden object reference for a PrefabInstance modification:
            /// objects in this file (including stripped stand-ins of prefab instances) use local
            /// fileIDs and receive stand-ins on demand if not yet recorded; persistent assets
            /// use external GUID references.</summary>
            YText FormatModificationReference(YText liveRef, ValueReferences refs)
            {
                if (liveRef == null || liveRef.Kind != YKind.Map) return FlowValue("{fileID: 0}");
                if (liveRef.Get("guid") != null) return liveRef;
                var target = refs.ObjectOf(liveRef);
                if (target == null) return FlowValue("{fileID: 0}");
                if (Link(target) is PrefabLink targetLink && m_FileInstances.Contains(targetLink.Instance))
                {
                    if (target is MonoBehaviour mb && Link(mb.gameObject) is PrefabLink goLink && !m_Stands.Contains(mb.gameObject))
                        Stand(mb.gameObject, goLink);
                    if (!m_Stands.Contains(target))
                        Stand(target, targetLink);
                }
                var written = FlowValue(new UnityYamlWriter.Writer(new StringBuilder(), m_Ids, null, Record, m_Locations).ReferenceText(target));
                if (IsUnlocated(written))
                {
                    m_UnlocatedCount++;
                    return FlowValue("{fileID: 0}");
                }
                return written;
            }

            void AddedComponent(InstanceState state, Component c, GameObject go, PrefabLink goLink, bool last)
            {
                state.AddedComponents.Add((goLink.SourceFileId, m_Ids[c], last));
                // Written as any component, on the stand-in of its GameObject (engine components:
                // prefab-nested Outer.prefab, RichVariant.prefab).
                WriteComponent(c, go);
            }

            /// <summary>The stripped document standing for an instance's object: the file's, else a
            /// new one (a script's names its script and the stand-in of its GameObject, as Unity's
            /// stripped MonoBehaviour documents do).</summary>
            void StandDocument(Object o)
            {
                long id = m_Ids[o];
                if (m_Out.ContainsKey(id)) return;
                var link = Link(o);
                if (m_Source.TryGetValue(id, out var file) && StrippedMatches(file, link, allowEmptyBody: true))
                {
                    m_Out[id] = Clone(file);
                    return;
                }
                int classId = o is GameObject ? EngineTypes.GameObjectId : o is MonoBehaviour ? MonoBehaviourId : EngineTypes.EngineClassIdOf(o.GetType());
                var body = YText.Map();
                body.Add("m_CorrespondingSourceObject", FlowValue($"{{fileID: {link.SourceFileId}, guid: {link.SourceGuid}, type: 3}}"));
                body.Add("m_PrefabInstance", FlowValue("{fileID: " + InstanceFileId(link.Instance) + "}"));
                body.Add("m_PrefabAsset", FlowValue("{fileID: 0}"));
                if (o is MonoBehaviour mb)
                {
                    var go = mb.gameObject;
                    body.Add("m_GameObject", FlowValue("{fileID: " + (m_Stands.Contains(go) ? m_Ids[go] : 0) + "}"));
                    body.Add("m_Enabled", Raw("1"));
                    body.Add("m_EditorHideFlags", Raw("0"));
                    body.Add("m_Script", FlowValue(new UnityYamlWriter.Writer(new StringBuilder(), m_Ids, null, null, m_Locations).MonoScriptReference(mb.GetType())));
                    body.Add("m_Name", Raw(""));
                    body.Add("m_EditorClassIdentifier", Raw(""));
                }
                var className = o is GameObject ? "GameObject" : o is MonoBehaviour ? "MonoBehaviour" : o.GetType().Name;
                m_Out[id] = new YTextDocument { Header = $"--- !u!{classId} &{id} stripped", ClassId = classId, FileId = id, ClassName = className, Body = body };
            }

            void Instances()
            {
                foreach (var state in m_Instances.Values)
                {
                    if (state == null) continue;
                    if (state.Unchanged)
                    {
                        m_Out[state.Document.FileId] = state.Document;
                        continue;
                    }
                    var modification = state.Document.Body.Get("m_Modification");
                    var list = modification?.Get("m_Modifications");
                    if (list == null) continue;
                    if (state.Rebuild) RebuildModifications(state, list);
                    ApplyModifications(list, state.Changes, state.Data.SourceGuid);
                    modification.Set("m_AddedComponents", AddedList(state, modification.Get("m_AddedComponents"), state.AddedComponents, "components", false));
                    modification.Set("m_AddedGameObjects", AddedList(state, modification.Get("m_AddedGameObjects"), state.AddedGameObjects, "GameObjects", true));
                    RemovedComponents(state, modification);
                    RemovedGameObjects(state, modification);
                    m_Out[state.Document.FileId] = state.Document;
                }
            }

            static bool HasConflictingAddedComponent(GameObject go, Component sourceComponent)
            {
                var sourceType = sourceComponent.GetType();
                foreach (var c in go.m_Components)
                    if (c != null && !c.m_Destroyed && PrefabLinks.Of(c) == null && ComponentFactory.Conflicts(sourceType, c.GetType()))
                        return true;
                return false;
            }

            /// <summary>The source components the instance's GameObjects lack: the file's entries
            /// for those still missing, then each newly removed one (unmeasured: no measured save
            /// has one), as references to the prefab's components.</summary>
            void RemovedComponents(InstanceState state, YText modification)
            {
                var data = state.Data;
                var removed = new List<(long FileId, string Guid)>();
                var liveGos = new List<GameObject>();
                HashSet<(long FileId, string Guid)> presentAll = null;
                HashSet<(long FileId, string Guid)> presentOnGo = null;
                foreach (var o in PrefabInstances.ObjectsOf(data, state.Root))
                {
                    if (o is not GameObject go || PrefabLinks.Source(go) is not GameObject sourceGo) continue;
                    liveGos.Add(go);
                    if (presentOnGo == null) presentOnGo = new HashSet<(long, string)>();
                    else presentOnGo.Clear();
                    foreach (var c in go.m_Components)
                    {
                        if (c == null || c.m_Destroyed) continue;
                        var cl = PrefabLinks.Of(c);
                        if (cl != null && ReferenceEquals(cl.Instance, data))
                        {
                            var key = (cl.SourceFileId, (cl.SourceGuid ?? data.SourceGuid ?? "").ToLowerInvariant());
                            presentOnGo.Add(key);
                            (presentAll ??= new HashSet<(long, string)>()).Add(key);
                        }
                    }
                    foreach (var sc in sourceGo.m_Components)
                    {
                        if (sc == null || sc.m_Destroyed) continue;
                        if (!m_Locations.TryGet(sc, out var guid, out var fileId, out _)) continue;
                        if (presentOnGo.Contains((fileId, (guid ?? "").ToLowerInvariant()))) continue;
                        // Fallback check in case of nested variant/link indirection
                        if (PrefabInstances.Counterpart(go, sc, data) != null) continue;
                        if (m_Target.Prefab || data.ConflictDroppedSources == null
                            || !data.ConflictDroppedSources.Contains((go, fileId))
                            || !HasConflictingAddedComponent(go, sc))
                            removed.Add((fileId, guid));
                    }
                }
                var existingItems = modification.Get("m_RemovedComponents")?.Items;
                if (removed.Count == 0 && (existingItems == null || existingItems.Count == 0))
                {
                    var empty = YText.Seq(flow: true);
                    modification.Set("m_RemovedComponents", empty);
                    return;
                }
                var removedIds = new HashSet<long>();
                foreach (var r in removed) removedIds.Add(r.FileId);
                var list = YText.Seq();
                var listed = new HashSet<long>();
                if (existingItems != null)
                {
                    foreach (var item in existingItems)
                    {
                        long id = ParseFileId(item);
                        var itemGuid = (item.Get("guid")?.Text ?? data.SourceGuid ?? "").ToLowerInvariant();
                        // Keep an existing entry unless the loaded source component is actually present
                        // on a live GameObject of this instance (e.g. restored). Entries for unloaded
                        // components or components whose owning GameObject is also in m_RemovedGameObjects
                        // stay preserved (matches the Unity 6000.0.71f1 Editor).
                        var loaded = AssetDatabaseRuntime.Load(itemGuid, id, typeof(Component)) as Component;
                        if (loaded != null && !removedIds.Contains(id)
                            && IsSourceComponentPresentInInstance(data, liveGos, presentAll, loaded, id, itemGuid))
                            continue;
                        list.Items.Add(item.Clone());
                        listed.Add(id);
                    }
                }
                foreach (var (fileId, guid) in removed)
                    if (listed.Add(fileId)) list.Items.Add(FlowValue($"{{fileID: {fileId}, guid: {guid}, type: 3}}"));
                list.Flow = list.Items.Count == 0;
                modification.Set("m_RemovedComponents", list);
            }

            static bool IsSourceComponentPresentInInstance(
                PrefabInstanceData data,
                List<GameObject> liveGos,
                HashSet<(long FileId, string Guid)> presentAll,
                Component sourceComponent,
                long fileId,
                string guid)
            {
                if (presentAll != null && presentAll.Contains((fileId, guid))) return true;
                for (int i = 0; i < liveGos.Count; i++)
                    if (PrefabInstances.Counterpart(liveGos[i], sourceComponent, data) != null)
                        return true;
                return false;
            }

            /// <summary>The source GameObjects removed from the instance (loaded from disk or
            /// destroyed in-session, non-recursive under a removed parent) that are still absent
            /// (matches the Unity 6000.0.71f1 Editor, tests/projects/prefabstructuralsaves).</summary>
            void RemovedGameObjects(InstanceState state, YText modification)
            {
                if (!Compat.PrefabStructuralSavesMeasured) return;
                var data = state.Data;
                var existingItems = modification.Get("m_RemovedGameObjects")?.Items;
                if ((existingItems == null || existingItems.Count == 0) && data.RemovedGameObjectRefs.Count == 0)
                {
                    modification.Set("m_RemovedGameObjects", YText.Seq(flow: true));
                    return;
                }
                var presentSources = new HashSet<GameObject>(ReferenceEqualityComparer.Instance);
                foreach (var o in PrefabInstances.ObjectsOf(data, state.Root))
                    if (o is GameObject go && PrefabLinks.Source(go) is GameObject sgo) presentSources.Add(sgo);
                var list = YText.Seq();
                var listed = new HashSet<(string Guid, long FileId)>();
                if (existingItems != null)
                {
                    foreach (var item in existingItems)
                    {
                        long id = ParseFileId(item);
                        var guid = (item.Get("guid")?.Text ?? data.SourceGuid ?? "").ToLowerInvariant();
                        var loaded = AssetDatabaseRuntime.Load(guid, id, typeof(GameObject)) as GameObject;
                        if (loaded != null && presentSources.Contains(loaded)) continue;
                        if (listed.Add((guid, id))) list.Items.Add(item.Clone());
                    }
                }
                foreach (var rRef in data.RemovedGameObjectRefs)
                {
                    if (rRef.IsNull) continue;
                    var guid = (rRef.Guid ?? data.SourceGuid ?? "").ToLowerInvariant();
                    var loaded = AssetDatabaseRuntime.Load(guid, rRef.FileId, typeof(GameObject)) as GameObject;
                    if (loaded != null && presentSources.Contains(loaded)) continue;
                    if (listed.Add((guid, rRef.FileId)))
                        list.Items.Add(FlowValue($"{{fileID: {rRef.FileId}, guid: {guid}, type: 3}}"));
                }
                list.Flow = list.Items.Count == 0;
                modification.Set("m_RemovedGameObjects", list);
            }

            /// <summary>
            /// An instance's list of added components or GameObjects: the file's entries in their order,
            /// then one for each newly added object. An entry stays as written for an object Unbound did
            /// not load, for an object still added with the same target (when listed after the
            /// prefab's objects, insertIndex -1, it must still come after them) and, for GameObjects,
            /// for another instance's object still saved (an instance placed under this one's
            /// object, while it is still there); one for an object applied to the prefab or gone is
            /// dropped (tests/projects/scenesave BaseApplied). A new object is listed after the
            /// prefab's objects (insertIndex -1, measured: prefab-nested, Base). The entries must give
            /// the order the objects have now when placed as a load places them (each at its
            /// insertIndex, else after the others, in the list's order); an added object moved to
            /// another target, among the prefab's objects or out of that order, and another instance
            /// moved away, are not measured and fail the save.
            /// </summary>
            YText AddedList(InstanceState state, YText fileList, List<(long Target, long Added, bool Last)> current, string what, bool gameObjects)
            {
                var list = YText.Seq();
                var now = new Dictionary<long, (long Target, bool Last)>();
                foreach (var c in current) now[c.Added] = (c.Target, c.Last);
                var listed = new HashSet<long>();
                foreach (var item in fileList?.Items ?? new List<YText>())
                {
                    long id = ParseFileId(item.Get("addedObject"));
                    if (now.TryGetValue(id, out var added))
                    {
                        bool moved = ParseFileId(item.Get("targetCorrespondingSourceObject")) != added.Target
                            || (item.Get("insertIndex")?.Text == "-1" && !added.Last);
                        if (moved) m_Unwritten.Add($"{what} added to a prefab instance and moved (their new place is not measured)");
                        list.Items.Add(item.Clone());
                        listed.Add(id);
                    }
                    else if (!m_Known.Contains(id))
                    {
                        if (m_Source.ContainsKey(id)) list.Items.Add(item.Clone());
                    }
                    else if (gameObjects && m_KnownObjects.TryGetValue(id, out var o) && o != null && Saved(o) && Link(o) is PrefabLink other && other.Instance != state.Data)
                    {
                        // Kept only while that instance is still under this one's object the entry names.
                        var parent = (o as Transform ?? (o as GameObject)?.transform)?.parent;
                        if (parent == null || Link(parent) is not PrefabLink at || at.Instance != state.Data
                            || at.SourceFileId != ParseFileId(item.Get("targetCorrespondingSourceObject")))
                            m_Unwritten.Add("an instance placed under a prefab instance's object and moved (its new place is not measured)");
                        list.Items.Add(item.Clone());
                    }
                }
                foreach (var c in current)
                {
                    if (listed.Contains(c.Added)) continue;
                    if (!c.Last) m_Unwritten.Add($"{what} added among a prefab instance's own (their place is not measured)");
                    var entry = YText.Map();
                    entry.Add("targetCorrespondingSourceObject", FlowValue($"{{fileID: {c.Target}, guid: {SourceGuid(state)}, type: 3}}"));
                    entry.Add("insertIndex", Raw("-1"));
                    entry.Add("addedObject", FlowValue("{fileID: " + c.Added + "}"));
                    list.Items.Add(entry);
                }
                if (!InOrder(list, gameObjects)) m_Unwritten.Add($"{what} added to a prefab instance and reordered (their new place is not measured)");
                list.Flow = list.Items.Count == 0;
                return list;
            }

            /// <summary>Whether the entries, placed as a load places them (each, in the list's order,
            /// at its insertIndex among the target's objects, else after them), give the order the
            /// targets' children or components have now.</summary>
            bool InOrder(YText list, bool gameObjects)
            {
                var byTarget = new Dictionary<Object, List<(Object Added, int Index)>>(ReferenceEqualityComparer.Instance);
                foreach (var item in list.Items)
                {
                    if (!ObjectOf(ParseFileId(item.Get("addedObject")), out var added)) continue;
                    Object container = gameObjects ? (added as Transform ?? (added as GameObject)?.transform)?.parent : (added as Component)?.gameObject;
                    if (container == null) continue;
                    if (!byTarget.TryGetValue(container, out var entries)) byTarget[container] = entries = new List<(Object, int)>();
                    int.TryParse(item.Get("insertIndex")?.Text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int index);
                    entries.Add((added is GameObject g ? g.transform : added, index));
                }
                foreach (var (container, entries) in byTarget)
                {
                    var current = new List<Object>();
                    if (container is Transform parent)
                    {
                        for (int i = 0; i < parent.childCount; i++)
                            if (Saved(parent.GetChild(i).gameObject)) current.Add(parent.GetChild(i));
                    }
                    else if (container is GameObject go)
                        foreach (var c in go.m_Components) if (c != null && !c.m_Destroyed) current.Add(c);
                    var placed = new List<Object>();
                    foreach (var o in current)
                        if (!entries.Exists(e => ReferenceEquals(e.Added, o))) placed.Add(o);
                    foreach (var (added, index) in entries)
                    {
                        if (index >= 0 && index <= placed.Count) placed.Insert(index, added);
                        else placed.Add(added);
                    }
                    if (!gameObjects && placed.Count > 1 && placed[0] is not Transform)
                    {
                        int ti = placed.FindIndex(o => o is Transform);
                        if (ti > 0)
                        {
                            var t = placed[ti];
                            placed.RemoveAt(ti);
                            placed.Insert(0, t);
                        }
                    }
                    if (placed.Count != current.Count) return false;
                    for (int i = 0; i < placed.Count; i++)
                        if (!ReferenceEquals(placed[i], current[i])) return false;
                }
                return true;
            }

            Dictionary<long, Object> m_ObjectsById;

            /// <summary>The object this save writes under a file id.</summary>
            bool ObjectOf(long id, out Object o)
            {
                if (m_ObjectsById == null)
                {
                    m_ObjectsById = new Dictionary<long, Object>();
                    foreach (var pair in m_Ids) m_ObjectsById[pair.Value] = pair.Key;
                }
                return m_ObjectsById.TryGetValue(id, out o) && o != null;
            }

            static string SourceGuid(InstanceState state) => state.Document.Body.Get("m_SourcePrefab")?.Get("guid")?.Text ?? "";

            /// <summary>Applies all changes to an instance's <c>m_Modifications</c> list in O(M + C log C):
            /// existing entries are updated in-place in O(1), and new entries are inserted right before
            /// the first existing entry with a larger target file id (preserving exact order among
            /// same-target additions).</summary>
            void ApplyModifications(YText list, List<(long Target, string Path, YText Value, YText Reference)> changes, string sourceGuid)
            {
                if (changes.Count == 0) return;
                int existingCount = list.Items.Count;
                var index = new Dictionary<(long, string), YText>(existingCount + changes.Count);
                var existingTargets = new long[existingCount];
                for (int i = 0; i < existingCount; i++)
                {
                    var m = list.Items[i];
                    long target = ParseFileId(m.Get("target"));
                    existingTargets[i] = target;
                    index.TryAdd((target, m.Get("propertyPath")?.Text ?? ""), m);
                }

                var guid = existingCount > 0 ? list.Items[0].Get("target")?.Get("guid")?.Text : sourceGuid;
                List<(long Target, int Order, YText Entry)> added = null;
                for (int c = 0; c < changes.Count; c++)
                {
                    var change = changes[c];
                    var key = (change.Target, change.Path);
                    if (index.TryGetValue(key, out var existing))
                    {
                        Fill(existing, change);
                        continue;
                    }
                    var entry = YText.Map();
                    entry.Add("target", FlowValue($"{{fileID: {change.Target}, guid: {guid}, type: 3}}"));
                    entry.Add("propertyPath", Raw(UnityYamlWriter.Scalar(change.Path)));
                    entry.Add("value", Raw(""));
                    entry.Add("objectReference", FlowValue("{fileID: 0}"));
                    Fill(entry, change);
                    index[key] = entry;
                    (added ??= new List<(long, int, YText)>()).Add((change.Target, c, entry));
                }

                if (added == null) return;
                list.Flow = false;

                if (existingCount == 0)
                {
                    added.Sort((a, b) => a.Target != b.Target ? a.Target.CompareTo(b.Target) : a.Order.CompareTo(b.Order));
                    for (int i = 0; i < added.Count; i++) list.Items.Add(added[i].Entry);
                    return;
                }

                // Prefix max over existingTargets gives the first index i with existingTargets[i] > target
                // via binary search, matching repeated linear-scan insertion even if existingTargets is unsorted.
                var prefixMax = new long[existingCount];
                long runningMax = long.MinValue;
                for (int i = 0; i < existingCount; i++)
                {
                    if (existingTargets[i] > runningMax) runningMax = existingTargets[i];
                    prefixMax[i] = runningMax;
                }

                var buckets = new Dictionary<int, List<(long Target, int Order, YText Entry)>>();
                for (int i = 0; i < added.Count; i++)
                {
                    long target = added[i].Target;
                    int lo = 0, hi = existingCount;
                    while (lo < hi)
                    {
                        int mid = lo + ((hi - lo) >> 1);
                        if (prefixMax[mid] > target) hi = mid;
                        else lo = mid + 1;
                    }
                    if (!buckets.TryGetValue(lo, out var bucket))
                        buckets[lo] = bucket = new List<(long, int, YText)>();
                    bucket.Add(added[i]);
                }

                var merged = new List<YText>(existingCount + added.Count);
                for (int i = 0; i <= existingCount; i++)
                {
                    if (buckets.TryGetValue(i, out var bucket))
                    {
                        if (bucket.Count > 1)
                            bucket.Sort((a, b) => a.Target != b.Target ? a.Target.CompareTo(b.Target) : a.Order.CompareTo(b.Order));
                        for (int j = 0; j < bucket.Count; j++) merged.Add(bucket[j].Entry);
                    }
                    if (i < existingCount) merged.Add(list.Items[i]);
                }
                list.Items.Clear();
                list.Items.AddRange(merged);
            }

            static void Fill(YText m, (long Target, string Path, YText Value, YText Reference) change)
            {
                if (change.Reference != null)
                {
                    m.Set("value", Raw(""));
                    m.Set("objectReference", change.Reference);
                }
                else
                {
                    m.Set("value", change.Value);
                    m.Set("objectReference", FlowValue("{fileID: 0}"));
                }
            }

            // ------------------------------------------------------------ the rest

            void Settings()
            {
                foreach (var classId in new[] { OcclusionCullingSettingsId, RenderSettingsId, LightmapSettingsId, NavMeshSettingsId })
                {
                    YTextDocument doc = null;
                    foreach (var d in m_Source.Values)
                        if (d.ClassId == classId) { doc = Clone(d); break; }
                    doc ??= Defaults.Settings(classId);
                    if (classId == RenderSettingsId && RenderSettings.InEffectFor(m_Target.Scene))
                        Overlay(doc.Body, Written(RenderSettings.WriteSerialized), ref m_UnlocatedCount);
                    // A scene file CreateSceneAsset writes has no skybox, unlike a new scene saved.
                    if (classId == RenderSettingsId && m_Target.Scene.IsNewSceneAsset)
                        doc.Body.Set("m_SkyboxMaterial", FlowValue("{fileID: 0}"));
                    if (classId == LightmapSettingsId)
                    {
                        LightingSettingsReference(doc.Body);
                        var lmEd = doc.Body.Get("m_LightmapEditorSettings");
                        if (lmEd != null && lmEd.Kind == YKind.Map)
                            lmEd.Set("m_ReflectionCompression", YText.Scalar(((int)m_Target.Scene.ReflectionCubemapCompression).ToString(System.Globalization.CultureInfo.InvariantCulture)));
                    }
                    // A bake that wrote the scene's lighting data names it (as the Editor's
                    // saved scene does: tests/projects/bakeenvironment EnvBakedNoSky.unity).
                    if (classId == LightmapSettingsId && m_Target.Scene.LightingDataWritten)
                    {
                        var data = m_Target.Scene.LightingDataRef;
                        var text = data.IsNull
                            ? "{fileID: 0}"
                            : FormattableString.Invariant($"{{fileID: {data.FileId}, guid: {data.Guid}, type: {data.Type}}}");
                        doc.Body.Set("m_LightingDataAsset", FlowValue(text));
                    }
                    m_Out[doc.FileId] = doc;
                }
            }

            /// <summary>The scene's Lighting Settings as it has them now (Lightmapping.lightingSettings
            /// assigns them): written when they are an asset or the scene's own object, else the save
            /// fails rather than drop the change.</summary>
            void LightingSettingsReference(YText body)
            {
                var current = m_Target.Scene.LightingSettings;
                // None now may be a reference the file names that did not load: kept.
                if (current == null) return;
                var written = FlowValue(current == null ? "{fileID: 0}" : new UnityYamlWriter.Writer(new StringBuilder(), m_Ids, null, null, m_Locations).ReferenceText(current));
                if (written.Raw == UnityYamlWriter.Writer.UnlocatedReference || ParseFileId(written) == 0)
                {
                    m_Unwritten.Add("Lighting Settings that are no asset of the project");
                    return;
                }
                if (!SameYamlValue(body.Get("m_LightingSettings"), written))
                    body.Set("m_LightingSettings", written);
            }

            /// <summary>The file's documents Unbound made no object of: kept while their GameObject is.</summary>
            void KeepUnclaimed()
            {
                // Instances whose objects Unbound made none of (a missing prefab) stay as read,
                // unless the prefab's contents are being replaced wholesale or the instance was explicitly unlinked.
                if (!m_Target.ReplaceAll)
                {
                    foreach (var d in m_Source.Values)
                        if (d.ClassId == EngineTypes.PrefabInstanceId && !m_Out.ContainsKey(d.FileId)
                            && (m_Target.GoneInstances == null || !m_Target.GoneInstances.Contains(d.FileId))
                            && !InstanceGone(d.FileId))
                            m_Out[d.FileId] = Clone(d);
                }
                HashSet<long> missingPrefabInstanceIds = null;
                foreach (var d in m_Out.Values)
                {
                    if (d.ClassId == EngineTypes.PrefabInstanceId && IsMissingPrefabDocument(d))
                        (missingPrefabInstanceIds ??= new HashSet<long>()).Add(d.FileId);
                }
                foreach (var d in m_Source.Values)
                {
                    if (m_Out.ContainsKey(d.FileId)) continue;
                    if (d.Stripped())
                    {
                        // A prefab instance's stand-in (references and other instances' modifications
                        // name it): kept with its instance.
                        if (m_Out.TryGetValue(ParseFileId(d.Body.Get("m_PrefabInstance")), out var instance) && instance.ClassId == EngineTypes.PrefabInstanceId)
                            m_Out[d.FileId] = Clone(d);
                        continue;
                    }
                    // Non-stripped GameObject/Component documents belonging to a kept Missing Prefab
                    // PrefabInstance stay verbatim (matches the Unity 6000.0.71f1 Editor).
                    if (missingPrefabInstanceIds != null && d.Body.Get("m_PrefabInstance") is YText piRef)
                    {
                        long piId = ParseFileId(piRef);
                        if (piId != 0 && missingPrefabInstanceIds.Contains(piId) && !m_KnownObjects.ContainsKey(d.FileId))
                        {
                            m_Out[d.FileId] = Clone(d);
                            continue;
                        }
                    }
                    if (m_KnownObjects.TryGetValue(d.FileId, out var known))
                    {
                        // An object of the file outside the hierarchy (an embedded Mesh, Material or
                        // Lighting Settings) is written while it lives: its fields when Unbound has a
                        // writer for its class, else as the file has it. One nothing written
                        // references goes (PruneUnreferenced).
                        if (known == null || known is GameObject || known is Component || !Saved(known)) continue;
                        var doc = Clone(d);
                        // One kept as read is named once it survives pruning: a scene save writes
                        // its objects as they are, dirty or not.
                        if (!NativeDocuments.Write(doc, known, m_Ids, m_Locations, ref m_UnlocatedCount, Record))
                            m_KeptEmbeddedClasses[d.FileId] = known.GetType().Name;
                        m_Out[d.FileId] = doc;
                        m_Embedded.Add(d.FileId);
                        continue;
                    }
                    if (d.ClassId == SceneRootsId || d.ClassId == EngineTypes.PrefabInstanceId || SceneSettings.IsSettingsClass(d.ClassId)) continue;
                    if (d.ClassId == EngineTypes.GameObjectId) continue;
                    var owner = d.Body.Get("m_GameObject");
                    if (owner != null && !m_LiveGameObjects.Contains(ParseFileId(owner)) && !IsStrippedKept(ParseFileId(owner))) continue;
                    m_Out[d.FileId] = Clone(d);
                }
            }

            /// <summary>The stand-ins of this save's instance objects; a reference to an object of an
            /// instance Unbound does not write fails the save.</summary>
            void StrippedForReferences()
            {
                foreach (var o in m_Stands)
                {
                    if (o == null) continue;
                    if (!m_Instances.TryGetValue(Link(o).Instance, out var state) || state == null)
                    {
                        m_Unwritten.Add("references to objects of prefab instances it does not write");
                        continue;
                    }
                    StandDocument(o);
                }
            }

            static bool IsMissingPrefabDocument(YTextDocument prefabInstanceDoc)
            {
                var sourceGuid = prefabInstanceDoc.Body.Get("m_SourcePrefab")?.Get("guid")?.Text;
                if (string.IsNullOrEmpty(sourceGuid)) return true;
                if (AssetDatabaseRuntime.LoadedOrNull(sourceGuid) != null) return false;
                if (!Native.IsReady) return true;
                try { return AssetDatabaseRuntime.Info(sourceGuid) == null; }
                catch (InvalidOperationException) { return true; }
            }

            bool IsStrippedKept(long id) => m_Out.TryGetValue(id, out var d) && d.Stripped();

            /// <summary>Whether objects of the instance were loaded (so it was written if any of
            /// them still is): an instance of a missing prefab has none and stays as read.</summary>
            bool InstanceGone(long instanceId)
            {
                if (m_LoadedInstanceIds == null)
                {
                    m_LoadedInstanceIds = new HashSet<long>();
                    foreach (var pair in m_Target.FileIds)
                    {
                        if (pair.Key is not null && Link(pair.Key) is PrefabLink link)
                            m_LoadedInstanceIds.Add(InstanceFileId(link.Instance));
                    }
                }
                return m_LoadedInstanceIds.Contains(instanceId);
            }

            void SceneRoots(List<GameObject> roots)
            {
                var body = m_Source.TryGetValue(SceneRootsFileId, out var source) ? source.Body.Clone() : null;
                if (body == null)
                {
                    body = YText.Map();
                    body.Add("m_ObjectHideFlags", Raw("0"));
                }
                var list = YText.Seq();
                foreach (var root in roots)
                {
                    var link = Link(root);
                    long id = link != null ? InstanceFileId(link.Instance) : m_Ids[root.transform];
                    list.Items.Add(FlowValue("{fileID: " + id + "}"));
                }
                if (list.Items.Count == 0) list.Flow = true;
                body.Set("m_Roots", list);
                m_Out[SceneRootsFileId] = new YTextDocument
                {
                    Header = $"--- !u!{SceneRootsId} &{SceneRootsFileId}",
                    ClassId = SceneRootsId,
                    FileId = SceneRootsFileId,
                    ClassName = "SceneRoots",
                    Body = body,
                };
            }
        }

        /// <summary>Whether the object is saved with its scene (not HideFlags.DontSaveInEditor).</summary>
        static bool Saved(Object o) => (o.HideFlagsNoThrow & HideFlags.DontSaveInEditor) == 0;

        static bool Stripped(this YTextDocument d) => d.Header.EndsWith(" stripped", StringComparison.Ordinal);
    }

    /// <summary>Objects of prefab instances whose script changes were recorded as overrides
    /// (PrefabUtility.RecordPrefabInstancePropertyModifications).</summary>
    internal static class PrefabRecords
    {
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Object, object> s_Recorded =
            new System.Runtime.CompilerServices.ConditionalWeakTable<Object, object>();

        /// <summary>Records an object's changes: a script of a prefab instance keeps its values as
        /// they are now (<see cref="PrefabInstances.Record"/>).</summary>
        internal static void Record(Object o)
        {
            if (o is null) return;
            s_Recorded.AddOrUpdate(o, PrefabInstances.Record(o));
        }

        internal static bool IsRecorded(Object o) => o is not null && s_Recorded.TryGetValue(o, out _);

        /// <summary>The engine wrote a recorded object (an apply, a revert, a merge, set modifications,
        /// an Undo): its record keeps no values any more, and its overrides are its values now until it
        /// is recorded again; it stays recorded.</summary>
        internal static void Drop(Object o)
        {
            if (o is not null && s_Recorded.TryGetValue(o, out var values) && values != null) s_Recorded.AddOrUpdate(o, null);
        }

        /// <summary>The values kept by a script's last record, or null.</summary>
        internal static PrefabInstances.RecordedValues Values(Object o) =>
            o is not null && s_Recorded.TryGetValue(o, out var values) ? values as PrefabInstances.RecordedValues : null;
    }

    /// <summary>The document of an object Unbound writes whole or in part outside a scene's
    /// hierarchy (an asset file's object, an object embedded in a scene).</summary>
    internal static class NativeDocuments
    {
        /// <summary>Writes the object's fields into its document: a script object's whole body, a
        /// material's modeled fields over the file's, a V1 sprite atlas's changed settings, an edited
        /// mesh's, texture's or physics material's data over the file's; false (the document kept
        /// as read) for other classes and for those it cannot write.</summary>
        /// <param name="references">Overrides how references are written (a scene's checks).</param>
        internal static bool Write(YTextDocument doc, Object o, Dictionary<Object, long> ids, AssetDatabaseRuntime.Locations locations, ref int unlocated,
            Func<Object, string> references = null)
        {
            if (SerializedTree.IsScript(o))
            {
                var written = SceneFiles.Resolve(SceneFiles.Body(w => w.ScriptBody(o), ids, locations, references), doc.Body, ref unlocated);
                PreserveExistingScriptReference(written, doc.Body);
                doc.Body = written;
                return true;
            }
            if (o is Material material)
            {
                var writer = new UnityYamlWriter.Writer(new StringBuilder(), ids, null, references, locations);
                bool includeVariantFields = doc.Body.Get("m_Parent") != null || material.isVariant;
                SceneFiles.Overlay(doc.Body, MaterialTypeTree.FileBody(material, r => SceneFiles.FlowValue(writer.ReferenceText(r)), includeVariantFields), ref unlocated);
                return true;
            }
            if (o is UnityEngine.U2D.SpriteAtlas atlas && !atlas.IsFromImporter)
            {
                WriteSpriteAtlas(doc.Body, atlas);
                return true;
            }
            // A legacy Texture2D document (serializedVersion: 2, authored before 6000.0): when the
            // file is saved in 6000.0 the Editor upgrades it to serializedVersion: 3 (dropping
            // m_ForcedFallbackFormat, m_DownscaleFallback and m_IgnoreMasterTextureLimit, inserting
            // any absent v3 fields in canonical order, and writing edited fields when the texture
            // itself is dirty; matches the Unity 6000.0.71f1 Editor, tests/projects/tmpatlas
            // LegacyPackages).
            if (o is Texture2D texture && Compat.ReadAssetSavesMeasured && IsLegacyTexture2D(doc.Body))
            {
                if (!EditorUtility.IsDirty(texture))
                {
                    UpgradeLegacyTexture2DSchema(doc.Body, texture, written: null);
                    return true;
                }
                if (!UnityYamlWriter.WritesNew(texture)) return false;
                var texText = UnityYamlWriter.Write(new[] { texture }, new Dictionary<Object, long>(ReferenceEqualityComparer.Instance) { [texture] = doc.FileId });
                var texWritten = UnityYamlText.Parse(texText)[0].Body;
                UpgradeLegacyTexture2DSchema(doc.Body, texture, texWritten);
                var texKept = YText.Map();
                foreach (var key in s_Texture2DKeys) texKept.Set(key, texWritten.Get(key));
                SceneFiles.Overlay(doc.Body, texKept, ref unlocated);
                return true;
            }
            // An edited native asset read from its file. Not edited, or a document in another
            // serialization than the release's (an older version, keys it does not hold) is kept as
            // read; so are unreadable, compressed and block-compressed ones (unmeasured).
            if (ReadNativeKeys(o) is string[] keys && EditorUtility.IsDirty(o) && Compat.ReadAssetSavesMeasured)
            {
                if (!UnityYamlWriter.WritesNew(o)) return false;
                YText written;
                if (o is AnimationClip clip)
                    written = SceneFiles.Body(w => new EditorYamlBodyWriter(w).AnimationClipBody(clip), ids, locations, references);
                else
                {
                    var text = UnityYamlWriter.Write(new[] { o }, new Dictionary<Object, long>(ReferenceEqualityComparer.Instance) { [o] = doc.FileId });
                    written = UnityYamlText.Parse(text)[0].Body;
                }
                if (!SameSerialization(doc.Body, written, keys)) return false;
                var kept = YText.Map();
                foreach (var key in keys) kept.Set(key, written.Get(key));
                SceneFiles.Overlay(doc.Body, kept, ref unlocated);
                return true;
            }
            return false;
        }

        /// <summary>Keeps an existing document's non-zero <c>m_Script</c> reference when saving a
        /// script object whose backing <c>MonoScript</c> could not be located by type (e.g. a
        /// package-compiled or runtime-only assembly), so saving a dirty <see cref="ScriptableObject"/>
        /// never clears its script reference to <c>{fileID: 0}</c>.</summary>
        static void PreserveExistingScriptReference(YText written, YText old)
        {
            if (written == null || old == null) return;
            var writtenScript = written.Get("m_Script");
            if (writtenScript == null || writtenScript.Kind != YKind.Map || !writtenScript.Flow
                || writtenScript.Get("fileID")?.Raw != "0")
                return;
            var oldScript = old.Get("m_Script");
            if (oldScript != null && oldScript.Kind == YKind.Map && oldScript.Flow
                && oldScript.Get("fileID")?.Raw is string fid && fid != "0" && fid != "-1")
                written.Set("m_Script", oldScript);
        }

        /// <summary>Whether <paramref name="file"/> is a legacy <see cref="Texture2D"/> document
        /// (<c>serializedVersion: 2</c>) whose editable keys match the schema upgraded to version 3
        /// when saved in 6000.0 (tests/projects/tmpatlas LegacyPackages).</summary>
        static bool IsLegacyTexture2D(YText file)
        {
            if (file.Get("serializedVersion")?.Raw != "2") return false;
            if (file.Get("m_TextureSettings") is not { Kind: YKind.Map } settings || settings.Get("serializedVersion")?.Raw != "2") return false;
            foreach (var key in s_Texture2DKeys)
                if (file.Get(key) == null) return false;
            return true;
        }

        /// <summary>Upgrades a legacy <see cref="Texture2D"/> document from
        /// <c>serializedVersion: 2</c> to <c>3</c>: drops the retired v2 keys, updates the version
        /// and inserts any missing v3 keys in Unity's canonical order while keeping existing
        /// unmodeled fields (such as <c>m_AlphaIsTransparency</c> and <c>m_ImageContentsHash</c>)
        /// as read.</summary>
        static void UpgradeLegacyTexture2DSchema(YText body, Texture2D texture, YText written)
        {
            body.Remove("m_ForcedFallbackFormat");
            body.Remove("m_DownscaleFallback");
            body.Remove("m_IgnoreMasterTextureLimit");
            body.Set("serializedVersion", YText.Scalar("3"));
            if (written != null)
            {
                for (int i = 0; i < written.Keys.Count; i++)
                {
                    var key = written.Keys[i];
                    if (body.Get(key) == null) body.SetInOrder(key, written.Values[i], written.Keys);
                }
                return;
            }
            texture.EnsureImportedMipmapLimitGroup();
            EnsureScalar(body, "m_IsAlphaChannelOptional", "0");
            EnsureScalar(body, "m_MipsStripped", "0");
            EnsureScalar(body, "m_IsPreProcessed", "0");
            EnsureScalar(body, "m_IgnoreMipmapLimit", texture.ignoreMipmapLimit ? "1" : "0");
            EnsureScalar(body, "m_MipmapLimitGroupName", UnityYamlWriter.Scalar(texture.m_MipmapLimitGroupName ?? ""));
            EnsureScalar(body, "m_VTOnly", "0");
            EnsureScalar(body, "m_PlatformBlob", "");
        }

        static void EnsureScalar(YText body, string key, string raw)
        {
            if (body.Get(key) == null) body.SetInOrder(key, YText.Scalar(raw), s_Texture2DKeyOrder);
        }

        static readonly string[] s_Texture2DKeyOrder =
        {
            "m_ObjectHideFlags", "m_CorrespondingSourceObject", "m_PrefabInstance", "m_PrefabAsset", "m_Name",
            "m_ImageContentsHash", "m_IsAlphaChannelOptional", "serializedVersion",
            "m_Width", "m_Height", "m_CompleteImageSize", "m_MipsStripped", "m_TextureFormat", "m_MipCount",
            "m_IsReadable", "m_IsPreProcessed", "m_IgnoreMipmapLimit", "m_MipmapLimitGroupName",
            "m_StreamingMipmaps", "m_StreamingMipmapsPriority", "m_VTOnly", "m_AlphaIsTransparency",
            "m_ImageCount", "m_TextureDimension", "m_TextureSettings", "m_LightmapFormat", "m_ColorSpace",
            "m_PlatformBlob", "image data", "_typelessdata", "m_StreamData",
        };

        /// <summary>Whether a file's document is in the serialization the writer writes: the same
        /// serialized version, of the document and of each written map that has one, and every
        /// written key present.</summary>
        static bool SameSerialization(YText file, YText written, string[] keys)
        {
            if (file.Get("serializedVersion")?.Raw != written.Get("serializedVersion")?.Raw) return false;
            foreach (var key in keys)
            {
                var value = written.Get(key);
                var held = file.Get(key);
                if (value == null || held == null) return false;
                if (value.Kind == YKind.Map && value.Get("serializedVersion") is YText version && held.Get("serializedVersion")?.Raw != version.Raw) return false;
            }
            return true;
        }

        /// <summary>The keys of a native asset read from its file that SaveAssets writes from the
        /// object, the rest of its document kept as the file has it: its name (a rename is an edit,
        /// tests/projects/tmpatlas op.Rename), a mesh's geometry, a texture's size, format, sampler
        /// settings, colour space and data, a physics material's values, an animation clip's curves,
        /// settings, bindings and events
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/scenesave native-saves,
        /// tests/projects/tmpatlas exit.Assets/Tex/*; the keys are those its API changes and Unbound
        /// reads back whole). Null for other types.</summary>
        static string[] ReadNativeKeys(Object o) => o switch
        {
            Mesh => s_MeshKeys,
            Texture2D => s_Texture2DKeys,
            PhysicsMaterial => s_PhysicsMaterialKeys,
            AnimationClip => s_AnimationClipKeys,
            _ => null,
        };

        static readonly string[] s_AnimationClipKeys =
        {
            "m_Name", "m_Legacy",
            "m_RotationCurves", "m_CompressedRotationCurves", "m_EulerCurves", "m_PositionCurves", "m_ScaleCurves",
            "m_FloatCurves", "m_PPtrCurves", "m_SampleRate", "m_WrapMode", "m_Bounds",
            "m_ClipBindingConstant", "m_AnimationClipSettings",
            "m_EditorCurves", "m_EulerEditorCurves", "m_HasGenericRootTransform", "m_Events",
        };

        static readonly string[] s_MeshKeys =
        {
            "m_Name", "m_SubMeshes", "m_Shapes", "m_BindPose", "m_BoneNameHashes", "m_RootBoneNameHash", "m_BonesAABB",
            "m_IndexFormat", "m_IndexBuffer", "m_VertexData", "m_LocalAABB",
            "'m_MeshMetrics[0]'", "'m_MeshMetrics[1]'",
        };

        static readonly string[] s_Texture2DKeys =
        {
            "m_Name", "m_Width", "m_Height", "m_CompleteImageSize", "m_TextureFormat", "m_MipCount", "m_TextureSettings",
            "m_ColorSpace", "image data", "_typelessdata",
        };

        static readonly string[] s_PhysicsMaterialKeys =
        {
            "m_Name", "m_DynamicFriction", "m_StaticFriction", "m_Bounciness", "m_FrictionCombine", "m_BounceCombine",
        };

        /// <summary>The keys of a V1 sprite atlas document in the order the Editor writes them.</summary>
        static readonly string[] s_SpriteAtlasKeyOrder =
        {
            "m_ObjectHideFlags", "m_CorrespondingSourceObject", "m_PrefabInstance", "m_PrefabAsset", "m_Name",
            "m_EditorData", "m_MasterAtlas", "m_PackedSprites", "m_PackedSpriteNamesToIndex", "m_RenderDataMap", "m_Tag", "m_IsVariant",
        };

        /// <summary>Writes a V1 sprite atlas into its `.spriteatlas` document: its Editor settings
        /// whole, and the packables, master, tag, variant flag and packed sprites that changed, each
        /// key in the Editor's place (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/spriteatlaseditor and tests/projects/spriteatlaspack).</summary>
        static void WriteSpriteAtlas(YText body, UnityEngine.U2D.SpriteAtlas atlas)
        {
            var editorData = body.Get("m_EditorData");
            if (editorData == null || editorData.Kind != YKind.Map)
            {
                editorData = YText.Map();
                body.SetInOrder("m_EditorData", editorData, s_SpriteAtlasKeyOrder);
            }
            var order = UnityEditor.U2D.SpriteAtlasEditorSettings.KeyOrder;
            atlas.SettingsOf().Write(editorData, prefixed: true);
            if (atlas.PackablesModified)
                editorData.SetInOrder("packables", atlas.ToPackablesYText(), order);
            if (atlas.MasterAtlasModified)
                body.SetInOrder("m_MasterAtlas", SceneFiles.FlowValue(UnityYamlWriter.Writer.ReferenceText(atlas.MasterAtlasRef)), s_SpriteAtlasKeyOrder);
            if (atlas.TagModified)
                body.SetInOrder("m_Tag", YText.Scalar(UnityYamlWriter.Scalar(atlas.RawTag ?? "")), s_SpriteAtlasKeyOrder);
            if (atlas.IsVariantModified)
                body.SetInOrder("m_IsVariant", YText.Scalar(atlas.isVariant ? "1" : "0"), s_SpriteAtlasKeyOrder);
            if (atlas.PackedDataModified)
            {
                editorData.SetInOrder("packedSpriteRenderDataKeys", atlas.ToPackedRenderDataKeysYText(), order);
                body.SetInOrder("m_PackedSprites", atlas.ToPackedSpritesYText(), s_SpriteAtlasKeyOrder);
                body.SetInOrder("m_PackedSpriteNamesToIndex", atlas.ToPackedSpriteNamesYText(), s_SpriteAtlasKeyOrder);
                atlas.ClearPackedDataModified();
            }
        }
    }
}

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Unbound.Runtime;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityEditor
{
    /// <summary>EditorJsonUtility: JsonUtility's format for any object, engine objects included,
    /// with references to assets by file id and GUID (they survive the session).</summary>
    public static partial class EditorJsonUtility
    {
        public static string ToJson(object obj) => ToJson(obj, false);

        public static string ToJson(object obj, bool prettyPrint) => JsonUtility.EditorToJson(obj, prettyPrint);

        public static void FromJsonOverwrite(string json, object objectToOverwrite) =>
            JsonUtility.EditorFromJsonOverwrite(json, objectToOverwrite);
    }
}

namespace UnityEditorInternal
{
    public partial class InternalEditorUtility
    {
        /// <summary>Reflects whether the Editor is running in batch mode (CLI <c>-batchmode</c> or headless build).</summary>
        public static bool inBatchMode => Application.isBatchMode;

        /// <summary>True when running interactively; false in batch mode.</summary>
        public static bool isHumanControllingUs => !Application.isBatchMode;

        public static bool CurrentThreadIsMainThread() => PlayerLoopDriver.IsMainThread;

        /// <summary>
        /// Reads the objects of a serialized file (Unity's text format), not as assets: editor
        /// singletons and settings load their state so.
        /// </summary>
        public static Object[] LoadSerializedFileAndForget(string path)
        {
            if (string.IsNullOrEmpty(path)) return Array.Empty<Object>();
            var file = SerializedFiles.ReadablePath(path);
            if (file == null) return Array.Empty<Object>();
            List<YDocument> documents;
            try
            {
                documents = Native.LoadDocuments(file);
            }
            catch (Exception e)
            {
                Debug.LogError($"Unbound: {path} cannot be read ({e.Message}); only Unity's text serialization is supported.");
                return Array.Empty<Object>();
            }
            var objects = new List<Object>();
            var otherDocuments = new List<YDocument>();
            foreach (var doc in documents)
            {
                if (doc.ClassId == UnityEditor.U2D.SpriteAtlasAsset.ClassId)
                {
                    var asset = new UnityEditor.U2D.SpriteAtlasAsset(fromDeserialization: true);
                    asset.ReadSerialized(doc.Body);
                    asset.IsPersistentAsset = false;
                    objects.Add(asset);
                }
                else
                {
                    otherDocuments.Add(doc);
                }
            }
            if (otherDocuments.Count > 0)
            {
                var loaded = ObjectGraphBuilder.Build(otherDocuments, path, null, ObjectGraphBuilder.Kind.Asset, null);
                foreach (var o in loaded.Objects.Values)
                {
                    o.IsPersistentAsset = false;
                    objects.Add(o);
                }
            }
            return objects.ToArray();
        }

        /// <summary>
        /// Writes objects in Unity's text serialization to the path, as the Editor does (a file
        /// of the Editor's own preferences goes to Unbound's copy, <see cref="SerializedFiles"/>).
        /// </summary>
        public static void SaveToSerializedFileAndForget(Object[] obj, string path, bool allowTextSerialization)
        {
            if (obj == null) throw new ArgumentNullException(nameof(obj));
            foreach (var o in obj)
                if (o != null) EditorUtility.ClearDirty(o);
            if (string.IsNullOrEmpty(path))
            {
                Debug.LogError("File couldn't be written because path is empty.");
                return;
            }
            var target = SerializedFiles.WritablePath(path, out bool isOverlay);
            var dir = Path.GetDirectoryName(target);
            if (isOverlay)
            {
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            }
            else if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Debug.LogError($"File {path} couldn't be written because its directory does not exist.");
                return;
            }
            File.WriteAllText(target, UnityYamlWriter.Write(obj));
            UnityEditor.ProjectImports.Wrote(target);
        }
    }
}

namespace Unbound.Runtime
{
    /// <summary>Where editor files live: project-relative paths are the project's, written there as
    /// the Editor writes them; files of the installed Editor's preferences (shared by every
    /// project and Editor on the machine) go to Unbound's copy in the global cache, read first.</summary>
    internal static class SerializedFiles
    {
        static string Project => ProjectInfo.ProjectPath;

        static string Absolute(string path) =>
            Path.IsPathRooted(path) ? Path.GetFullPath(path) : Path.GetFullPath(Path.Combine(Project, path));

        static string Overlay(string absolute)
        {
            bool windows = OperatingSystem.IsWindows();
            var preferences = Path.GetFullPath(UnityEditorInternal.InternalEditorUtility.unityPreferencesFolder);
            var candidate = absolute;
            if (windows)
            {
                preferences = preferences.Replace('\\', '/');
                candidate = candidate.Replace('\\', '/');
            }
            preferences = preferences.TrimEnd('/') + "/";
            var comparison = windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (candidate.StartsWith(preferences, comparison))
            {
                return Path.Combine(UserPaths.GlobalCacheRoot(), "EditorPreferences", candidate.Substring(preferences.Length));
            }
            return null;
        }

        internal static string WritablePath(string path, out bool isOverlay)
        {
            var absolute = Absolute(path);
            var overlay = Overlay(absolute);
            isOverlay = overlay != null;
            return overlay ?? absolute;
        }

        internal static string WritablePath(string path) => WritablePath(path, out _);

        /// <summary>The file to read for a path (Unbound's copy first); null when there is none.</summary>
        internal static string ReadablePath(string path)
        {
            var absolute = Absolute(path);
            var overlay = Overlay(absolute);
            if (overlay != null && File.Exists(overlay)) return overlay;
            return File.Exists(absolute) ? absolute : null;
        }
    }

    /// <summary>
    /// Unity's text serialization of script objects (MonoBehaviour, ScriptableObject): the
    /// document per object, the native header fields, then the serialized fields in Unity's YAML
    /// forms (flow maps for math structs and references, block maps and sequences otherwise).
    /// </summary>
    internal static class EditorYamlWriter
    {
        internal static string Write(Object[] objects)
        {
            var ids = new Dictionary<Object, long>(ReferenceEqualityComparer.Instance);
            long next = 1;
            foreach (var o in objects)
                if (o != null && !ids.ContainsKey(o)) ids[o] = next++;
            return Write(objects, ids);
        }

        /// <summary>The objects' documents in the given order, each under its file id in
        /// <paramref name="ids"/> (references between them by those ids).</summary>
        internal static string Write(Object[] objects, Dictionary<Object, long> ids)
        {
            var sb = new StringBuilder("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n");
            foreach (var o in objects)
            {
                if (o == null) continue;
                var writer = new UnityYamlWriter.Writer(sb, ids);
                if (o is UnityEditor.U2D.SpriteAtlasAsset atlasAsset)
                {
                    sb.Append("--- !u!").Append(UnityEditor.U2D.SpriteAtlasAsset.ClassId).Append(" &").Append(ids[o]).Append('\n');
                    sb.Append("SpriteAtlasAsset:\n");
                    atlasAsset.WriteYaml(writer);
                    continue;
                }
                if (o is Material material)
                {
                    var doc = new YTextDocument
                    {
                        Header = "--- !u!" + EngineTypes.EngineClassIdOf(typeof(Material)) + " &" + ids[o],
                        ClassName = "Material",
                        Body = MaterialTypeTree.NewFileBody(material, r => SceneFiles.FlowValue(writer.ReferenceText(r))),
                    };
                    var text = UnityYamlText.Write(new List<YTextDocument> { doc });
                    sb.Append(text, UnityYamlText.Preamble.Length, text.Length - UnityYamlText.Preamble.Length);
                    continue;
                }
                if (o is Mesh mesh)
                {
                    sb.Append("--- !u!").Append(EngineTypes.EngineClassIdOf(typeof(Mesh))).Append(" &").Append(ids[o]).Append('\n');
                    sb.Append("Mesh:\n");
                    new EditorYamlBodyWriter(writer).MeshBody(mesh);
                    continue;
                }
                if (o is Texture2D texture)
                {
                    sb.Append("--- !u!").Append(EngineTypes.EngineClassIdOf(typeof(Texture2D))).Append(" &").Append(ids[o]).Append('\n');
                    sb.Append("Texture2D:\n");
                    writer.Texture2DBody(texture);
                    continue;
                }
                if (ControllerFiles.Writes(o))
                {
                    sb.Append("--- !u!").Append(EngineTypes.EngineClassIdOf(o.GetType())).Append(" &").Append(ids[o]).Append('\n');
                    sb.Append(o.GetType().Name).Append(":\n");
                    var body = new EditorYamlBodyWriter(writer);
                    switch (o)
                    {
                        case UnityEditor.Animations.AnimatorController c: body.AnimatorControllerBody(c); break;
                        case UnityEditor.Animations.AnimatorStateMachine m: body.AnimatorStateMachineBody(m); break;
                        case UnityEditor.Animations.AnimatorState s: body.AnimatorStateBody(s); break;
                        case UnityEditor.Animations.AnimatorTransitionBase t: body.AnimatorTransitionBody(t); break;
                        case UnityEditor.Animations.BlendTree b: body.BlendTreeBody(b); break;
                    }
                    continue;
                }
                if (o is AnimationClip clip)
                {
                    sb.Append("--- !u!").Append(EngineTypes.EngineClassIdOf(typeof(AnimationClip))).Append(" &").Append(ids[o]).Append('\n');
                    sb.Append("AnimationClip:\n");
                    new EditorYamlBodyWriter(writer).AnimationClipBody(clip);
                    continue;
                }
                if (o is PhysicsMaterial physics)
                {
                    sb.Append("--- !u!").Append(EngineTypes.EngineClassIdOf(typeof(PhysicsMaterial))).Append(" &").Append(ids[o]).Append('\n');
                    sb.Append("PhysicsMaterial:\n");
                    writer.PhysicsMaterialBody(physics);
                    continue;
                }
                if (o is TextAsset textAsset)
                {
                    sb.Append("--- !u!").Append(EngineTypes.EngineClassIdOf(typeof(TextAsset))).Append(" &").Append(ids[o]).Append('\n');
                    sb.Append("TextAsset:\n");
                    writer.ObjectHeader(textAsset);
                    writer.String("m_Name", textAsset.name);
                    writer.String("m_Script", textAsset.text);
                    continue;
                }
                if (!SerializedTree.IsScript(o))
                    throw new NotSupportedException($"Unbound writes script objects, materials and physics materials only; {o.GetType().Name} '{o.name}' cannot be saved.");
                sb.Append("--- !u!114 &").Append(ids[o]).Append('\n');
                sb.Append("MonoBehaviour:\n");
                writer.ScriptBody(o);
            }
            return sb.ToString();
        }

        /// <summary>Whether <see cref="TryWriteScriptedObjects"/> can serialize <paramref name="o"/>
        /// for build outputs (SBP bundles and mobile asset packs).</summary>
        internal static bool CanWriteScriptedObject(Object o) => o != null && (WritesNew(o) || o is TextAsset);

        /// <summary>Serializes build-supported objects produced by a <c>ScriptedImporter</c> in
        /// deterministic order (main object first, then ascending local fileID) into Unity YAML.</summary>
        internal static bool TryWriteScriptedObjects(
            IReadOnlyDictionary<long, Object> objectsById,
            Object mainObject,
            Func<Object, bool> filter,
            out long mainFileId,
            out string yaml)
        {
            mainFileId = 0;
            yaml = null;
            if (objectsById == null || objectsById.Count == 0)
                return false;

            var sortedEntries = new List<KeyValuePair<long, Object>>(objectsById);
            sortedEntries.Sort((a, b) => a.Key.CompareTo(b.Key));

            var ids = new Dictionary<Object, long>(ReferenceEqualityComparer.Instance);
            var ordered = new List<Object>(sortedEntries.Count);

            if (mainObject != null && CanWriteScriptedObject(mainObject) && (filter == null || filter(mainObject)))
            {
                for (int i = 0; i < sortedEntries.Count; i++)
                {
                    var kv = sortedEntries[i];
                    if (ReferenceEquals(kv.Value, mainObject) && ids.TryAdd(kv.Value, kv.Key))
                    {
                        ordered.Add(kv.Value);
                        mainFileId = kv.Key;
                        break;
                    }
                }
            }

            for (int i = 0; i < sortedEntries.Count; i++)
            {
                var kv = sortedEntries[i];
                if (kv.Value == null || !CanWriteScriptedObject(kv.Value) || (filter != null && !filter(kv.Value)))
                    continue;
                if (ids.TryAdd(kv.Value, kv.Key))
                {
                    ordered.Add(kv.Value);
                    if (mainFileId == 0)
                        mainFileId = kv.Key;
                }
            }

            if (ordered.Count == 0)
                return false;

            yaml = Write(ordered.ToArray(), ids);
            return !string.IsNullOrWhiteSpace(yaml);
        }

        /// <summary>Whether <see cref="Write(Object[], Dictionary{Object, long})"/> writes the
        /// object whole into a new file.</summary>
        internal static bool WritesNew(Object o) => SerializedTree.IsScript(o) || o is Material || o is PhysicsMaterial
            || o is AnimationClip clip && AnimationClipFiles.Unwritable(clip) == null
            || ControllerFiles.Writes(o)
            || o is Texture2D { isReadable: true } && !UnityEngine.Experimental.Rendering.GraphicsFormatUtility.IsCompressedFormat(((Texture2D)o).format)
            || o is Mesh { isReadable: true } && ((Mesh)o).m_MeshCompression == 0;

        // Not written (unmeasured): compressed or unreadable meshes, unreadable and block-compressed
        // or crunched textures.

    }

    /// <summary>Zero-allocation editor-side wrapper around <see cref="UnityYamlWriter.Writer"/> for
    /// Mesh, AnimatorController, and AnimationClip YAML body writers.</summary>
    internal readonly partial struct EditorYamlBodyWriter
    {
        readonly UnityYamlWriter.Writer m_W;
        internal EditorYamlBodyWriter(UnityYamlWriter.Writer writer) => m_W = writer;
        StringBuilder m_Out => m_W.m_Out;
        void Indent(int level) => m_W.Indent(level);
        void ObjectHeader(Object o) => m_W.ObjectHeader(o);
        void StreamData() => m_W.StreamData();
        void Raw(string key, string raw, int level = 1) => m_W.Raw(key, raw, level);
        void Float(string key, float value, int level = 1) => m_W.Float(key, value, level);
        void Int(string key, long value, int level = 1) => m_W.Int(key, value, level);
        void Bool(string key, bool value, int level = 1) => m_W.Bool(key, value, level);
        void String(string key, string value, int level = 1) => m_W.String(key, value, level);
        void Vector3(string key, Vector3 value, int level = 1) => m_W.Vector3(key, value, level);
        void Vector2(string key, Vector2 value, int level = 1) => m_W.Vector2(key, value, level);
        void Ref(string key, Object value, int level = 1) => m_W.Ref(key, value, level);
        void RefList<T>(string key, IEnumerable<T> values, int level = 1) where T : Object => m_W.RefList(key, values, level);
        void Scalars(string key, IEnumerable<string> values, int level = 1) => m_W.Scalars(key, values, level);
        void Item(string key, string value, int level) => m_W.Item(key, value, level);
        void Key(string key, int level) => m_W.Key(key, level);
        void Line(int level, string key, string value) => m_W.Line(level, key, value);
        void SequenceValue(int level, string value) => m_W.SequenceValue(level, value);
        void Curve(AnimationCurve curve, int level) => m_W.Curve(curve, level);
        static int Infinity(WrapMode mode) => UnityYamlWriter.Writer.Infinity(mode);
        string Reference(Object o) => m_W.Reference(o);
        string MonoScriptReference(Type type) => m_W.MonoScriptReference(type);
        static string F(float v) => UnityYamlWriter.Writer.F(v);
        static string D(double v) => UnityYamlWriter.Writer.D(v);
        static string Scalar(string s) => UnityYamlWriter.Scalar(s);
        static string Scalar(string s, int column, int indent) => UnityYamlWriter.Scalar(s, column, indent);
    }
}

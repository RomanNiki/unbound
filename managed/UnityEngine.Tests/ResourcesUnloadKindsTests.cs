using System.Collections.Generic;
using System.IO;
using System.Linq;
using Unbound.Runtime;
using UnityEngine;
using Xunit;
using Object = UnityEngine.Object;

namespace Unbound.Tests
{
    public struct UnloadNestedStruct
    {
        public TextAsset[] items;
    }

    public struct UnloadCycleA
    {
        public UnloadCycleB[] bs;
        public TextAsset text;
    }

    public struct UnloadCycleB
    {
        public UnloadCycleA[] as_;
    }

    public sealed class UnloadCycleHolder : MonoBehaviour
    {
        public UnloadCycleA seed;
        public UnloadCycleB cycleRoot;
    }

    public sealed class UnloadKindsHolder : MonoBehaviour
    {
        public TextAsset text;
        public UnloadNestedStruct nested;
    }

    /// <summary>Statics of a class without class initialization: read by the walk.</summary>
    static class UnloadStaticHolder
    {
        internal static Material s_Highlight;
        internal static TextAsset s_Table;
    }

    /// <summary>Statics of a class whose class initialization is its field initializers
    /// (beforefieldinit), as game code often has next to cached ids: not read by the walk, which
    /// would run the initializers early (Unbound's choice).</summary>
    static class UnloadInitializedHolder
    {
        internal static readonly int s_TintId = Shader.PropertyToID("_Tint");
        internal static Material s_Held;
        internal static Texture2D s_CleanTex;
        internal static ScriptableObject s_CleanSo;
    }

    /// <summary>Generic static holder (e.g. Singleton&lt;T&gt;) — not enumerated by Assembly.GetTypes().</summary>
    static class UnloadGenericSingleton<T> where T : Object
    {
        internal static T Instance;
    }

    /// <summary>Records whether <see cref="UnloadExplicitCctorHolder"/>'s static constructor ran
    /// (no class initialization of its own).</summary>
    static class UnloadCctorProbe
    {
        internal static bool Ran;
    }

    /// <summary>A class with an explicit static constructor: nothing may run it but its first use.</summary>
    static class UnloadExplicitCctorHolder
    {
        internal static Material s_Held = null;

        static UnloadExplicitCctorHolder() { UnloadCctorProbe.Ran = true; }
    }

    /// <summary>
    /// Resources.UnloadAsset of textures, meshes, audio clips and text assets, and
    /// Resources.UnloadUnusedAssets. Scripting API 6000.0, Resources.UnloadUnusedAssets: "An asset is
    /// deemed to be unused if it isn't reached after walking the whole game object hierarchy,
    /// including script components. Static variables are also examined. The script execution
    /// stack, however, is not examined [...] All assets other than ScriptableObjects are loaded back
    /// in the next time one of its properties or methods is used"; HideFlags.DontUnloadUnusedAsset:
    /// "The object will not be unloaded by Resources.UnloadUnusedAssets." The Editor's reload of a
    /// material's saved values is measured (tests/projects/droppedparams unload.material and
    /// materialalias); the other kinds restore their data unmeasured. These tests check that what scripts changed is gone and the
    /// saved data is back; they assert no wrapper identity beyond the object the loader keeps.
    /// </summary>
    public class ResourcesUnloadKindsTests
    {
        static int Hits(string member) => Stubs.HitReport().FirstOrDefault(h => h.Key == member).Value;

        static List<string> Errors(System.Action action)
        {
            var errors = new List<string>();
            Application.LogCallback capture = (message, stack, type) => { if (type == LogType.Error) errors.Add(message); };
            Application.logMessageReceived += capture;
            try { action(); }
            finally { Application.logMessageReceived -= capture; }
            return errors;
        }

        /// <summary>Resources.UnloadUnusedAssets, complete when it returns. These cases check the
        /// unload itself, so they run under a release that does not queue it: the scene-operation
        /// queue is shared by test classes running in parallel. The queued completion of the
        /// measured release is SceneOperationQueueTests' and tests/projects/editorcallbacks
        /// --queue-budget's.</summary>
        static AsyncOperation UnloadUnused()
        {
            AsyncOperation operation;
            using (UnityEngine.Tests.TestRelease.Pin(UnityEngine.Tests.TestRelease.Unmeasured))
                operation = Resources.UnloadUnusedAssets();
            Assert.True(operation.isDone);
            return operation;
        }

        static LoadedFile Loaded(string guid, string path, long fileId, Object asset)
        {
            var file = new LoadedFile { Guid = guid, Path = path, MainObject = asset };
            file.Objects[fileId] = asset;
            AssetDatabaseRuntime.AddLoaded(file);
            return file;
        }

        static string TempFile(string contents)
        {
            var path = Path.Combine(Path.GetTempPath(), $"unbound-unload-{System.Guid.NewGuid():N}.txt");
            File.WriteAllText(path, contents);
            return path;
        }

        static TextAsset ImportedText(string path) =>
            new TextAsset(path, Path.GetFileNameWithoutExtension(path), new FileInfo(path).Length) { IsPersistentAsset = true };

        [Fact]
        public void AnImportedTextureIsImportedAgainIntoItsHandle()
        {
            const string guid = "c0de0000000000000000000000000001";
            var info = new ImportedTextureInfo
            {
                Width = 4, Height = 2, MipCount = 1, Srgb = 1, FilterMode = (int)FilterMode.Bilinear,
                AnisoLevel = 1, Readable = 1, Format = 0, Dimension = 2,
            };
            var calls = new List<(ulong, string)>();
            var previous = Texture2D.Reimport;
            Texture2D.Reimport = (handle, g) => { calls.Add((handle, g)); return (true, info); };
            var texture = Texture2D.FromImport(9001, guid, "Imported", info);
            Loaded(guid, "Assets/Resources/Imported.png", AssetImporters.Texture2DFileId, texture);
            const string member = "Resources.UnloadAsset(Texture2D)";
            try
            {
                texture.filterMode = FilterMode.Point;
                texture.Reinitialize(8, 8);
                texture.SetPixel(0, 0, Color.red);
                texture.Apply(false, true);
                Assert.False(texture.isReadable);
                int before = Hits(member);

                Assert.Empty(Errors(() => Resources.UnloadAsset(texture)));

                Assert.Equal(before, Hits(member));
                Assert.Equal(new[] { (9001UL, guid) }, calls);
                Assert.True(texture != null);
                Assert.Equal(4, texture.width);
                Assert.Equal(2, texture.height);
                Assert.True(texture.isReadable);
                Assert.Equal(FilterMode.Bilinear, texture.filterMode);
                Assert.Equal(9001UL, texture.m_NativeHandle);
                Assert.Null(texture.m_Pixels);
                if (Compat.UnloadAssetKindsMeasured)
                {
                    Assert.DoesNotContain(Resources.FindObjectsOfTypeAll(typeof(Texture2D)), o => o.GetInstanceID() == texture.GetInstanceID());
                    var reloaded = AssetDatabaseRuntime.Load(guid, AssetImporters.Texture2DFileId, typeof(Texture2D)) as Texture2D;
                    Assert.NotNull(reloaded);
                    Assert.NotSame(texture, reloaded);
                    Assert.True(texture == reloaded);
                    Assert.Equal(texture.GetInstanceID(), reloaded.GetInstanceID());
                    Assert.Contains(Resources.FindObjectsOfTypeAll(typeof(Texture2D)), o => o.GetInstanceID() == texture.GetInstanceID());
                    reloaded.filterMode = FilterMode.Trilinear;
                    Assert.Equal(FilterMode.Trilinear, texture.filterMode);
                }
                else
                {
                    Assert.Same(texture, AssetDatabaseRuntime.Load(guid, AssetImporters.Texture2DFileId, typeof(Texture2D)));
                }
            }
            finally
            {
                Texture2D.Reimport = previous;
                AssetDatabaseRuntime.Invalidate(guid);
                Object.DestroyImmediate(texture, true);
            }
        }

        // Three positions (0,0,0) (1,0,0) (0,1,0), one triangle of UInt16 indices.
        const string TriangleMesh = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!43 &4300000
Mesh:
  m_ObjectHideFlags: 0
  m_Name: Triangle
  serializedVersion: 11
  m_SubMeshes:
  - serializedVersion: 2
    firstByte: 0
    indexCount: 3
    topology: 0
    baseVertex: 0
    firstVertex: 0
    vertexCount: 3
  m_MeshCompression: 0
  m_IsReadable: 1
  m_IndexFormat: 0
  m_IndexBuffer: 000001000200
  m_VertexData:
    serializedVersion: 3
    m_VertexCount: 3
    m_Channels:
    - stream: 0
      offset: 0
      format: 0
      dimension: 3
    m_DataSize: 36
    _typelessdata: 0000000000000000000000000000803f0000000000000000000000000000803f00000000
  m_LocalAABB:
    m_Center: {x: 0.5, y: 0.5, z: 0}
    m_Extent: {x: 0.5, y: 0.5, z: 0}
";

        [Fact]
        public void AMeshReadsItsDocumentAgain()
        {
            const string guid = "c0de0000000000000000000000000002";
            var mesh = new Mesh { name = "Triangle", IsPersistentAsset = true };
            var file = Loaded(guid, "Assets/Resources/Triangle.asset", 4300000, mesh);
            mesh.ReadSerialized(UnityYaml.Parse(TriangleMesh)[0].Body, file);
            var reads = new List<string>();
            var previous = AssetDatabaseRuntime.ReloadDocuments;
            AssetDatabaseRuntime.ReloadDocuments = g => { reads.Add(g); return UnityYaml.Parse(TriangleMesh); };
            const string member = "Resources.UnloadAsset(Mesh)";
            try
            {
                mesh.vertices = new[] { new Vector3(5, 5, 5), new Vector3(6, 5, 5), new Vector3(5, 6, 5) };
                mesh.UploadMeshData(true);
                Assert.False(mesh.isReadable);
                int before = Hits(member);

                Assert.Empty(Errors(() => Resources.UnloadAsset(mesh)));

                Assert.Equal(before, Hits(member));
                Assert.Equal(new[] { guid }, reads);
                Assert.True(mesh != null);
                Assert.True(mesh.isReadable);
                Assert.Equal(new[] { Vector3.zero, new Vector3(1, 0, 0), new Vector3(0, 1, 0) }, mesh.vertices);
                Assert.Equal(new[] { 0, 1, 2 }, mesh.triangles);
                Assert.Same(mesh, AssetDatabaseRuntime.Load(guid, 4300000, typeof(Mesh)));
            }
            finally
            {
                AssetDatabaseRuntime.ReloadDocuments = previous;
                AssetDatabaseRuntime.Invalidate(guid);
                Object.DestroyImmediate(mesh, true);
            }
        }

        [Fact]
        public void AnImportedAudioClipIsImportedAgainIntoItsHandle()
        {
            const string guid = "c0de0000000000000000000000000003";
            var previous = AudioBackend.Current;
            var backend = new VirtualAudioBackend();
            AudioBackend.Use(backend);
            var saved = new[] { 0.1f, 0.2f, 0.3f, 0.4f };
            backend.Assets[guid] = (new AudioClipInfo { Frames = 4, Channels = 1, Frequency = 4, Preload = 1 }, saved);
            AudioClip clip = null;
            const string member = "Resources.UnloadAsset(AudioClip)";
            try
            {
                clip = AudioClip.FromImport(guid, "Clip");
                Loaded(guid, "Assets/Resources/Clip.wav", AudioClipImporter.AudioClipFileId, clip);
                ulong handle = clip.m_Handle;
                Assert.True(clip.SetData(new[] { 0.9f, 0.9f, 0.9f, 0.9f }, 0));
                int before = Hits(member);

                Assert.Empty(Errors(() => Resources.UnloadAsset(clip)));

                Assert.Equal(before, Hits(member));
                Assert.True(clip != null);
                Assert.Equal(handle, clip.m_Handle);
                var data = new float[4];
                Assert.True(clip.GetData(data, 0));
                Assert.Equal(saved, data);
                if (Compat.UnloadAssetKindsMeasured)
                {
                    Assert.DoesNotContain(Resources.FindObjectsOfTypeAll(typeof(AudioClip)), o => o.GetInstanceID() == clip.GetInstanceID());
                    var reloaded = AssetDatabaseRuntime.Load(guid, AudioClipImporter.AudioClipFileId, typeof(AudioClip)) as AudioClip;
                    Assert.NotNull(reloaded);
                    Assert.NotSame(clip, reloaded);
                    Assert.True(clip == reloaded);
                    Assert.Equal(clip.GetInstanceID(), reloaded.GetInstanceID());
                    Assert.Contains(Resources.FindObjectsOfTypeAll(typeof(AudioClip)), o => o.GetInstanceID() == clip.GetInstanceID());
                    reloaded.name = "AliasedClip";
                    Assert.Equal("AliasedClip", clip.name);
                }
                else
                {
                    Assert.Same(clip, AssetDatabaseRuntime.Load(guid, AudioClipImporter.AudioClipFileId, typeof(AudioClip)));
                }
            }
            finally
            {
                AssetDatabaseRuntime.Invalidate(guid);
                if (clip != null) Object.DestroyImmediate(clip, true);
                AudioBackend.Use(previous);
            }
        }

        [Fact]
        public void AnImportedTextAssetReadsItsFileAgain()
        {
            const string guid = "c0de0000000000000000000000000004";
            var path = TempFile("saved");
            var text = ImportedText(path);
            Loaded(guid, "Assets/Resources/Note.txt", AssetImporters.TextAssetFileId, text);
            const string member = "Resources.UnloadAsset(TextAsset)";
            try
            {
                Assert.Equal("saved", text.text);
                File.WriteAllText(path, "changed on disk");
                Assert.Equal("saved", text.text);
                int before = Hits(member);

                Assert.Empty(Errors(() => Resources.UnloadAsset(text)));

                Assert.Equal(before, Hits(member));
                Assert.True(text != null);
                Assert.Equal("changed on disk", text.text);
                Assert.Same(text, AssetDatabaseRuntime.Load(guid, AssetImporters.TextAssetFileId, typeof(TextAsset)));
            }
            finally
            {
                AssetDatabaseRuntime.Invalidate(guid);
                Object.DestroyImmediate(text, true);
                File.Delete(path);
            }
        }

        [Fact]
        public void ATextureNoFileImportedStillWarns()
        {
            // A texture asset Unbound did not import (serialized in an asset file, made here by
            // code): there is no reload path, so it is refused loudly and left as it is.
            const string guid = "c0de0000000000000000000000000005";
            var texture = new Texture2D(2, 2) { name = "serialized", IsPersistentAsset = true };
            texture.SetPixel(0, 0, Color.red);
            Loaded(guid, "Assets/Resources/Atlas.asset", 2800000, texture);
            const string member = "Resources.UnloadAsset(Texture2D)";
            try
            {
                int before = Hits(member);
                Assert.Empty(Errors(() => Resources.UnloadAsset(texture)));
                Assert.Equal(before + 1, Hits(member));
                Assert.Equal(Color.red, texture.GetPixel(0, 0));
                Assert.Equal(2, texture.width);
            }
            finally
            {
                AssetDatabaseRuntime.Invalidate(guid);
                Object.DestroyImmediate(texture, true);
            }
        }

        [Fact]
        public void UnloadUnusedAssetsUnloadsWhatNothingReferencesAndKeepsTheRest()
        {
            const string heldGuid = "c0de0000000000000000000000000006";
            const string unusedGuid = "c0de0000000000000000000000000007";
            const string flaggedGuid = "c0de0000000000000000000000000008";
            var heldPath = TempFile("held 0");
            var unusedPath = TempFile("unused 0");
            var flaggedPath = TempFile("flagged 0");
            var held = ImportedText(heldPath);
            var unused = ImportedText(unusedPath);
            var flagged = ImportedText(flaggedPath);
            flagged.hideFlags = HideFlags.DontUnloadUnusedAsset;
            Loaded(heldGuid, "Assets/Resources/Held.txt", AssetImporters.TextAssetFileId, held);
            Loaded(unusedGuid, "Assets/Resources/Unused.txt", AssetImporters.TextAssetFileId, unused);
            Loaded(flaggedGuid, "Assets/Resources/Flagged.txt", AssetImporters.TextAssetFileId, flagged);
            var go = new GameObject("holder");
            go.AddComponent<UnloadKindsHolder>().text = held;
            try
            {
                Assert.Equal("held 0", held.text);
                Assert.Equal("unused 0", unused.text);
                Assert.Equal("flagged 0", flagged.text);
                File.WriteAllText(heldPath, "held 1");
                File.WriteAllText(unusedPath, "unused 1");
                File.WriteAllText(flaggedPath, "flagged 1");

                Assert.Empty(Errors(() => UnloadUnused()));
                // Referenced from a scene object's component: still loaded.
                Assert.Equal("held 0", held.text);
                // Referenced only from this method's stack: unloaded, read again at its next use.
                Assert.Equal("unused 1", unused.text);
                // DontUnloadUnusedAsset: kept.
                Assert.Equal("flagged 0", flagged.text);
                Assert.True(held != null && unused != null && flagged != null);
            }
            finally
            {
                Object.DestroyImmediate(go);
                foreach (var g in new[] { heldGuid, unusedGuid, flaggedGuid }) AssetDatabaseRuntime.Invalidate(g);
                foreach (var t in new[] { held, unused, flagged }) Object.DestroyImmediate(t, true);
                foreach (var p in new[] { heldPath, unusedPath, flaggedPath }) File.Delete(p);
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static (string Guid, int InstanceId)[] CreateUnreferencedCleanAssets()
        {
            const string unusedSoGuid = "c0de0000000000000000000000000009";
            const string unusedTexGuid = "c0de0000000000000000000000000019";
            const string unusedMeshGuid = "c0de0000000000000000000000000029";
            const string unusedMatGuid = "c0de0000000000000000000000000039";
            const string unusedAudioGuid = "c0de0000000000000000000000000049";

            var unusedSo = ScriptableObject.CreateInstance<ScriptableObject>();
            unusedSo.IsPersistentAsset = true;
            unusedSo.name = "UnusedSO";

            var unusedTex = new Texture2D(2, 2) { name = "UnusedTex", IsPersistentAsset = true };
            var unusedMesh = new Mesh { name = "UnusedMesh", IsPersistentAsset = true };
            var unusedMat = new Material { name = "UnusedMat", IsPersistentAsset = true };
            var unusedAudio = AudioClip.Create("UnusedAudio", 64, 1, 44100, false);
            unusedAudio.IsPersistentAsset = true;

            UnityEditor.EditorUtility.ClearDirty(unusedSo);
            UnityEditor.EditorUtility.ClearDirty(unusedTex);
            UnityEditor.EditorUtility.ClearDirty(unusedMesh);
            UnityEditor.EditorUtility.ClearDirty(unusedMat);
            UnityEditor.EditorUtility.ClearDirty(unusedAudio);

            Loaded(unusedSoGuid, "Assets/Resources/UnusedSO.asset", 11400000, unusedSo);
            Loaded(unusedTexGuid, "Assets/Resources/UnusedTex.asset", 2800000, unusedTex);
            Loaded(unusedMeshGuid, "Assets/Resources/UnusedMesh.asset", 4300000, unusedMesh);
            Loaded(unusedMatGuid, "Assets/Resources/UnusedMat.mat", 2100000, unusedMat);
            Loaded(unusedAudioGuid, "Assets/Resources/UnusedAudio.wav", 8300000, unusedAudio);

            return new[]
            {
                (unusedSoGuid, unusedSo.GetInstanceID()),
                (unusedTexGuid, unusedTex.GetInstanceID()),
                (unusedMeshGuid, unusedMesh.GetInstanceID()),
                (unusedMatGuid, unusedMat.GetInstanceID()),
                (unusedAudioGuid, unusedAudio.GetInstanceID()),
            };
        }

        [Fact]
        public void UnloadUnusedAssetsUnloadsUnreferencedCleanAssetsAcrossKindsAndKeepsReferencedOnes()
        {
            const string heldTexGuid = "c0de0000000000000000000000000059";
            const string heldMatGuid = "c0de0000000000000000000000000069";
            const string flaggedMeshGuid = "c0de0000000000000000000000000079";
            const string dirtyMatGuid = "c0de0000000000000000000000000089";
            const string cctorCleanMatGuid = "c0de0000000000000000000000000099";
            const string cctorCleanTexGuid = "c0de00000000000000000000000000a9";
            const string cctorCleanSoGuid = "c0de00000000000000000000000000b9";
            const string genericCleanSoGuid = "c0de00000000000000000000000000c9";

            var unreferenced = CreateUnreferencedCleanAssets();

            var heldTex = new Texture2D(2, 2) { name = "HeldTex", IsPersistentAsset = true };
            var heldMat = new Material { name = "HeldMat", IsPersistentAsset = true };
            heldMat.mainTexture = heldTex;

            var flaggedMesh = new Mesh { name = "FlaggedMesh", IsPersistentAsset = true };
            flaggedMesh.hideFlags = HideFlags.DontUnloadUnusedAsset;

            var dirtyMat = new Material { name = "DirtyMat", IsPersistentAsset = true };

            // Clean assets held ONLY in a class with a static field initializer and a generic Singleton<T>.
            var cctorCleanMat = new Material { name = "CctorCleanMat", IsPersistentAsset = true };
            var cctorCleanTex = new Texture2D(2, 2) { name = "CctorCleanTex", IsPersistentAsset = true };
            var cctorCleanSo = ScriptableObject.CreateInstance<ScriptableObject>();
            cctorCleanSo.IsPersistentAsset = true;
            cctorCleanSo.name = "CctorCleanSo";
            var genericCleanSo = ScriptableObject.CreateInstance<ScriptableObject>();
            genericCleanSo.IsPersistentAsset = true;
            genericCleanSo.name = "GenericCleanSo";

            foreach (var o in new Object[] { heldTex, heldMat, flaggedMesh, dirtyMat, cctorCleanMat, cctorCleanTex, cctorCleanSo, genericCleanSo })
                UnityEditor.EditorUtility.ClearDirty(o);
            // Mutate dirtyMat to mark it dirty in Editor mode.
            dirtyMat.color = Color.magenta;

            Loaded(heldTexGuid, "Assets/Resources/HeldTex.asset", 2800000, heldTex);
            Loaded(heldMatGuid, "Assets/Resources/HeldMat.mat", 2100000, heldMat);
            Loaded(flaggedMeshGuid, "Assets/Resources/FlaggedMesh.asset", 4300000, flaggedMesh);
            Loaded(dirtyMatGuid, "Assets/Resources/DirtyMat.mat", 2100000, dirtyMat);
            Loaded(cctorCleanMatGuid, "Assets/Resources/CctorCleanMat.mat", 2100000, cctorCleanMat);
            Loaded(cctorCleanTexGuid, "Assets/Resources/CctorCleanTex.asset", 2800000, cctorCleanTex);
            Loaded(cctorCleanSoGuid, "Assets/Resources/CctorCleanSo.asset", 11400000, cctorCleanSo);
            Loaded(genericCleanSoGuid, "Assets/Resources/GenericCleanSo.asset", 11400000, genericCleanSo);

            UnloadInitializedHolder.s_Held = cctorCleanMat;
            UnloadInitializedHolder.s_CleanTex = cctorCleanTex;
            UnloadInitializedHolder.s_CleanSo = cctorCleanSo;
            UnloadGenericSingleton<ScriptableObject>.Instance = genericCleanSo;

            var go = new GameObject("SceneHolder");
            go.AddComponent<MeshRenderer>().sharedMaterial = heldMat;

            try
            {
                int first = AssetDatabaseRuntime.UnloadUnused();
                Assert.True(first >= unreferenced.Length);
                // Second pass finds nothing left to unload.
                Assert.Equal(0, AssetDatabaseRuntime.UnloadUnused());

                // Genuinely unreferenced clean assets are evicted from AssetDatabaseRuntime and ObjectRegistry.
                foreach (var (guid, id) in unreferenced)
                {
                    Assert.False(AssetDatabaseRuntime.IsLoaded(guid));
                    Assert.Null(ObjectRegistry.FindById(id));
                }

                // Referenced assets (direct via MeshRenderer AND transitive Material -> Texture2D) stay alive.
                Assert.False(heldMat.m_Destroyed);
                Assert.False(heldTex.m_Destroyed);
                Assert.True(AssetDatabaseRuntime.IsLoaded(heldMatGuid));
                Assert.True(AssetDatabaseRuntime.IsLoaded(heldTexGuid));
                // DontUnloadUnusedAsset stays alive.
                Assert.False(flaggedMesh.m_Destroyed);
                // Dirty Editor asset stays alive with its edit intact.
                Assert.False(dirtyMat.m_Destroyed);
                Assert.Equal(Color.magenta, dirtyMat.color);
                // Clean assets held in beforefieldinit static class and generic Singleton<T> survive untouched.
                Assert.False(cctorCleanMat.m_Destroyed);
                Assert.False(cctorCleanTex.m_Destroyed);
                Assert.False(cctorCleanSo.m_Destroyed);
                Assert.False(genericCleanSo.m_Destroyed);
                Assert.True(AssetDatabaseRuntime.IsLoaded(cctorCleanMatGuid));
                Assert.True(AssetDatabaseRuntime.IsLoaded(cctorCleanTexGuid));
                Assert.True(AssetDatabaseRuntime.IsLoaded(cctorCleanSoGuid));
                Assert.True(AssetDatabaseRuntime.IsLoaded(genericCleanSoGuid));
            }
            finally
            {
                UnloadInitializedHolder.s_Held = null;
                UnloadInitializedHolder.s_CleanTex = null;
                UnloadInitializedHolder.s_CleanSo = null;
                UnloadGenericSingleton<ScriptableObject>.Instance = null;
                Object.DestroyImmediate(go);
                foreach (var (guid, _) in unreferenced) AssetDatabaseRuntime.Invalidate(guid);
                foreach (var g in new[]
                {
                    heldTexGuid, heldMatGuid, flaggedMeshGuid, dirtyMatGuid,
                    cctorCleanMatGuid, cctorCleanTexGuid, cctorCleanSoGuid, genericCleanSoGuid,
                })
                    AssetDatabaseRuntime.Invalidate(g);
                foreach (var o in new Object[]
                {
                    heldTex, heldMat, flaggedMesh, dirtyMat,
                    cctorCleanMat, cctorCleanTex, cctorCleanSo, genericCleanSo,
                })
                    if (!o.m_Destroyed) Object.DestroyImmediate(o, true);
            }
        }

        [Fact]
        public void UnloadUnusedAssetsSeesStaticsAndTheSkybox()
        {
            // "Static variables are also examined" (Scripting API 6000.0): statics the walk can read
            // hold their assets, and the active skybox is in use. A class with field initializers is
            // not read (Unbound's choice): what only it holds counts as unused, and keeps its edits.
            const string heldGuid = "c0de0000000000000000000000000010";
            const string highlightGuid = "c0de000000000000000000000000000a";
            const string skyGuid = "c0de000000000000000000000000000b";
            const string tableGuid = "c0de000000000000000000000000000c";
            var highlight = new Material { name = "Highlight", color = Color.white, IsPersistentAsset = true };
            var sky = new Material { name = "Sky", color = Color.white, IsPersistentAsset = true };
            var held = new Material { name = "Held", color = Color.white, IsPersistentAsset = true };
            var tablePath = TempFile("table 0");
            var table = ImportedText(tablePath);
            Loaded(highlightGuid, "Assets/Resources/Highlight.mat", 2100000, highlight);
            Loaded(skyGuid, "Assets/Sky.mat", 2100000, sky);
            Loaded(heldGuid, "Assets/Resources/Held.mat", 2100000, held);
            Loaded(tableGuid, "Assets/Resources/Table.txt", AssetImporters.TextAssetFileId, table);
            var previousSky = RenderSettings.skybox;
            try
            {
                UnloadStaticHolder.s_Highlight = highlight;
                UnloadStaticHolder.s_Table = table;
                UnloadInitializedHolder.s_Held = held;
                RenderSettings.skybox = sky;
                highlight.color = Color.red;
                held.color = Color.green;
                sky.color = Color.blue;
                Assert.Equal("table 0", table.text);
                File.WriteAllText(tablePath, "table 1");

                var reached = AssetDatabaseRuntime.Reachability.Walk();
                Assert.Contains<object>(highlight, reached, reached.Comparer);
                Assert.Contains<object>(table, reached, reached.Comparer);
                Assert.Contains<object>(sky, reached, reached.Comparer);
                Assert.DoesNotContain<object>(held, reached, reached.Comparer);

                Assert.Empty(Errors(() => UnloadUnused()));

                // Script edits kept, nothing read again.
                Assert.Equal(Color.red, highlight.color);
                Assert.Equal(Color.blue, sky.color);
                Assert.Same(sky, RenderSettings.skybox);
                Assert.Equal("table 0", table.text);
                // Unused but a material: kept as it is, edit included.
                Assert.False(held.m_Destroyed);
                Assert.Equal(Color.green, held.color);
            }
            finally
            {
                UnloadStaticHolder.s_Highlight = null;
                UnloadStaticHolder.s_Table = null;
                UnloadInitializedHolder.s_Held = null;
                RenderSettings.skybox = previousSky;
                foreach (var g in new[] { highlightGuid, skyGuid, heldGuid, tableGuid }) AssetDatabaseRuntime.Invalidate(g);
                Object.DestroyImmediate(highlight, true);
                Object.DestroyImmediate(held, true);
                Object.DestroyImmediate(sky, true);
                Object.DestroyImmediate(table, true);
                File.Delete(tablePath);
            }
        }

        [Fact]
        public void TheWalkDoesNotRunExplicitStaticConstructors()
        {
            // Guard: a class with an explicit static constructor is initialized exactly at its first
            // use; examining statics must not run it (its statics are not read).
            AssetDatabaseRuntime.Reachability.Walk();
            UnloadUnused();
            Assert.False(UnloadCctorProbe.Ran);
        }

        [Fact]
        public void ASecondUnloadUnusedAssetsDoesNoReloadWork()
        {
            // "Loaded back in the next time one of its properties or methods is used" (Scripting
            // API 6000.0): nothing is read again while unloading. A text asset frees its bytes once;
            // textures and meshes, which Unbound cannot load back lazily, are kept with their edits.
            const string textureGuid = "c0de000000000000000000000000000d";
            const string meshGuid = "c0de000000000000000000000000000e";
            const string textGuid = "c0de000000000000000000000000000f";
            var info = new ImportedTextureInfo
            {
                Width = 4, Height = 2, MipCount = 1, Srgb = 1, FilterMode = (int)FilterMode.Bilinear,
                AnisoLevel = 1, Readable = 1, Format = 0, Dimension = 2,
            };
            var reimports = new List<string>();
            var reads = new List<string>();
            var previousReimport = Texture2D.Reimport;
            var previousReload = AssetDatabaseRuntime.ReloadDocuments;
            Texture2D.Reimport = (handle, g) => { reimports.Add(g); return (true, info); };
            AssetDatabaseRuntime.ReloadDocuments = g => { reads.Add(g); return UnityYaml.Parse(TriangleMesh); };
            var texture = Texture2D.FromImport(9002, textureGuid, "Unused", info);
            Loaded(textureGuid, "Assets/Resources/Unused.png", AssetImporters.Texture2DFileId, texture);
            var mesh = new Mesh { name = "Triangle", IsPersistentAsset = true };
            var meshFile = Loaded(meshGuid, "Assets/Resources/Triangle.asset", 4300000, mesh);
            mesh.ReadSerialized(UnityYaml.Parse(TriangleMesh)[0].Body, meshFile);
            var textPath = TempFile("note 0");
            var text = ImportedText(textPath);
            Loaded(textGuid, "Assets/Resources/Note.txt", AssetImporters.TextAssetFileId, text);
            try
            {
                texture.filterMode = FilterMode.Point;
                var edited = new[] { new Vector3(5, 5, 5), new Vector3(6, 5, 5), new Vector3(5, 6, 5) };
                mesh.vertices = edited;
                Assert.Equal("note 0", text.text);
                Assert.True(text.DataLoaded);
                File.WriteAllText(textPath, "note 1");

                int first = AssetDatabaseRuntime.UnloadUnused();
                Assert.False(text.DataLoaded);
                int second = AssetDatabaseRuntime.UnloadUnused();

                Assert.True(first >= 1);
                Assert.Equal(0, second);
                Assert.Empty(reimports);
                Assert.Empty(reads);
                Assert.False(text.DataLoaded);
                Assert.Equal(FilterMode.Point, texture.filterMode);
                Assert.Equal(edited, mesh.vertices);
                // Loaded back at its next use.
                Assert.Equal("note 1", text.text);
            }
            finally
            {
                Texture2D.Reimport = previousReimport;
                AssetDatabaseRuntime.ReloadDocuments = previousReload;
                foreach (var g in new[] { textureGuid, meshGuid, textGuid }) AssetDatabaseRuntime.Invalidate(g);
                Object.DestroyImmediate(texture, true);
                Object.DestroyImmediate(mesh, true);
                Object.DestroyImmediate(text, true);
                File.Delete(textPath);
            }
        }

        const string SerializedTexture2DYaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!28 &2800000
Texture2D:
  m_ObjectHideFlags: 0
  m_Name: SerTex
  m_ForcedFallbackFormat: 4
  m_DownscaleFallback: 0
  m_IsAlphaChannelOptional: 0
  serializedVersion: 3
  m_Width: 1
  m_Height: 1
  m_CompleteImageSize: 4
  m_MipsStripped: 0
  m_TextureFormat: 4
  m_MipCount: 1
  m_IsReadable: 1
  m_IsPreProcessed: 0
  m_IgnoreMipmapLimit: 0
  m_MipmapLimitGroupName: 
  m_StreamingMipmaps: 0
  m_StreamingMipmapsPriority: 0
  m_ImageCount: 1
  m_TextureDimension: 2
  m_TextureSettings:
    serializedVersion: 2
    m_FilterMode: 1
    m_Aniso: 1
    m_MipBias: 0
    m_WrapU: 0
    m_WrapV: 0
    m_WrapW: 0
  m_LightmapFormat: 0
  m_ColorSpace: 1
  m_PlatformBlob: 
  image data: 4
  _typelessdata: ff0000ff
  m_StreamData:
    serializedVersion: 2
    offset: 0
    size: 0
    path: 
";

        const string SerializedCubemapYaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!89 &8900000
Cubemap:
  m_ObjectHideFlags: 0
  m_Name: SerCube
  serializedVersion: 3
  m_Width: 1
  m_Height: 1
  m_CompleteImageSize: 24
  m_TextureFormat: 4
  m_MipCount: 1
  m_IsReadable: 1
  m_ImageCount: 6
  m_TextureDimension: 4
  m_TextureSettings:
    serializedVersion: 2
    m_FilterMode: 1
    m_Aniso: 1
    m_MipBias: 0
    m_WrapU: 1
    m_WrapV: 1
    m_WrapW: 1
  m_ColorSpace: 1
  image data: 24
  _typelessdata: ff0000ffff0000ffff0000ffff0000ffff0000ffff0000ff
";

        const string SerializedAnimationClipYaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!74 &7400000
AnimationClip:
  m_ObjectHideFlags: 0
  m_Name: SerClip
  serializedVersion: 7
  m_Legacy: 0
  m_Compressed: 0
  m_UseHighQualityCurve: 1
  m_SampleRate: 30
  m_WrapMode: 0
";

        const string SerializedCubemapArrayYaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!188 &18800000
CubemapArray:
  m_ObjectHideFlags: 0
  m_Name: SerCubeArr
  serializedVersion: 3
  m_Width: 1
  m_CubemapCount: 1
  m_Format: 4
  m_MipCount: 1
  m_IsReadable: 1
  m_TextureSettings:
    serializedVersion: 2
    m_FilterMode: 1
    m_Aniso: 1
    m_MipBias: 0
    m_WrapU: 1
    m_WrapV: 1
    m_WrapW: 1
  m_ColorSpace: 1
";

        const string SerializedFontYaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!128 &12800000
Font:
  m_ObjectHideFlags: 0
  m_Name: SerFont
  m_LineSpacing: 20
  m_FontSize: 16
  m_Ascent: 12
  m_Descent: -4
  m_FontNames:
  - Arial
  m_CharacterRects: []
";

        [Fact]
        public void SerializedTextureCubemapAndClipUnloadAndAliasOnMeasuredRelease()
        {
            const string texGuid = "c0de0000000000000000000000000021";
            const string cubeGuid = "c0de0000000000000000000000000022";
            const string clipGuid = "c0de0000000000000000000000000023";
            const string spriteGuid = "c0de0000000000000000000000000024";
            const string cubeArrGuid = "c0de0000000000000000000000000025";
            const string fontGuid = "c0de0000000000000000000000000026";
            var spriteYaml = File.ReadAllText(Path.Combine(System.AppContext.BaseDirectory, "SpriteFixtures", "Rectangle.asset"));
            List<YDocument> ParseSpriteDocs() => UnityYamlText.Parse(spriteYaml)
                .Select(d => new YDocument { ClassId = d.ClassId, FileId = d.FileId, TypeName = d.ClassName, Body = d.Body.ToNode() }).ToList();
            var spriteDocs = ParseSpriteDocs();
            var spriteTexGuid = spriteDocs[0].Body.Get("m_RD").Ref("texture").Guid;
            var spriteTex = new Texture2D(64, 64) { name = "SpriteTex", IsPersistentAsset = true };
            Loaded(spriteTexGuid, "Assets/ImportedSpriteTex.png", 2800000, spriteTex);

            var prevReload = AssetDatabaseRuntime.ReloadDocuments;
            AssetDatabaseRuntime.ReloadDocuments = g => g switch
            {
                texGuid => UnityYaml.Parse(SerializedTexture2DYaml),
                cubeGuid => UnityYaml.Parse(SerializedCubemapYaml),
                clipGuid => UnityYaml.Parse(SerializedAnimationClipYaml),
                spriteGuid => ParseSpriteDocs(),
                cubeArrGuid => UnityYaml.Parse(SerializedCubemapArrayYaml),
                fontGuid => UnityYaml.Parse(SerializedFontYaml),
                _ => null
            };
            var tex = new Texture2D(1, 1) { name = "SerTex", IsPersistentAsset = true };
            var texFile = Loaded(texGuid, "Assets/Resources/SerTex.asset", 2800000, tex);
            tex.ReadSerialized(UnityYaml.Parse(SerializedTexture2DYaml)[0].Body, texFile);

            var cube = new Cubemap(1, TextureFormat.RGBA32, false) { name = "SerCube", IsPersistentAsset = true };
            var cubeFile = Loaded(cubeGuid, "Assets/Resources/SerCube.asset", 8900000, cube);
            cube.ReadSerialized(UnityYaml.Parse(SerializedCubemapYaml)[0].Body, cubeFile);

            var clip = new AnimationClip { name = "SerClip", IsPersistentAsset = true };
            var clipFile = Loaded(clipGuid, "Assets/Resources/SerClip.anim", 7400000, clip);
            clip.ReadSerialized(UnityYaml.Parse(SerializedAnimationClipYaml)[0].Body, clipFile);

            var sprite = (Sprite)System.Activator.CreateInstance(typeof(Sprite), nonPublic: true);
            sprite.IsPersistentAsset = true;
            var spriteFile = Loaded(spriteGuid, "Assets/Resources/SerSprite.asset", spriteDocs[0].FileId, sprite);
            sprite.ReadSerialized(spriteDocs[0].Body, spriteFile);

            var cubeArr = (CubemapArray)System.Activator.CreateInstance(typeof(CubemapArray), nonPublic: true);
            cubeArr.IsPersistentAsset = true;
            var cubeArrFile = Loaded(cubeArrGuid, "Assets/Resources/SerCubeArr.asset", 18800000, cubeArr);
            cubeArr.ReadSerialized(UnityYaml.Parse(SerializedCubemapArrayYaml)[0].Body, cubeArrFile);

            var font = new Font { name = "SerFont", IsPersistentAsset = true };
            var fontFile = Loaded(fontGuid, "Assets/Resources/SerFont.fontsettings", 12800000, font);
            font.ReadSerialized(UnityYaml.Parse(SerializedFontYaml)[0].Body, fontFile);
            try
            {
                using (UnityEngine.Tests.TestRelease.Pin(UnityEngine.Tests.TestRelease.Measured))
                {
                    // Serialized Texture2D (also checks grouped mipmap wrapper re-registration).
                    tex.SetMipmapLimitGroupInternal("UI");
                    tex.filterMode = FilterMode.Point;
                    tex.SetPixel(0, 0, Color.magenta);
                    tex.Apply(false, false);
                    Assert.Empty(Errors(() => Resources.UnloadAsset(tex)));
                    Assert.DoesNotContain(Resources.FindObjectsOfTypeAll(typeof(Texture2D)), o => o.GetInstanceID() == tex.GetInstanceID());
                    var reloadedTex = AssetDatabaseRuntime.Load(texGuid, 2800000, typeof(Texture2D)) as Texture2D;
                    Assert.NotNull(reloadedTex);
                    Assert.NotSame(tex, reloadedTex);
                    Assert.True(tex == reloadedTex);
                    Assert.Equal(FilterMode.Bilinear, reloadedTex.filterMode);
                    Assert.Equal(Color.red, reloadedTex.GetPixel(0, 0));
                    reloadedTex.filterMode = FilterMode.Trilinear;
                    Assert.Equal(FilterMode.Trilinear, tex.filterMode);
                    // Per-wrapper registration flag is independent on reload wrappers (cleared by ReadSerialized + OnReloadWrapperCreated).
                    Assert.False(reloadedTex.m_RegisteredGrouped);
                    reloadedTex.SetMipmapLimitGroupInternal("UI");
                    Assert.True(reloadedTex.m_RegisteredGrouped);

                    // Serialized Cubemap
                    cube.filterMode = FilterMode.Point;
                    cube.SetPixel(CubemapFace.PositiveX, 0, 0, Color.magenta);
                    cube.Apply(false, false);
                    Assert.Empty(Errors(() => Resources.UnloadAsset(cube)));
                    Assert.DoesNotContain(Resources.FindObjectsOfTypeAll(typeof(Cubemap)), o => o.GetInstanceID() == cube.GetInstanceID());
                    var reloadedCube = AssetDatabaseRuntime.Load(cubeGuid, 8900000, typeof(Cubemap)) as Cubemap;
                    Assert.NotNull(reloadedCube);
                    Assert.NotSame(cube, reloadedCube);
                    Assert.True(cube == reloadedCube);
                    Assert.Equal(FilterMode.Bilinear, reloadedCube.filterMode);
                    Assert.Equal(Color.red, reloadedCube.GetPixel(CubemapFace.PositiveX, 0, 0));
                    reloadedCube.filterMode = FilterMode.Trilinear;
                    Assert.Equal(FilterMode.Trilinear, cube.filterMode);

                    // Serialized CubemapArray
                    cubeArr.name = "MutCubeArr";
                    cubeArr.filterMode = FilterMode.Point;
                    Assert.Empty(Errors(() => Resources.UnloadAsset(cubeArr)));
                    Assert.DoesNotContain(Resources.FindObjectsOfTypeAll(typeof(CubemapArray)), o => o.GetInstanceID() == cubeArr.GetInstanceID());
                    var reloadedCubeArr = AssetDatabaseRuntime.Load(cubeArrGuid, 18800000, typeof(CubemapArray)) as CubemapArray;
                    Assert.NotNull(reloadedCubeArr);
                    Assert.NotSame(cubeArr, reloadedCubeArr);
                    Assert.True(cubeArr == reloadedCubeArr);
                    Assert.Equal("SerCubeArr", reloadedCubeArr.name);
                    Assert.Equal(FilterMode.Bilinear, reloadedCubeArr.filterMode);
                    reloadedCubeArr.filterMode = FilterMode.Trilinear;
                    Assert.Equal(FilterMode.Trilinear, cubeArr.filterMode);

                    // Serialized AnimationClip (m_Version advances monotonically so Animator bindings invalidate)
                    clip.name = "MutClip";
                    clip.frameRate = 99f;
                    clip.SetCurve("", typeof(Transform), "m_LocalPosition.x", AnimationCurve.Linear(0f, 0f, 1f, 5f));
                    int versionBeforeUnload = clip.m_Version;
                    Assert.Empty(Errors(() => Resources.UnloadAsset(clip)));
                    Assert.DoesNotContain(Resources.FindObjectsOfTypeAll(typeof(AnimationClip)), o => o.GetInstanceID() == clip.GetInstanceID());
                    var reloadedClip = AssetDatabaseRuntime.Load(clipGuid, 7400000, typeof(AnimationClip)) as AnimationClip;
                    Assert.NotNull(reloadedClip);
                    Assert.NotSame(clip, reloadedClip);
                    Assert.True(clip == reloadedClip);
                    Assert.Equal("SerClip", reloadedClip.name);
                    Assert.Equal(30f, reloadedClip.frameRate);
                    Assert.True(reloadedClip.m_Version > versionBeforeUnload);
                    reloadedClip.frameRate = 45f;
                    Assert.Equal(45f, clip.frameRate);

                    // Serialized Sprite (runtime OverrideGeometry flag is cleared on reload)
                    sprite.OverrideGeometry(new[] { new Vector2(0, 0), new Vector2(2, 0), new Vector2(0, 2) }, new ushort[] { 0, 1, 2 });
                    Assert.Equal(3, sprite.vertices.Length);
                    Assert.Empty(Errors(() => Resources.UnloadAsset(sprite)));
                    Assert.DoesNotContain(Resources.FindObjectsOfTypeAll(typeof(Sprite)), o => o.GetInstanceID() == sprite.GetInstanceID());
                    var reloadedSprite = AssetDatabaseRuntime.Load(spriteGuid, spriteDocs[0].FileId, typeof(Sprite)) as Sprite;
                    Assert.NotNull(reloadedSprite);
                    Assert.NotSame(sprite, reloadedSprite);
                    Assert.True(sprite == reloadedSprite);
                    Assert.Equal(4, reloadedSprite.vertices.Length);
                    Assert.Equal(4, sprite.vertices.Length);

                    // Serialized Font (clears runtime characterInfo / fallback overrides)
                    font.name = "MutFont";
                    font.characterInfo = new[] { new CharacterInfo { index = 'A' } };
                    Assert.Single(font.characterInfo);
                    Assert.Empty(Errors(() => Resources.UnloadAsset(font)));
                    Assert.DoesNotContain(Resources.FindObjectsOfTypeAll(typeof(Font)), o => o.GetInstanceID() == font.GetInstanceID());
                    var reloadedFont = AssetDatabaseRuntime.Load(fontGuid, 12800000, typeof(Font)) as Font;
                    Assert.NotNull(reloadedFont);
                    Assert.NotSame(font, reloadedFont);
                    Assert.True(font == reloadedFont);
                    Assert.Equal("SerFont", reloadedFont.name);
                    Assert.Empty(reloadedFont.characterInfo);
                    reloadedFont.name = "AliasFont";
                    Assert.Equal("AliasFont", font.name);
                }

                // Control: unmeasured release refuses serialized Cubemap / AnimationClip without unloading.
                using (UnityEngine.Tests.TestRelease.Pin(UnityEngine.Tests.TestRelease.Unmeasured))
                {
                    clip.frameRate = 77f;
                    int before = Hits("Resources.UnloadAsset(AnimationClip)");
                    Assert.Empty(Errors(() => Resources.UnloadAsset(clip)));
                    Assert.Equal(before + 1, Hits("Resources.UnloadAsset(AnimationClip)"));
                    Assert.Equal(77f, clip.frameRate);
                }
            }
            finally
            {
                AssetDatabaseRuntime.ReloadDocuments = prevReload;
                foreach (var g in new[] { texGuid, cubeGuid, clipGuid, spriteGuid, spriteTexGuid, cubeArrGuid, fontGuid }) AssetDatabaseRuntime.Invalidate(g);
                Object.DestroyImmediate(tex, true);
                Object.DestroyImmediate(cube, true);
                Object.DestroyImmediate(clip, true);
                Object.DestroyImmediate(sprite, true);
                Object.DestroyImmediate(spriteTex, true);
                Object.DestroyImmediate(cubeArr, true);
                Object.DestroyImmediate(font, true);
            }
        }

        [Fact]
        public void ClonedAssetsKeepIndependentSharedState()
        {
            var tex = new Texture2D(2, 2) { filterMode = FilterMode.Point };
            var texClone = Object.Instantiate(tex);
            var cube = new Cubemap(2, TextureFormat.RGBA32, false) { filterMode = FilterMode.Point };
            var cubeClone = Object.Instantiate(cube);
            var sprite = Sprite.Create(tex, new Rect(0, 0, 2, 2), new Vector2(0.5f, 0.5f), 100f);
            var spriteClone = Object.Instantiate(sprite);
            try
            {
                texClone.filterMode = FilterMode.Trilinear;
                Assert.Equal(FilterMode.Point, tex.filterMode);
                Assert.Equal(FilterMode.Trilinear, texClone.filterMode);

                cubeClone.filterMode = FilterMode.Trilinear;
                Assert.Equal(FilterMode.Point, cube.filterMode);
                Assert.Equal(FilterMode.Trilinear, cubeClone.filterMode);

                Assert.NotSame(sprite, spriteClone);
                Assert.Equal(sprite.rect, spriteClone.rect);
            }
            finally
            {
                Object.DestroyImmediate(spriteClone);
                Object.DestroyImmediate(sprite);
                Object.DestroyImmediate(cubeClone);
                Object.DestroyImmediate(cube);
                Object.DestroyImmediate(texClone);
                Object.DestroyImmediate(tex);
            }
        }

        [Fact]
        public void PrunedReachabilityWalkKeepsStructAndArrayReferencesAndUnloadsUnreachableTextAssets()
        {
            const string keptGuid = "c0de0000000000000000000000000091";
            const string unusedGuid = "c0de0000000000000000000000000092";
            var keptPath = TempFile("kept-initial");
            var unusedPath = TempFile("unused-initial");
            var kept = ImportedText(keptPath);
            var unused = ImportedText(unusedPath);
            Loaded(keptGuid, "Assets/Resources/KeptStruct.txt", AssetImporters.TextAssetFileId, kept);
            Loaded(unusedGuid, "Assets/Resources/UnusedStruct.txt", AssetImporters.TextAssetFileId, unused);
            var go = new GameObject("StructHolder");
            var holder = go.AddComponent<UnloadKindsHolder>();
            holder.nested = new UnloadNestedStruct { items = new[] { kept } };
            try
            {
                // Materialize both lazy TextAssets, then mutate files on disk.
                Assert.Equal("kept-initial", kept.text);
                Assert.Equal("unused-initial", unused.text);
                File.WriteAllText(keptPath, "kept-disk-updated");
                File.WriteAllText(unusedPath, "unused-disk-updated");

                UnloadUnused();

                // Reachable through struct + array field stays resident (sees cached contents);
                // unreachable lazy TextAsset was unloaded and re-reads from disk.
                Assert.Equal("kept-initial", kept.text);
                Assert.Equal("unused-disk-updated", unused.text);
            }
            finally
            {
                Object.DestroyImmediate(go);
                AssetDatabaseRuntime.Invalidate(keptGuid);
                AssetDatabaseRuntime.Invalidate(unusedGuid);
                Object.DestroyImmediate(kept, true);
                Object.DestroyImmediate(unused, true);
                try { File.Delete(keptPath); } catch { }
                try { File.Delete(unusedPath); } catch { }
            }
        }

        [Fact]
        public void MutuallyRecursiveStructArrayTypesRemainConservativeInReachabilityWalk()
        {
            const string keptGuid = "c0de0000000000000000000000000093";
            var keptPath = TempFile("cycle-initial");
            var kept = ImportedText(keptPath);
            Loaded(keptGuid, "Assets/Resources/CycleKept.txt", AssetImporters.TextAssetFileId, kept);
            var go = new GameObject("CycleHolder");
            var holder = go.AddComponent<UnloadCycleHolder>();
            // Dedicated component declares UnloadCycleA before UnloadCycleB so MayHoldReferences
            // evaluates A -> B[] -> B -> A[] -> A first while the live TextAsset sits solely
            // behind cycleRoot (UnloadCycleB).
            holder.cycleRoot = new UnloadCycleB
            {
                as_ = new[] { new UnloadCycleA { text = kept } },
            };
            try
            {
                Assert.Equal("cycle-initial", kept.text);
                File.WriteAllText(keptPath, "cycle-disk-updated");
                UnloadUnused();
                Assert.Equal("cycle-initial", kept.text);
            }
            finally
            {
                Object.DestroyImmediate(go);
                AssetDatabaseRuntime.Invalidate(keptGuid);
                Object.DestroyImmediate(kept, true);
                try { File.Delete(keptPath); } catch { }
            }
        }

        [Fact]
        public unsafe void YBinaryDecodesUyb2InternedStringsInlineLongScalarsAndLegacyUyb1()
        {
            static void WriteU32(MemoryStream ms, uint v)
            {
                System.Span<byte> b = stackalloc byte[4];
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(b, v);
                ms.Write(b);
            }
            static void WriteI32(MemoryStream ms, int v)
            {
                System.Span<byte> b = stackalloc byte[4];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(b, v);
                ms.Write(b);
            }
            static void WriteI64(MemoryStream ms, long v)
            {
                System.Span<byte> b = stackalloc byte[8];
                System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(b, v);
                ms.Write(b);
            }
            static void WriteStr(MemoryStream ms, string s)
            {
                var utf8 = System.Text.Encoding.UTF8.GetBytes(s);
                WriteU32(ms, (uint)utf8.Length);
                ms.Write(utf8);
            }

            // Build a UYB2 payload with 2 documents sharing interned type/key/value strings + 1 inline long scalar.
            string longScalar = new string('z', 100);
            byte[] uyb2;
            using (var ms = new MemoryStream())
            {
                ms.Write("UYB2"u8);
                // String table: [0]="GameObject", [1]="m_Name", [2]="Hero", [3]="m_Long", [4]="m_EmptySeq"
                WriteU32(ms, 5);
                WriteStr(ms, "GameObject");
                WriteStr(ms, "m_Name");
                WriteStr(ms, "Hero");
                WriteStr(ms, "m_Long");
                WriteStr(ms, "m_EmptySeq");
                // 2 documents
                WriteU32(ms, 2);
                for (int d = 0; d < 2; d++)
                {
                    WriteI32(ms, 1); // classId
                    WriteI64(ms, 10 + d); // fileId
                    ms.WriteByte(0); // stripped
                    WriteU32(ms, 0); // typeName idx = "GameObject"
                    ms.WriteByte(3); // Map
                    WriteU32(ms, 3); // 3 entries
                    WriteU32(ms, 1); ms.WriteByte(1); WriteU32(ms, 2); // m_Name: Hero (interned)
                    WriteU32(ms, 3); ms.WriteByte(4); WriteStr(ms, longScalar); // m_Long: inline scalar
                    WriteU32(ms, 4); ms.WriteByte(2); WriteU32(ms, 0); // m_EmptySeq: []
                }
                uyb2 = ms.ToArray();
            }

            List<YDocument> docs2;
            fixed (byte* ptr = uyb2) docs2 = YBinary.DecodeDocuments(ptr, uyb2.Length);
            Assert.Equal(2, docs2.Count);
            Assert.True(ReferenceEquals(docs2[0].TypeName, docs2[1].TypeName));
            Assert.True(ReferenceEquals(docs2[0].Body.Str("m_Name"), docs2[1].Body.Str("m_Name")));
            Assert.Equal("Hero", docs2[0].Body.Str("m_Name"));
            Assert.Equal(longScalar, docs2[0].Body.Str("m_Long"));
            Assert.Empty(docs2[0].Body["m_EmptySeq"].Seq());

            // Control: legacy UYB1 still decodes accurately.
            byte[] uyb1;
            using (var ms = new MemoryStream())
            {
                ms.Write("UYB1"u8);
                WriteU32(ms, 1);
                WriteI32(ms, 1);
                WriteI64(ms, 99);
                ms.WriteByte(0);
                WriteStr(ms, "GameObject");
                ms.WriteByte(3);
                WriteU32(ms, 1);
                WriteStr(ms, "m_Name");
                ms.WriteByte(1);
                WriteStr(ms, "Legacy");
                uyb1 = ms.ToArray();
            }
            List<YDocument> docs1;
            fixed (byte* ptr = uyb1) docs1 = YBinary.DecodeDocuments(ptr, uyb1.Length);
            Assert.Single(docs1);
            Assert.Equal("Legacy", docs1[0].Body.Str("m_Name"));
        }

        [Fact]
        public unsafe void YBinaryUyb2InternsScalarNodesAndFieldCoverageClonesBeforeTracking()
        {
            static void WriteU32(MemoryStream ms, uint v)
            {
                System.Span<byte> b = stackalloc byte[4];
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(b, v);
                ms.Write(b);
            }
            static void WriteI32(MemoryStream ms, int v)
            {
                System.Span<byte> b = stackalloc byte[4];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(b, v);
                ms.Write(b);
            }
            static void WriteI64(MemoryStream ms, long v)
            {
                System.Span<byte> b = stackalloc byte[8];
                System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(b, v);
                ms.Write(b);
            }
            static void WriteStr(MemoryStream ms, string s)
            {
                var utf8 = System.Text.Encoding.UTF8.GetBytes(s);
                WriteU32(ms, (uint)utf8.Length);
                ms.Write(utf8);
            }

            byte[] uyb2;
            using (var ms = new MemoryStream())
            {
                ms.Write("UYB2"u8);
                // [0]="GameObject", [1]="a", [2]="b", [3]="0"
                WriteU32(ms, 4);
                WriteStr(ms, "GameObject");
                WriteStr(ms, "a");
                WriteStr(ms, "b");
                WriteStr(ms, "0");
                WriteU32(ms, 1);
                WriteI32(ms, 1);
                WriteI64(ms, 42);
                ms.WriteByte(0);
                WriteU32(ms, 0);
                ms.WriteByte(3); // Map
                WriteU32(ms, 2);
                WriteU32(ms, 1); ms.WriteByte(1); WriteU32(ms, 3); // a: 0
                WriteU32(ms, 2); ms.WriteByte(1); WriteU32(ms, 3); // b: 0
                uyb2 = ms.ToArray();
            }

            List<YDocument> docs;
            fixed (byte* ptr = uyb2) docs = YBinary.DecodeDocuments(ptr, uyb2.Length);
            var body = docs[0].Body;
            // Untracked UYB2 maps share the immutable interned scalar YNode instance.
            Assert.True(ReferenceEquals(body.Values[0], body.Values[1]));

            // FieldCoverage.Track must clone scalar entries so reading "a" does not mark "b" read.
            FieldCoverage.Track(body);
            Assert.False(ReferenceEquals(body.Values[0], body.Values[1]));
            _ = body.Int("a");
            Assert.True(body.Values[0].CoverageRead);
            Assert.False(body.Values[1].CoverageRead);

            // Single-digit fast path in AsLong / AsDouble matches multi-digit, negative, and fallback.
            for (int d = 0; d <= 9; d++)
            {
                var n = YNode.MakeScalar(d.ToString());
                Assert.Equal((long)d, n.AsLong(-1));
                Assert.Equal((double)d, n.AsDouble(-1.0));
            }
            Assert.Equal(-7L, YNode.MakeScalar("-7").AsLong(0));
            Assert.Equal(123456789012L, YNode.MakeScalar("123456789012").AsLong(0));
            Assert.Equal(42L, YNode.MakeScalar("not-a-number").AsLong(42));
            Assert.Equal(3.5, YNode.MakeScalar("3.5").AsDouble(0.0));
            Assert.Equal(-0.25, YNode.MakeScalar("-0.25").AsDouble(0.0));
            Assert.Equal(9.5, YNode.MakeScalar("bad").AsDouble(9.5));
        }

        [Fact]
        public unsafe void YBinaryDecodesLargeHexBlobsDirectlyIntoRawBytesWithoutUtf16String()
        {
            static void WriteU32(MemoryStream ms, uint v)
            {
                System.Span<byte> b = stackalloc byte[4];
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(b, v);
                ms.Write(b);
            }
            static void WriteI32(MemoryStream ms, int v)
            {
                System.Span<byte> b = stackalloc byte[4];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(b, v);
                ms.Write(b);
            }
            static void WriteI64(MemoryStream ms, long v)
            {
                System.Span<byte> b = stackalloc byte[8];
                System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(b, v);
                ms.Write(b);
            }
            static void WriteStr(MemoryStream ms, string s)
            {
                var utf8 = System.Text.Encoding.UTF8.GetBytes(s);
                WriteU32(ms, (uint)utf8.Length);
                ms.Write(utf8);
            }

            var expected = new byte[1024];
            for (int i = 0; i < expected.Length; i++) expected[i] = (byte)((i * 37 + 13) & 0xFF);
            string hexLower = System.Convert.ToHexString(expected).ToLowerInvariant();
            string nonHex = new string('g', 2048);

            byte[] uyb2;
            using (var ms = new MemoryStream())
            {
                ms.Write("UYB2"u8);
                WriteU32(ms, 4);
                WriteStr(ms, "Texture2D");
                WriteStr(ms, "_typelessdata");
                WriteStr(ms, "image data");
                WriteStr(ms, "m_Name");
                WriteU32(ms, 1);
                WriteI32(ms, 28);
                WriteI64(ms, 2800000);
                ms.WriteByte(0);
                WriteU32(ms, 0);
                ms.WriteByte(3); // Map
                WriteU32(ms, 3);
                WriteU32(ms, 1); ms.WriteByte(4); WriteStr(ms, hexLower); // _typelessdata -> RawBytes
                WriteU32(ms, 2); ms.WriteByte(4); WriteStr(ms, nonHex);   // image data with non-hex -> Scalar fallback
                WriteU32(ms, 3); ms.WriteByte(4); WriteStr(ms, hexLower); // non-blob key -> stays Scalar
                uyb2 = ms.ToArray();
            }

            List<YDocument> docs;
            fixed (byte* ptr = uyb2) docs = YBinary.DecodeDocuments(ptr, uyb2.Length);
            var body = docs[0].Body;
            var rawNode = body.Get("_typelessdata");
            Assert.NotNull(rawNode.RawBytes);
            Assert.Null(rawNode.Scalar);
            Assert.Equal(expected, body.HexBytes("_typelessdata"));
            // Lazy string reconstruction preserves generic callers.
            Assert.Equal(hexLower, body.Str("_typelessdata"));

            // Control 1: non-hex data under a blob key falls back cleanly to Scalar.
            var fallbackNode = body.Get("image data");
            Assert.Null(fallbackNode.RawBytes);
            Assert.Equal(nonHex, fallbackNode.Scalar);

            // Control 2: non-blob key keeps its Scalar string representation directly.
            var nameNode = body.Get("m_Name");
            Assert.Null(nameNode.RawBytes);
            Assert.Equal(hexLower, nameNode.Scalar);
        }

        [Fact]
        public unsafe void YBinary_Tag5_DecodesCompactBinaryBytesDirectlyAndFallsBackToLowerHex()
        {
            static void WriteU32(MemoryStream ms, uint v)
            {
                System.Span<byte> b = stackalloc byte[4];
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(b, v);
                ms.Write(b);
            }
            static void WriteI32(MemoryStream ms, int v) => WriteU32(ms, unchecked((uint)v));
            static void WriteI64(MemoryStream ms, long v)
            {
                System.Span<byte> b = stackalloc byte[8];
                System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(b, v);
                ms.Write(b);
            }
            static void WriteStr(MemoryStream ms, string s)
            {
                var utf8 = System.Text.Encoding.UTF8.GetBytes(s);
                WriteU32(ms, (uint)utf8.Length);
                ms.Write(utf8);
            }

            var payload = new byte[] { 0x00, 0x11, 0xab, 0xcd, 0xef, 0x42, 0x99, 0xff };
            byte[] uyb2;
            using (var ms = new MemoryStream())
            {
                ms.Write("UYB2"u8);
                WriteU32(ms, 2);
                WriteStr(ms, "Texture2D");
                WriteStr(ms, "_typelessdata");
                WriteU32(ms, 1);
                WriteI32(ms, 28);
                WriteI64(ms, 2800000);
                ms.WriteByte(0);
                WriteU32(ms, 0);
                ms.WriteByte(3); // Map
                WriteU32(ms, 1);
                WriteU32(ms, 1); // "_typelessdata"
                ms.WriteByte(5); // Tag 5: raw binary bytes
                WriteU32(ms, (uint)payload.Length);
                ms.Write(payload);
                uyb2 = ms.ToArray();
            }

            List<YDocument> docs;
            fixed (byte* ptr = uyb2) docs = YBinary.DecodeDocuments(ptr, uyb2.Length);
            Assert.Single(docs);
            var blobNode = docs[0].Body.Get("_typelessdata");
            Assert.NotNull(blobNode);
            Assert.Equal(YKind.Scalar, blobNode.Kind);
            Assert.Null(blobNode.Scalar);
            Assert.Equal(payload, docs[0].Body.HexBytes("_typelessdata"));
            Assert.Equal("0011abcdef4299ff", docs[0].Body.Str("_typelessdata"));
        }
    }
}

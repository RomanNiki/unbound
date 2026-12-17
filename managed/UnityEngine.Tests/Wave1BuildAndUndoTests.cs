using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.Build.Content;
using UnityEditor.Build.Player;
using UnityEngine;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    [Collection("Engine")]
    public class Wave1BuildAndUndoTests : IDisposable
    {
        readonly bool m_PrevFog;
        readonly FogMode m_PrevFogMode;
        readonly LightmapData[] m_PrevLightmaps;
        readonly LightmapsMode m_PrevLightmapsMode;
        readonly bool m_PrevLodCrossFade;
        readonly Func<ScriptCompilationSettings, bool, IReadOnlyList<string>> m_PrevCompileHook;

        public Wave1BuildAndUndoTests()
        {
            m_PrevFog = RenderSettings.fog;
            m_PrevFogMode = RenderSettings.fogMode;
            m_PrevLightmaps = LightmapSettings.lightmaps;
            m_PrevLightmapsMode = LightmapSettings.lightmapsMode;
            m_PrevLodCrossFade = QualitySettings.enableLODCrossFade;
            m_PrevCompileHook = PlayerBuildInterface.s_CompilePlayerScripts;
            Undo.ClearAll();
        }

        public void Dispose()
        {
            RenderSettings.fog = m_PrevFog;
            RenderSettings.fogMode = m_PrevFogMode;
            LightmapSettings.lightmaps = m_PrevLightmaps;
            LightmapSettings.lightmapsMode = m_PrevLightmapsMode;
            QualitySettings.enableLODCrossFade = m_PrevLodCrossFade;
            PlayerBuildInterface.s_CompilePlayerScripts = m_PrevCompileHook;
            BuildPipeline.s_IsBuildingPlayer = false;
            ContentBuildInterface.s_BuildDepth = 0;
            Undo.ClearAll();
        }

        [Fact]
        public void ContentBuildInterface_GlobalUsage_ReflectsActiveSceneFogLightmapsAndLodCrossFade()
        {
            RenderSettings.fog = false;
            LightmapSettings.lightmaps = Array.Empty<LightmapData>();
            QualitySettings.enableLODCrossFade = false;

            var emptyTag = ContentBuildInterface.GetGlobalUsageFromActiveScene(BuildTarget.StandaloneLinux64);
            Assert.Equal(0u, emptyTag.m_FogModesUsed);
            Assert.Equal(0u, emptyTag.m_LightmapModesUsed);
            Assert.False(emptyTag.m_ShadowMasksUsed);
            Assert.False(emptyTag.m_LODFadeCrossfade);

            var shadowMaskTex = new Texture2D(2, 2);
            try
            {
                RenderSettings.fog = true;
                RenderSettings.fogMode = FogMode.ExponentialSquared;
                LightmapSettings.lightmapsMode = LightmapsMode.CombinedDirectional;
                LightmapSettings.lightmaps = new[] { new LightmapData { shadowMask = shadowMaskTex } };
                QualitySettings.enableLODCrossFade = true;

                // Control: GraphicsSettings reflects QualitySettings.enableLODCrossFade, while
                // GetGlobalUsageFromActiveScene reflects scene LODGroups (false with none).
                var activeNoLod = ContentBuildInterface.GetGlobalUsageFromActiveScene(BuildTarget.Android);
                Assert.Equal(1u << (int)FogMode.ExponentialSquared, activeNoLod.m_FogModesUsed);
                Assert.Equal(2u, activeNoLod.m_LightmapModesUsed);
                Assert.True(activeNoLod.m_ShadowMasksUsed);
                Assert.False(activeNoLod.m_LODFadeCrossfade);

                var gfxTag = ContentBuildInterface.GetGlobalUsageFromGraphicsSettings();
                Assert.True(gfxTag.m_BrgShaderStripModeMask != 0u);
                Assert.True(gfxTag.m_LODFadeCrossfade);

                var lodGo = new GameObject("CrossFadeLod");
                try
                {
                    lodGo.AddComponent<LODGroup>().fadeMode = LODFadeMode.CrossFade;
                    var activeWithLod = ContentBuildInterface.GetGlobalUsageFromActiveScene(BuildTarget.Android);
                    Assert.True(activeWithLod.m_LODFadeCrossfade);
                }
                finally
                {
                    Object.DestroyImmediate(lodGo);
                }
            }
            finally
            {
                LightmapSettings.lightmaps = Array.Empty<LightmapData>();
                Object.DestroyImmediate(shadowMaskTex);
            }
        }

        [Fact]
        public void ContentBuildInterface_ObjectIsSupportedInBuild_FiltersEditorAndDontSaveInBuildObjects()
        {
            Assert.False(ContentBuildInterface.ObjectIsSupportedInBuild(null));

            var go = new GameObject("BuildableGo");
            var editorOnlyGo = new GameObject("DontSaveGo") { hideFlags = HideFlags.DontSaveInBuild };
            var runtimeAsset = ScriptableObject.CreateInstance<Wave1UndoAsset>();
            var sceneAsset = new SceneAsset();
            var defaultAsset = (DefaultAsset)Activator.CreateInstance(typeof(DefaultAsset), nonPublic: true);
            try
            {
                Assert.True(ContentBuildInterface.ObjectIsSupportedInBuild(go));
                Assert.True(ContentBuildInterface.ObjectIsSupportedInBuild(runtimeAsset));

                Assert.False(ContentBuildInterface.ObjectIsSupportedInBuild(editorOnlyGo));
                Assert.False(ContentBuildInterface.ObjectIsSupportedInBuild(sceneAsset));
                Assert.False(ContentBuildInterface.ObjectIsSupportedInBuild(defaultAsset));
            }
            finally
            {
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(editorOnlyGo);
                Object.DestroyImmediate(runtimeAsset);
                Object.DestroyImmediate(sceneAsset);
                Object.DestroyImmediate(defaultAsset);
            }
        }

        [Fact]
        public void ContentBuildInterface_IsBuildInProgress_TracksActiveBuildState()
        {
            Assert.False(ContentBuildInterface.IsBuildInProgress());

            ContentBuildInterface.s_BuildDepth = 1;
            Assert.True(ContentBuildInterface.IsBuildInProgress());
            ContentBuildInterface.s_BuildDepth = 0;
            Assert.False(ContentBuildInterface.IsBuildInProgress());

            BuildPipeline.s_IsBuildingPlayer = true;
            Assert.True(ContentBuildInterface.IsBuildInProgress());
            BuildPipeline.s_IsBuildingPlayer = false;
            Assert.False(ContentBuildInterface.IsBuildInProgress());
        }

        [Fact]
        public void PlayerBuildInterface_CompilePlayerScripts_InvokesCompilerExtractsTypeDbAndTracksCompiling()
        {
            string outDir = Path.Combine(Path.GetTempPath(), "unbound-pbi-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                bool sawCompiling = false;
                bool sawEditorFlag = true;
                ScriptCompilationSettings captured = default;
                string selfDll = typeof(Wave1BuildAndUndoTests).Assembly.Location;

                PlayerBuildInterface.s_CompilePlayerScripts = (settings, editorScripts) =>
                {
                    sawCompiling = EditorApplication.isCompiling;
                    sawEditorFlag = editorScripts;
                    captured = settings;
                    return new[] { selfDll };
                };

                var reqA = new ScriptCompilationSettings
                {
                    target = BuildTarget.Android,
                    group = BuildTargetGroup.Android,
                    options = ScriptCompilationOptions.DevelopmentBuild | ScriptCompilationOptions.Assertions,
                    extraScriptingDefines = new[] { "CUSTOM_BUILD_A" },
                };
                var resA = PlayerBuildInterface.CompilePlayerScripts(reqA, outDir);

                Assert.True(sawCompiling);
                Assert.False(EditorApplication.isCompiling);
                Assert.False(sawEditorFlag);
                Assert.Equal(BuildTarget.Android, captured.target);
                Assert.Equal(BuildTargetGroup.Android, captured.group);
                Assert.Contains(Path.GetFileName(selfDll), resA.assemblies);
                Assert.True(File.Exists(Path.Combine(outDir, Path.GetFileName(selfDll))));
                Assert.NotNull(resA.typeDB);
                Assert.True(resA.typeDB.TypeCount > 0);
                Assert.True(resA.typeDB.TryGetTypeSignature(typeof(Wave1UndoComponent), out var compSig));
                Assert.Contains("score:Int32", compSig);
                Assert.Contains("label:String", compSig);
                Assert.DoesNotContain("hiddenRuntimeOnly", compSig);

                // Verify TypeDB JSON and binary serialization round-trip preserves Hash128 and type signatures.
                var roundTrip = new TypeDB();
                roundTrip.DeserializeFromBinary(resA.typeDB.SerializeToBinary());
                Assert.Equal(resA.typeDB.GetHash128(), roundTrip.GetHash128());
                Assert.True(roundTrip.TryGetTypeSignature(typeof(Wave1UndoComponent), out var rtSig));
                Assert.Equal(compSig, rtSig);

                // Changing extraScriptingDefines changes TypeDB hash (control).
                var reqB = reqA;
                reqB.extraScriptingDefines = new[] { "CUSTOM_BUILD_B" };
                var resB = PlayerBuildInterface.CompilePlayerScripts(reqB, outDir);
                Assert.NotEqual(resA.typeDB.GetHash128(), resB.typeDB.GetHash128());

                // Player serialization hash uses TypeDB metadata when present.
                var hashA = ContentBuildInterface.CalculatePlayerSerializationHashForType(typeof(Wave1UndoComponent), resA.typeDB);
                var hashRt = ContentBuildInterface.CalculatePlayerSerializationHashForType(typeof(Wave1UndoComponent), roundTrip);
                Assert.Equal(hashA, hashRt);

                // Failed host compilation returns empty assemblies (never fabricates Assembly-CSharp.dll).
                PlayerBuildInterface.s_CompilePlayerScripts = (_, _) => Array.Empty<string>();
                var failedRes = PlayerBuildInterface.CompilePlayerScripts(reqA, outDir);
                Assert.Empty(failedRes.assemblies);
            }
            finally
            {
                if (Directory.Exists(outDir))
                    try { Directory.Delete(outDir, true); } catch { }
            }
        }

        [Fact]
        public void Undo_DestroyObjectImmediate_SupportsFullUndoRedoRoundTripForHierarchyComponentAndAsset()
        {
            var errors = new List<string>();
            Application.LogCallback onLog = (msg, _, type) => { if (type == LogType.Error) errors.Add(msg); };
            Application.logMessageReceived += onLog;

            var parent = new GameObject("Parent");
            var sibling0 = new GameObject("Sibling0");
            var target = new GameObject("TargetGo") { layer = 5 };
            var sibling2 = new GameObject("Sibling2");
            var child = new GameObject("ChildGo");
            var asset = ScriptableObject.CreateInstance<Wave1UndoAsset>();
            asset.name = "UndoAsset";
            asset.payload = 42;

            try
            {
                sibling0.transform.SetParent(parent.transform, false);
                target.transform.SetParent(parent.transform, false);
                sibling2.transform.SetParent(parent.transform, false);
                target.transform.localPosition = new Vector3(1f, 2f, 3f);
                var comp = target.AddComponent<Wave1UndoComponent>();
                comp.score = 99;
                comp.label = "hero";
                child.transform.SetParent(target.transform, false);
                child.transform.localPosition = new Vector3(4f, 5f, 6f);

                int targetId = target.GetInstanceID();
                int childId = child.GetInstanceID();
                int assetId = asset.GetInstanceID();

                // 1. Destroy GameObject hierarchy with Undo, then Undo -> Redo -> Undo.
                Undo.IncrementCurrentGroup();
                Undo.DestroyObjectImmediate(target);
                Assert.True(target == null);
                Assert.Equal(2, parent.transform.childCount);

                Undo.PerformUndo();
                Assert.Empty(errors);
                Assert.Equal(3, parent.transform.childCount);
                var restoredGo = parent.transform.GetChild(1).gameObject;
                Assert.Equal("TargetGo", restoredGo.name);
                Assert.Equal(targetId, restoredGo.GetInstanceID());
                Assert.Equal(5, restoredGo.layer);
                Assert.Equal(new Vector3(1f, 2f, 3f), restoredGo.transform.localPosition);
                var restoredComp = restoredGo.GetComponent<Wave1UndoComponent>();
                Assert.NotNull(restoredComp);
                Assert.Equal(99, restoredComp.score);
                Assert.Equal("hero", restoredComp.label);
                Assert.Equal(1, restoredGo.transform.childCount);
                Assert.Equal("ChildGo", restoredGo.transform.GetChild(0).name);
                Assert.Equal(childId, restoredGo.transform.GetChild(0).gameObject.GetInstanceID());
                Assert.Equal(new Vector3(4f, 5f, 6f), restoredGo.transform.GetChild(0).localPosition);

                Undo.PerformRedo();
                Assert.Empty(errors);
                Assert.True(restoredGo == null);
                Assert.Equal(2, parent.transform.childCount);

                Undo.PerformUndo();
                Assert.Empty(errors);
                Assert.Equal(3, parent.transform.childCount);
                var restoredAgain = parent.transform.GetChild(1).gameObject;
                Assert.Equal("TargetGo", restoredAgain.name);
                Assert.Equal(99, restoredAgain.GetComponent<Wave1UndoComponent>().score);

                // 2. Destroy single Component with Undo, then Undo -> Redo.
                Undo.IncrementCurrentGroup();
                var compToDestroy = restoredAgain.GetComponent<Wave1UndoComponent>();
                Undo.DestroyObjectImmediate(compToDestroy);
                Assert.Null(restoredAgain.GetComponent<Wave1UndoComponent>());

                Undo.PerformUndo();
                Assert.Empty(errors);
                var restoredSingleComp = restoredAgain.GetComponent<Wave1UndoComponent>();
                Assert.NotNull(restoredSingleComp);
                Assert.Equal(99, restoredSingleComp.score);
                Assert.Equal("hero", restoredSingleComp.label);

                Undo.PerformRedo();
                Assert.Empty(errors);
                Assert.Null(restoredAgain.GetComponent<Wave1UndoComponent>());

                // 3. Destroy ScriptableObject with Undo, then Undo -> Redo.
                Undo.IncrementCurrentGroup();
                Undo.DestroyObjectImmediate(asset);
                Assert.True(asset == null);

                Undo.PerformUndo();
                Assert.Empty(errors);
                var restoredAsset = ObjectRegistry.FindById(assetId) as Wave1UndoAsset;
                Assert.NotNull(restoredAsset);
                Assert.Equal("UndoAsset", restoredAsset.name);
                Assert.Equal(42, restoredAsset.payload);

                Undo.PerformRedo();
                Assert.Empty(errors);
                Assert.True(restoredAsset == null);
            }
            finally
            {
                Application.logMessageReceived -= onLog;
                if (parent != null) Object.DestroyImmediate(parent);
                if (asset != null) Object.DestroyImmediate(asset);
            }
        }

        [Fact]
        public void Undo_RegisterCreatedObjectUndo_AndAddComponent_SupportRedoRoundTrip()
        {
            var errors = new List<string>();
            Application.LogCallback onLog = (msg, _, type) => { if (type == LogType.Error) errors.Add(msg); };
            Application.logMessageReceived += onLog;

            var host = new GameObject("Host");
            try
            {
                Undo.IncrementCurrentGroup();
                var created = new GameObject("CreatedObj");
                created.transform.SetParent(host.transform, false);
                created.transform.localPosition = new Vector3(7f, 8f, 9f);
                Undo.RegisterCreatedObjectUndo(created, "Create Test Object");
                int createdId = created.GetInstanceID();

                var added = Undo.AddComponent<Wave1UndoComponent>(created);
                added.score = 123;
                added.label = "reborn";

                // Undo destroys both the added component and the created GameObject.
                Undo.PerformUndo();
                Assert.Empty(errors);
                Assert.True(created == null);
                Assert.Equal(0, host.transform.childCount);

                // Redo recreates the GameObject AND its component with preserved state.
                Undo.PerformRedo();
                Assert.Empty(errors);
                Assert.Equal(1, host.transform.childCount);
                var recreated = host.transform.GetChild(0).gameObject;
                Assert.Equal("CreatedObj", recreated.name);
                Assert.Equal(createdId, recreated.GetInstanceID());
                Assert.Equal(new Vector3(7f, 8f, 9f), recreated.transform.localPosition);
                var recreatedComp = recreated.GetComponent<Wave1UndoComponent>();
                Assert.NotNull(recreatedComp);
                Assert.Equal(123, recreatedComp.score);
                Assert.Equal("reborn", recreatedComp.label);

                // Second Undo destroys again cleanly.
                Undo.PerformUndo();
                Assert.Empty(errors);
                Assert.Equal(0, host.transform.childCount);
            }
            finally
            {
                Application.logMessageReceived -= onLog;
                if (host != null) Object.DestroyImmediate(host);
            }
        }

        [Fact]
        public void Undo_DestroyObjectImmediate_PreservesInactiveStateRequireComponentAndRefusesTransform()
        {
            Wave1LifecycleProbe.AwakeCalls = 0;
            Wave1LifecycleProbe.EnableCalls = 0;
            Wave1LifecycleProbe.ObservedScoreInAwake = -1;

            var inactiveGo = new GameObject("InactiveProbe");
            inactiveGo.SetActive(false);
            var inactiveProbe = inactiveGo.AddComponent<Wave1LifecycleProbe>();
            inactiveProbe.score = 77;
            int inactiveId = inactiveGo.GetInstanceID();

            var reqGo = new GameObject("RequirePair");
            reqGo.SetActive(false);
            var reqMain = reqGo.AddComponent<Wave1RequiresUnique>();
            reqMain.tagValue = 11;
            var reqDep = reqGo.GetComponent<Wave1UniqueDependency>();
            reqDep.weight = 55;
            int reqDepId = reqDep.GetInstanceID();
            reqGo.SetActive(true);
            int reqGoId = reqGo.GetInstanceID();

            try
            {
                // 1. Inactive GameObject undo restore does NOT invoke Awake or OnEnable.
                Undo.IncrementCurrentGroup();
                Undo.DestroyObjectImmediate(inactiveGo);
                Undo.PerformUndo();
                var restoredInactive = ObjectRegistry.FindById(inactiveId) as GameObject;
                Assert.NotNull(restoredInactive);
                Assert.False(restoredInactive.activeSelf);
                Assert.Equal(0, Wave1LifecycleProbe.AwakeCalls);
                Assert.Equal(0, Wave1LifecycleProbe.EnableCalls);
                Assert.Equal(77, restoredInactive.GetComponent<Wave1LifecycleProbe>().score);

                // 2. [RequireComponent] + [DisallowMultipleComponent] pair restores without duplicates or lost state.
                Undo.IncrementCurrentGroup();
                Undo.DestroyObjectImmediate(reqGo);
                Undo.PerformUndo();
                var restoredReq = ObjectRegistry.FindById(reqGoId) as GameObject;
                Assert.NotNull(restoredReq);
                Assert.Single(restoredReq.GetComponents<Wave1RequiresUnique>());
                Assert.Single(restoredReq.GetComponents<Wave1UniqueDependency>());
                Assert.Equal(11, restoredReq.GetComponent<Wave1RequiresUnique>().tagValue);
                Assert.Equal(55, restoredReq.GetComponent<Wave1UniqueDependency>().weight);
                Assert.Equal(reqDepId, restoredReq.GetComponent<Wave1UniqueDependency>().GetInstanceID());

                // 3. Refused Transform destruction does NOT push a broken DestroyedOperation.
                Undo.ClearAll();
                Undo.DestroyObjectImmediate(restoredReq.transform);
                var undoList = new List<string>();
                var redoList = new List<string>();
                Undo.GetRecords(undoList, redoList);
                Assert.Empty(undoList);
            }
            finally
            {
                var r1 = ObjectRegistry.FindById(inactiveId) as GameObject;
                if (r1 != null) Object.DestroyImmediate(r1);
                var r2 = ObjectRegistry.FindById(reqGoId) as GameObject;
                if (r2 != null) Object.DestroyImmediate(r2);
            }
        }

        public sealed class Wave1LifecycleProbe : MonoBehaviour
        {
            public static int AwakeCalls;
            public static int EnableCalls;
            public static int ObservedScoreInAwake;
            public int score;
            void Awake() { AwakeCalls++; ObservedScoreInAwake = score; }
            void OnEnable() { EnableCalls++; }
        }

        [DisallowMultipleComponent]
        public sealed class Wave1UniqueDependency : MonoBehaviour
        {
            public int weight;
        }

        [RequireComponent(typeof(Wave1UniqueDependency))]
        public sealed class Wave1RequiresUnique : MonoBehaviour
        {
            public int tagValue;
        }

        public sealed class Wave1UndoComponent : MonoBehaviour
        {
            public int score;
            [SerializeField] internal string label;
            [NonSerialized] public int hiddenRuntimeOnly;
        }

        public sealed class Wave1UndoAsset : ScriptableObject
        {
            public int payload;
        }
    }
}

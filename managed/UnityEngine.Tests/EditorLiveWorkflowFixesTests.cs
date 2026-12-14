using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using Unbound.Runtime;
using UnityEditor;
using UnityEngine;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    public sealed class TestResourcesSaveSettings : ScriptableObject
    {
        [SerializeField]
        internal string assetVersion = "";

        [SerializeField]
        public int untouchedValue = 0;

        [SerializeField]
        public string label = "";
    }

    [Collection("Serial")]
    public sealed class EditorLiveWorkflowFixesTests : IDisposable
    {
        readonly string m_PrevProject = ProjectInfo.ProjectPath;
        readonly bool m_PrevReadOnly = ProjectInfo.ReadOnly;
        readonly bool m_PrevPlaying = EditorSession.IsPlaying;
        readonly Func<string, AssetDatabaseRuntime.AssetInfo> m_PrevInfoOverride = AssetDatabaseRuntime.InfoOverride;
        readonly Func<string, List<YDocument>> m_PrevDocLoaderOverride = Native.DocumentLoaderOverride;
        readonly Func<string, string, string> m_PrevDeclCall = ShaderDeclarations.s_CallForTests;
        readonly Func<string, string> m_PrevPassCall = ShaderPassInfo.s_CallForTests;
        readonly string m_Project;
        IDisposable m_ListingScope;

        public EditorLiveWorkflowFixesTests()
        {
            m_Project = Path.Combine(Path.GetTempPath(), "unbound-e008-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(m_Project, "Assets"));
            ProjectInfo.ProjectPath = m_Project;
            ProjectInfo.ReadOnly = false;
            EditorSession.IsPlaying = false;
            AssetDatabase.SetRootsForTests(("Assets", true));
            AssetDatabase.Invalidate();
        }

        public void Dispose()
        {
            EditorApplication.RunEditorCallbacksNow();
            m_ListingScope?.Dispose();
            m_ListingScope = null;
            AssetDatabaseRuntime.InfoOverride = m_PrevInfoOverride;
            Native.DocumentLoaderOverride = m_PrevDocLoaderOverride;
            ShaderDeclarations.s_CallForTests = m_PrevDeclCall;
            ShaderPassInfo.s_CallForTests = m_PrevPassCall;
            ShaderDeclarations.ResetForTests();
            ShaderPassInfo.ResetForTests();
            Resources.PackedFinder = null;
            PackageImports.RefreshForTests = null;
            AssetDatabase.SetRootsForTests(null);
            EditorSession.IsPlaying = m_PrevPlaying;
            AssetDatabaseRuntime.Clear();
            AssetDatabase.Invalidate();
            ProjectInfo.ProjectPath = m_PrevProject;
            ProjectInfo.ReadOnly = m_PrevReadOnly;
            try { Directory.Delete(m_Project, true); } catch (IOException) { }
        }

        // ------------------------------------------------------------------ Fix 1: live shader refresh

        [Fact]
        public void ApplyRefreshWithShaderChangeInvalidatesManagedShaderCachesWhileKeepingBuiltins()
        {
            const string shaderName = "Tests/LiveImport/TMP_SDF";
            ShaderDeclarations.ResetForTests();
            ShaderPassInfo.ResetForTests();

            bool imported = false;
            ShaderDeclarations.s_CallForTests = (method, _) =>
            {
                if (method != "shader-declarations") return "{\"found\":false}";
                return imported
                    ? "{\"found\":true,\"builtin\":false,\"subshaders_known\":true,\"keywords_known\":true,\"transient\":false,\"reason\":\"\",\"subshaders\":[{\"tags\":[],\"passes\":[{\"name\":\"TMP_SDF\",\"tags\":[]}]}],\"keywords\":[]}"
                    : "{\"found\":false,\"builtin\":false,\"subshaders_known\":false,\"keywords_known\":false,\"transient\":false,\"reason\":\"\",\"subshaders\":[],\"keywords\":[]}";
            };
            ShaderPassInfo.s_CallForTests = name => imported && name == shaderName
                ? "{\"shader\":\"" + shaderName + "\",\"found\":true,\"known\":true,\"tags\":{},\"passes\":[{\"name\":\"TMP_SDF\",\"tags\":{}}]}"
                : "{\"shader\":\"Hidden/InternalErrorShader\",\"found\":false,\"known\":false,\"tags\":{},\"passes\":[]}";

            var probeShader = Shader.Create(shaderName, 3000);
            probeShader.IsPersistentAsset = true;
            Shader.Register(probeShader);
            var transientShader = Shader.Create("Tests/LiveImport/InMemoryOnly", 2000);
            Shader.Register(transientShader);

            try
            {
                // Prime caches before import: both report missing/not found.
                var beforeDecl = ShaderDeclarations.Of(probeShader);
                Assert.False(beforeDecl.Found);
                var beforePasses = ShaderPassInfo.OfName(shaderName);
                Assert.False(beforePasses.Found);
                Assert.Same(probeShader, Shader.Find(shaderName));
                Assert.Same(transientShader, Shader.Find("Tests/LiveImport/InMemoryOnly"));
                int genBefore = ShaderPassInfo.s_Generation;

                // Simulate AssetDatabase.RefreshWritten() reporting a newly imported .shader asset.
                imported = true;
                AssetDatabase.ApplyRefresh("{\"assets\":[{\"path\":\"Assets/TextMesh Pro/Shaders/TMP_SDF.shader\",\"guid\":\"68e6db2ebdc24f95958faec2be5558d6\",\"kind\":\"shader\"}]}");

                Assert.True(ShaderPassInfo.s_Generation > genBefore);
                var afterDecl = ShaderDeclarations.Of(probeShader);
                Assert.True(afterDecl.Found);
                Assert.Single(afterDecl.SubShaders);
                Assert.Equal("TMP_SDF", afterDecl.SubShaders[0].PassNames[0]);

                var afterPasses = ShaderPassInfo.OfName(shaderName);
                Assert.True(afterPasses.Found);
                Assert.True(afterPasses.Known);
                Assert.Equal("TMP_SDF", afterPasses.Passes[0].Name);

                // Persistent project shader entry evicted from Shader.Find cache; non-persistent
                // in-memory shader and built-in shaders stay registered.
                Assert.Null(Shader.Find(shaderName));
                Assert.Same(transientShader, Shader.Find("Tests/LiveImport/InMemoryOnly"));
                Assert.NotNull(Shader.Find("Hidden/InternalErrorShader"));
            }
            finally
            {
                ShaderDeclarations.s_CallForTests = m_PrevDeclCall;
                ShaderPassInfo.s_CallForTests = m_PrevPassCall;
                ShaderDeclarations.ResetForTests();
                ShaderPassInfo.ResetForTests();
                Shader.Unregister(probeShader);
                Shader.Unregister(transientShader);
                Object.DestroyImmediate(probeShader);
                Object.DestroyImmediate(transientShader);
            }
        }

        // ------------------------------------------------------------------ Fix 2: SaveAssetIfDirty

        static string MakeSettingsYaml(string name, string assetVersion, int untouchedValue, string label, string scriptGuid) =>
            "%YAML 1.1\n"
            + "%TAG !u! tag:unity3d.com,2011:\n"
            + "--- !u!114 &11400000\n"
            + "MonoBehaviour:\n"
            + "  m_ObjectHideFlags: 0\n"
            + "  m_CorrespondingSourceObject: {fileID: 0}\n"
            + "  m_PrefabInstance: {fileID: 0}\n"
            + "  m_PrefabAsset: {fileID: 0}\n"
            + "  m_GameObject: {fileID: 0}\n"
            + "  m_Enabled: 1\n"
            + "  m_EditorHideFlags: 0\n"
            + $"  m_Script: {{fileID: 11500000, guid: {scriptGuid}, type: 3}}\n"
            + $"  m_Name: {name}\n"
            + "  m_EditorClassIdentifier: \n"
            + $"  assetVersion: {assetVersion}\n"
            + $"  untouchedValue: {untouchedValue}\n"
            + $"  label: {label}\n";

        static string WritePackage(string packagePath, string guid, string assetPath, string content, string meta)
        {
            using var stream = File.Create(packagePath);
            using var zipped = new GZipStream(stream, System.IO.Compression.CompressionLevel.Fastest);
            using var tar = new TarWriter(zipped, TarEntryFormat.Ustar);
            void Add(string entry, string text)
            {
                tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, entry)
                {
                    DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)),
                });
            }
            tar.WriteEntry(new UstarTarEntry(TarEntryType.Directory, guid + "/"));
            Add(guid + "/asset", content);
            Add(guid + "/asset.meta", meta);
            Add(guid + "/pathname", assetPath + "\n00");
            return packagePath;
        }

        void SeedSettingsAsset(string guid, string assetPath, string yaml, out string physicalPath, out TestResourcesSaveSettings loaded)
        {
            physicalPath = Path.Combine(m_Project, assetPath);
            Directory.CreateDirectory(Path.GetDirectoryName(physicalPath));
            File.WriteAllText(physicalPath, yaml);
            File.WriteAllText(physicalPath + ".meta", $"fileFormatVersion: 2\nguid: {guid}\nNativeFormatImporter:\n  mainObjectFileID: 11400000\n");

            string capturedPath = physicalPath;
            string capturedGuid = guid;
            string capturedAssetPath = assetPath;
            m_ListingScope?.Dispose();
            m_ListingScope = AssetDatabase.ListForTests(
                $"[ {{\"guid\":\"{capturedGuid}\",\"path\":\"{capturedAssetPath}\",\"kind\":\"yaml\",\"importer\":\"NativeFormatImporter\",\"mainFileId\":11400000}} ]");
            AssetDatabaseRuntime.InfoOverride = g =>
                string.Equals(g, capturedGuid, StringComparison.OrdinalIgnoreCase)
                    ? new AssetDatabaseRuntime.AssetInfo
                    {
                        Guid = capturedGuid,
                        Path = capturedAssetPath,
                        File = capturedPath,
                        Kind = "yaml",
                        MainFileId = 11400000,
                    }
                    : null;

            var docs = UnityYamlText.Parse(yaml);
            loaded = ScriptableObject.CreateInstance<TestResourcesSaveSettings>();
            loaded.name = "MySettings";
            loaded.IsPersistentAsset = true;
            loaded.assetVersion = docs[0].Body.Get("assetVersion")?.Raw ?? "";
            loaded.untouchedValue = int.Parse(docs[0].Body.Get("untouchedValue")?.Raw ?? "0");
            loaded.label = docs[0].Body.Get("label")?.Raw ?? "";

            var file = new LoadedFile
            {
                Guid = capturedGuid,
                Path = capturedAssetPath,
                MainObject = loaded,
                MainFileId = 11400000,
            };
            file.Objects[11400000] = loaded;
            AssetDatabaseRuntime.RegisterFileForTests(capturedGuid, file);
            Resources.PackedFinder = (reqPath, _) =>
                string.Equals(reqPath, "MySettings", StringComparison.OrdinalIgnoreCase)
                    ? new List<(string, string)> { (capturedGuid, capturedAssetPath) }
                    : new List<(string, string)>();
        }

        [Fact]
        public void SaveAssetIfDirtyPersistsResourcesLoadedScriptableObjectAndPreservesUntouchedFields()
        {
            const string guid = "3f5b5dff67a942289a9defa416b206f3";
            const string scriptGuid = "2705215ac5b84b70bacc50632be6e391";
            const string assetPath = "Assets/TextMesh Pro/Resources/MySettings.asset";
            string initialYaml = MakeSettingsYaml("MySettings", "1", 42, "OriginalLabel", scriptGuid);

            SeedSettingsAsset(guid, assetPath, initialYaml, out string physicalPath, out _);

            // Load via Resources.Load (same path as TMP_Settings.instance) and confirm AssetDatabase lookup matches.
            var fromResources = Resources.Load<TestResourcesSaveSettings>("MySettings");
            Assert.NotNull(fromResources);
            var fromAssetDb = AssetDatabase.LoadAssetAtPath<TestResourcesSaveSettings>(assetPath);
            Assert.Same(fromResources, fromAssetDb);

            // Control: mutating WITHOUT EditorUtility.SetDirty must NOT rewrite the file on disk.
            fromResources.assetVersion = "999";
            AssetDatabase.SaveAssetIfDirty(fromResources);
            Assert.Equal(initialYaml, File.ReadAllText(physicalPath));

            // Now mark dirty and save via SaveAssetIfDirty(Object).
            fromResources.assetVersion = "2";
            EditorUtility.SetDirty(fromResources);
            Assert.True(EditorUtility.IsDirty(fromResources));
            AssetDatabase.SaveAssetIfDirty(fromResources);

            Assert.False(EditorUtility.IsDirty(fromResources));
            string saved = File.ReadAllText(physicalPath);
            Assert.Contains("assetVersion: 2", saved);
            Assert.Contains("untouchedValue: 42", saved);
            Assert.Contains("label: OriginalLabel", saved);
            Assert.Contains($"m_Script: {{fileID: 11500000, guid: {scriptGuid}, type: 3}}", saved);
        }

        sealed class ActionDispose : IDisposable
        {
            readonly Action m_Action;
            internal ActionDispose(Action action) => m_Action = action;
            public void Dispose() => m_Action();
        }

        static IDisposable RegisterScript(string guid, Type type)
        {
            var field = typeof(GameDomain).GetField("s_ScriptsByGuid", BindingFlags.Static | BindingFlags.NonPublic);
            var map = (Dictionary<string, Type>)field.GetValue(null);
            map[guid] = type;
            return new ActionDispose(() => map.Remove(guid));
        }

        [Fact]
        public void ImportPackageReimportsSameGuidAssetInPlaceSoCachedSingletonSaveAssetIfDirtyStillPersists()
        {
            const string guid = "4a6b5dff67a942289a9defa416b206f4";
            const string scriptGuid = "2705215ac5b84b70bacc50632be6e391";
            const string assetPath = "Assets/TextMesh Pro/Resources/MySettings.asset";
            string backupYaml = MakeSettingsYaml("MySettings", "1", 77, "UserCustomSettings", scriptGuid);
            string packageYaml = MakeSettingsYaml("MySettings", "2", 0, "PackageDefault", scriptGuid);
            string meta = $"fileFormatVersion: 2\nguid: {guid}\nNativeFormatImporter:\n  mainObjectFileID: 11400000\n";

            SeedSettingsAsset(guid, assetPath, backupYaml, out string physicalPath, out _);
            using var scriptReg = RegisterScript(scriptGuid, typeof(TestResourcesSaveSettings));
            Native.DocumentLoaderOverride = g =>
                string.Equals(g, guid, StringComparison.OrdinalIgnoreCase)
                    ? EditStartupDomainReload.ParseYamlDocuments(File.ReadAllText(physicalPath))
                    : null;

            // Hold a live singleton reference loaded via Resources.Load before ImportPackage runs
            // (mirroring TMP_Settings.s_Instance before TMP_PackageResourceImporter imports essentials).
            var cachedSingleton = Resources.Load<TestResourcesSaveSettings>("MySettings");
            Assert.NotNull(cachedSingleton);
            byte[] backupBytes = File.ReadAllBytes(physicalPath);

            // Import a package overwriting the exact same asset path and GUID.
            string pkg = WritePackage(Path.Combine(m_Project, "Essentials.unitypackage"), guid, assetPath, packageYaml, meta);
            PackageImports.RefreshForTests = () => { };
            AssetDatabase.ImportPackage(pkg, false);
            EditorApplication.RunEditorCallbacksNow();

            // Same-GUID overwrite must reload in place so the cached singleton retains its
            // AssetDatabase GUID/location and receives the package's values in place.
            Assert.True(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(cachedSingleton.GetInstanceID(), out string liveGuid, out long liveFileId));
            Assert.Equal(guid, liveGuid);
            Assert.Equal(11400000L, liveFileId);
            Assert.Equal("PackageDefault", cachedSingleton.label);

            // Mirror TMP_PackageResourceImporter.ImportCallback: restore backup, refresh in place,
            // set assetVersion, SetDirty, and SaveAssetIfDirty(cachedSingleton).
            File.WriteAllBytes(physicalPath, backupBytes);
            Assert.True(AssetDatabaseRuntime.ReimportInPlace(guid));
            Assert.Equal("UserCustomSettings", cachedSingleton.label);
            Assert.Equal(77, cachedSingleton.untouchedValue);

            cachedSingleton.assetVersion = "2";
            EditorUtility.SetDirty(cachedSingleton);
            AssetDatabase.SaveAssetIfDirty(cachedSingleton);

            Assert.False(EditorUtility.IsDirty(cachedSingleton));
            string finalYaml = File.ReadAllText(physicalPath);
            Assert.Contains("assetVersion: 2", finalYaml);
            Assert.Contains("untouchedValue: 77", finalYaml);
            Assert.Contains("label: UserCustomSettings", finalYaml);
            Assert.Contains($"m_Script: {{fileID: 11500000, guid: {scriptGuid}, type: 3}}", finalYaml);
        }

        // ------------------------------------------------------------------ Fix 3: Game View Canvas scaling

        static float ScaleWithScreenSizeFactor(Vector2 screenSize, Vector2 referenceResolution, float matchWidthOrHeight)
        {
            float logWidth = Mathf.Log(screenSize.x / referenceResolution.x, 2f);
            float logHeight = Mathf.Log(screenSize.y / referenceResolution.y, 2f);
            float logWeightedAverage = Mathf.Lerp(logWidth, logHeight, matchWidthOrHeight);
            return Mathf.Pow(2f, logWeightedAverage);
        }

        [Fact]
        public void ScreenSpaceCameraCanvasMatchesStandaloneRunWhenTargetDiffersFromOuterEditorWindow()
        {
            int prevW = Screen.width, prevH = Screen.height;
            var camGo = new GameObject("Main Camera");
            var cam = camGo.AddComponent<Camera>();
            cam.orthographic = true;
            cam.orthographicSize = 5f;

            var canvasGo = new GameObject("IntroMenuCanvas", typeof(RectTransform));
            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceCamera;
            canvas.worldCamera = cam;
            canvas.planeDistance = 100f;
            var rootRect = (RectTransform)canvas.transform;

            var refRes = new Vector2(1920f, 1080f);
            Canvas.WillRenderCanvases scalerCallback = () =>
            {
                if (canvas == null || !canvas.isRootCanvas) return;
                canvas.scaleFactor = ScaleWithScreenSizeFactor(canvas.renderingDisplaySize, refRes, 0f);
            };
            Canvas.preWillRenderCanvases += scalerCallback;
            RenderTexture gameViewTarget = null;

            try
            {
                // 1. Standalone `unbound run` baseline at 640x360.
                Screen.Update(640, 360);
                CanvasSystem.DriveRootRects();
                Canvas.ForceUpdateCanvases();
                float expectedScale = canvas.scaleFactor;
                Vector2 expectedSizeDelta = rootRect.sizeDelta;
                Vector3 expectedLocalScale = rootRect.localScale;
                Assert.Equal(640f / 1920f, expectedScale, 4);
                Assert.Equal(1920f, expectedSizeDelta.x, 2);
                Assert.Equal(1080f, expectedSizeDelta.y, 2);
                Assert.Equal(10f / 1080f, expectedLocalScale.y, 5);

                // 2. Editor window is 2x larger (1280x720, simulating 2x HiDPI or larger Editor window):
                //    layout updates to 1280x720 first so scaleFactor becomes 2x (0.6667).
                Screen.Update(1280, 720);
                CanvasSystem.DriveRootRects();
                Canvas.ForceUpdateCanvases();
                Assert.Equal(1280f / 1920f, canvas.scaleFactor, 4);

                // 3. Now render into a 640x360 Game View target while outer Screen is STILL 1280x720:
                //    Canvas.renderingDisplaySize must report 640x360 (camera.pixelRect.size), and a
                //    single DriveRootRects() + ForceUpdateCanvases() pass (as in RenderEditGameView
                //    and RenderCamerasToTarget) must immediately re-drive rootRect to exact 640x360
                //    scaleFactor, sizeDelta (1920x1080, NOT 960x540!), and localScale (NOT 2x!).
                gameViewTarget = new RenderTexture(640, 360, 24);
                cam.targetTexture = gameViewTarget;
                Assert.Equal(new Vector2(640f, 360f), canvas.renderingDisplaySize);

                CanvasSystem.DriveRootRects();
                Canvas.ForceUpdateCanvases();

                Assert.Equal(expectedScale, canvas.scaleFactor, 4);
                Assert.Equal(expectedSizeDelta.x, rootRect.sizeDelta.x, 2);
                Assert.Equal(expectedSizeDelta.y, rootRect.sizeDelta.y, 2);
                Assert.Equal(expectedLocalScale.x, rootRect.localScale.x, 5);
                Assert.Equal(expectedLocalScale.y, rootRect.localScale.y, 5);

                // 4. Control: ScreenSpaceOverlay canvas under PushTemporarySize(640, 360) also matches
                //    standalone 640x360 while outer Screen stays 1280x720 after PopTemporarySize.
                cam.targetTexture = null;
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                var prev = Screen.PushTemporarySize(640, 360);
                try
                {
                    Assert.Equal(new Vector2(640f, 360f), canvas.renderingDisplaySize);
                    CanvasSystem.DriveRootRects();
                    Canvas.ForceUpdateCanvases();
                    Assert.Equal(expectedScale, canvas.scaleFactor, 4);
                    Assert.Equal(1920f, rootRect.sizeDelta.x, 2);
                    Assert.Equal(1080f, rootRect.sizeDelta.y, 2);
                }
                finally
                {
                    Screen.PopTemporarySize(prev);
                }
                Assert.Equal(1280, Screen.width);
                Assert.Equal(720, Screen.height);
            }
            finally
            {
                Canvas.preWillRenderCanvases -= scalerCallback;
                cam.targetTexture = null;
                if (gameViewTarget != null) Object.DestroyImmediate(gameViewTarget);
                Object.DestroyImmediate(canvasGo);
                Object.DestroyImmediate(camGo);
                Screen.Update(prevW, prevH);
            }
        }

        [Fact]
        public void UiToolkitScaleWithScreenSizeSyncsForOffscreenGameViewTargetAndRestores()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);
            int prevW = Screen.width, prevH = Screen.height;
            var screenSettings = ScriptableObject.CreateInstance<UnityEngine.UIElements.PanelSettings>();
            screenSettings.name = "ScreenPanel";
            screenSettings.scaleMode = UnityEngine.UIElements.PanelScaleMode.ScaleWithScreenSize;
            screenSettings.referenceResolution = new Vector2Int(1920, 1080);
            screenSettings.screenMatchMode = UnityEngine.UIElements.PanelScreenMatchMode.MatchWidthOrHeight;
            screenSettings.match = 0.5f;

            var rtSettings = ScriptableObject.CreateInstance<UnityEngine.UIElements.PanelSettings>();
            rtSettings.name = "OffscreenPanel";
            var offscreenRt = new RenderTexture(256, 128, 0);
            rtSettings.targetTexture = offscreenRt;
            rtSettings.scaleMode = UnityEngine.UIElements.PanelScaleMode.ConstantPixelSize;

            var docGo = new GameObject("UiDoc");
            var rtDocGo = new GameObject("RtUiDoc");
            RenderTexture captureTarget = null;
            try
            {
                Screen.Update(738, 376);
                var doc = docGo.AddComponent<UnityEngine.UIElements.UIDocument>();
                doc.panelSettings = screenSettings;
                doc.rootVisualElement.style.flexGrow = 1f;
                var full = new UnityEngine.UIElements.VisualElement();
                full.style.width = UnityEngine.UIElements.Length.Percent(100f);
                full.style.height = UnityEngine.UIElements.Length.Percent(100f);
                doc.rootVisualElement.Add(full);

                var rtDoc = rtDocGo.AddComponent<UnityEngine.UIElements.UIDocument>();
                rtDoc.panelSettings = rtSettings;

                UnityEngine.UIElements.UIElementsRuntimeUtility.UpdatePanels();
                var panel = screenSettings.panel;
                var rtPanel = rtSettings.panel;

                Assert.Equal(738f, panel.visualTree.layout.width * panel.scaledPixelsPerPoint, 1);
                Assert.Equal(376f, panel.visualTree.layout.height * panel.scaledPixelsPerPoint, 1);
                Assert.Equal(256f, rtPanel.visualTree.layout.width, 1);
                Assert.Equal(128f, rtPanel.visualTree.layout.height, 1);

                float capturedScale = 0f;
                Vector2 capturedRootSize = Vector2.zero;
                Vector2 capturedChildSize = Vector2.zero;
                Vector2 capturedRtSize = Vector2.zero;
                full.RegisterCallback<UnityEngine.UIElements.GeometryChangedEvent>(_ =>
                {
                    if (Screen.width == 1280 && Screen.height == 720)
                    {
                        capturedScale = panel.scaledPixelsPerPoint;
                        capturedRootSize = panel.visualTree.layout.size;
                        capturedChildSize = full.layout.size;
                        capturedRtSize = rtPanel.visualTree.layout.size;
                    }
                });

                captureTarget = new RenderTexture(1280, 720, 24);
                FrameBuilder.RenderCamerasToTarget(new System.Collections.Generic.List<Camera>(), captureTarget, drawOverlayCanvases: true);

                // During the 1280x720 offscreen capture, the screen panel must rescale to 1280/1920
                // so its 1920x1080 root fills 100% of the 1280x720 target (not top-left 738x376).
                Assert.Equal(1280f / 1920f, capturedScale, 4);
                Assert.Equal(1920f, capturedRootSize.x, 1);
                Assert.Equal(1080f, capturedRootSize.y, 1);
                Assert.Equal(1920f, capturedChildSize.x, 1);
                Assert.Equal(1080f, capturedChildSize.y, 1);
                Assert.Equal(1280f, capturedChildSize.x * capturedScale, 1);
                Assert.Equal(720f, capturedChildSize.y * capturedScale, 1);

                // Negative control: an offscreen RenderTexture panel keeps its targetTexture size.
                Assert.Equal(256f, capturedRtSize.x, 1);
                Assert.Equal(128f, capturedRtSize.y, 1);

                // After RenderCamerasToTarget returns, Screen and panel layout restore to 738x376.
                Assert.Equal(738, Screen.width);
                Assert.Equal(376, Screen.height);
                Assert.Equal(738f, panel.visualTree.layout.width * panel.scaledPixelsPerPoint, 1);
                Assert.Equal(376f, panel.visualTree.layout.height * panel.scaledPixelsPerPoint, 1);
            }
            finally
            {
                if (captureTarget != null) Object.DestroyImmediate(captureTarget);
                Object.DestroyImmediate(docGo);
                Object.DestroyImmediate(rtDocGo);
                Object.DestroyImmediate(screenSettings);
                Object.DestroyImmediate(rtSettings);
                Object.DestroyImmediate(offscreenRt);
                UnityEngine.UIElements.UIElementsRuntimeUtility.RemoveUnusedPanels();
                Screen.Update(prevW, prevH);
            }
        }

        [Fact]
        public void UiToolkitPanelSettingsSwapDuringGeometryChangedLaysOutNewPanelForTarget()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);
            int prevW = Screen.width, prevH = Screen.height;
            var portrait = ScriptableObject.CreateInstance<UnityEngine.UIElements.PanelSettings>();
            portrait.name = "PortraitPanel";
            portrait.scaleMode = UnityEngine.UIElements.PanelScaleMode.ScaleWithScreenSize;
            portrait.referenceResolution = new Vector2Int(1080, 1920);
            portrait.match = 0.5f;

            var landscape = ScriptableObject.CreateInstance<UnityEngine.UIElements.PanelSettings>();
            landscape.name = "LandscapePanel";
            landscape.scaleMode = UnityEngine.UIElements.PanelScaleMode.ScaleWithScreenSize;
            landscape.referenceResolution = new Vector2Int(1920, 1080);
            landscape.match = 0.5f;

            var docGo = new GameObject("ResponsiveUiDoc");
            RenderTexture captureTarget = null;
            try
            {
                Screen.Update(360, 640);
                var doc = docGo.AddComponent<UnityEngine.UIElements.UIDocument>();
                doc.panelSettings = portrait;
                UnityEngine.UIElements.UIElementsRuntimeUtility.UpdatePanels();

                float landscapeScale = 0f;
                Vector2 landscapeRootSize = Vector2.zero;
                doc.rootVisualElement.RegisterCallback<UnityEngine.UIElements.GeometryChangedEvent>(_ =>
                {
                    if (Screen.width > Screen.height && doc.panelSettings != landscape)
                        doc.panelSettings = landscape;
                });

                captureTarget = new RenderTexture(1280, 720, 24);
                var prev = Screen.PushTemporarySize(1280, 720);
                try
                {
                    FrameBuilder.OverlayPanels.SyncScreenLayout();
                    Assert.Same(landscape, doc.panelSettings);
                    landscapeScale = landscape.panel.scaledPixelsPerPoint;
                    landscapeRootSize = landscape.panel.visualTree.layout.size;
                }
                finally
                {
                    Screen.PopTemporarySize(prev);
                    FrameBuilder.OverlayPanels.SyncScreenLayout();
                }

                Assert.Equal(1280f / 1920f, landscapeScale, 4);
                Assert.Equal(1920f, landscapeRootSize.x, 1);
                Assert.Equal(1080f, landscapeRootSize.y, 1);
            }
            finally
            {
                if (captureTarget != null) Object.DestroyImmediate(captureTarget);
                Object.DestroyImmediate(docGo);
                Object.DestroyImmediate(portrait);
                Object.DestroyImmediate(landscape);
                UnityEngine.UIElements.UIElementsRuntimeUtility.RemoveUnusedPanels();
                Screen.Update(prevW, prevH);
            }
        }
    }
}

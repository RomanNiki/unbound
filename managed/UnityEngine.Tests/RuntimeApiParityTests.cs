#define ENABLE_UNITY_COLLECTIONS_CHECKS
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Unbound.Runtime;
using Unity.Collections.LowLevel.Unsafe;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    public class LoadSceneAsyncAllowActivationTests
    {
        static void StepFrame()
        {
            Time.BeginFrame(1.0 / 60.0);
            SceneManagerInternal.PreparePending();
            SceneManagerInternal.ProcessPending();
        }

        [Fact]
        public void LoadSceneAsync_AllowSceneActivationFalse_AdvancesToReadyAndCompletesOnTrue()
        {
            var prevBuild = new List<(string Path, string Guid)>(ProjectInfo.BuildScenes);
            var prevReader = SceneLoader.DocumentReader;
            var prevLoaded = new List<SceneData>(SceneRegistry.Loaded);
            var prevActive = SceneRegistry.Active;
            bool prevPlaying = EditorSession.IsPlaying;
            var loadedEvents = new List<(string Name, LoadSceneMode Mode)>();
            void OnLoaded(Scene s, LoadSceneMode m) => loadedEvents.Add((s.name, m));
            SceneManager.sceneLoaded += OnLoaded;
            try
            {
                SceneManagerInternal.ResetPending();
                SceneRegistry.Loaded.Clear();
                var initial = SceneRegistry.Create("Loading", "Assets/Scenes/Loading.unity", 0);
                initial.IsLoaded = true;
                initial.LoadingState = Scene.LoadingState.Loaded;
                SceneRegistry.Loaded.Add(initial);
                SceneRegistry.Active = initial;

                ProjectInfo.BuildScenes.Clear();
                ProjectInfo.BuildScenes.Add(("Assets/Scenes/Loading.unity", "aaaa"));
                ProjectInfo.BuildScenes.Add(("Assets/Scenes/Gameplay.unity", "bbbb"));
                ProjectInfo.BuildScenes.Add(("Assets/Scenes/Overlay.unity", "cccc"));
                SceneLoader.DocumentReader = _ => new List<YDocument>();
                EditorSession.BeginEnteringPlayMode();
                EditorSession.EndEnteringPlayMode();

                // Single load with allowSceneActivation = false must reach exact 0.9f and wait.
                var op = SceneManager.LoadSceneAsync(1, LoadSceneMode.Single);
                Assert.NotNull(op);
                op.allowSceneActivation = false;
                bool completed = false;
                op.completed += _ => completed = true;

                for (int i = 0; i < 6 && op.progress < 0.9f; i++) StepFrame();
                Assert.Equal(0.9f, op.progress);
                Assert.False(op.isDone);
                Assert.False(completed);
                Assert.Empty(loadedEvents);

                // Control: stays held at 0.9f across extra frames while allowSceneActivation is false.
                for (int i = 0; i < 3; i++)
                {
                    StepFrame();
                    Assert.Equal(0.9f, op.progress);
                    Assert.False(op.isDone);
                    Assert.False(completed);
                }

                // Enabling activation completes cleanly to 1.0f and fires completed + sceneLoaded.
                op.allowSceneActivation = true;
                for (int i = 0; i < 4 && !op.isDone; i++) StepFrame();
                Assert.True(op.isDone);
                Assert.Equal(1f, op.progress);
                Assert.True(completed);
                Assert.Single(loadedEvents);
                Assert.Equal(("Gameplay", LoadSceneMode.Single), loadedEvents[0]);
                Assert.Equal("Gameplay", SceneManager.GetActiveScene().name);

                // Additive load with allowSceneActivation = false also holds at 0.9f and completes on true.
                var additive = SceneManager.LoadSceneAsync("Overlay", LoadSceneMode.Additive);
                Assert.NotNull(additive);
                additive.allowSceneActivation = false;
                bool addCompleted = false;
                additive.completed += _ => addCompleted = true;

                for (int i = 0; i < 6 && additive.progress < 0.9f; i++) StepFrame();
                Assert.Equal(0.9f, additive.progress);
                Assert.False(additive.isDone);
                Assert.False(addCompleted);

                additive.allowSceneActivation = true;
                for (int i = 0; i < 4 && !additive.isDone; i++) StepFrame();
                Assert.True(additive.isDone);
                Assert.Equal(1f, additive.progress);
                Assert.True(addCompleted);
                Assert.Equal(2, loadedEvents.Count);
                Assert.Equal(("Overlay", LoadSceneMode.Additive), loadedEvents[1]);
                Assert.Equal("Gameplay", SceneManager.GetActiveScene().name);
            }
            finally
            {
                SceneManager.sceneLoaded -= OnLoaded;
                SceneManagerInternal.ResetPending();
                SceneLoader.DocumentReader = prevReader;
                ProjectInfo.BuildScenes.Clear();
                ProjectInfo.BuildScenes.AddRange(prevBuild);
                SceneRegistry.Loaded.Clear();
                SceneRegistry.Loaded.AddRange(prevLoaded);
                SceneRegistry.Active = prevActive;
                if (!prevPlaying && EditorSession.IsPlaying)
                {
                    EditorSession.BeginLeavingPlayMode();
                    EditorSession.EndLeavingPlayMode();
                }
            }
        }

        [Fact]
        public void LoadSceneAsync_EditorLoadSceneAsyncInPlayMode_HonorsAllowSceneActivation()
        {
            var prevReader = SceneLoader.DocumentReader;
            var prevLoaded = new List<SceneData>(SceneRegistry.Loaded);
            var prevActive = SceneRegistry.Active;
            bool prevPlaying = EditorSession.IsPlaying;
            try
            {
                SceneManagerInternal.ResetPending();
                SceneRegistry.Loaded.Clear();
                var initial = SceneRegistry.Create("Boot", "Assets/Scenes/Boot.unity", 0);
                initial.IsLoaded = true;
                initial.LoadingState = Scene.LoadingState.Loaded;
                SceneRegistry.Loaded.Add(initial);
                SceneRegistry.Active = initial;

                // Control: outside Play mode, LoadSceneAsyncInPlayMode throws InvalidOperationException.
                if (EditorSession.IsPlaying)
                {
                    EditorSession.BeginLeavingPlayMode();
                    EditorSession.EndLeavingPlayMode();
                }
                Assert.Throws<InvalidOperationException>(() =>
                    EditorSceneManager.LoadSceneAsyncInPlayMode(
                        "Assets/Scenes/ByPath.unity",
                        new LoadSceneParameters(LoadSceneMode.Additive)));

                EditorSession.BeginEnteringPlayMode();
                EditorSession.EndEnteringPlayMode();

                // Control: null, empty, and missing paths with the native document reader return null
                // without queuing or unloading the active scene.
                SceneLoader.DocumentReader = Native.LoadDocuments;
                Assert.Null(EditorSceneManager.LoadSceneAsyncInPlayMode(null, new LoadSceneParameters(LoadSceneMode.Single)));
                Assert.Null(EditorSceneManager.LoadSceneAsyncInPlayMode("", new LoadSceneParameters(LoadSceneMode.Single)));
                Assert.Null(EditorSceneManager.LoadSceneAsyncInPlayMode("Assets/Scenes/DoesNotExist.unity", new LoadSceneParameters(LoadSceneMode.Single)));
                StepFrame();
                StepFrame();
                Assert.Equal("Boot", SceneManager.GetActiveScene().name);
                Assert.Single(SceneRegistry.Loaded);

                SceneLoader.DocumentReader = _ => new List<YDocument>();

                // Additive path load honors allowSceneActivation = false -> 0.9f -> 1.0f.
                var op = EditorSceneManager.LoadSceneAsyncInPlayMode(
                    "Assets/Scenes/ByPath.unity",
                    new LoadSceneParameters(LoadSceneMode.Additive));
                Assert.NotNull(op);
                op.allowSceneActivation = false;
                bool completed = false;
                op.completed += _ => completed = true;

                for (int i = 0; i < 6 && op.progress < 0.9f; i++) StepFrame();
                Assert.Equal(0.9f, op.progress);
                Assert.False(op.isDone);
                Assert.False(completed);

                StepFrame();
                Assert.Equal(0.9f, op.progress);
                Assert.False(op.isDone);

                op.allowSceneActivation = true;
                for (int i = 0; i < 4 && !op.isDone; i++) StepFrame();
                Assert.True(op.isDone);
                Assert.Equal(1f, op.progress);
                Assert.True(completed);
                Assert.Contains(SceneRegistry.Loaded, s => s.Name == "ByPath" && s.BuildIndex == -1 && s.IsLoaded);

                // Control: Single path load also holds at 0.9f without replacing the active scene
                // until allowSceneActivation becomes true.
                var single = EditorSceneManager.LoadSceneAsyncInPlayMode(
                    "Assets/Scenes/SingleByPath.unity",
                    new LoadSceneParameters(LoadSceneMode.Single));
                Assert.NotNull(single);
                single.allowSceneActivation = false;
                bool singleCompleted = false;
                single.completed += _ => singleCompleted = true;

                for (int i = 0; i < 6 && single.progress < 0.9f; i++) StepFrame();
                Assert.Equal(0.9f, single.progress);
                Assert.False(single.isDone);
                Assert.False(singleCompleted);
                Assert.Equal("Boot", SceneManager.GetActiveScene().name);

                single.allowSceneActivation = true;
                for (int i = 0; i < 4 && !single.isDone; i++) StepFrame();
                Assert.True(single.isDone);
                Assert.Equal(1f, single.progress);
                Assert.True(singleCompleted);
                Assert.Equal("SingleByPath", SceneManager.GetActiveScene().name);
                Assert.Equal(-1, SceneManager.GetActiveScene().buildIndex);
            }
            finally
            {
                SceneManagerInternal.ResetPending();
                SceneLoader.DocumentReader = prevReader;
                SceneRegistry.Loaded.Clear();
                SceneRegistry.Loaded.AddRange(prevLoaded);
                SceneRegistry.Active = prevActive;
                if (!prevPlaying && EditorSession.IsPlaying)
                {
                    EditorSession.BeginLeavingPlayMode();
                    EditorSession.EndLeavingPlayMode();
                }
            }
        }
    }

    public class ResourcesAPIOverrideTests
    {
        sealed class InterceptingResourcesAPI : ResourcesAPI
        {
            public readonly List<string> Calls = new();
            public TextAsset SyntheticAsset;
            public Shader SyntheticShader;

            protected internal override Object Load(string path, Type systemTypeInstance)
            {
                Calls.Add($"Load:{path}:{systemTypeInstance?.Name}");
                if (path == "synthetic") return SyntheticAsset;
                return base.Load(path, systemTypeInstance);
            }

            protected internal override Object[] LoadAll(string path, Type systemTypeInstance)
            {
                Calls.Add($"LoadAll:{path}:{systemTypeInstance?.Name}");
                if (path == "synthetic-dir") return new Object[] { SyntheticAsset };
                return base.LoadAll(path, systemTypeInstance);
            }

            protected internal override ResourceRequest LoadAsync(string path, Type systemTypeInstance)
            {
                Calls.Add($"LoadAsync:{path}:{systemTypeInstance?.Name}");
                return base.LoadAsync(path, systemTypeInstance);
            }

            protected internal override Object[] FindObjectsOfTypeAll(Type systemTypeInstance)
            {
                Calls.Add($"FindAll:{systemTypeInstance?.Name}");
                if (systemTypeInstance == typeof(TextAsset) && SyntheticAsset != null)
                    return new Object[] { SyntheticAsset };
                return base.FindObjectsOfTypeAll(systemTypeInstance);
            }

            protected internal override Shader FindShaderByName(string name)
            {
                Calls.Add($"FindShader:{name}");
                if (name == "Synthetic/Override") return SyntheticShader;
                return base.FindShaderByName(name);
            }

            protected internal override void UnloadAsset(Object assetToUnload)
            {
                Calls.Add($"Unload:{assetToUnload?.name ?? "null"}");
                base.UnloadAsset(assetToUnload);
            }
        }

        [Fact]
        public void ResourcesAPI_OverrideAPI_InterceptsAllEntryPointsAndRevertsOnNull()
        {
            var prevOverride = ResourcesAPI.overrideAPI;
            var prevFinder = Resources.PackedFinder;
            var synthetic = new TextAsset("override-body") { name = "SyntheticText" };
            var syntheticShader = (Shader)Activator.CreateInstance(typeof(Shader), nonPublic: true);
            syntheticShader.name = "Synthetic/Override";
            try
            {
                Resources.PackedFinder = (_, _) => new List<(string, string)>();
                var custom = new InterceptingResourcesAPI
                {
                    SyntheticAsset = synthetic,
                    SyntheticShader = syntheticShader,
                };
                ResourcesAPI.overrideAPI = custom;
                Assert.Same(custom, ResourcesAPI.overrideAPI);
                Assert.Same(custom, ResourcesAPI.ActiveAPI);

                // Load / Load<T>
                Assert.Same(synthetic, Resources.Load("synthetic"));
                Assert.Same(synthetic, Resources.Load<TextAsset>("synthetic"));
                Assert.Null(Resources.Load("missing"));

                // LoadAll / LoadAll<T>
                var allTyped = Resources.LoadAll<TextAsset>("synthetic-dir");
                Assert.Single(allTyped);
                Assert.Same(synthetic, allTyped[0]);

                // LoadAsync
                var req = Resources.LoadAsync("missing-async", typeof(TextAsset));
                Assert.NotNull(req);

                // FindObjectsOfTypeAll(Type) and generic FindObjectsOfTypeAll<T>()
                var foundNonGeneric = Resources.FindObjectsOfTypeAll(typeof(TextAsset));
                Assert.Single(foundNonGeneric);
                Assert.Same(synthetic, foundNonGeneric[0]);
                var foundGeneric = Resources.FindObjectsOfTypeAll<TextAsset>();
                Assert.Single(foundGeneric);
                Assert.Same(synthetic, foundGeneric[0]);

                // Shader.Find routes through ResourcesAPI.FindShaderByName
                Assert.Same(syntheticShader, Shader.Find("Synthetic/Override"));

                // UnloadAsset
                Resources.UnloadAsset(null);

                Assert.Equal(new[]
                {
                    "Load:synthetic:Object",
                    "Load:synthetic:TextAsset",
                    "Load:missing:Object",
                    "LoadAll:synthetic-dir:TextAsset",
                    "LoadAsync:missing-async:TextAsset",
                    "FindAll:TextAsset",
                    "FindAll:TextAsset",
                    "FindShader:Synthetic/Override",
                    "Unload:null",
                }, custom.Calls);

                // Control: resetting overrideAPI to null reverts all entry points to default API.
                custom.Calls.Clear();
                ResourcesAPI.overrideAPI = null;
                Assert.Null(ResourcesAPI.overrideAPI);
                Assert.NotSame(custom, ResourcesAPI.ActiveAPI);
                Assert.Null(Resources.Load("synthetic"));
                Assert.Null(Shader.Find("Synthetic/Override"));
                Assert.Empty(custom.Calls);

                // Control: domain reload resets overrideAPI to avoid pinning collectible contexts.
                ResourcesAPI.overrideAPI = custom;
                ResourcesAPI.ResetForDomainReload();
                Assert.Null(ResourcesAPI.overrideAPI);
            }
            finally
            {
                ResourcesAPI.overrideAPI = prevOverride;
                Resources.PackedFinder = prevFinder;
                Object.DestroyImmediate(synthetic);
                Object.DestroyImmediate(syntheticShader);
            }
        }
    }

    [Collection("Serial")]
    public class ScriptingDefineSymbolsTests
    {
        [Fact]
        public void GetScriptingDefineSymbols_NeverReturnsNullAcrossTargetsAndOverloads()
        {
            var targets = new[]
            {
                NamedBuildTarget.Standalone,
                NamedBuildTarget.Android,
                NamedBuildTarget.iOS,
                NamedBuildTarget.WebGL,
                NamedBuildTarget.Server,
                NamedBuildTarget.Unknown,
                default(NamedBuildTarget),
            };
            foreach (var target in targets)
            {
                var asString = PlayerSettings.GetScriptingDefineSymbols(target);
                Assert.NotNull(asString);
                PlayerSettings.GetScriptingDefineSymbols(target, out string[] asArray);
                Assert.NotNull(asArray);
            }

            var groups = new[]
            {
                BuildTargetGroup.Standalone,
                BuildTargetGroup.Android,
                BuildTargetGroup.iOS,
                BuildTargetGroup.WebGL,
                BuildTargetGroup.Unknown,
            };
            #pragma warning disable 618
            foreach (var group in groups)
            {
                var asString = PlayerSettings.GetScriptingDefineSymbolsForGroup(group);
                Assert.NotNull(asString);
                PlayerSettings.GetScriptingDefineSymbolsForGroup(group, out string[] asArray);
                Assert.NotNull(asArray);
            }
            #pragma warning restore 618
        }

        [Fact]
        public void SetAndGetScriptingDefineSymbols_ParsesNormalizesDeduplicatesAndRoundTrips()
        {
            string androidKey = NamedBuildTarget.Android.TargetName;
            bool hadOverride = PlayerSettings.s_SetDefines.TryGetValue(androidKey, out var prevOverride);
            try
            {
                // String overload: normalizes ';', ',', ' ', trims blanks, preserves first-seen order without duplicates.
                try { PlayerSettings.SetScriptingDefineSymbols(NamedBuildTarget.Android, "  FOO ; BAR , BAZ ; FOO ; "); }
                catch (InvalidOperationException) when (!Native.IsReady) { }

                Assert.Equal("FOO;BAR;BAZ", PlayerSettings.GetScriptingDefineSymbols(NamedBuildTarget.Android));
                PlayerSettings.GetScriptingDefineSymbols(NamedBuildTarget.Android, out string[] fromString);
                Assert.Equal(new[] { "FOO", "BAR", "BAZ" }, fromString);

                // Array overload: splits embedded separators, skips empty/null entries, deduplicates.
                try { PlayerSettings.SetScriptingDefineSymbols(NamedBuildTarget.Android, new[] { "X;Y", "Z", "X", "", null, "  W  " }); }
                catch (InvalidOperationException) when (!Native.IsReady) { }

                Assert.Equal("X;Y;Z;W", PlayerSettings.GetScriptingDefineSymbols(NamedBuildTarget.Android));
                PlayerSettings.GetScriptingDefineSymbols(NamedBuildTarget.Android, out string[] fromArray);
                Assert.Equal(new[] { "X", "Y", "Z", "W" }, fromArray);

                // Control: null array throws ArgumentNullException (matches Unity 6000.0.71f1).
                Assert.Throws<ArgumentNullException>(() =>
                    PlayerSettings.SetScriptingDefineSymbols(NamedBuildTarget.Android, (string[])null));

                // Empty string / empty array clears defines and returns non-null empty string & empty array.
                try { PlayerSettings.SetScriptingDefineSymbols(NamedBuildTarget.Android, Array.Empty<string>()); }
                catch (InvalidOperationException) when (!Native.IsReady) { }

                Assert.Equal("", PlayerSettings.GetScriptingDefineSymbols(NamedBuildTarget.Android));
                PlayerSettings.GetScriptingDefineSymbols(NamedBuildTarget.Android, out string[] emptyArr);
                Assert.NotNull(emptyArr);
                Assert.Empty(emptyArr);

                // Obsolete BuildTargetGroup array overloads delegate identically.
                #pragma warning disable 618
                try { PlayerSettings.SetScriptingDefineSymbolsForGroup(BuildTargetGroup.Android, new[] { "ALPHA", "BETA" }); }
                catch (InvalidOperationException) when (!Native.IsReady) { }

                PlayerSettings.GetScriptingDefineSymbolsForGroup(BuildTargetGroup.Android, out string[] groupArr);
                Assert.Equal(new[] { "ALPHA", "BETA" }, groupArr);
                #pragma warning restore 618
            }
            finally
            {
                if (hadOverride) PlayerSettings.s_SetDefines[androidKey] = prevOverride;
                else PlayerSettings.s_SetDefines.Remove(androidKey);
            }
        }

        [Fact]
        public void GetAndSetScriptingDefineSymbols_MissingTargetKeyAndLinqUpdatePattern()
        {
            var prevProjectDefines = new Dictionary<string, string[]>(ProjectInfo.DefinesByGroup, StringComparer.Ordinal);
            var prevOverrides = new Dictionary<string, string>(PlayerSettings.s_SetDefines, StringComparer.Ordinal);
            try
            {
                PlayerSettings.s_SetDefines.Clear();
                ProjectInfo.DefinesByGroup = new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    [NamedBuildTarget.Android.TargetName] = new[] { "EXISTING_ANDROID", "LEGACY_DISABLED" },
                };

                var targets = new[] { NamedBuildTarget.iOS, NamedBuildTarget.Android };
                var enabled = new[] { "FEATURE_ENABLED" };
                var disabled = new[] { "LEGACY_DISABLED" };

                // Mirrors multi-target LINQ Union/Except define updates where one target key is absent from ProjectSettings.
                foreach (var target in targets)
                {
                    PlayerSettings.GetScriptingDefineSymbols(target, out var current);
                    Assert.NotNull(current);

                    var updated = current
                        .Union(enabled)
                        .Except(disabled)
                        .ToArray();

                    try { PlayerSettings.SetScriptingDefineSymbols(target, updated); }
                    catch (InvalidOperationException) when (!Native.IsReady) { }
                }

                PlayerSettings.GetScriptingDefineSymbols(NamedBuildTarget.iOS, out var iosDefines);
                PlayerSettings.GetScriptingDefineSymbols(NamedBuildTarget.Android, out var androidDefines);
                Assert.Equal(new[] { "FEATURE_ENABLED" }, iosDefines);
                Assert.Equal(new[] { "EXISTING_ANDROID", "FEATURE_ENABLED" }, androidDefines);
            }
            finally
            {
                ProjectInfo.DefinesByGroup = prevProjectDefines;
                PlayerSettings.s_SetDefines.Clear();
                foreach (var kv in prevOverrides) PlayerSettings.s_SetDefines[kv.Key] = kv.Value;
            }
        }
    }

    public class AtomicSafetyHandleFinalizerTests
    {
        [Fact]
        public void AtomicSafetyHandle_CheckDeallocateAndRelease_MatchUnity6000_0()
        {
            AtomicSafetyHandle defaultHandle = default;
            Assert.True(AtomicSafetyHandle.IsDefaultValue(in defaultHandle));

            // Default handle: CheckDeallocateAndThrow throws ObjectDisposedException; Release is a safe no-op.
            Assert.False(AtomicSafetyHandle.IsValidNonDefaultHandle(in defaultHandle));
            Assert.Throws<ObjectDisposedException>(() => AtomicSafetyHandle.CheckDeallocateAndThrow(defaultHandle));
            Assert.Throws<ObjectDisposedException>(() => AtomicSafetyHandle.CheckGetSecondaryDataPointerAndThrow(defaultHandle));
            AtomicSafetyHandle.Release(defaultHandle);
            Assert.Equal(
                EnforceJobResult.HandleWasAlreadyDeallocated,
                AtomicSafetyHandle.EnforceAllBufferJobsHaveCompletedAndRelease(defaultHandle));

            // Live handle: checks succeed, Release invalidates it; post-release checks throw (genuine use-after-free control), second release is a no-op.
            var handle = AtomicSafetyHandle.Create();
            Assert.False(AtomicSafetyHandle.IsDefaultValue(in handle));
            Assert.True(AtomicSafetyHandle.IsHandleValid(in handle));
            Assert.True(AtomicSafetyHandle.IsValidNonDefaultHandle(in handle));
            AtomicSafetyHandle.CheckReadAndThrow(handle);
            AtomicSafetyHandle.CheckWriteAndThrow(handle);
            AtomicSafetyHandle.CheckExistsAndThrow(in handle);
            AtomicSafetyHandle.CheckGetSecondaryDataPointerAndThrow(handle);
            AtomicSafetyHandle.CheckDeallocateAndThrow(handle);
            AtomicSafetyHandle.Release(handle);

            Assert.False(AtomicSafetyHandle.IsHandleValid(in handle));
            Assert.False(AtomicSafetyHandle.IsValidNonDefaultHandle(in handle));
            Assert.Throws<ObjectDisposedException>(() => AtomicSafetyHandle.CheckReadAndThrow(handle));
            Assert.Throws<ObjectDisposedException>(() => AtomicSafetyHandle.CheckWriteAndThrow(handle));
            Assert.Throws<ObjectDisposedException>(() => AtomicSafetyHandle.CheckExistsAndThrow(in handle));
            Assert.Throws<ObjectDisposedException>(() => AtomicSafetyHandle.CheckGetSecondaryDataPointerAndThrow(handle));
            Assert.Throws<ObjectDisposedException>(() => AtomicSafetyHandle.CheckDeallocateAndThrow(handle));
            AtomicSafetyHandle.Release(handle);
            Assert.Equal(
                EnforceJobResult.HandleWasAlreadyDeallocated,
                AtomicSafetyHandle.EnforceAllBufferJobsHaveCompletedAndRelease(handle));
        }
    }

    public class ColliderDistance2DLayoutTests
    {
        [Fact]
        public void ColliderDistance2D_PrivateFieldsMatchUnity6000_0Layout()
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var t = typeof(ColliderDistance2D);

            var fPointA = t.GetField("m_PointA", flags);
            var fPointB = t.GetField("m_PointB", flags);
            var fNormal = t.GetField("m_Normal", flags);
            var fDistance = t.GetField("m_Distance", flags);
            var fIsValid = t.GetField("m_IsValid", flags);

            Assert.NotNull(fPointA);
            Assert.NotNull(fPointB);
            Assert.NotNull(fNormal);
            Assert.NotNull(fDistance);
            Assert.NotNull(fIsValid);

            Assert.Equal(typeof(Vector2), fPointA.FieldType);
            Assert.Equal(typeof(Vector2), fPointB.FieldType);
            Assert.Equal(typeof(Vector2), fNormal.FieldType);
            Assert.Equal(typeof(float), fDistance.FieldType);
            Assert.Equal(typeof(int), fIsValid.FieldType);

            // Control: reflection-based deserializers write private m_Normal via SetValueDirect.
            var instance = new ColliderDistance2D
            {
                pointA = new Vector2(1f, 2f),
                pointB = new Vector2(4f, 6f),
                distance = -0.5f,
                isValid = true,
            };
            TypedReference tr = __makeref(instance);
            fNormal.SetValueDirect(tr, new Vector2(0.6f, 0.8f));

            Assert.Equal(new Vector2(1f, 2f), instance.pointA);
            Assert.Equal(new Vector2(4f, 6f), instance.pointB);
            Assert.Equal(new Vector2(0.6f, 0.8f), instance.normal);
            Assert.Equal(-0.5f, instance.distance);
            Assert.True(instance.isOverlapped);
            Assert.True(instance.isValid);

            // Control: isValid = false writes 0 into m_IsValid.
            instance.isValid = false;
            Assert.Equal(0, (int)fIsValid.GetValue(instance));
            Assert.False(instance.isValid);
        }

        [Fact]
        public void NeighboringPhysics2DStructs_PrivateFieldsMatchUnity6000_0NamesAndRoundTrip()
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;

            static FieldInfo RequireField(Type type, string name, Type expectedType = null)
            {
                var field = type.GetField(name, flags);
                Assert.NotNull(field);
                if (expectedType != null) Assert.Equal(expectedType, field.FieldType);
                return field;
            }

            // JointMotor2D
            var motor = new JointMotor2D();
            var motorRef = __makeref(motor);
            RequireField(typeof(JointMotor2D), "m_MotorSpeed", typeof(float)).SetValueDirect(motorRef, 12.5f);
            RequireField(typeof(JointMotor2D), "m_MaximumMotorTorque", typeof(float)).SetValueDirect(motorRef, 250f);
            Assert.Equal(12.5f, motor.motorSpeed);
            Assert.Equal(250f, motor.maxMotorTorque);

            // JointAngleLimits2D
            var angleLimits = new JointAngleLimits2D();
            var angleRef = __makeref(angleLimits);
            RequireField(typeof(JointAngleLimits2D), "m_LowerAngle", typeof(float)).SetValueDirect(angleRef, -45f);
            RequireField(typeof(JointAngleLimits2D), "m_UpperAngle", typeof(float)).SetValueDirect(angleRef, 90f);
            Assert.Equal(-45f, angleLimits.min);
            Assert.Equal(90f, angleLimits.max);

            // JointSuspension2D
            var suspension = new JointSuspension2D();
            var suspRef = __makeref(suspension);
            RequireField(typeof(JointSuspension2D), "m_DampingRatio", typeof(float)).SetValueDirect(suspRef, 0.7f);
            RequireField(typeof(JointSuspension2D), "m_Frequency", typeof(float)).SetValueDirect(suspRef, 3.5f);
            RequireField(typeof(JointSuspension2D), "m_Angle", typeof(float)).SetValueDirect(suspRef, 90f);
            Assert.Equal(0.7f, suspension.dampingRatio);
            Assert.Equal(3.5f, suspension.frequency);
            Assert.Equal(90f, suspension.angle);

            // JointTranslationLimits2D
            var transLimits = new JointTranslationLimits2D();
            var transRef = __makeref(transLimits);
            RequireField(typeof(JointTranslationLimits2D), "m_LowerTranslation", typeof(float)).SetValueDirect(transRef, -2f);
            RequireField(typeof(JointTranslationLimits2D), "m_UpperTranslation", typeof(float)).SetValueDirect(transRef, 5f);
            Assert.Equal(-2f, transLimits.min);
            Assert.Equal(5f, transLimits.max);

            // RaycastHit2D
            var hit = new RaycastHit2D();
            var hitRef = __makeref(hit);
            RequireField(typeof(RaycastHit2D), "m_Centroid", typeof(Vector2)).SetValueDirect(hitRef, new Vector2(1f, 2f));
            RequireField(typeof(RaycastHit2D), "m_Point", typeof(Vector2)).SetValueDirect(hitRef, new Vector2(3f, 4f));
            RequireField(typeof(RaycastHit2D), "m_Normal", typeof(Vector2)).SetValueDirect(hitRef, new Vector2(0f, 1f));
            RequireField(typeof(RaycastHit2D), "m_Distance", typeof(float)).SetValueDirect(hitRef, 7.25f);
            RequireField(typeof(RaycastHit2D), "m_Fraction", typeof(float)).SetValueDirect(hitRef, 0.5f);
            RequireField(typeof(RaycastHit2D), "m_Collider");
            Assert.Equal(new Vector2(1f, 2f), hit.centroid);
            Assert.Equal(new Vector2(3f, 4f), hit.point);
            Assert.Equal(new Vector2(0f, 1f), hit.normal);
            Assert.Equal(7.25f, hit.distance);
            Assert.Equal(0.5f, hit.fraction);

            // ContactPoint2D
            var contact = new ContactPoint2D();
            Assert.False(contact.enabled); // Control: default m_Enabled == 0 reads false.
            var contactRef = __makeref(contact);
            RequireField(typeof(ContactPoint2D), "m_Point", typeof(Vector2)).SetValueDirect(contactRef, new Vector2(5f, 6f));
            RequireField(typeof(ContactPoint2D), "m_Normal", typeof(Vector2)).SetValueDirect(contactRef, new Vector2(-1f, 0f));
            RequireField(typeof(ContactPoint2D), "m_RelativeVelocity", typeof(Vector2)).SetValueDirect(contactRef, new Vector2(2f, -3f));
            RequireField(typeof(ContactPoint2D), "m_Friction", typeof(float)).SetValueDirect(contactRef, 0.4f);
            RequireField(typeof(ContactPoint2D), "m_Bounciness", typeof(float)).SetValueDirect(contactRef, 0.2f);
            RequireField(typeof(ContactPoint2D), "m_Separation", typeof(float)).SetValueDirect(contactRef, -0.05f);
            RequireField(typeof(ContactPoint2D), "m_NormalImpulse", typeof(float)).SetValueDirect(contactRef, 1.5f);
            RequireField(typeof(ContactPoint2D), "m_TangentImpulse", typeof(float)).SetValueDirect(contactRef, 0.25f);
            RequireField(typeof(ContactPoint2D), "m_Collider");
            RequireField(typeof(ContactPoint2D), "m_OtherCollider");
            RequireField(typeof(ContactPoint2D), "m_Rigidbody");
            RequireField(typeof(ContactPoint2D), "m_OtherRigidbody");
            var fEnabled = RequireField(typeof(ContactPoint2D), "m_Enabled", typeof(int));
            fEnabled.SetValueDirect(contactRef, 1);
            Assert.Equal(new Vector2(5f, 6f), contact.point);
            Assert.Equal(new Vector2(-1f, 0f), contact.normal);
            Assert.Equal(new Vector2(2f, -3f), contact.relativeVelocity);
            Assert.Equal(0.4f, contact.friction);
            Assert.Equal(0.2f, contact.bounciness);
            Assert.Equal(-0.05f, contact.separation);
            Assert.Equal(1.5f, contact.normalImpulse);
            Assert.Equal(0.25f, contact.tangentImpulse);
            Assert.True(contact.enabled);
            fEnabled.SetValueDirect(contactRef, 0);
            Assert.False(contact.enabled);

            // PhysicsScene2D & PhysicsShape2D
            var scene2d = new PhysicsScene2D();
            var sceneRef = __makeref(scene2d);
            RequireField(typeof(PhysicsScene2D), "m_Handle", typeof(int)).SetValueDirect(sceneRef, 42);
            Assert.Equal(42, scene2d.GetHashCode());
            Assert.Equal("(42)", scene2d.ToString());

            RequireField(typeof(PhysicsShape2D), "m_ShapeType", typeof(PhysicsShapeType2D));
            RequireField(typeof(PhysicsShape2D), "m_Radius", typeof(float));
            RequireField(typeof(PhysicsShape2D), "m_VertexStartIndex", typeof(int));
            RequireField(typeof(PhysicsShape2D), "m_VertexCount", typeof(int));
            RequireField(typeof(PhysicsShape2D), "m_UseAdjacentStart", typeof(int));
            RequireField(typeof(PhysicsShape2D), "m_UseAdjacentEnd", typeof(int));
            RequireField(typeof(PhysicsShape2D), "m_AdjacentStart", typeof(Vector2));
            RequireField(typeof(PhysicsShape2D), "m_AdjacentEnd", typeof(Vector2));
        }
    }
}

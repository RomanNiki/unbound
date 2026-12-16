using System;
using System.Linq;
using System.Reflection;
using Unbound.Mcp;
using Unbound.Runtime;
using UnityEditor;
using UnityEngine;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    /// <summary>
    /// Verifies the unidirectional assembly split between <c>UnityEngine.CoreModule</c>,
    /// <c>UnityEditor.CoreModule</c>, and <c>Unbound.Mcp</c>, plus <see cref="IEditorHooks"/>
    /// standalone fallback behaviour for mobile/player hosts.
    /// </summary>
    public class EditorHooksAndSplitTests
    {
        static bool IsMcpNamespace(string ns) =>
            !string.IsNullOrEmpty(ns) && (ns == "Unbound.Mcp" || ns.StartsWith("Unbound.Mcp.", StringComparison.Ordinal));

        static bool IsEditorNamespace(string ns) =>
            !string.IsNullOrEmpty(ns) && (
                ns == "UnityEditor"
                || ns.StartsWith("UnityEditor.", StringComparison.Ordinal)
                || ns == "UnityEditorInternal"
                || ns.StartsWith("UnityEditorInternal.", StringComparison.Ordinal));

        static bool IsRuntimeModuleEditorStub(Type t) =>
            t.IsDefined(typeof(Unbound.StubAttribute), inherit: false)
            || (t.IsEnum && (t.Namespace == "UnityEditorInternal" || t.Namespace == "UnityEditor.Analytics"));

        [Fact]
        public void UnityEngineCoreModule_ContainsNoHandWrittenEditorOrMcpTypes_AndNoReverseReferences()
        {
            var engineAsm = typeof(Object).Assembly;
            var editorAsm = typeof(EditorApplication).Assembly;
            Assert.Equal("UnityEngine.CoreModule", engineAsm.GetName().Name);

            var mcpTypes = engineAsm
                .GetTypes()
                .Where(t => IsMcpNamespace(t.Namespace))
                .Select(t => t.FullName)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToArray();
            Assert.Empty(mcpTypes);

            var handWrittenEditorTypes = engineAsm
                .GetTypes()
                .Where(t => IsEditorNamespace(t.Namespace) && !IsRuntimeModuleEditorStub(t))
                .Select(t => t.FullName)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToArray();
            Assert.Empty(handWrittenEditorTypes);

            // Unity 6000.0 defines UnityEditor.Experimental.RenderSettings in UnityEngine.CoreModule
            // (not UnityEditor.CoreModule); verify ownership and absence of any duplicate in Editor.
            var expRenderSettings = engineAsm.GetType("UnityEditor.Experimental.RenderSettings");
            Assert.NotNull(expRenderSettings);
            Assert.Same(engineAsm, expRenderSettings.Assembly);
            Assert.Null(editorAsm.GetType("UnityEditor.Experimental.RenderSettings"));

            var referencedNames = engineAsm
                .GetReferencedAssemblies()
                .Select(a => a.Name)
                .ToArray();
            Assert.DoesNotContain("UnityEditor.CoreModule", referencedNames);
            Assert.DoesNotContain("UnityEditor", referencedNames);
            Assert.DoesNotContain("Unbound.Mcp", referencedNames);
        }

        [Fact]
        public void UnityEditorCoreModule_ReferencesEngine_NotMcp()
        {
            var editorAsm = typeof(EditorApplication).Assembly;
            Assert.Equal("UnityEditor.CoreModule", editorAsm.GetName().Name);

            var referencedNames = editorAsm
                .GetReferencedAssemblies()
                .Select(a => a.Name)
                .ToArray();
            Assert.Contains("UnityEngine.CoreModule", referencedNames);
            Assert.DoesNotContain("Unbound.Mcp", referencedNames);

            var mcpTypes = editorAsm
                .GetTypes()
                .Where(t => t.Namespace == "Unbound.Mcp"
                    || (t.Namespace?.StartsWith("Unbound.Mcp.", StringComparison.Ordinal) ?? false))
                .ToArray();
            Assert.Empty(mcpTypes);
        }

        [Fact]
        public void UnityEditorCoreModule_HasAssemblyIsEditorAssemblyAttribute()
        {
            Assert.True(
                typeof(SceneAsset).Assembly.IsDefined(typeof(AssemblyIsEditorAssembly), inherit: true));
            Assert.False(
                typeof(GameObject).Assembly.IsDefined(typeof(AssemblyIsEditorAssembly), inherit: true));
        }

        [Fact]
        public void UnboundMcp_ReferencesEngineAndEditor_AndOwnsEditMcpBridge()
        {
            var mcpAsm = typeof(McpBootstrap).Assembly;
            Assert.Equal("Unbound.Mcp", mcpAsm.GetName().Name);
            Assert.Equal(mcpAsm, typeof(EditMcpBridge).Assembly);

            var referencedNames = mcpAsm
                .GetReferencedAssemblies()
                .Select(a => a.Name)
                .ToArray();
            Assert.Contains("UnityEngine.CoreModule", referencedNames);
            Assert.Contains("UnityEditor.CoreModule", referencedNames);
        }

        [Fact]
        public void EditorHooks_IsRegisteredInDesktopTests_AndResetsCleanlyToStandalone()
        {
            Assert.True(EditorHooks.IsEditorLoaded);
            Assert.Equal(typeof(EditorApplication).Assembly, EditorHooks.Current.EditorAssembly);

            var previous = EditorHooks.Current;
            var go = new GameObject("EditorHooksStandaloneProbe");
            try
            {
                EditorHooks.ResetToStandalone();
                Assert.False(EditorHooks.IsEditorLoaded);
                Assert.Same(StandaloneEditorHooks.Instance, EditorHooks.Current);

                // Register(null) must never leave Current null.
                EditorHooks.Register(null);
                Assert.False(EditorHooks.IsEditorLoaded);
                Assert.Same(StandaloneEditorHooks.Instance, EditorHooks.Current);

                // Standalone hooks must return safe player defaults without throwing.
                var hooks = EditorHooks.Current;
                Assert.Null(hooks.EditorAssembly);
                Assert.False(hooks.IsDirty(go));
                hooks.MarkObjectDirty(go);
                hooks.MarkHierarchyDirty(go);
                Assert.False(hooks.IsDirty(go));
                Assert.Equal("", hooks.GetAssetPath(go));
                Assert.Equal("", hooks.AssetPathToGUID("Assets/NonExistent.mat"));
                Assert.Equal("", hooks.GUIDToAssetPath("00000000000000000000000000000000"));
                Assert.False(hooks.TryGetGUIDAndLocalFileIdentifier(go, out var guid, out var fileId));
                Assert.Equal("", guid);
                Assert.Equal(0L, fileId);
                Assert.False(hooks.IsProSkin);
                Assert.NotNull(hooks.GetEditorSkin(0));
                Assert.True(hooks.RunsBehaviour(null));
                Assert.Equal("m_FieldName", hooks.NicifyVariableName("m_FieldName"));
                Assert.False(hooks.HasPackage("com.unity.render-pipelines.universal"));
                Assert.Empty(hooks.GetNativeFields(go));
                Assert.True(hooks.GetSpriteAtlasIncludeInBuild(null));
                Assert.Equal(1f, hooks.GetSpriteAtlasVariantScale(null));
                Assert.Equal(42, hooks.GetProjectSettingsInt("missing", 42));

                // SuppressSetterDirty scope must be balanced and idempotent on double dispose.
                int depthBefore = EditorHooks.SuppressSetterDirtyDepth;
                var scope = EditorHooks.BeginSuppressSetterDirty();
                Assert.Equal(depthBefore + 1, EditorHooks.SuppressSetterDirtyDepth);
                scope.Dispose();
                Assert.Equal(depthBefore, EditorHooks.SuppressSetterDirtyDepth);
                scope.Dispose();
                Assert.Equal(depthBefore, EditorHooks.SuppressSetterDirtyDepth);
            }
            finally
            {
                EditorHooks.Register(previous);
                Object.DestroyImmediate(go);
            }

            Assert.True(EditorHooks.IsEditorLoaded);
            Assert.Same(previous, EditorHooks.Current);
        }

        [Fact]
        public void RuntimeOperations_SucceedUnderStandaloneEditorHooks()
        {
            var previous = EditorHooks.Current;
            GameObject go = null;
            AnimationClip clip = null;
            Material mat = null;
            try
            {
                EditorHooks.ResetToStandalone();
                Assert.False(EditorHooks.IsEditorLoaded);

                go = new GameObject("StandaloneRuntimeObject");
                go.name = "StandaloneRenamed";
                Assert.Equal("StandaloneRenamed", go.name);

                clip = new AnimationClip { name = "StandaloneClip" };
                Assert.Equal("StandaloneClip", clip.name);

                mat = new Material(Shader.Find("Standard") ?? Shader.Find("Hidden/InternalErrorShader"));
                Assert.NotNull(mat);

                Assert.True(EditorSession.Runs(null));
                Assert.False(EditModeView.IsRenderingEditorCamera(null));
            }
            finally
            {
                EditorHooks.Register(previous);
                if (mat != null) Object.DestroyImmediate(mat);
                if (clip != null) Object.DestroyImmediate(clip);
                if (go != null) Object.DestroyImmediate(go);
            }
        }

        [Fact]
        public void CyclicAnimatorStateMachine_SyncsToDataWithoutStackOverflow()
        {
            var controller = new UnityEditor.Animations.AnimatorController();
            var sm = new UnityEditor.Animations.AnimatorStateMachine { name = "Cyclic" };
            var stateA = sm.AddState("A");
            var stateB = sm.AddState("B");
            stateA.AddTransition(stateB);
            stateB.AddTransition(stateA);
            stateA.AddTransition(stateA);

            // Force a fresh sync through both property getter (visited == null) and AddLayer.
            ControllerEdits.Next();
            var data = sm.StateMachineData;
            Assert.Equal(2, data.States.Count);
            Assert.Equal(2, data.States[0].Transitions.Count);
            Assert.Single(data.States[1].Transitions);

            controller.AddLayer(new UnityEditor.Animations.AnimatorControllerLayer { name = "Base", stateMachine = sm });
            Assert.NotNull(controller.Graph);
            Assert.Equal(2, controller.Graph.Layers[0].States.Count);

            Object.DestroyImmediate(controller);
            Object.DestroyImmediate(sm);
            Object.DestroyImmediate(stateA);
            Object.DestroyImmediate(stateB);
        }

        [Fact]
        public void AnimatorModelAdapters_ExtractsBothRuntimeTransitionTypes_WhenEditorLoaded()
        {
            var stateTransition = new RuntimeAnimatorStateTransition();
            var transition = new RuntimeAnimatorTransition();
            try
            {
                Assert.Same(stateTransition.Data, AnimatorModelAdapters.ExtractTransition(stateTransition));
                Assert.Same(transition.Data, AnimatorModelAdapters.ExtractTransition(transition));
            }
            finally
            {
                Object.DestroyImmediate(stateTransition);
                Object.DestroyImmediate(transition);
            }
        }

        [Fact]
        public void VfxResource_SetValueSheet_RejectsNonObjectSkinnedMeshRendererContainer()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);
            var res = new UnityEditor.VFX.VisualEffectResource();
            try
            {
                Assert.Throws<InvalidOperationException>(() =>
                    res.SetValueSheet(new UnityEditor.VFX.VFXExpressionValueContainerDesc[]
                    {
                        new UnityEditor.VFX.VFXExpressionValueContainerDesc<SkinnedMeshRenderer> { expressionIndex = 0, value = null },
                    }));
            }
            finally
            {
                Object.DestroyImmediate(res);
            }
        }
        [Fact]
        public void WriteBakedFile_SignatureUsesNullableMainFileIdDefaultingToNull()
        {
            var ifaceMethod = typeof(IEditorHooks).GetMethod(nameof(IEditorHooks.WriteBakedFile));
            Assert.NotNull(ifaceMethod);
            var ifaceParam = ifaceMethod.GetParameters()[2];
            Assert.Equal(typeof(long?), ifaceParam.ParameterType);
            Assert.True(ifaceParam.HasDefaultValue);
            Assert.Null(ifaceParam.DefaultValue);

            var editorImplMethod = EditorHooks.Current.GetType().GetMethod(nameof(IEditorHooks.WriteBakedFile));
            Assert.NotNull(editorImplMethod);
            var editorParam = editorImplMethod.GetParameters()[2];
            Assert.Equal(typeof(long?), editorParam.ParameterType);
            Assert.True(editorParam.HasDefaultValue);
            Assert.Null(editorParam.DefaultValue);

            // Standalone fallback accepts omitted (null), explicit null, and explicit file ID cleanly.
            Assert.Equal("", StandaloneEditorHooks.Instance.WriteBakedFile("Assets/Lightmap-0.exr", Array.Empty<byte>()));
            Assert.Equal("", StandaloneEditorHooks.Instance.WriteBakedFile("Assets/Lightmap-0.exr", Array.Empty<byte>(), null));
            Assert.Equal("", StandaloneEditorHooks.Instance.WriteBakedFile("Assets/LightingData.asset", Array.Empty<byte>(), 112000000L));
        }
    }
}

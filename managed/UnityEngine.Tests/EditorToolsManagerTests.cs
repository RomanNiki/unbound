#define UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.EditorTools;
using UnityEngine;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    [Collection(CollectibleContexts.Name)]
    public class EditorToolsManagerTests
    {
        static int StubHits(string member) =>
            Stubs.HitReport().FirstOrDefault(h => h.Key == member).Value;

        static readonly List<string> s_Events = new List<string>();

        sealed class VariantGroupA { }

        [EditorTool("Unit/Global A")]
        sealed class UnitGlobalToolA : EditorTool
        {
            public override void OnActivated() => s_Events.Add("A.OnActivated");
            public override void OnWillBeDeactivated() => s_Events.Add("A.OnWillBeDeactivated");
        }

        [EditorTool("Unit/Global B", null, null, 200, typeof(VariantGroupA), 10)]
        sealed class UnitGlobalToolB : EditorTool
        {
            public override bool gridSnapEnabled => true;
            public override void OnActivated() => s_Events.Add("B.OnActivated");
            public override void OnWillBeDeactivated() => s_Events.Add("B.OnWillBeDeactivated");
        }

        [EditorTool("Unit/Global B2", null, null, 200, typeof(VariantGroupA), 20)]
        sealed class UnitGlobalToolB2 : EditorTool
        {
            public override void OnActivated() => s_Events.Add("B2.OnActivated");
            public override void OnWillBeDeactivated() => s_Events.Add("B2.OnWillBeDeactivated");
        }

        [EditorTool("Unit/Ctx Move", null, typeof(UnitCustomContext))]
        sealed class UnitCtxMoveTool : EditorTool
        {
            public override void OnActivated() => s_Events.Add("CtxMove.OnActivated");
            public override void OnWillBeDeactivated() => s_Events.Add("CtxMove.OnWillBeDeactivated");
        }

        [EditorTool("Unit/Ctx Extra", null, typeof(UnitCustomContext))]
        sealed class UnitCtxExtraTool : EditorTool
        {
            public override void OnActivated() => s_Events.Add("CtxExtra.OnActivated");
            public override void OnWillBeDeactivated() => s_Events.Add("CtxExtra.OnWillBeDeactivated");
        }

        [EditorTool("Unit/Comp Tool", typeof(BoxCollider))]
        sealed class UnitComponentTool : EditorTool { }

        [EditorToolContext("Unit/Custom Ctx")]
        sealed class UnitCustomContext : EditorToolContext
        {
            public override void OnActivated() => s_Events.Add("Ctx.OnActivated");
            public override void OnWillBeDeactivated() => s_Events.Add("Ctx.OnWillBeDeactivated");
            protected override Type GetEditorToolType(Tool tool) => tool == Tool.Move ? typeof(UnitCtxMoveTool) : base.GetEditorToolType(tool);
            public override IEnumerable<Type> GetAdditionalToolTypes() { yield return typeof(UnitCtxExtraTool); }
        }

        [EditorToolContext("Unit/Null Move Ctx")]
        sealed class UnitNullMoveContext : EditorToolContext
        {
            protected override Type GetEditorToolType(Tool tool) => tool == Tool.Move ? null : base.GetEditorToolType(tool);
        }

        [EditorToolContext("Unit/All Null Ctx")]
        sealed class UnitAllNullContext : EditorToolContext
        {
            protected override Type GetEditorToolType(Tool tool) => null;
        }

        [EditorToolContext("Unit/Invalid Resolve Ctx")]
        sealed class UnitInvalidResolveContext : EditorToolContext
        {
            protected override Type GetEditorToolType(Tool tool)
            {
                if (tool == Tool.Move) return typeof(string);
                if (tool == Tool.Rotate) return typeof(EditorTool);
                return base.GetEditorToolType(tool);
            }
        }

        sealed class UnitReentrantTool : EditorTool
        {
            internal static bool FailOnActivate;
            internal static bool FailOnDeactivate;
            internal static Exception Caught;

            public override void OnActivated()
            {
                if (FailOnActivate)
                {
                    FailOnActivate = false;
                    try { ToolManager.SetActiveTool<UnitGlobalToolA>(); }
                    catch (Exception e) { Caught = e; }
                }
            }

            public override void OnWillBeDeactivated()
            {
                if (FailOnDeactivate)
                {
                    FailOnDeactivate = false;
                    try { ToolManager.SetActiveTool<UnitGlobalToolA>(); }
                    catch (Exception e) { Caught = e; }
                }
            }
        }

        sealed class UnitReentrantContext : EditorToolContext
        {
            internal static bool FailOnActivate;
            internal static bool FailOnDeactivate;
            internal static Exception Caught;

            public override void OnActivated()
            {
                if (FailOnActivate)
                {
                    FailOnActivate = false;
                    try { ToolManager.SetActiveContext<GameObjectToolContext>(); }
                    catch (Exception e) { Caught = e; }
                }
            }

            public override void OnWillBeDeactivated()
            {
                if (FailOnDeactivate)
                {
                    FailOnDeactivate = false;
                    try { ToolManager.SetActiveContext<GameObjectToolContext>(); }
                    catch (Exception e) { Caught = e; }
                }
            }
        }

        sealed class UnitUnattributedToolContext : EditorToolContext { }

        sealed class Sculpt : EditorTool { }
        sealed class myTool : EditorTool { }
        sealed class brush : EditorTool { }

        sealed class UnitNonSceneWindow : EditorWindow { }

        sealed class UnitOnEnableCaptureTool : EditorTool
        {
            internal Object SeenTarget;
            internal Object[] SeenTargets;

            void OnEnable()
            {
                SeenTarget = target;
                SeenTargets = targets?.ToArray();
            }
        }

        [AttributeUsage(AttributeTargets.Class, Inherited = true)]
        sealed class UnitInheritedToolAttr : ToolAttribute
        {
            public UnitInheritedToolAttr(string name, Type target) : base(name, target) { }
        }

        [UnitInheritedToolAttr("BaseInherited", typeof(BoxCollider))]
        class UnitBaseInheritedTool : EditorTool { }

        sealed class UnitDerivedNoDirectAttrTool : UnitBaseInheritedTool { }

        sealed class CapturingLogHandler : ILogHandler
        {
            public readonly List<(LogType Type, string Message)> Entries = new List<(LogType, string)>();
            public void LogFormat(LogType logType, Object context, string format, params object[] args) =>
                Entries.Add((logType, args == null || args.Length == 0 ? format : string.Format(format, args)));
            public void LogException(Exception exception, Object context) =>
                Entries.Add((LogType.Exception, exception.ToString()));
        }

        [Fact]
        public void AttributesAndBaseToolContextMatchUnity6000()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);

            Assert.Equal(1000, ToolAttribute.defaultPriority);

            var a1 = new EditorToolAttribute("Tool1");
            Assert.Equal(("Tool1", (Type)null, (Type)null, 1000, (Type)null, 1000),
                (a1.displayName, a1.targetType, a1.targetContext, a1.toolPriority, a1.variantGroup, a1.variantPriority));

            var a6 = new EditorToolAttribute("Tool6", typeof(Transform), typeof(UnitCustomContext), 50, typeof(VariantGroupA), 25);
            Assert.Equal(("Tool6", typeof(Transform), typeof(UnitCustomContext), 50, typeof(VariantGroupA), 25),
                (a6.displayName, a6.targetType, a6.targetContext, a6.toolPriority, a6.variantGroup, a6.variantPriority));

            var badCtxEx = Assert.Throws<ArgumentException>(() => new EditorToolAttribute("Bad", null, typeof(string)));
            Assert.Equal("editorToolContext", badCtxEx.ParamName);

            var cDef = new EditorToolContextAttribute();
            Assert.Equal(("", (Type)null, (Type)null, 1000, (Type)null, 1000),
                (cDef.displayName, cDef.targetType, cDef.targetContext, cDef.toolPriority, cDef.variantGroup, cDef.variantPriority));

            var origSel = Selection.objects;
            var go1 = new GameObject("ToolSel1");
            var go2 = new GameObject("ToolSel2");
            var tool = ScriptableObject.CreateInstance<UnitGlobalToolA>();
            var ctx = ScriptableObject.CreateInstance<UnitUnattributedToolContext>();
            var invalidCtx = ScriptableObject.CreateInstance<UnitInvalidResolveContext>();
            try
            {
                Selection.objects = new Object[] { go1, go2 };
                Selection.activeObject = go1;

                Assert.Null(tool.toolbarIcon);
                Assert.False(tool.gridSnapEnabled);
                Assert.True(tool.IsAvailable());
                Assert.Same(go1, tool.target);
                Assert.Equal(2, tool.targets.Count());

                ((IEditor)tool).SetTarget(go2);
                ((IEditor)tool).SetTargets(new Object[] { go2 });
                Assert.Same(go2, tool.target);
                Assert.Single(tool.targets);

                ((IEditor)tool).SetTargets(Array.Empty<Object>());
                Assert.Equal(2, tool.targets.Count());

                Assert.Equal(typeof(NoneTool), ctx.ResolveTool(Tool.None));
                Assert.Equal(typeof(ViewModeTool), ctx.ResolveTool(Tool.View));
                Assert.Null(ctx.ResolveTool(Tool.Custom));
                Assert.Equal(typeof(MoveTool), ctx.ResolveTool(Tool.Move));
                Assert.Equal(typeof(RotateTool), ctx.ResolveTool(Tool.Rotate));
                Assert.Equal(typeof(ScaleTool), ctx.ResolveTool(Tool.Scale));
                Assert.Equal(typeof(RectTool), ctx.ResolveTool(Tool.Rect));
                Assert.Equal(typeof(TransformTool), ctx.ResolveTool(Tool.Transform));
                Assert.Empty(ctx.GetAdditionalToolTypes());

                // Built-in tool toolbar icons & gridSnapEnabled match Unity 6000.0.71f1.
                Assert.Same(GUIContent.none, EditorToolManager.GetSingleton<NoneTool>().toolbarIcon);
                Assert.Same(GUIContent.none, EditorToolManager.GetSingleton<ViewModeTool>().toolbarIcon);
                Assert.Equal("Move Tool", EditorToolManager.GetSingleton<MoveTool>().toolbarIcon.text);
                Assert.Equal("Rotate Tool", EditorToolManager.GetSingleton<RotateTool>().toolbarIcon.text);
                Assert.Equal("Scale Tool", EditorToolManager.GetSingleton<ScaleTool>().toolbarIcon.text);
                Assert.Equal("Rect Tool", EditorToolManager.GetSingleton<RectTool>().toolbarIcon.text);
                Assert.Equal("Transform Tool", EditorToolManager.GetSingleton<TransformTool>().toolbarIcon.text);

                // ResolveTool invalid types log errors (P3 #10: verify via Debug.unityLogger.logHandler capture).
                var origHandler = Debug.unityLogger.logHandler;
                var capture = new CapturingLogHandler();
                Debug.unityLogger.logHandler = capture;
                try
                {
                    Assert.Null(invalidCtx.ResolveTool(Tool.Move));
                    Assert.Null(invalidCtx.ResolveTool(Tool.Rotate));
                }
                finally
                {
                    Debug.unityLogger.logHandler = origHandler;
                }
                Assert.Equal(2, capture.Entries.Count(e => e.Type == LogType.Error && e.Message.Contains("invalid EditorTool type")));

                // P3 #9: ToolAttribute lookup uses inherit: false matching Unity 6000.0.
                Assert.True(EditorToolUtility.IsComponentEditor(typeof(UnitBaseInheritedTool)));
                Assert.False(EditorToolUtility.IsComponentEditor(typeof(UnitDerivedNoDirectAttrTool)));
                Assert.Equal("BaseInherited", EditorToolUtility.GetToolMenuPath(typeof(UnitBaseInheritedTool)));
                Assert.Equal("Unit Derived No Direct Attr Tool", EditorToolUtility.GetToolMenuPath(typeof(UnitDerivedNoDirectAttrTool)));
                Assert.Equal(typeof(NullTargetKey), new EditorTypeAssociation(typeof(UnitDerivedNoDirectAttrTool), typeof(ToolAttribute)).targetBehaviour);

                // P2 #3: EditorToolUtility.GetIcon uses Unity's OverlayUtilities.GetSignificantLettersForIcon rule.
                Assert.Equal("Sc", EditorToolUtility.GetIcon(typeof(Sculpt), true).text);
                Assert.Equal("To", EditorToolUtility.GetIcon(typeof(myTool), true).text);
                Assert.Equal("br", EditorToolUtility.GetIcon(typeof(brush), true).text);
                Assert.Equal("UG", EditorToolUtility.GetIcon(typeof(UnitGlobalToolA), true).text);
                var goIcon = EditorToolUtility.GetIcon(typeof(GameObjectToolContext), true);
                Assert.Equal("Game Object", goIcon.tooltip);
                Assert.NotNull(goIcon.image);
                Assert.Equal("Move Tool", EditorToolUtility.GetToolbarIcon(EditorToolManager.GetSingleton<MoveTool>()).text);
                Assert.Equal("ET", EditorToolUtility.GetToolbarIcon<EditorTool>(null).text);

                // P2 #5: ComponentEditor.InstantiateEditor sets targets/target BEFORE OnEnable runs.
                var boxGo = new GameObject("CompEditorBox");
                var box = boxGo.AddComponent<BoxCollider>();
                var boxInspector = Editor.CreateEditor(box);
                try
                {
                    Selection.activeObject = go1;
                    Selection.objects = new Object[] { go1 };
                    var assoc = new EditorTypeAssociation(typeof(UnitOnEnableCaptureTool), typeof(EditorToolAttribute));
                    var compEd = new ComponentEditor(assoc, ActiveEditorTracker.sharedTracker, boxInspector);
                    var created = (UnitOnEnableCaptureTool)compEd.InstantiateEditor();
                    try
                    {
                        Assert.Same(box, created.SeenTarget);
                        Assert.Single(created.SeenTargets);
                        Assert.Same(box, created.SeenTargets[0]);
                    }
                    finally
                    {
                        Object.DestroyImmediate(created);
                    }
                }
                finally
                {
                    Object.DestroyImmediate(boxInspector);
                    Object.DestroyImmediate(boxGo);
                }
            }
            finally
            {
                Selection.objects = origSel;
                Object.DestroyImmediate(tool);
                Object.DestroyImmediate(ctx);
                Object.DestroyImmediate(invalidCtx);
                Object.DestroyImmediate(go1);
                Object.DestroyImmediate(go2);
            }
        }

        [Fact]
        public void ToolManagerContextSwitchingEventsAndSnapMatchUnity6000()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);

            var origTool = Tools.current;
            var origCtx = ToolManager.activeContextType;
            var lastCustomField = typeof(EditorToolManager).GetField("m_LastCustomTool", BindingFlags.Instance | BindingFlags.NonPublic);
            var origLastCustom = lastCustomField.GetValue(EditorToolManager.instance);
            var origPivot = Tools.pivotRotation;
            var origSnap = EditorSnapSettings.snapEnabled;
            var origGrid = EditorSnapSettings.gridSnapEnabled;

            Action onToolChanging = () => s_Events.Add("TM.toolChanging");
            Action onToolChanged = () => s_Events.Add("TM.toolChanged");
            Action onCtxChanging = () => s_Events.Add("TM.ctxChanging");
            Action onCtxChanged = () => s_Events.Add("TM.ctxChanged");
#pragma warning disable 618
            Action onOldChanging = () => s_Events.Add("Old.toolChanging");
            Action onOldChanged = () => s_Events.Add("Old.toolChanged");
#pragma warning restore 618

            ToolManager.activeToolChanging += onToolChanging;
            ToolManager.activeToolChanged += onToolChanged;
            ToolManager.activeContextChanging += onCtxChanging;
            ToolManager.activeContextChanged += onCtxChanged;
#pragma warning disable 618
            UnityEditor.EditorTools.EditorTools.activeToolChanging += onOldChanging;
            UnityEditor.EditorTools.EditorTools.activeToolChanged += onOldChanged;
#pragma warning restore 618

            try
            {
                ToolManager.SetActiveContext<GameObjectToolContext>();
                Tools.current = Tool.Move;
                s_Events.Clear();

                ToolManager.SetActiveTool<UnitGlobalToolA>();
                Assert.Equal("TM.toolChanging,Old.toolChanging,A.OnActivated,TM.toolChanged,Old.toolChanged", string.Join(",", s_Events));
                Assert.Equal(Tool.Custom, Tools.current);
                Assert.Equal(typeof(UnitGlobalToolA), ToolManager.activeToolType);
                Assert.True(ToolManager.IsActiveTool(EditorToolManager.GetActiveTool()));

                s_Events.Clear();
                ToolManager.SetActiveTool<UnitGlobalToolA>();
                Assert.Empty(s_Events);

                s_Events.Clear();
                ToolManager.SetActiveTool(typeof(UnitGlobalToolB));
                Assert.Equal("TM.toolChanging,Old.toolChanging,A.OnWillBeDeactivated,B.OnActivated,TM.toolChanged,Old.toolChanged", string.Join(",", s_Events));

                // Custom tool gridSnapEnabled drives EditorSnapSettings.activeToolGridSnapEnabled / gridSnapActive.
                EditorSnapSettings.snapEnabled = true;
                EditorSnapSettings.gridSnapEnabled = true;
                Tools.pivotRotation = PivotRotation.Local;
                Assert.True(EditorSnapSettings.activeToolGridSnapEnabled);
                Assert.True(EditorSnapSettings.gridSnapActive);

                ToolManager.SetActiveTool<UnitGlobalToolA>();
                Assert.False(EditorSnapSettings.activeToolGridSnapEnabled);
                Assert.False(EditorSnapSettings.gridSnapActive);

                // RestorePreviousTool / RestorePreviousPersistentTool / variant group / obsolete EditorTools.
                Tools.current = Tool.Move;
                ToolManager.SetActiveTool<UnitGlobalToolA>();
                ToolManager.SetActiveTool<UnitGlobalToolB>();
                ToolManager.RestorePreviousTool();
                Assert.Equal(typeof(UnitGlobalToolA), ToolManager.activeToolType);
                ToolManager.RestorePreviousPersistentTool();
                Assert.Equal(typeof(MoveTool), ToolManager.activeToolType);

                Tools.current = Tool.Custom;
                Assert.Equal(typeof(UnitGlobalToolA), ToolManager.activeToolType);

                Tools.current = Tool.Scale;
                ToolManager.SetActiveTool<UnitGlobalToolB>();
                ToolManager.SetActiveTool<UnitGlobalToolB2>();
                ToolManager.RestorePreviousTool();
                Assert.Equal(typeof(ScaleTool), ToolManager.activeToolType);

#pragma warning disable 618
                Tools.current = Tool.Rotate;
                UnityEditor.EditorTools.EditorTools.SetActiveTool<UnitGlobalToolA>();
                UnityEditor.EditorTools.EditorTools.SetActiveTool<UnitGlobalToolB>();
                UnityEditor.EditorTools.EditorTools.RestorePreviousPersistentTool();
                Assert.Equal(typeof(UnitGlobalToolA), UnityEditor.EditorTools.EditorTools.activeToolType);
                UnityEditor.EditorTools.EditorTools.RestorePreviousTool();
                Assert.Equal(typeof(UnitGlobalToolB), UnityEditor.EditorTools.EditorTools.activeToolType);
#pragma warning restore 618

                // Validation & null tool -> NoneTool.
                ToolManager.SetActiveTool((EditorTool)null);
                Assert.Equal(Tool.None, Tools.current);
                Assert.Equal(typeof(NoneTool), ToolManager.activeToolType);
                Assert.Throws<ArgumentException>(() => ToolManager.SetActiveTool(typeof(EditorTool)));
                Assert.Throws<ArgumentException>(() => ToolManager.SetActiveTool(typeof(string)));
                Assert.Throws<ArgumentException>(() => ToolManager.SetActiveTool((Type)null));
                Assert.Throws<InvalidOperationException>(() => ToolManager.SetActiveTool(typeof(UnitComponentTool)));

                // Reentrancy guards pop cleanly.
                Tools.current = Tool.Move;
                UnitReentrantTool.FailOnActivate = true;
                UnitReentrantTool.Caught = null;
                ToolManager.SetActiveTool<UnitReentrantTool>();
                Assert.IsType<InvalidOperationException>(UnitReentrantTool.Caught);
                UnitReentrantTool.FailOnDeactivate = true;
                UnitReentrantTool.Caught = null;
                ToolManager.SetActiveTool<UnitGlobalToolA>();
                Assert.IsType<InvalidOperationException>(UnitReentrantTool.Caught);
                Assert.Equal(typeof(UnitGlobalToolA), ToolManager.activeToolType);

                // Context switching & additional tool fallback.
                Tools.current = Tool.Move;
                s_Events.Clear();
                ToolManager.SetActiveContext<UnitCustomContext>();
                Assert.Equal("TM.ctxChanging,Ctx.OnActivated,TM.toolChanging,Old.toolChanging,CtxMove.OnActivated,TM.toolChanged,Old.toolChanged,TM.ctxChanged",
                    string.Join(",", s_Events));
                Assert.Equal(typeof(UnitCtxMoveTool), ToolManager.activeToolType);
                Assert.Equal(Tool.Move, Tools.current);
                Assert.True(ToolManager.IsActiveContext(EditorToolManager.activeToolContext));

                // Additional tool from UnitCustomContext stays active in batch when additionalContextToolTypesCache is empty (measured in Unity 6000.0.71f1),
                // and reverts to MoveTool when additionalContextToolTypesCache contains it.
                ToolManager.SetActiveTool<UnitCtxExtraTool>();
                Assert.Equal(typeof(UnitCtxExtraTool), ToolManager.activeToolType);
                ToolManager.SetActiveContext(null);
                Assert.Equal(typeof(GameObjectToolContext), ToolManager.activeContextType);
                Assert.Equal(typeof(UnitCtxExtraTool), ToolManager.activeToolType);

                ToolManager.SetActiveContext<UnitCustomContext>();
                Tools.current = Tool.Move;
                EditorToolManager.additionalContextToolTypesCache = new[] { typeof(UnitCtxExtraTool) };
                try
                {
                    ToolManager.SetActiveTool<UnitCtxExtraTool>();
                    ToolManager.SetActiveContext(null);
                    Assert.Equal(typeof(GameObjectToolContext), ToolManager.activeContextType);
                    Assert.Equal(typeof(MoveTool), ToolManager.activeToolType);
                }
                finally
                {
                    EditorToolManager.additionalContextToolTypesCache = Enumerable.Empty<Type>();
                }

                // P1 #1: GameObjectToolContext is registered with [EditorToolContext, Icon("GameObject Icon")].
                Assert.Contains(EditorToolUtility.availableGlobalToolContexts, a => a.editor == typeof(GameObjectToolContext));
                Assert.True(EditorToolUtility.toolContextsInProject >= 1);
                ToolManager.SetActiveContext<UnitCustomContext>();
                ToolManager.ExitToolContext();
                Assert.Equal(typeof(GameObjectToolContext), ToolManager.activeContextType);

                // P1 #2: ToolShortcutContext.active depends on focusedWindow (SceneView/SceneHierarchyWindow only).
                var focusedField = typeof(EditorWindow).GetField("s_Focused", BindingFlags.Static | BindingFlags.NonPublic);
                var origFocused = focusedField.GetValue(null);
                var nonSceneWin = ScriptableObject.CreateInstance<UnitNonSceneWindow>();
                var sceneView = ScriptableObject.CreateInstance<SceneView>();
                try
                {
                    var shortcutCtx = new ToolShortcutContext();
                    focusedField.SetValue(null, null);
                    Assert.False(shortcutCtx.active);
                    focusedField.SetValue(null, nonSceneWin);
                    Assert.False(shortcutCtx.active);
                    focusedField.SetValue(null, sceneView);
                    Assert.True(shortcutCtx.active);
                }
                finally
                {
                    focusedField.SetValue(null, origFocused);
                    Object.DestroyImmediate(nonSceneWin);
                    Object.DestroyImmediate(sceneView);
                }

                // P2 #6: ActiveEditorTracker.fallbackTracker on 6000.0.
                Assert.NotNull(ActiveEditorTracker.fallbackTracker);

                // Null-move & all-null context fallbacks.
                Tools.current = Tool.Move;
                ToolManager.SetActiveContext<UnitNullMoveContext>();
                Assert.Equal(typeof(RotateTool), ToolManager.activeToolType);
                ToolManager.SetActiveContext<UnitAllNullContext>();
                Assert.Equal(typeof(NoneTool), ToolManager.activeToolType);

                var badCtx = Assert.Throws<ArgumentException>(() => ToolManager.SetActiveContext(typeof(string)));
                Assert.Equal("context", badCtx.ParamName);

                ToolManager.SetActiveContext<GameObjectToolContext>();
                UnitReentrantContext.FailOnActivate = true;
                UnitReentrantContext.Caught = null;
                ToolManager.SetActiveContext<UnitReentrantContext>();
                Assert.IsType<InvalidOperationException>(UnitReentrantContext.Caught);
                UnitReentrantContext.FailOnDeactivate = true;
                UnitReentrantContext.Caught = null;
                ToolManager.SetActiveContext<GameObjectToolContext>();
                Assert.IsType<InvalidOperationException>(UnitReentrantContext.Caught);
                Assert.Equal(typeof(GameObjectToolContext), ToolManager.activeContextType);

                // Internal helpers: SanitizeToolPath, GetToolMenuPath, ToolVariantPrefs serialization, TryPopToolState, GetAvailableTools.
                Assert.Equal("Foo/Bar", EditorToolUtility.SanitizeToolPath("  Foo/Bar///  "));
                Assert.Equal("Line1 Line2", EditorToolUtility.SanitizeToolPath("Line1\nLine2"));
                Assert.Equal("Unit Unattributed", EditorToolUtility.GetToolMenuPath(typeof(UnitUnattributedToolContext)));

                // P2 #7: ToolVariantPrefs serialization round-trip into a fresh instance (non-tautological).
                var prefs = new ToolVariantPrefs();
                prefs.SetPreferredVariant(typeof(VariantGroupA), typeof(UnitGlobalToolB2));
                prefs.OnBeforeSerialize();
                var freshPrefs = new ToolVariantPrefs();
                var keysF = typeof(ToolVariantPrefs).GetField("m_Keys", BindingFlags.Instance | BindingFlags.NonPublic);
                var valsF = typeof(ToolVariantPrefs).GetField("m_Values", BindingFlags.Instance | BindingFlags.NonPublic);
                keysF.SetValue(freshPrefs, keysF.GetValue(prefs));
                valsF.SetValue(freshPrefs, valsF.GetValue(prefs));
                Assert.Null(freshPrefs.GetPreferredVariant(typeof(VariantGroupA)));
                freshPrefs.OnAfterDeserialize();
                Assert.Equal(typeof(UnitGlobalToolB2), freshPrefs.GetPreferredVariant(typeof(VariantGroupA)));

                Tools.current = Tool.Move;
                Assert.False(EditorToolManager.TryPopToolState());
                ToolManager.SetActiveTool<UnitGlobalToolA>();
                Assert.True(EditorToolManager.TryPopToolState());
                Assert.Equal(typeof(MoveTool), ToolManager.activeToolType);

                var available = new List<ToolEntry>();
                EditorToolManager.GetAvailableTools(available);
                Assert.True(available.Count >= 6);
                Assert.Equal(available.Count, EditorToolManager.OrderAvailableTools(available).Count);

                ToolManager.RefreshAvailableTools();
            }
            finally
            {
                ToolManager.activeToolChanging -= onToolChanging;
                ToolManager.activeToolChanged -= onToolChanged;
                ToolManager.activeContextChanging -= onCtxChanging;
                ToolManager.activeContextChanged -= onCtxChanged;
#pragma warning disable 618
                UnityEditor.EditorTools.EditorTools.activeToolChanging -= onOldChanging;
                UnityEditor.EditorTools.EditorTools.activeToolChanged -= onOldChanged;
#pragma warning restore 618
                ToolManager.SetActiveContext(origCtx);
                Tools.current = origTool;
                lastCustomField.SetValue(EditorToolManager.instance, origLastCustom);
                Tools.pivotRotation = origPivot;
                EditorSnapSettings.snapEnabled = origSnap;
                EditorSnapSettings.gridSnapEnabled = origGrid;
            }
        }

        [Fact]
        public void LocalizationAttributeAndL10nInternalsAndDomainReloadWork()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);

            Assert.Null(new LocalizationAttribute().locGroupName);
            Assert.Equal("CustomGroup", new LocalizationAttribute("CustomGroup").locGroupName);
            Assert.Null(L10n.GetGroupName(null));
            Assert.Null(L10n.GetGroupName(typeof(string).Assembly));
            Assert.Equal("Hello", L10n.Tr("Hello", (object)null));
            Assert.Equal("Hello", L10n.Tr("Hello", new object()));
            Assert.Equal("World", L10n.Tr("World", typeof(string).Assembly));
            Assert.Null(L10n.Tr((string)null, typeof(string).Assembly));
            L10n.ClearCache();

            // P2 #8: exercise L10n.Tr(string, Assembly) cache population & L10n.ClearCache() when enableEditorLocalization == true.
            var prevEnableLoc = LocalizationDatabase.enableEditorLocalization;
            var cacheField = typeof(L10n).GetField("s_LocalizedStringCache", BindingFlags.Static | BindingFlags.NonPublic);
            try
            {
                LocalizationDatabase.enableEditorLocalization = true;
                L10n.ClearCache();
                var cacheObj = (System.Collections.IDictionary)cacheField.GetValue(null);
                Assert.Empty(cacheObj);
                Assert.Null(L10n.Tr((string)null, typeof(string).Assembly));
                Assert.Equal(string.Empty, L10n.Tr(string.Empty, typeof(string).Assembly));
                Assert.Equal("CachedHello", L10n.Tr("CachedHello", new object()));
                Assert.Equal("CachedWorld", L10n.Tr("CachedWorld", typeof(string).Assembly));
                Assert.Equal("CachedWorld", L10n.Tr("CachedWorld", typeof(string).Assembly));
                Assert.True(cacheObj.Count >= 2);
                L10n.ClearCache();
                Assert.Empty(cacheObj);
            }
            finally
            {
                LocalizationDatabase.enableEditorLocalization = prevEnableLoc;
            }

            // P2 #4: fresh EditorToolManager OnEnable initializes activeToolContext and fires activeContextChanged.
            var singletonField = typeof(ScriptableSingleton<EditorToolManager>).GetField("s_Instance", BindingFlags.Static | BindingFlags.NonPublic);
            var createdField = typeof(EditorToolManager).GetField("s_CreatedInstance", BindingFlags.Static | BindingFlags.NonPublic);
            var savedSingleton = singletonField.GetValue(null);
            var savedCreated = createdField.GetValue(null);
            int freshCtxChanged = 0;
            Action onFreshCtxChanged = () => freshCtxChanged++;
            EditorToolManager tempMgr = null;
            try
            {
                singletonField.SetValue(null, null);
                createdField.SetValue(null, null);
                ToolManager.activeContextChanged += onFreshCtxChanged;
                _ = ToolManager.activeToolType;
                tempMgr = (EditorToolManager)singletonField.GetValue(null);
                Assert.Equal(1, freshCtxChanged);
            }
            finally
            {
                ToolManager.activeContextChanged -= onFreshCtxChanged;
                if (tempMgr != null) Object.DestroyImmediate(tempMgr);
                singletonField.SetValue(null, savedSingleton);
                createdField.SetValue(null, savedCreated);
            }

            // Domain reload evicts collectible EditorTool/EditorToolContext singletons, delegates, caches, and L10n group cache.
            var prevProject = ProjectInfo.ProjectPath;
            var prevUnbound = ProjectInfo.UnboundDirectoryPath;
            var prevFilter = GameDomain.ImageFilter;
            var prevTool = Tools.current;
            var prevCtx = ToolManager.activeContextType;
            var project = Path.Combine(Path.GetTempPath(), "unbound-editortools-reload-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(Path.Combine(project, "Assets"));
                ProjectInfo.ProjectPath = project;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(project, ProjectInfo.UnboundFolder);
                GameDomain.ImageFilter = null;

                var asmName = "EditorToolsReloadTestAsm_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                var dllPath = EmitAssembly(project, asmName, @"
using System;
using UnityEditor;
using UnityEditor.EditorTools;
[assembly: Localization(""DomainLocGroup"")]
[EditorTool(""Domain/Tool"")]
public sealed class DomainReloadCustomTool : EditorTool
{
    public static void OnChanged() { }
    public static void OnMgrChanged(EditorTool a, EditorTool b) { }
    public static void Subscribe()
    {
        ToolManager.activeContextChanging += OnChanged;
#pragma warning disable 618
        EditorTools.activeToolChanged += OnChanged;
#pragma warning restore 618
        var mgrType = typeof(ToolManager).Assembly.GetType(""UnityEditor.EditorTools.EditorToolManager"");
        var ev = mgrType.GetEvent(""activeToolChanged"", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        ev.AddMethod.Invoke(null, new object[] { (Action<EditorTool, EditorTool>)OnMgrChanged });
    }
}
[EditorToolContext(""Domain/Ctx"")]
public sealed class DomainReloadCustomContext : EditorToolContext { }
");
                var gameAsm = new GameAssembly
                {
                    Name = asmName,
                    Dll = dllPath,
                    SourcePath = "Assets/Editor/DomainTools.cs",
                    Editor = true,
                    Sources = new[] { "Assets/Editor/DomainTools.cs" },
                };
                GameDomain.Load(new List<GameAssembly> { gameAsm }, facadeDir: null, collectible: true);
                ActivateDomainTools(asmName);

                bool collected = EditStartupDomainReload.Reload();
                Assert.True(collected);
                Assert.Equal(typeof(GameObjectToolContext), ToolManager.activeContextType);
                Assert.Equal(Tool.Move, Tools.current);
            }
            finally
            {
                ToolManager.SetActiveContext(prevCtx);
                Tools.current = prevTool;
                GameDomain.ImageFilter = prevFilter;
                ProjectInfo.ProjectPath = prevProject;
                ProjectInfo.UnboundDirectoryPath = prevUnbound;
                try { Directory.Delete(project, true); } catch { }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void ActivateDomainTools(string asmName)
        {
            var asm = GameDomain.Find(asmName);
            Assert.NotNull(asm);
            Assert.Equal("DomainLocGroup", L10n.GetGroupName(asm));
            Assert.Equal("Hi", L10n.Tr("Hi", asm));
            var toolType = asm.GetType("DomainReloadCustomTool");
            var ctxType = asm.GetType("DomainReloadCustomContext");
            toolType.GetMethod("Subscribe").Invoke(null, null);

            // P1 #1: with 1 custom [EditorToolContext] in GameDomain + built-in GameObjectToolContext,
            // toolContextsInProject == 2 and CycleToolContexts() switches to it and back.
            EditorToolUtility.ClearDomainCaches();
            Assert.Equal(2, EditorToolUtility.toolContextsInProject);
            ToolManager.SetActiveContext<GameObjectToolContext>();
            ToolManager.CycleToolContexts();
            Assert.Equal(ctxType, ToolManager.activeContextType);
            ToolManager.CycleToolContexts();
            Assert.Equal(typeof(GameObjectToolContext), ToolManager.activeContextType);
            ToolManager.CycleToolContexts();
            Assert.Equal(ctxType, ToolManager.activeContextType);
            ToolManager.ExitToolContext();
            Assert.Equal(typeof(GameObjectToolContext), ToolManager.activeContextType);

            ToolManager.SetActiveContext(ctxType);
            ToolManager.SetActiveTool(toolType);
            Assert.Equal(toolType, ToolManager.activeToolType);
            Assert.Equal(ctxType, ToolManager.activeContextType);
        }

        static string EmitAssembly(string dir, string asmName, string source)
        {
            var refs = new List<MetadataReference>
            {
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(Enumerable).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(UnityEngine.Object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(UnityEditor.Editor).Assembly.Location),
                MetadataReference.CreateFromFile(Assembly.Load("System.Runtime").Location),
            };
            var comp = CSharpCompilation.Create(
                asmName,
                new[] { CSharpSyntaxTree.ParseText(source) },
                refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            var dllPath = Path.Combine(dir, asmName + ".dll");
            var res = comp.Emit(dllPath);
            Assert.True(res.Success, string.Join("\n", res.Diagnostics));
            return dllPath;
        }

        [Fact]
        public void UnmeasuredReleaseFamilyReportsNotImplemented()
        {
            using var release = TestRelease.Pin(TestRelease.Unmeasured);

            Stubs.Forget("UnityEditor.EditorTools.ToolAttribute.ctor");
            Stubs.Forget("UnityEditor.EditorTools.EditorToolAttribute.ctor");
            Stubs.Forget("UnityEditor.EditorTools.EditorToolContextAttribute.ctor");
            Stubs.Forget("UnityEditor.EditorTools.ToolManager.SetActiveTool");
            Stubs.Forget("UnityEditor.EditorTools.ToolManager.SetActiveContext");
            Stubs.Forget("UnityEditor.EditorTools.ToolManager.RestorePreviousTool");
            Stubs.Forget("UnityEditor.EditorTools.EditorTools.SetActiveTool");
            Stubs.Forget("UnityEditor.LocalizationAttribute.ctor");
            Stubs.Forget("UnityEditor.L10n.GetGroupName");
            Stubs.Forget("UnityEditor.L10n.Tr");
            Stubs.Forget("UnityEditor.L10n.ClearCache");
            Stubs.Forget("UnityEditor.NoneTool.toolbarIcon");
            Stubs.Forget("UnityEditor.MoveTool.toolbarIcon");
            Stubs.Forget("UnityEditor.MoveTool.gridSnapEnabled");
            Stubs.Forget("UnityEditor.ActiveEditorTracker.fallbackTracker");
            Stubs.Forget("UnityEditor.ActiveEditorTracker.editorTrackerRebuilt");
            Stubs.Forget("UnityEditor.EditorTools.ToolShortcutContext.active");

            _ = new EditorToolAttribute("Unm");
            _ = new EditorToolContextAttribute("Unm");
            ToolManager.SetActiveTool<UnitGlobalToolA>();
            ToolManager.SetActiveContext<UnitCustomContext>();
            ToolManager.RestorePreviousTool();
#pragma warning disable 618
            UnityEditor.EditorTools.EditorTools.SetActiveTool<UnitGlobalToolA>();
#pragma warning restore 618
            _ = new LocalizationAttribute("Unm");
            Assert.Null(L10n.GetGroupName(typeof(string).Assembly));
            Assert.Null(L10n.Tr("x", (object)null));
            L10n.ClearCache();
            Assert.Null(ActiveEditorTracker.fallbackTracker);
            Action dummyRebuilt = () => { };
            ActiveEditorTracker.editorTrackerRebuilt += dummyRebuilt;
            ActiveEditorTracker.editorTrackerRebuilt -= dummyRebuilt;
            Assert.False(new ToolShortcutContext().active);

            // P2 #4: unmeasured EditorToolManager OnEnable does not subscribe to Selection.selectedObjectWasDestroyed.
            var selDestField = typeof(Selection).GetField("s_SelectedObjectWasDestroyed", BindingFlags.Static | BindingFlags.NonPublic);
            int beforeSubCount = ((Delegate)selDestField.GetValue(null))?.GetInvocationList().Length ?? 0;
            var unmMgr = ScriptableObject.CreateInstance<EditorToolManager>();
            try
            {
                int afterSubCount = ((Delegate)selDestField.GetValue(null))?.GetInvocationList().Length ?? 0;
                Assert.Equal(beforeSubCount, afterSubCount);
            }
            finally
            {
                Object.DestroyImmediate(unmMgr);
            }

            var noneTool = ScriptableObject.CreateInstance<NoneTool>();
            var moveTool = ScriptableObject.CreateInstance<MoveTool>();
            try
            {
                Assert.Null(noneTool.toolbarIcon);
                Assert.Null(moveTool.toolbarIcon);
                Assert.False(moveTool.gridSnapEnabled);
            }
            finally
            {
                Object.DestroyImmediate(noneTool);
                Object.DestroyImmediate(moveTool);
            }

            Assert.True(StubHits("UnityEditor.EditorTools.ToolAttribute.ctor") > 0);
            Assert.True(StubHits("UnityEditor.EditorTools.EditorToolAttribute.ctor") > 0);
            Assert.True(StubHits("UnityEditor.EditorTools.EditorToolContextAttribute.ctor") > 0);
            Assert.True(StubHits("UnityEditor.EditorTools.ToolManager.SetActiveTool") > 0);
            Assert.True(StubHits("UnityEditor.EditorTools.ToolManager.SetActiveContext") > 0);
            Assert.True(StubHits("UnityEditor.EditorTools.ToolManager.RestorePreviousTool") > 0);
            Assert.True(StubHits("UnityEditor.EditorTools.EditorTools.SetActiveTool") > 0);
            Assert.True(StubHits("UnityEditor.LocalizationAttribute.ctor") > 0);
            Assert.True(StubHits("UnityEditor.L10n.GetGroupName") > 0);
            Assert.True(StubHits("UnityEditor.L10n.Tr") > 0);
            Assert.True(StubHits("UnityEditor.L10n.ClearCache") > 0);
            Assert.True(StubHits("UnityEditor.NoneTool.toolbarIcon") > 0);
            Assert.True(StubHits("UnityEditor.MoveTool.toolbarIcon") > 0);
            Assert.True(StubHits("UnityEditor.MoveTool.gridSnapEnabled") > 0);
            Assert.True(StubHits("UnityEditor.ActiveEditorTracker.fallbackTracker") > 0);
            Assert.True(StubHits("UnityEditor.ActiveEditorTracker.editorTrackerRebuilt") > 0);
            Assert.True(StubHits("UnityEditor.EditorTools.ToolShortcutContext.active") > 0);

            // Existing pre-Slice-13 ToolManager/Tools.current behavior still works on unmeasured families.
            Assert.Equal("UnityEditor.EditorTools.GameObjectToolContext", ToolManager.activeContextType.FullName);
        }
    }
}

using System;
using System.Collections.Generic;
using System.Reflection;
using Unbound.Runtime;
using Unbound.Tests;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    public sealed class TestMaterialEditorShaderGUIA : ShaderGUI
    {
        public static readonly List<string> Events = new List<string>();

        public override void AssignNewShaderToMaterial(Material material, Shader oldShader, Shader newShader)
        {
            Events.Add("A.Assign:" + (oldShader != null ? oldShader.name : "null") + "->" + (newShader != null ? newShader.name : "null"));
            base.AssignNewShaderToMaterial(material, oldShader, newShader);
        }

        public override void ValidateMaterial(Material material)
        {
            Events.Add("A.Validate:" + (material?.shader?.name ?? "null"));
        }

        public override void OnClosed(Material material)
        {
            Events.Add("A.Closed:" + (material?.name ?? "null"));
        }
    }

    public sealed class TestMaterialEditorShaderGUIB : ShaderGUI
    {
        public static readonly List<string> Events = new List<string>();

        public override void AssignNewShaderToMaterial(Material material, Shader oldShader, Shader newShader)
        {
            Events.Add("B.Assign:" + (oldShader != null ? oldShader.name : "null") + "->" + (newShader != null ? newShader.name : "null"));
            base.AssignNewShaderToMaterial(material, oldShader, newShader);
        }

        public override void ValidateMaterial(Material material)
        {
            Events.Add("B.Validate:" + (material?.shader?.name ?? "null"));
        }

        public override void OnClosed(Material material)
        {
            Events.Add("B.Closed:" + (material?.name ?? "null"));
        }
    }

    public sealed class TestMaterialEditorSub : MaterialEditor
    {
        public readonly List<string> Changes = new List<string>();

        protected override void OnShaderChanged()
        {
            base.OnShaderChanged();
            Changes.Add((target as Material)?.shader?.name ?? "null");
        }

        public void InvokeOnShaderChanged() => OnShaderChanged();
    }

    sealed class TestCustomMenuHost : IHasCustomMenu
    {
        public void AddItemsToMenu(GenericMenu menu) => menu.AddItem(new GUIContent("Item"), false, () => { });
    }

    [Collection("Frames")]
    public sealed class MaterialEditorTests : IDisposable
    {
        const string PlainShaderSrc = @"Shader ""Tests/MEPlain""
{
    Properties
    {
        _Color (""Color"", Color) = (1,0.5,0.25,1)
        _Val (""Float Val"", Float) = 1.5
        _Range (""Range Val"", Range(0, 10)) = 5.0
        _IntVal (""Int Val"", Integer) = 7
        _Vec (""Vector Val"", Vector) = (1,2,3,4)
        _MainTex (""Main Tex"", 2D) = ""white"" {}
        [PerRendererData] _PerRend (""Per Renderer"", Float) = 2.0
    }
    SubShader { Pass { } }
}";

        const string ShaderASrc = @"Shader ""Tests/MECustomA""
{
    Properties { _Val (""Val"", Float) = 1 }
    SubShader { Pass { } }
    CustomEditor ""UnityEngine.Tests.TestMaterialEditorShaderGUIA""
}";

        const string ShaderA2Src = @"Shader ""Tests/MECustomA2""
{
    Properties { _Val (""Val"", Float) = 2 }
    SubShader { Pass { } }
    CustomEditor ""UnityEngine.Tests.TestMaterialEditorShaderGUIA""
}";

        const string ShaderBSrc = @"Shader ""Tests/MECustomB""
{
    Properties { _Val (""Val"", Float) = 3 }
    SubShader { Pass { } }
    CustomEditor ""UnityEngine.Tests.TestMaterialEditorShaderGUIB""
    CustomEditorForRenderPipeline ""UnityEngine.Tests.TestMaterialEditorShaderGUIA"" ""UnityEngine.Material""
}";

        public void Dispose()
        {
            if (Compat.EditorMaterialEditorMeasured)
            {
                MaterialProperty.ClearStack();
                EditorMaterialUtility.disableApplyMaterialPropertyDrawers = false;
                EditorGUIUtility.SetBoldDefaultFont(false);
            }
            EditorGUI.showMixedValue = false;
            EditorGUI.indentLevel = 0;
            GUI.enabled = true;
            Event.current = null;
        }

        [Fact]
        public void CustomMenuAndShaderUtilAndEditorMaterialUtilityMatchMeasured6000_0()
        {
            using var _ = TestRelease.Pin("6000.0.71f1");

            // IHasCustomMenu
            var menu = new GenericMenu();
            IHasCustomMenu host = new TestCustomMenuHost();
            host.AddItemsToMenu(menu);
            Assert.Equal(1, menu.GetItemCount());

            // ShaderUtil custom editor lookup
            var plain = ShaderUtil.CreateShaderAsset(PlainShaderSrc, false);
            var shaderA = ShaderUtil.CreateShaderAsset(ShaderASrc, false);
            var shaderB = ShaderUtil.CreateShaderAsset(ShaderBSrc, false);

            Assert.Equal("", plain.customEditor);
            Assert.Equal("UnityEngine.Tests.TestMaterialEditorShaderGUIA", shaderA.customEditor);
            Assert.Equal("", ShaderUtil.GetCurrentCustomEditor(plain));
            Assert.Equal("UnityEngine.Tests.TestMaterialEditorShaderGUIA", ShaderUtil.GetCurrentCustomEditor(shaderA));
            Assert.Null(ShaderUtil.GetCurrentCustomEditor(null));
            Assert.Equal("UnityEngine.Tests.TestMaterialEditorShaderGUIA", ShaderUtil.GetCustomEditorForRenderPipeline(shaderB, "UnityEngine.Material"));
            Assert.Null(ShaderUtil.GetCustomEditorForRenderPipeline(shaderB, "Material"));
            Assert.Equal("UnityEngine.Tests.TestMaterialEditorShaderGUIA", ShaderUtil.GetCustomEditorForRenderPipeline(shaderB, typeof(Material)));
            Assert.Null(ShaderUtil.GetCustomEditorForRenderPipeline(shaderB, (Type)null));
            Assert.Null(ShaderUtil.GetCustomEditorForRenderPipeline(shaderB, "Missing.Pipeline"));
            Assert.Null(ShaderUtil.GetCustomEditorForRenderPipeline(null, "UnityEngine.Material"));

            // EditorMaterialUtility
            Assert.False(EditorMaterialUtility.disableApplyMaterialPropertyDrawers);
            MaterialEditor.BeginNoApplyMaterialPropertyDrawers();
            Assert.True(EditorMaterialUtility.disableApplyMaterialPropertyDrawers);
            MaterialEditor.EndNoApplyMaterialPropertyDrawers();
            Assert.False(EditorMaterialUtility.disableApplyMaterialPropertyDrawers);

            var defTex = new Texture2D(2, 2) { name = "DefTex" };
            var altTex = new Texture2D(2, 2) { name = "AltTex" };
            EditorMaterialUtility.SetShaderDefaults(plain, new[] { "_MainTex" }, new Texture[] { defTex });
            Assert.Same(defTex, EditorMaterialUtility.GetShaderDefaultTexture(plain, "_MainTex"));
            Assert.Null(EditorMaterialUtility.GetShaderDefaultTexture(plain, "_Missing"));
            Assert.Throws<ArgumentNullException>(() => EditorMaterialUtility.GetShaderDefaultTexture(null, "_MainTex"));

            var mat = new Material(plain) { name = "ResetMat" };
            mat.SetTexture("_MainTex", null);
            EditorMaterialUtility.ResetDefaultTextures(mat, false);
            Assert.Same(defTex, mat.GetTexture("_MainTex"));
            mat.SetTexture("_MainTex", altTex);
            EditorMaterialUtility.ResetDefaultTextures(mat, false);
            Assert.Same(altTex, mat.GetTexture("_MainTex"));
            EditorMaterialUtility.ResetDefaultTextures(mat, true);
            Assert.Same(defTex, mat.GetTexture("_MainTex"));
            Assert.Throws<ArgumentNullException>(() => EditorMaterialUtility.ResetDefaultTextures(null, false));
        }

        [Fact]
        public void MaterialStateHeightsRectsSetShaderAndUndoMatchMeasured6000_0()
        {
            using var _ = TestRelease.Pin("6000.0.71f1");

            var plain = ShaderUtil.CreateShaderAsset(PlainShaderSrc, false);
            var shaderA = ShaderUtil.CreateShaderAsset(ShaderASrc, false);
            var shaderA2 = ShaderUtil.CreateShaderAsset(ShaderA2Src, false);
            var shaderB = ShaderUtil.CreateShaderAsset(ShaderBSrc, false);

            var baseMat = new Material(plain) { name = "BaseMat" };
            var baseMat2 = new Material(plain) { name = "BaseMat2" };
            var varMat = new Material(plain) { name = "VarMat", parent = baseMat };
            var varMat2 = new Material(plain) { name = "VarMat2", parent = baseMat };

            // allowLocking & GetPropertyState
            Assert.True(baseMat.allowLocking);
            baseMat.allowLocking = false;
            Assert.False(baseMat.allowLocking);
            baseMat.allowLocking = true;

            int valId = Shader.PropertyToID("_Val");
            varMat.GetPropertyState(valId, out bool o, out bool l, out bool b);
            Assert.Equal((false, false, false), (o, l, b));
            varMat.SetFloat("_Val", 99f);
            varMat.GetPropertyState(valId, out o, out l, out b);
            Assert.Equal((true, false, false), (o, l, b));
            baseMat.SetPropertyLock("_Val", true);
            baseMat.GetPropertyState(valId, out o, out l, out b);
            Assert.Equal((false, true, false), (o, l, b));
            varMat.GetPropertyState(valId, out o, out l, out b);
            Assert.Equal((false, false, true), (o, l, b));
            baseMat.SetPropertyLock("_Val", false);

            varMat.GetPropertyState(MaterialSerializedProperty.CustomRenderQueue, out o, out l, out b);
            Assert.Equal((false, false, false), (o, l, b));
            varMat.renderQueue = 2500;
            varMat.GetPropertyState(MaterialSerializedProperty.CustomRenderQueue, out o, out l, out b);
            Assert.Equal((true, false, false), (o, l, b));

            // MaterialEditor statics
            Assert.Equal(2, MaterialEditor.kMiniTextureFieldLabelIndentLevel);
            Assert.Equal(new[] { "_Color", "_Val", "_Range", "_IntVal", "_Vec", "_MainTex", "_PerRend" },
                MaterialEditor.GetMaterialPropertyNames(new Object[] { baseMat }));
            Assert.Empty(MaterialEditor.GetMaterialPropertyNames(Array.Empty<Object>()));
            Assert.Throws<ArgumentNullException>(() => MaterialEditor.GetMaterialPropertyNames(null));
            Assert.Throws<ArgumentException>(() => MaterialEditor.GetMaterialPropertyNames(new Object[] { null }));

            Assert.Null(MaterialEditor.GetTextureTypeFromDimension(TextureDimension.Unknown));
            Assert.Null(MaterialEditor.GetTextureTypeFromDimension(TextureDimension.None));
            Assert.Equal(typeof(Texture), MaterialEditor.GetTextureTypeFromDimension(TextureDimension.Tex2D));
            Assert.Equal(typeof(Texture), MaterialEditor.GetTextureTypeFromDimension(TextureDimension.Any));
            Assert.Equal(typeof(Cubemap), MaterialEditor.GetTextureTypeFromDimension(TextureDimension.Cube));
            Assert.Equal(typeof(Texture3D), MaterialEditor.GetTextureTypeFromDimension(TextureDimension.Tex3D));
            Assert.Equal(typeof(Texture2DArray), MaterialEditor.GetTextureTypeFromDimension(TextureDimension.Tex2DArray));
            Assert.Equal(typeof(CubemapArray), MaterialEditor.GetTextureTypeFromDimension(TextureDimension.CubeArray));

            Assert.Equal(0, MaterialEditor.GetVariantCount(new Object[] { baseMat }));
            Assert.Equal(1, MaterialEditor.GetVariantCount(new Object[] { varMat }));
            Assert.Equal(1, MaterialEditor.GetVariantCount(new Object[] { baseMat, varMat }));

            // Heights & titles & undo
            var meBase = (MaterialEditor)Editor.CreateEditor(baseMat);
            var meVar = (MaterialEditor)Editor.CreateEditor(varMat);
            var meMultiMat = (MaterialEditor)Editor.CreateEditor(new Object[] { baseMat, baseMat2 });
            var meMultiVar = (MaterialEditor)Editor.CreateEditor(new Object[] { varMat, varMat2 });
            var meMultiMix = (MaterialEditor)Editor.CreateEditor(new Object[] { baseMat, varMat });

            Assert.Equal("BaseMat (Material)", meBase.targetTitle);
            Assert.Equal("VarMat (Material Variant)", meVar.targetTitle);
            Assert.Equal("2 Materials", meMultiMat.targetTitle);
            Assert.Equal("2 Material Variants", meMultiVar.targetTitle);
            Assert.Equal("2 Materials", meMultiMix.targetTitle);

            var props = MaterialEditor.GetMaterialProperties(new Object[] { baseMat });
            foreach (var p in props)
            {
                float expected = p.type == MaterialProperty.PropType.Vector ? 36f : p.type == MaterialProperty.PropType.Texture ? 70f : 18f;
                Assert.Equal(expected, MaterialEditor.GetDefaultPropertyHeight(p));
                Assert.Equal(expected, meBase.GetPropertyHeight(p));
                Assert.Equal(expected, meBase.GetPropertyHeight(p, "Custom"));
            }

            Undo.IncrementCurrentGroup();
            meBase.RegisterPropertyChangeUndo("MyProp");
            baseMat.SetFloat("_Val", 123f);
            Undo.FlushUndoRecordObjects();
            Assert.Equal("Modify MyProp of BaseMat (Material)", Undo.GetCurrentGroupName());
            Undo.PerformUndo();
            Assert.Equal(1.5f, baseMat.GetFloat("_Val"));

            // Rect helpers
            float oldLw = EditorGUIUtility.labelWidth;
            float oldFw = EditorGUIUtility.fieldWidth;
            EditorGUIUtility.labelWidth = 100f;
            EditorGUIUtility.fieldWidth = 64f;
            EditorGUI.indentLevel = 0;
            var sample = new Rect(10f, 20f, 260f, 18f);
            Assert.Equal(new Rect(25f, 38f, 179f, 46f), meBase.GetTexturePropertyCustomArea(sample));
            Assert.Equal(0, EditorGUI.indentLevel);
            EditorGUI.indentLevel = 2;
            Assert.Equal(new Rect(55f, 38f, 149f, 46f), meBase.GetTexturePropertyCustomArea(sample));
            Assert.Equal(2, EditorGUI.indentLevel);
            EditorGUI.indentLevel = 0;
            Assert.Equal(new Rect(206f, 20f, 64f, 18f), MaterialEditor.GetRightAlignedFieldRect(sample));
            Assert.Equal(new Rect(110f, 20f, 64f, 18f), MaterialEditor.GetLeftAlignedFieldRect(sample));
            Assert.Equal(new Rect(110f, 20f, 91f, 18f), MaterialEditor.GetFlexibleRectBetweenLabelAndField(sample));
            Assert.Equal(new Rect(179f, 20f, 91f, 18f), MaterialEditor.GetFlexibleRectBetweenFieldAndRightEdge(sample));
            Assert.Equal(new Rect(110f, 20f, 160f, 18f), MaterialEditor.GetRectAfterLabelWidth(sample));
            EditorGUIUtility.labelWidth = oldLw;
            EditorGUIUtility.fieldWidth = oldFw;

            // customShaderGUI & SetShader
            TestMaterialEditorShaderGUIA.Events.Clear();
            TestMaterialEditorShaderGUIB.Events.Clear();
            var assemblies = (List<Assembly>)typeof(GameDomain)
                .GetField("s_Assemblies", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            assemblies.Add(typeof(MaterialEditorTests).Assembly);
            TestMaterialEditorSub subEd = null;
            try
            {
                var customMat = new Material(shaderA) { name = "CustomMat" };
                subEd = (TestMaterialEditorSub)Editor.CreateEditor(customMat, typeof(TestMaterialEditorSub));
                Assert.IsType<TestMaterialEditorShaderGUIA>(subEd.customShaderGUI);

                subEd.SetShader(shaderA2, false);
                Assert.Equal("Tests/MECustomA2", customMat.shader.name);
                Assert.Equal(new[] { "A.Assign:Tests/MECustomA->Tests/MECustomA2", "A.Validate:Tests/MECustomA2" }, TestMaterialEditorShaderGUIA.Events);
                Assert.Equal(new[] { "Tests/MECustomA2" }, subEd.Changes);

                TestMaterialEditorShaderGUIA.Events.Clear();
                TestMaterialEditorShaderGUIB.Events.Clear();
                subEd.Changes.Clear();
                subEd.SetShader(shaderB);
                Assert.Equal("Tests/MECustomB", customMat.shader.name);
                Assert.IsType<TestMaterialEditorShaderGUIB>(subEd.customShaderGUI);
                Assert.Equal(new[] { "A.Closed:CustomMat" }, TestMaterialEditorShaderGUIA.Events);
                Assert.Equal(new[] { "B.Assign:Tests/MECustomA2->Tests/MECustomB", "B.Validate:Tests/MECustomB" }, TestMaterialEditorShaderGUIB.Events);
                Assert.Empty(subEd.Changes);

                TestMaterialEditorShaderGUIB.Events.Clear();
                subEd.SetShader(plain, false);
                Assert.Null(subEd.customShaderGUI);
                Assert.Equal(new[] { "B.Closed:CustomMat" }, TestMaterialEditorShaderGUIB.Events);
                subEd.PropertiesChanged();
            }
            finally
            {
                assemblies.Remove(typeof(MaterialEditorTests).Assembly);
                if (subEd != null) Object.DestroyImmediate(subEd);
            }

            MaterialEditor.ApplyMaterialPropertyDrawers(baseMat);
            MaterialEditor.ApplyMaterialPropertyDrawersFromNative(baseMat);
            MaterialEditor.ApplyMaterialPropertyDrawers(Array.Empty<Object>());
            MaterialEditor.ApplyMaterialPropertyDrawers((Object[])null);

            Object.DestroyImmediate(meBase);
            Object.DestroyImmediate(meVar);
            Object.DestroyImmediate(meMultiMat);
            Object.DestroyImmediate(meMultiVar);
            Object.DestroyImmediate(meMultiMix);
        }

        sealed class LogCapture : ILogHandler
        {
            public readonly List<(LogType Type, string Message)> Entries = new List<(LogType, string)>();
            public void LogFormat(LogType logType, Object context, string format, params object[] args) =>
                Entries.Add((logType, args != null && args.Length > 0 ? string.Format(format, args) : format));
            public void LogException(Exception exception, Object context) =>
                Entries.Add((LogType.Exception, exception.ToString()));
        }

        [Fact]
        public void BeginEndPropertyAndAnimatedCheckMatchMeasured6000_0()
        {
            using var _ = TestRelease.Pin("6000.0.71f1");

            Assert.False(EditorGUIUtility.GetBoldDefaultFont());
            EditorGUIUtility.SetBoldDefaultFont(true);
            Assert.True(EditorGUIUtility.GetBoldDefaultFont());
            EditorGUIUtility.SetBoldDefaultFont(false);
            Assert.False(EditorGUIUtility.GetBoldDefaultFont());

            var plain = ShaderUtil.CreateShaderAsset(PlainShaderSrc, false);
            var baseMat = new Material(plain) { name = "G1" };
            var baseMat2 = new Material(plain) { name = "G2" };
            baseMat2.SetFloat("_Val", 42f);
            baseMat2.SetFloat("_PerRend", 99f);
            var varMat = new Material(plain) { name = "GV", parent = baseMat };
            varMat.SetFloat("_Val", 77f);
            var varLocked = new Material(plain) { name = "GL", parent = baseMat };
            baseMat.SetPropertyLock("_Range", true);
            baseMat.enableInstancing = false;
            baseMat2.enableInstancing = true;
            var me = (MaterialEditor)Editor.CreateEditor(baseMat);

            var mixedProp = MaterialEditor.GetMaterialProperty(new Object[] { baseMat, baseMat2 }, "_Val");
            var overrideProp = MaterialEditor.GetMaterialProperty(new Object[] { varMat }, "_Val");
            var lockedProp = MaterialEditor.GetMaterialProperty(new Object[] { varLocked }, "_Range");
            var perRendProp = MaterialEditor.GetMaterialProperty(new Object[] { baseMat, baseMat2 }, "_PerRend");
            var soMixed = new SerializedObject(new Object[] { baseMat, baseMat2 });
            var spInst = soMixed.FindProperty("m_EnableInstancingVariants");
            var spUnsupported = soMixed.FindProperty("m_Name");

            var capture = new LogCapture();
            var prevHandler = Debug.unityLogger.logHandler;
            Debug.unityLogger.logHandler = capture;
            try
            {
                foreach (var eventType in new[] { EventType.Layout, EventType.Repaint })
                {
                    Event.current = new Event { type = eventType };
                    GUIUtility.BeginGUI(1, 777, 0);
                    try
                    {
                    GUILayout.BeginArea(new Rect(0, 0, 300, 200));

                    me.SetDefaultGUIWidths();
                    if (eventType == EventType.Repaint)
                    {
                        Assert.Equal(64f, EditorGUIUtility.fieldWidth);
                        Assert.Equal(196f, EditorGUIUtility.labelWidth);
                    }

                    MaterialEditor.BeginProperty(new Rect(0, 0, 200, 18), mixedProp);
                    Assert.True(EditorGUI.showMixedValue);
                    Assert.False(EditorGUIUtility.GetBoldDefaultFont());
                    Assert.True(GUI.enabled);
                    MaterialEditor.BeginProperty(new Rect(0, 0, 200, 18), mixedProp);
                    MaterialEditor.EndProperty();
                    Assert.True(EditorGUI.showMixedValue);
                    MaterialEditor.EndProperty();
                    Assert.False(EditorGUI.showMixedValue);

                    MaterialEditor.BeginProperty(new Rect(0, 0, 200, 18), overrideProp);
                    Assert.True(EditorGUIUtility.GetBoldDefaultFont());
                    MaterialEditor.EndProperty();
                    Assert.False(EditorGUIUtility.GetBoldDefaultFont());

                    MaterialEditor.BeginProperty(new Rect(0, 0, 200, 18), lockedProp);
                    Assert.False(GUI.enabled);
                    MaterialEditor.EndProperty();
                    Assert.True(GUI.enabled);

                    MaterialEditor.BeginProperty(new Rect(0, 0, 200, 18), perRendProp);
                    Assert.False(EditorGUI.showMixedValue);
                    MaterialEditor.EndProperty();

                    MaterialEditor.BeginProperty(overrideProp);
                    Assert.True(EditorGUIUtility.GetBoldDefaultFont());
                    MaterialEditor.EndProperty();
                    Assert.False(EditorGUIUtility.GetBoldDefaultFont());

                    MaterialEditor.BeginProperty(new Rect(0, 0, 200, 18), spInst);
                    Assert.True(EditorGUI.showMixedValue);
                    MaterialEditor.EndProperty();
                    Assert.False(EditorGUI.showMixedValue);

                    MaterialEditor.BeginProperty(spInst);
                    Assert.True(EditorGUI.showMixedValue);
                    MaterialEditor.EndProperty();

                    MaterialEditor.BeginProperty(MaterialSerializedProperty.EnableInstancingVariants, new Object[] { baseMat, baseMat2 });
                    Assert.True(EditorGUI.showMixedValue);
                    MaterialEditor.EndProperty();

                    MaterialEditor.BeginProperty(new Rect(0, 0, 200, 18), MaterialSerializedProperty.EnableInstancingVariants, new Object[] { baseMat, baseMat2 });
                    Assert.True(EditorGUI.showMixedValue);
                    MaterialEditor.EndProperty();

                    var ex = Assert.Throws<ArgumentException>(() => MaterialEditor.BeginProperty(spUnsupported));
                    Assert.Equal("The SerializedProperty 'm_Name' is not supported by BeginProperty.", ex.Message);

                    var bg = GUI.backgroundColor;
                    me.BeginAnimatedCheck(new Rect(0, 0, 100, 18), overrideProp);
                    me.BeginAnimatedCheck(overrideProp);
                    me.EndAnimatedCheck();
                    me.EndAnimatedCheck();
                    Assert.Equal(bg, GUI.backgroundColor);

                    GUILayout.EndArea();
                    }
                    finally { GUIUtility.EndGUI(1); }
                }

                MaterialEditor.EndProperty();
                Assert.Contains(capture.Entries, e => e.Type == LogType.Error && e.Message == "MaterialProperty stack is empty");
            }
            finally
            {
                Debug.unityLogger.logHandler = prevHandler;
                Object.DestroyImmediate(me);
            }
        }

        [Fact]
        public void UnmeasuredReleaseReportsStubsForAllBatch5aMembers()
        {
            var plain = ShaderUtil.CreateShaderAsset(PlainShaderSrc, false);
            var mat = new Material(plain) { name = "UnmMat" };
            var prop = MaterialEditor.GetMaterialProperty(new Object[] { mat }, "_Val");
            var so = new SerializedObject(mat);
            var sp = so.FindProperty("m_EnableInstancingVariants");
            var me = (TestMaterialEditorSub)Editor.CreateEditor(mat, typeof(TestMaterialEditorSub));

            string[] expectedNotices =
            {
                "UnityEngine.Shader.customEditor",
                "UnityEngine.Shader.Internal_GetCustomEditorForRenderPipeline",
                "UnityEditor.ShaderUtil.GetCustomEditorForRenderPipeline",
                "UnityEditor.ShaderUtil.GetCurrentCustomEditor",
                "UnityEditor.ShaderUtil.GetMaterialPropertyNames",
                "UnityEditor.EditorMaterialUtility.disableApplyMaterialPropertyDrawers",
                "UnityEditor.EditorMaterialUtility.GetShaderDefaultTexture",
                "UnityEditor.EditorMaterialUtility.ResetDefaultTextures",
                "UnityEditor.EditorGUIUtility.GetBoldDefaultFont",
                "UnityEditor.EditorGUIUtility.SetBoldDefaultFont",
                "UnityEngine.Material.allowLocking",
                "UnityEngine.Material.GetPropertyState",
                "UnityEditor.MaterialProperty.ClearStack",
                "UnityEditor.MaterialProperty.BeginProperty",
                "UnityEditor.MaterialProperty.EndProperty",
                "UnityEditor.MaterialEditor.customShaderGUI",
                "UnityEditor.MaterialEditor.targetTitle",
                "UnityEditor.MaterialEditor.UndoRedoPerformed",
                "UnityEditor.MaterialEditor.SetShader",
                "UnityEditor.MaterialEditor.PropertiesChanged",
                "UnityEditor.MaterialEditor.OnShaderChanged",
                "UnityEditor.MaterialEditor.GetVariantCount",
                "UnityEditor.MaterialEditor.BeginProperty",
                "UnityEditor.MaterialEditor.EndProperty",
                "UnityEditor.MaterialEditor.BeginAnimatedCheck",
                "UnityEditor.MaterialEditor.EndAnimatedCheck",
                "UnityEditor.MaterialEditor.RegisterPropertyChangeUndo",
                "UnityEditor.MaterialEditor.GetMaterialPropertyNames",
                "UnityEditor.MaterialEditor.SetDefaultGUIWidths",
                "UnityEditor.MaterialEditor.GetPropertyHeight",
                "UnityEditor.MaterialEditor.GetDefaultPropertyHeight",
                "UnityEditor.MaterialEditor.GetTexturePropertyCustomArea",
                "UnityEditor.MaterialEditor.GetRightAlignedFieldRect",
                "UnityEditor.MaterialEditor.GetLeftAlignedFieldRect",
                "UnityEditor.MaterialEditor.GetFlexibleRectBetweenLabelAndField",
                "UnityEditor.MaterialEditor.GetFlexibleRectBetweenFieldAndRightEdge",
                "UnityEditor.MaterialEditor.GetRectAfterLabelWidth",
                "UnityEditor.MaterialEditor.GetTextureTypeFromDimension",
                "UnityEditor.MaterialEditor.BeginNoApplyMaterialPropertyDrawers",
                "UnityEditor.MaterialEditor.EndNoApplyMaterialPropertyDrawers",
                "UnityEditor.MaterialEditor.ApplyMaterialPropertyDrawers",
                "UnityEditor.MaterialEditor.ApplyMaterialPropertyDrawersFromNative",
            };
            foreach (var n in expectedNotices) Stubs.Forget(n);

            var capture = new LogCapture();
            var prevHandler = Debug.unityLogger.logHandler;
            Debug.unityLogger.logHandler = capture;
            using var _ = TestRelease.Pin(TestRelease.Unmeasured);
            try
            {

            Assert.Null(plain.customEditor);
            plain.Internal_GetCustomEditorForRenderPipeline("UnityEngine.Material", out var rp);
            Assert.Null(rp);
            Assert.Null(ShaderUtil.GetCustomEditorForRenderPipeline(plain, "UnityEngine.Material"));
            Assert.Null(ShaderUtil.GetCustomEditorForRenderPipeline(plain, typeof(Material)));
            Assert.Null(ShaderUtil.GetCurrentCustomEditor(plain));
            Assert.Empty(ShaderUtil.GetMaterialPropertyNames(new Object[] { mat }));

            Assert.False(EditorMaterialUtility.disableApplyMaterialPropertyDrawers);
            EditorMaterialUtility.disableApplyMaterialPropertyDrawers = true;
            Assert.False(EditorMaterialUtility.disableApplyMaterialPropertyDrawers);
            Assert.Null(EditorMaterialUtility.GetShaderDefaultTexture(plain, "_MainTex"));
            EditorMaterialUtility.ResetDefaultTextures(mat, true);

            Assert.False(EditorGUIUtility.GetBoldDefaultFont());
            EditorGUIUtility.SetBoldDefaultFont(true);
            Assert.False(EditorGUIUtility.GetBoldDefaultFont());

            Assert.False(mat.allowLocking);
            mat.allowLocking = true;
            Assert.False(mat.allowLocking);
            mat.GetPropertyState(Shader.PropertyToID("_Val"), out bool o1, out bool l1, out bool b1);
            Assert.Equal((false, false, false), (o1, l1, b1));
            mat.GetPropertyState(MaterialSerializedProperty.CustomRenderQueue, out bool o2, out bool l2, out bool b2);
            Assert.Equal((false, false, false), (o2, l2, b2));

            MaterialProperty.ClearStack();
            MaterialProperty.BeginProperty(prop, prop.targets);
            MaterialProperty.BeginProperty(MaterialSerializedProperty.CustomRenderQueue, new Object[] { mat });
            MaterialProperty.BeginProperty(Rect.zero, prop, 0, prop.targets);
            MaterialProperty.EndProperty();

            Assert.Null(me.customShaderGUI);
            Assert.Null(me.targetTitle);
#pragma warning disable CS0618
            me.UndoRedoPerformed();
#pragma warning restore CS0618
            var undoInfo = new UndoRedoInfo();
            me.UndoRedoPerformed(in undoInfo);
            me.SetShader(plain);
            me.SetShader(plain, false);
            me.PropertiesChanged();
            me.InvokeOnShaderChanged();
            Assert.Equal(0, MaterialEditor.GetVariantCount(new Object[] { mat }));
            MaterialEditor.BeginProperty(MaterialSerializedProperty.CustomRenderQueue, new Object[] { mat });
            MaterialEditor.BeginProperty(Rect.zero, MaterialSerializedProperty.CustomRenderQueue, new Object[] { mat });
            MaterialEditor.BeginProperty(sp);
            MaterialEditor.BeginProperty(Rect.zero, sp);
            MaterialEditor.BeginProperty(prop);
            MaterialEditor.BeginProperty(Rect.zero, prop);
            MaterialEditor.EndProperty();
            me.BeginAnimatedCheck(Rect.zero, prop);
            me.BeginAnimatedCheck(prop);
            me.EndAnimatedCheck();
            me.RegisterPropertyChangeUndo("X");
            Assert.Empty(MaterialEditor.GetMaterialPropertyNames(new Object[] { mat }));
            me.SetDefaultGUIWidths();
            Assert.Equal(0f, me.GetPropertyHeight(prop));
            Assert.Equal(0f, me.GetPropertyHeight(prop, "L"));
            Assert.Equal(0f, MaterialEditor.GetDefaultPropertyHeight(prop));
            Assert.Equal(default, me.GetTexturePropertyCustomArea(new Rect(0, 0, 100, 18)));
            Assert.Equal(default, MaterialEditor.GetRightAlignedFieldRect(new Rect(0, 0, 100, 18)));
            Assert.Equal(default, MaterialEditor.GetLeftAlignedFieldRect(new Rect(0, 0, 100, 18)));
            Assert.Equal(default, MaterialEditor.GetFlexibleRectBetweenLabelAndField(new Rect(0, 0, 100, 18)));
            Assert.Equal(default, MaterialEditor.GetFlexibleRectBetweenFieldAndRightEdge(new Rect(0, 0, 100, 18)));
            Assert.Equal(default, MaterialEditor.GetRectAfterLabelWidth(new Rect(0, 0, 100, 18)));
            Assert.Null(MaterialEditor.GetTextureTypeFromDimension(TextureDimension.Tex2D));
            MaterialEditor.BeginNoApplyMaterialPropertyDrawers();
            MaterialEditor.EndNoApplyMaterialPropertyDrawers();
            MaterialEditor.ApplyMaterialPropertyDrawers(mat);
            MaterialEditor.ApplyMaterialPropertyDrawersFromNative(mat);
            MaterialEditor.ApplyMaterialPropertyDrawers(new Object[] { mat });

            foreach (var notice in expectedNotices)
                Assert.Contains(capture.Entries, e => e.Message.Contains(notice, StringComparison.Ordinal));
            }
            finally
            {
                Debug.unityLogger.logHandler = prevHandler;
                Object.DestroyImmediate(me);
            }
        }

        [Fact]
        public void MaterialUndoSnapshotVariantSerializationAndTargetTitle()
        {
            using var pin = TestRelease.Pin(TestRelease.Measured);
            var plain = ShaderUtil.CreateShaderAsset(PlainShaderSrc, false);
            var shaderA = ShaderUtil.CreateShaderAsset(ShaderASrc, false);
            var shaderB = ShaderUtil.CreateShaderAsset(ShaderBSrc, false);

            // 1. Undo preserves TextureSlot.Unresolved, Element/ElementBinding, m_DisabledPasses, m_AllowLocking, m_Arrays, and m_Sheet.
            var mat = new Material(plain) { name = "UndoFullMat" };
            var rt = new RenderTexture(4, 4, 24);
            mat.SetTexture("_MainTex", rt, RenderTextureSubElement.Depth);
            mat.SetFloatArray("_Arr", new[] { 1f, 2f });
            var missingRef = new ObjectRef(2800000, "a5a000000000000000000000000000ff", 3);
            var doc = UnityYaml.Parse(@"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!21 &2100000
Material:
  m_Name: UndoFullMat
  m_Shader: {fileID: 0}
  m_SavedProperties:
    m_TexEnvs:
    - _MissingTex:
        m_Texture: {fileID: 2800000, guid: a5a000000000000000000000000000ff, type: 3}
        m_Scale: {x: 1, y: 1}
        m_Offset: {x: 0, y: 0}
  m_AllowLocking: 0
");
            var matUnres = new Material(plain) { name = "UnresMat" };
            matUnres.ReadSerialized(doc[0].Body, new NullResolver());
            Assert.False(matUnres.allowLocking);
            Assert.Equal(missingRef, matUnres.UnresolvedTexture(Shader.PropertyToID("_MissingTex")));

            Undo.IncrementCurrentGroup();
            Undo.RecordObject(matUnres, "Edit Unres");
            matUnres.SetFloat("_Val", 55f);
            matUnres.SetShaderPassEnabled("ShadowCaster", false);
            matUnres.allowLocking = true;
            Undo.FlushUndoRecordObjects();
            Assert.False(matUnres.GetShaderPassEnabled("ShadowCaster"));
            Assert.True(matUnres.allowLocking);
            Undo.PerformUndo();
            Assert.Equal(missingRef, matUnres.UnresolvedTexture(Shader.PropertyToID("_MissingTex")));
            Assert.True(matUnres.GetShaderPassEnabled("ShadowCaster"));
            Assert.False(matUnres.allowLocking);

            // Disabled pass edit alone is detected by SameAs (published in Undo.GetRecords) and undone.
            var undoRecs = new List<string>();
            var redoRecs = new List<string>();
            Undo.IncrementCurrentGroup();
            Undo.RecordObject(mat, "Disable Pass Only");
            mat.SetShaderPassEnabled("ShadowCaster", false);
            Undo.FlushUndoRecordObjects();
            Undo.GetRecords(undoRecs, redoRecs);
            Assert.Contains("Disable Pass Only", undoRecs);
            Assert.False(mat.GetShaderPassEnabled("ShadowCaster"));
            Undo.PerformUndo();
            Assert.True(mat.GetShaderPassEnabled("ShadowCaster"));

            // No-op disable+re-enable (or lock+unlock) on a fresh material must NOT trigger SameAs == false.
            var freshMat = new Material(plain) { name = "FreshNoOpMat" };
            var snapBefore = freshMat.CaptureUndoSnapshot();
            freshMat.SetShaderPassEnabled("ShadowCaster", false);
            freshMat.SetShaderPassEnabled("ShadowCaster", true);
            freshMat.SetPropertyLock("_Val", true);
            freshMat.SetPropertyLock("_Val", false);
            Assert.True(snapBefore.SameAs(freshMat.CaptureUndoSnapshot()));
            var freshUndoMat = new Material(plain) { name = "FreshUndoNoOpMat" };
            Undo.IncrementCurrentGroup();
            Undo.RecordObject(freshUndoMat, "NoOp Pass Toggle");
            freshUndoMat.SetShaderPassEnabled("ShadowCaster", false);
            freshUndoMat.SetShaderPassEnabled("ShadowCaster", true);
            Undo.FlushUndoRecordObjects();
            undoRecs.Clear();
            redoRecs.Clear();
            Undo.GetRecords(undoRecs, redoRecs);
            Assert.DoesNotContain("NoOp Pass Toggle", undoRecs);

            // Inheriting variant's rawRenderQueue reflects parent edits immediately without calling renderQueue first,
            // so BeginProperty(CustomRenderQueue) reports non-mixed.
            var rqParent = new Material(plain) { name = "RqParent" };
            rqParent.renderQueue = 2500;
            var rqVar = new Material(plain) { name = "RqVar", parent = rqParent };
            rqVar.RevertAllPropertyOverrides();
            rqParent.renderQueue = 2600;
            Assert.Equal(2600, rqVar.rawRenderQueue);
            GUIUtility.BeginGUI(1, 777, 0);
            try
            {
                MaterialProperty.ClearStack();
                MaterialEditor.BeginProperty(new Rect(0f, 0f, 200f, 18f), MaterialSerializedProperty.CustomRenderQueue, new Object[] { rqParent, rqVar });
                Assert.False(EditorGUI.showMixedValue);
                MaterialEditor.EndProperty();
            }
            finally
            {
                GUIUtility.EndGUI(1);
            }

            // Element / ElementBinding & FloatArray preserved across Undo.
            int undeclId = Shader.PropertyToID("_UndeclaredRt");
            mat.SetTexture(undeclId, rt, RenderTextureSubElement.Depth);
            Assert.Null(mat.GetTexture(undeclId));
            Undo.IncrementCurrentGroup();
            Undo.RecordObject(mat, "Edit Array And Element");
            mat.SetFloatArray("_Arr", new[] { 9f, 10f });
            mat.SetTexture(undeclId, rt);
            Assert.False(mat.m_Textures[undeclId].ElementBinding);
            Assert.Equal(RenderTextureSubElement.Default, mat.m_Textures[undeclId].Element);
            Undo.FlushUndoRecordObjects();
            Undo.PerformUndo();
            Assert.Equal(new[] { 1f, 2f }, mat.GetFloatArray("_Arr"));
            Assert.Null(mat.GetTexture(undeclId));
            Assert.True(mat.m_Textures.TryGetValue(undeclId, out var restoredSlot));
            Assert.Same(rt, restoredSlot.Texture);
            Assert.Equal(RenderTextureSubElement.Depth, restoredSlot.Element);
            Assert.True(restoredSlot.ElementBinding);

            // m_Sheet restored across shader-switch Undo (does not retain switched shader's extra properties).
            var sheetMat = new Material(shaderA) { name = "SheetUndoMat" };
            Assert.Empty(sheetMat.SheetNames(Material.SheetKind.Colors));
            Undo.IncrementCurrentGroup();
            Undo.RecordObject(sheetMat, "Switch Shader For Sheet");
            sheetMat.shader = plain;
            Assert.Contains(Shader.PropertyToID("_Color"), sheetMat.SheetNames(Material.SheetKind.Colors));
            Undo.FlushUndoRecordObjects();
            Undo.PerformUndo();
            Assert.Equal("Tests/MECustomA", sheetMat.shader.name);
            Assert.Empty(sheetMat.SheetNames(Material.SheetKind.Colors));

            // EditorMaterialUtility.Set drains lazy ImportedTextures before enforcing mutual exclusion.
            var impShader = ShaderUtil.CreateShaderAsset(PlainShaderSrc, false);
            var texMeta = new Texture2D(2, 2) { name = "MetaTex" };
            var texOverride = new Texture2D(2, 2) { name = "OverrideTex" };
            impShader.m_NonModifiableTextures["_MainTex"] = texMeta;
            EditorMaterialUtility.SetShaderDefaults(impShader, new[] { "_MainTex" }, new Texture[] { texOverride });
            Assert.Same(texOverride, EditorMaterialUtility.GetShaderDefaultTexture(impShader, "_MainTex"));
            Assert.Null(impShader.NonModifiableTexture("_MainTex"));
            // Also verify lazy m_ImporterTextures with a real loadable texture is drained BEFORE SetShaderDefaults
            // removes the opposite dictionary entry (otherwise NonModifiableTexture would still return texMeta).
            const string metaGuid = "a5a00000000000000000000000000999";
            AssetDatabaseRuntime.Adopt(metaGuid, "Assets/MaterialEditorMetaLocked.png", texMeta, 2800000);
            try
            {
                var impShader2 = ShaderUtil.CreateShaderAsset(PlainShaderSrc, false);
                impShader2.m_ImporterTextures = new List<(string, ObjectRef, bool)> { ("_MainTex", new ObjectRef(2800000, metaGuid, 3), true) };
                EditorMaterialUtility.SetShaderDefaults(impShader2, new[] { "_MainTex" }, new Texture[] { texOverride });
                Assert.Null(impShader2.m_ImporterTextures);
                Assert.Same(texOverride, EditorMaterialUtility.GetShaderDefaultTexture(impShader2, "_MainTex"));
                Assert.Null(impShader2.NonModifiableTexture("_MainTex"));
            }
            finally
            {
                AssetDatabaseRuntime.Invalidate(metaGuid);
            }

            // 2. Loaded variant with m_ModifiedSerializedProperties: 16 marks CustomRenderQueue overridden.
            var parentMat = new Material(plain) { name = "ParentMat" };
            var varDoc = UnityYaml.Parse(@"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!21 &2100000
Material:
  m_Name: LoadedVar
  m_Shader: {fileID: 0}
  m_Parent: {fileID: 2100000, guid: 11111111111111111111111111111111, type: 2}
  m_ModifiedSerializedProperties: 16
  m_CustomRenderQueue: 2100
  m_SavedProperties:
    m_TexEnvs: []
    m_Ints: []
    m_Floats: []
    m_Colors: []
");
            var loadedVar = new Material(plain) { name = "LoadedVar" };
            loadedVar.ReadSerialized(varDoc[0].Body, new SingleMatResolver("11111111111111111111111111111111", parentMat));
            loadedVar.GetPropertyState(MaterialSerializedProperty.CustomRenderQueue, out bool qOver, out _, out _);
            loadedVar.GetPropertyState(MaterialSerializedProperty.EnableInstancingVariants, out bool iOver, out _, out _);
            Assert.True(qOver);
            Assert.False(iOver);

            // 3. SetShader + Undo triggers MaterialEditor.UndoRedoPerformed and refreshes customShaderGUI.
            var assemblies = (List<Assembly>)typeof(GameDomain)
                .GetField("s_Assemblies", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
            assemblies.Add(typeof(MaterialEditorTests).Assembly);
            var customMat = new Material(shaderA) { name = "UndoGuiMat" };
            var subEd = (TestMaterialEditorSub)Editor.CreateEditor(customMat, typeof(TestMaterialEditorSub));
            try
            {
                Assert.IsType<TestMaterialEditorShaderGUIA>(subEd.customShaderGUI);
                Undo.IncrementCurrentGroup();
                subEd.SetShader(shaderB);
                Undo.FlushUndoRecordObjects();
                Assert.IsType<TestMaterialEditorShaderGUIB>(subEd.customShaderGUI);
                subEd.Changes.Clear();
                Undo.PerformUndo();
                Assert.Equal("Tests/MECustomA", customMat.shader.name);
                Assert.IsType<TestMaterialEditorShaderGUIA>(subEd.customShaderGUI);
                Assert.Equal(new[] { "Tests/MECustomA" }, subEd.Changes);
            }
            finally
            {
                Object.DestroyImmediate(subEd);
                assemblies.Remove(typeof(MaterialEditorTests).Assembly);
            }

            // 4. targetTitle with m_AllowMultiObjectAccess == false logs no error.
            var mat2 = new Material(plain) { name = "SecondMat" };
            var multiEd = (MaterialEditor)Editor.CreateEditor(new Object[] { mat, mat2 });
            var capture = new LogCapture();
            var prevHandler = Debug.unityLogger.logHandler;
            Debug.unityLogger.logHandler = capture;
            bool prevMulti = Editor.m_AllowMultiObjectAccess;
            try
            {
                Editor.m_AllowMultiObjectAccess = false;
                Assert.Equal("UndoFullMat (Material)", multiEd.targetTitle);
                Assert.DoesNotContain(capture.Entries, e => e.Type == LogType.Error);
            }
            finally
            {
                Editor.m_AllowMultiObjectAccess = prevMulti;
                Debug.unityLogger.logHandler = prevHandler;
                Object.DestroyImmediate(multiEd);
            }
        }

        [Fact]
        public void IgnoredNoticePathsLogWhenUnimplementedFeaturesAreUsed()
        {
            using var pin = TestRelease.Pin(TestRelease.Measured);
            const string drawerShaderSrc = @"Shader ""Tests/DrawerShader""
{
    Properties
    {
        [Toggle] _UseThing (""Use Thing"", Float) = 0
    }
    SubShader { Pass { } }
}";
            var drawerShader = ShaderUtil.CreateShaderAsset(drawerShaderSrc, false);
            var mat = new Material(drawerShader) { name = "DrawerMat" };
            var prop = MaterialEditor.GetMaterialProperty(new Object[] { mat }, "_UseThing");
            var me = (MaterialEditor)Editor.CreateEditor(mat);

            string[] expectedIgnored =
            {
                "EditorGUIUtility.SetBoldDefaultFont",
                "UnityEditor.MaterialEditor.GetPropertyHeight.MaterialPropertyDrawer",
                "UnityEditor.MaterialEditor.ApplyMaterialPropertyDrawers.MaterialPropertyDrawer",
                "UnityEditor.MaterialEditor.BeginAnimatedCheck.AnimationMode",
                "MaterialProperty.EndProperty context menu",
                "MaterialProperty.EndProperty lock action",
            };
            foreach (var key in expectedIgnored) Stubs.Forget(key);

            var capture = new LogCapture();
            var prevHandler = Debug.unityLogger.logHandler;
            Debug.unityLogger.logHandler = capture;
            GameObject animGo = null;
            try
            {
                // 1. SetBoldDefaultFont(true) logs ignored font-switch notice.
                EditorGUIUtility.SetBoldDefaultFont(false);
                EditorGUIUtility.SetBoldDefaultFont(true);
                EditorGUIUtility.SetBoldDefaultFont(false);

                // 2. GetPropertyHeight & ApplyMaterialPropertyDrawers with [Toggle] drawer attribute.
                _ = me.GetPropertyHeight(prop);
                MaterialEditor.ApplyMaterialPropertyDrawers(mat);

                // 3. BeginAnimatedCheck with non-null m_RenderersForAnimationMode.
                animGo = new GameObject("AnimGo");
                var rend = animGo.AddComponent<MeshRenderer>();
                typeof(MaterialEditor).GetField("m_RenderersForAnimationMode", BindingFlags.Instance | BindingFlags.NonPublic)
                    .SetValue(me, new Renderer[] { rend });
                me.BeginAnimatedCheck(new Rect(0, 0, 100, 18), prop);
                me.EndAnimatedCheck();

                // 4. MaterialProperty.EndProperty context click and lock click.
                GUIUtility.BeginGUI(1, 777, 0);
                try
                {
                    MaterialProperty.ClearStack();
                    var rect = new Rect(0f, 0f, 200f, 20f);
                    Event.current = new Event { type = EventType.ContextClick, mousePosition = new Vector2(50f, 10f) };
                    MaterialEditor.BeginProperty(rect, prop);
                    MaterialEditor.EndProperty();

                    Event.current = new Event { type = EventType.MouseUp, button = 0, mousePosition = new Vector2(15f, 10f) };
                    MaterialEditor.BeginProperty(rect, prop);
                    MaterialEditor.EndProperty();
                }
                finally
                {
                    GUIUtility.EndGUI(1);
                }

                foreach (var key in expectedIgnored)
                    Assert.Contains(capture.Entries, e => e.Type == LogType.Warning && e.Message.Contains(key, StringComparison.Ordinal));
            }
            finally
            {
                Debug.unityLogger.logHandler = prevHandler;
                if (animGo != null) Object.DestroyImmediate(animGo);
                Object.DestroyImmediate(me);
            }
        }

        sealed class NullResolver : IReferenceResolver
        {
            public Object Resolve(ObjectRef reference, Type expected) => null;
        }

        sealed class SingleMatResolver : IReferenceResolver
        {
            readonly string m_Guid;
            readonly Material m_Mat;
            public SingleMatResolver(string guid, Material mat) { m_Guid = guid; m_Mat = mat; }
            public Object Resolve(ObjectRef reference, Type expected) => reference.Guid == m_Guid ? m_Mat : null;
        }
    }
}

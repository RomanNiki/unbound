using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    public class EditorTargetlessDefaultsTests
    {
        sealed class CapturingLogHandler : ILogHandler
        {
            public readonly List<(LogType Type, string Message)> Logs = new();
            public void LogFormat(LogType logType, Object context, string format, params object[] args) =>
                Logs.Add((logType, string.Format(format, args)));
            public void LogException(Exception exception, Object context) =>
                Logs.Add((LogType.Exception, exception.ToString()));
        }

        [Fact]
        public void TargetlessEditorsMatchUnityDefaultTargetTargetsAndSerializedObjectWithoutStubWarnings()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var prevHandler = Debug.unityLogger.logHandler;
            var capture = new CapturingLogHandler();
            Debug.unityLogger.logHandler = capture;
            try
            {
                var types = new[]
                {
                    typeof(Editor),
                    typeof(GameObjectInspector),
                    typeof(GenericInspector),
                    typeof(MaterialEditor),
                    typeof(TransformInspector),
                    typeof(ScriptedImporterEditor),
                };

                foreach (var type in types)
                {
                    var editor = (Editor)ScriptableObject.CreateInstance(type);
                    try
                    {
                        Assert.Null(editor.targets);
                        Assert.Throws<NullReferenceException>(() => _ = editor.target);
                        Assert.Throws<InvalidOperationException>(() => editor.target = null);

                        var so = editor.serializedObject;
                        Assert.NotNull(so);
                        Assert.Null(so.targetObject);
                        Assert.Empty(so.targetObjects);
                        Assert.Null(so.context);
                        Assert.False(so.forceChildVisibility);
                        Assert.False(so.hasModifiedProperties);
                        Assert.False(so.isEditingMultipleObjects);
                        Assert.Equal(64, so.maxArraySizeForMultiEditing);
                        Assert.False(so.isValid);
                        so.Update();
                        Assert.Null(so.targetObject);
                        Assert.Empty(so.targetObjects);
                    }
                    finally
                    {
                        Object.DestroyImmediate(editor);
                    }
                }

                // Zero Unbound stub warnings should be emitted when creating serializedObject for built-in inspectors.
                Assert.DoesNotContain(capture.Logs, entry => entry.Message.Contains("Unbound:", StringComparison.Ordinal));
            }
            finally
            {
                Debug.unityLogger.logHandler = prevHandler;
            }
        }

        [Fact]
        public void TargetlessMaterialEditorIsVisibleAndTextureImporterInspectorSerializedObjectThrowNre()
        {
            using var pin = TestRelease.Pin(TestRelease.Measured);
            var matEditor = ScriptableObject.CreateInstance<MaterialEditor>();
            var texInspector = (TextureImporterInspector)ScriptableObject.CreateInstance(typeof(TextureImporterInspector));
            var emptyTexInspector = (TextureImporterInspector)ScriptableObject.CreateInstance(typeof(TextureImporterInspector));
            try
            {
                Assert.Throws<NullReferenceException>(() => _ = matEditor.isVisible);

                Assert.Null(texInspector.targets);
                Assert.Throws<NullReferenceException>(() => _ = texInspector.target);
                Assert.Throws<NullReferenceException>(() => _ = texInspector.serializedObject);
                // Matches Unity 6000.0 Editor.cs:704-722: only ArgumentException clears m_SerializedObject.
                Assert.NotNull(texInspector.serializedObject);

                // Empty targets also fails PostSerializedObjectCreation (TextureImporterInspector.cs:679).
                emptyTexInspector.InternalSetTargets(Array.Empty<Object>());
                Assert.Throws<NullReferenceException>(() => _ = emptyTexInspector.serializedObject);
            }
            finally
            {
                Object.DestroyImmediate(matEditor);
                Object.DestroyImmediate(texInspector);
                Object.DestroyImmediate(emptyTexInspector);
            }
        }

        [Fact]
        public void CreateEditorInitializeInternalSetTargetsAndInspectorElementNullTargetsControl()
        {
            var prevHandler = Debug.unityLogger.logHandler;
            var capture = new CapturingLogHandler();
            Debug.unityLogger.logHandler = capture;
            var go = new GameObject("TargetControl");
            var otherGo = new GameObject("OtherTargetControl");
            Editor editor = null;
            Editor cached = null;
            try
            {
                editor = Editor.CreateEditor(go);
                Assert.NotNull(editor);
                Assert.IsType<GameObjectInspector>(editor);
                Assert.Same(go, editor.target);
                Assert.Single(editor.targets, go);
                var so = editor.serializedObject;
                Assert.NotNull(so);
                Assert.True(so.isValid);
                Assert.Same(go, so.targetObject);
                Assert.Equal(64, so.maxArraySizeForMultiEditing);
                Assert.DoesNotContain(capture.Logs, entry => entry.Message.Contains("Unbound:", StringComparison.Ordinal));

                // Public Editor.Initialize matches Unity 6000.0 Editor.cs:1487-1490.
                Assert.Throws<InvalidOperationException>(() => editor.Initialize(new Object[] { otherGo }));

                // Create InspectorElement while editor has live targets, then clear targets via
                // InternalSetTargets(null): matches Unity 6000.0 Editor.cs:773 by preserving m_SerializedObject,
                // while InspectorElement.Bind still exercises the m_Editor.targets != null guard.
                var inspectorElement = new InspectorElement(editor);
                editor.InternalSetTargets(null);
                Assert.Null(editor.targets);
                Assert.Throws<NullReferenceException>(() => _ = editor.target);
                Assert.Same(so, editor.serializedObject);

                inspectorElement.Bind(new SerializedObject(otherGo));
                Assert.NotNull(inspectorElement.editor);
                Assert.Same(otherGo, inspectorElement.editor.target);

                // CreateCachedEditorWithContext uses ArrayUtility.ArrayEquals (Unity 6000.0 Editor.cs:630):
                // (null, null) keeps cached; (null, [otherGo]) replaces it; ([otherGo], null) destroys it.
                cached = ScriptableObject.CreateInstance<GameObjectInspector>();
                var originalCached = cached;
                Editor.CreateCachedEditorWithContext((Object[])null, null, null, ref cached);
                Assert.Same(originalCached, cached);
                Editor.CreateCachedEditorWithContext(new Object[] { otherGo }, null, null, ref cached);
                Assert.NotNull(cached);
                Assert.NotSame(originalCached, cached);
                Assert.Same(otherGo, cached.target);
                Editor.CreateCachedEditorWithContext((Object[])null, null, null, ref cached);
                Assert.Null(cached);
            }
            finally
            {
                Debug.unityLogger.logHandler = prevHandler;
                if (cached != null) Object.DestroyImmediate(cached);
                if (editor != null) Object.DestroyImmediate(editor);
                Object.DestroyImmediate(otherGo);
                Object.DestroyImmediate(go);
            }
        }
    }
}

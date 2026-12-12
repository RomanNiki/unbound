using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

using Unbound.Runtime;

namespace Unbound.Mcp
{
    using Editor = UnityEditor.Editor;
    using EditorGuiStream = Unbound.Editor.EditorGuiStream;
    using EditorSession = Unbound.Editor.EditorSession;
    using EditModeView = Unbound.Editor.EditModeView;
    internal static partial class EditMcpBridge
    {
        sealed class CachedCustomEditor
        {
            internal Editor Editor;
            internal Object Target;
            internal Type EditorType;
            internal VisualElement UitkRoot;
            internal Panel UitkPanel;
            internal bool CheckedUitk;
        }

        const int MaxCachedCustomEditors = 64;
        static readonly Dictionary<int, CachedCustomEditor> s_CustomEditors = new Dictionary<int, CachedCustomEditor>();
        static int s_CustomEditorsDomainGeneration = -1;
        static long s_CustomEditorsSessionGeneration = -1;

        internal static void ClearCustomEditorCache()
        {
            if (s_CustomEditors.Count == 0)
            {
                s_CustomEditorsDomainGeneration = GameDomain.Generation;
                s_CustomEditorsSessionGeneration = EditorSession.SessionGeneration;
                return;
            }
            foreach (var entry in s_CustomEditors.Values)
                DisposeCachedEditor(entry);
            s_CustomEditors.Clear();
            s_CustomEditorsDomainGeneration = GameDomain.Generation;
            s_CustomEditorsSessionGeneration = EditorSession.SessionGeneration;
        }

        static void DisposeCachedEditor(CachedCustomEditor entry)
        {
            if (entry == null) return;
            try { entry.UitkRoot?.RemoveFromHierarchy(); } catch { }
            try { entry.UitkPanel?.Dispose(); } catch { }
            entry.UitkRoot = null;
            entry.UitkPanel = null;
            if (entry.Editor != null && !entry.Editor.m_Destroyed)
            {
                try { Object.DestroyImmediate(entry.Editor); } catch { }
            }
            entry.Editor = null;
        }

        static void EnsureCustomEditorCacheCurrent()
        {
            if (s_CustomEditorsDomainGeneration != GameDomain.Generation
                || s_CustomEditorsSessionGeneration != EditorSession.SessionGeneration)
            {
                ClearCustomEditorCache();
            }
        }

        static bool HasCustomPropertyDrawer(Object target)
        {
            if (target == null || target.m_Destroyed) return false;
            if (target is not MonoBehaviour && target is not ScriptableObject) return false;

            using var so = new SerializedObject(target);
            if (!so.isValid) return false;
            var it = so.GetIterator();
            int visited = 0;
            for (bool enter = true; it.NextVisible(enter) && visited < 256; enter = false, visited++)
            {
                if (it.propertyPath == "m_Script") continue;
                var drawers = DrawerDispatch.For(it);
                if (drawers.PropertyDrawers != null)
                {
                    for (int i = 0; i < drawers.PropertyDrawers.Count; i++)
                    {
                        if (DrawerNesting.IsGameDrawer(drawers.PropertyDrawers[i]))
                            return true;
                    }
                }
                if (drawers.Decorators != null)
                {
                    for (int i = 0; i < drawers.Decorators.Count; i++)
                    {
                        if (DrawerNesting.IsGameDrawer(drawers.Decorators[i]))
                            return true;
                    }
                }
            }
            return false;
        }

        static bool IsBuiltInRenderPipelineEditor(Type editorType)
        {
            for (var t = editorType; t != null && t != typeof(Editor); t = t.BaseType)
            {
                string ns = t.Namespace ?? "";
                if (ns.StartsWith("UnityEditor.Rendering.", StringComparison.Ordinal)
                    || ns.StartsWith("UnityEditor.Universal", StringComparison.Ordinal)
                    || string.Equals(t.FullName, "UnityEditor.CameraEditor", StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        static CachedCustomEditor GetOrCreateCustomEditor(Object target, Type explicitEditorType)
        {
            EnsureCustomEditorCacheCurrent();
            int id = target.GetInstanceID();
            if (s_CustomEditors.TryGetValue(id, out var cached))
            {
                if (cached.Editor != null && !cached.Editor.m_Destroyed
                    && ReferenceEquals(cached.Target, target)
                    && (explicitEditorType == null || cached.EditorType == explicitEditorType))
                {
                    return cached;
                }
                DisposeCachedEditor(cached);
                s_CustomEditors.Remove(id);
            }

            if (s_CustomEditors.Count >= MaxCachedCustomEditors)
                ClearCustomEditorCache();

            var editor = explicitEditorType != null
                ? Editor.CreateEditor(target, explicitEditorType)
                : Editor.CreateEditor(target);
            if (editor == null) return null;

            var entry = new CachedCustomEditor
            {
                Editor = editor,
                Target = target,
                EditorType = editor.GetType(),
            };
            s_CustomEditors[id] = entry;
            return entry;
        }

        static JsonNode HandleEditorGuiInspector(JsonElement args)
        {
            string targetId = RequireString(args, "targetId");
            var target = RequireObject(targetId, "targetId");
            var events = EditorGuiStream.ParseEvents(args);

            Type customEditorType = CustomEditorAttributes.FindCustomEditorTypeByType(target.GetType(), multiEdit: false);
            bool isBuiltinRpCameraOrLightEditor = IsBuiltInRenderPipelineEditor(customEditorType);
            bool isUserCustomEditor = customEditorType != null
                && customEditorType.Assembly != typeof(Editor).Assembly
                && !isBuiltinRpCameraOrLightEditor;
            bool hasCustomDrawer = !isUserCustomEditor && HasCustomPropertyDrawer(target);

            if (!isUserCustomEditor && !hasCustomDrawer)
            {
                return new JsonObject
                {
                    ["hasCustomEditor"] = false,
                    ["commands"] = new JsonArray(),
                };
            }

            var entry = GetOrCreateCustomEditor(target, isUserCustomEditor ? customEditorType : null);
            if (entry == null || entry.Editor == null)
            {
                return new JsonObject
                {
                    ["hasCustomEditor"] = false,
                    ["commands"] = new JsonArray(),
                };
            }

            string editorTypeName = entry.EditorType?.FullName ?? entry.Editor.GetType().FullName;
            try
            {
                if (!entry.CheckedUitk)
                {
                    entry.CheckedUitk = true;
                    var uitk = entry.Editor.CreateInspectorGUI();
                    if (uitk != null)
                    {
                        entry.UitkRoot = uitk;
                        entry.UitkPanel = new Panel(entry.Editor, ContextType.Editor, EventDispatcher.CreateDefault());
                        entry.UitkPanel.visualTree.Add(uitk);
                        var so = entry.Editor.GetSerializedObjectInternal();
                        if (so != null) BindingExtensions.Bind(uitk, so);
                    }
                }

                List<GuiStreamCommand> cmds;
                bool changed;
                if (entry.UitkRoot != null)
                {
                    cmds = EditorGuiStream.RecordVisualElement(
                        entry.UitkRoot,
                        entry.Editor.GetSerializedObjectInternal(),
                        entry.Editor.GetInstanceID(),
                        events,
                        out changed);
                }
                else
                {
                    cmds = EditorGuiStream.Record(
                        entry.Editor.GetInstanceID(),
                        events,
                        () => entry.Editor.OnInspectorGUI(),
                        out changed);
                }

                if (changed)
                    MarkObjectSceneDirty(target);

                return new JsonObject
                {
                    ["hasCustomEditor"] = true,
                    ["editorType"] = editorTypeName,
                    ["commands"] = EditorGuiStream.CommandsToJson(cmds),
                };
            }
            catch (TargetInvocationException tie) when (tie.InnerException != null)
            {
                return new JsonObject
                {
                    ["hasCustomEditor"] = true,
                    ["editorType"] = editorTypeName,
                    ["commands"] = new JsonArray(),
                    ["error"] = tie.InnerException.Message,
                };
            }
            catch (Exception ex)
            {
                return new JsonObject
                {
                    ["hasCustomEditor"] = true,
                    ["editorType"] = editorTypeName,
                    ["commands"] = new JsonArray(),
                    ["error"] = ex.Message,
                };
            }
        }

        static string MakeWindowId(EditorWindow window) =>
            $"win:{EditorSession.SessionGeneration}:{window.GetInstanceID()}";

        static string WindowTitle(EditorWindow window)
        {
            if (window == null) return "EditorWindow";
            string text = window.titleContent?.text;
            return !string.IsNullOrEmpty(text) ? text : window.GetType().Name;
        }

        static EditorWindow FindOpenWindow(string windowId)
        {
            if (string.IsNullOrWhiteSpace(windowId)) return null;
            int instanceId = 0;
            var parts = windowId.Split(':');
            if (parts.Length == 3 && parts[0] == "win")
            {
                if (!long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long gen)
                    || gen != EditorSession.SessionGeneration)
                    return null;
                if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out instanceId))
                    return null;
            }
            else if (!int.TryParse(windowId, NumberStyles.Integer, CultureInfo.InvariantCulture, out instanceId))
            {
                return null;
            }

            var open = EditorWindow.OpenWindows;
            for (int i = 0; i < open.Count; i++)
            {
                var w = open[i];
                if (w != null && !w.m_Destroyed && w.GetInstanceID() == instanceId)
                    return w;
            }
            return null;
        }

        static JsonNode HandleEditorGuiWindows(JsonElement args)
        {
            var arr = new JsonArray();
            var open = EditorWindow.OpenWindows;
            for (int i = 0; i < open.Count; i++)
            {
                var w = open[i];
                if (w == null || w.m_Destroyed) continue;
                arr.Add(new JsonObject
                {
                    ["windowId"] = MakeWindowId(w),
                    ["typeName"] = w.GetType().FullName ?? w.GetType().Name,
                    ["title"] = WindowTitle(w),
                });
            }
            return new JsonObject
            {
                ["windows"] = arr,
            };
        }

        static JsonNode HandleEditorGuiWindowRender(JsonElement args)
        {
            string windowId = RequireString(args, "windowId");
            var win = FindOpenWindow(windowId);
            if (win == null)
                throw new McpError("not_found", $"EditorWindow '{windowId}' is not open.");

            var events = EditorGuiStream.ParseEvents(args);
            string title = WindowTitle(win);
            string typeName = win.GetType().FullName ?? win.GetType().Name;

            try
            {
                var onGui = ScriptMessages.Find(win.GetType(), "OnGUI", Type.EmptyTypes);
                List<GuiStreamCommand> cmds;
                if (onGui != null)
                {
                    cmds = EditorGuiStream.Record(
                        win.GetInstanceID(),
                        events,
                        () => onGui.Invoke(win, null),
                        out _);
                    if (cmds.Count == 0 && win.rootVisualElement != null && win.rootVisualElement.childCount > 0)
                    {
                        cmds = EditorGuiStream.RecordVisualElement(
                            win.rootVisualElement,
                            null,
                            win.GetInstanceID(),
                            events,
                            out _);
                    }
                }
                else
                {
                    if (win.rootVisualElement != null && win.rootVisualElement.childCount == 0)
                    {
                        var createGui = ScriptMessages.Find(win.GetType(), "CreateGUI", Type.EmptyTypes);
                        createGui?.Invoke(win, null);
                    }
                    cmds = win.rootVisualElement != null && win.rootVisualElement.childCount > 0
                        ? EditorGuiStream.RecordVisualElement(
                            win.rootVisualElement,
                            null,
                            win.GetInstanceID(),
                            events,
                            out _)
                        : new List<GuiStreamCommand>();
                }

                // Refresh title in case OnGUI updated titleContent.
                title = WindowTitle(win);

                return new JsonObject
                {
                    ["hasCustomEditor"] = true,
                    ["editorType"] = typeName,
                    ["title"] = title,
                    ["commands"] = EditorGuiStream.CommandsToJson(cmds),
                };
            }
            catch (TargetInvocationException tie) when (tie.InnerException != null)
            {
                return new JsonObject
                {
                    ["hasCustomEditor"] = true,
                    ["editorType"] = typeName,
                    ["title"] = title,
                    ["commands"] = new JsonArray(),
                    ["error"] = tie.InnerException.Message,
                };
            }
            catch (Exception ex)
            {
                return new JsonObject
                {
                    ["hasCustomEditor"] = true,
                    ["editorType"] = typeName,
                    ["title"] = title,
                    ["commands"] = new JsonArray(),
                    ["error"] = ex.Message,
                };
            }
        }

        static JsonNode HandleEditorGuiWindowClose(JsonElement args)
        {
            string windowId = RequireString(args, "windowId");
            var win = FindOpenWindow(windowId);
            if (win == null)
            {
                return new JsonObject
                {
                    ["windowId"] = windowId,
                    ["closed"] = false,
                };
            }
            win.Close();
            return new JsonObject
            {
                ["windowId"] = windowId,
                ["closed"] = true,
            };
        }
    }
}

using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace UnityEditor
{
    /// <summary>
    /// GPU object picking and screen-space vertex snapping for <see cref="HandleUtility"/>:
    /// <see cref="PickGameObject"/>, <see cref="PickRectObjects"/>, <see cref="FindNearestVertex"/>,
    /// and <see cref="FindSelectionBaseForPicking"/>.
    /// </summary>
    public sealed partial class HandleUtility
    {
        static readonly int s_SelectionIdProp = Shader.PropertyToID("_SelectionID");
        static readonly List<(Renderer Renderer, int Submesh)> s_PickEntries = new List<(Renderer, int)>();
        static readonly List<Material> s_PickMaterials = new List<Material>();
        static readonly HashSet<GameObject> s_IgnoreSet = new HashSet<GameObject>();
        static readonly HashSet<GameObject> s_FilterSet = new HashSet<GameObject>();
        static readonly HashSet<Transform> s_VertexIgnoreSet = new HashSet<Transform>();
        static readonly HashSet<GameObject> s_RectSeen = new HashSet<GameObject>();
        static readonly List<GameObject> s_RectResults = new List<GameObject>();
        static readonly Stack<Transform> s_WalkStack = new Stack<Transform>();
        static readonly Plane[] s_FrustumPlanes = new Plane[6];
        static CommandBuffer s_PickCmd;
        static RenderTexture s_PickRT;

        internal static Transform[] ignoreRaySnapObjects;

        static bool VisualMeasured(string member)
        {
            if (Compat.EditorHandlesVisualMeasured) return true;
            Stubs.NotImplemented("UnityEditor.HandleUtility." + member);
            return false;
        }

        /// <summary>Finds the selection-base GameObject for picking: walks up the hierarchy for a
        /// component with <see cref="SelectionBaseAttribute"/>, falling back to the outermost prefab
        /// instance root when present.</summary>
        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        internal static GameObject FindSelectionBaseForPicking(Transform transform)
        {
            if (!VisualMeasured(nameof(FindSelectionBaseForPicking))) return default;
            if (transform == null) return null;
            return FindSelectionBaseForPickingCore(transform.gameObject);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        internal static GameObject FindSelectionBaseForPicking(GameObject go)
        {
            if (!VisualMeasured(nameof(FindSelectionBaseForPicking))) return default;
            if (go == null) return null;
            return FindSelectionBaseForPickingCore(go);
        }

        static GameObject FindSelectionBaseForPickingCore(GameObject go)
        {
            if (go == null) return null;

            Transform prefabBase = null;
            bool isPrefabPart = PrefabUtility.IsPartOfNonAssetPrefabInstance(go);
            if (isPrefabPart)
            {
                GameObject outerRoot = PrefabUtility.GetOutermostPrefabInstanceRoot(go);
                prefabBase = outerRoot != null ? outerRoot.transform : null;

                if (go.transform.parent == null || go.transform.parent.gameObject == null)
                    return null;

                var parentGo = go.transform.parent.gameObject;
                if (PrefabUtility.IsPartOfNonAssetPrefabInstance(parentGo))
                {
                    GameObject parentOuter = PrefabUtility.GetOutermostPrefabInstanceRoot(parentGo);
                    if (prefabBase != (parentOuter != null ? parentOuter.transform : null))
                        return null;
                }
            }

            var sv = SceneVisibilityManager.instance;
            GameObject outerMostSelectableRoot = null;
            GameObject prefabBaseGo = null;

            for (Transform tr = go.transform; tr != null; tr = tr.parent)
            {
                var current = tr.gameObject;
                if (!sv.IsPickingDisabled(current))
                {
                    if (tr == prefabBase && prefabBaseGo == null)
                        prefabBaseGo = current;

                    if (isPrefabPart)
                    {
                        GameObject nestedRoot = PrefabUtility.GetNearestPrefabInstanceRoot(tr);
                        if (nestedRoot != null && tr == nestedRoot.transform)
                            outerMostSelectableRoot = current;
                    }

                    if (HasSelectionBaseAttribute(current))
                        return current;
                }
            }

            return prefabBaseGo ?? outerMostSelectableRoot;
        }

        static readonly List<Component> s_SelectionBaseComponents = new List<Component>();

        static bool HasSelectionBaseAttribute(GameObject go)
        {
            s_SelectionBaseComponents.Clear();
            go.GetComponents(s_SelectionBaseComponents);
            for (int i = 0; i < s_SelectionBaseComponents.Count; i++)
            {
                var comp = s_SelectionBaseComponents[i];
                if (comp == null) continue;
                if (Attribute.IsDefined(comp.GetType(), typeof(SelectionBaseAttribute), inherit: true))
                {
                    s_SelectionBaseComponents.Clear();
                    return true;
                }
            }
            s_SelectionBaseComponents.Clear();
            return false;
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static GameObject PickGameObject(Vector2 position, out int materialIndex) =>
            PickGameObject(position, false, null, null, out materialIndex);

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static GameObject PickGameObject(Vector2 position, GameObject[] ignore, out int materialIndex) =>
            PickGameObject(position, false, ignore, null, out materialIndex);

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static GameObject PickGameObject(Vector2 position, bool selectPrefabRoot) =>
            PickGameObject(position, selectPrefabRoot, null, null, out _);

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static GameObject PickGameObject(Vector2 position, bool selectPrefabRoot, GameObject[] ignore) =>
            PickGameObject(position, selectPrefabRoot, ignore, null, out _);

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static GameObject PickGameObject(Vector2 position, bool selectPrefabRoot, GameObject[] ignore, GameObject[] filter) =>
            PickGameObject(position, selectPrefabRoot, ignore, filter, out _);

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static GameObject PickGameObject(Vector2 position, GameObject[] ignore, GameObject[] selection, out int materialIndex) =>
            PickGameObject(position, false, ignore, selection, out materialIndex);

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static GameObject PickGameObject(Vector2 position, bool selectPrefabRoot, GameObject[] ignore, GameObject[] filter, out int materialIndex)
        {
            materialIndex = 0;
            if (!VisualMeasured(nameof(PickGameObject))) return null;
            Camera cam = Camera.current;
            if (cam == null) throw new NullReferenceException("Object reference not set to an instance of an object.");
            if (EditorGUIUtility.pixelsPerPoint != 1f)
                Stubs.Ignored("HandleUtility.PickGameObject.PixelsPerPoint",
                    "HandleUtility.PickGameObject with EditorGUIUtility.pixelsPerPoint != 1 is not measured");
            if (!Native.IsReady) return null;

            Vector2 pixel = GUIPointToScreenPixels(position);
            Rect vp = cam.pixelRect;
            int w = Mathf.Max(1, Mathf.RoundToInt(vp.width));
            int h = Mathf.Max(1, Mathf.RoundToInt(vp.height));
            int px = Mathf.FloorToInt(pixel.x - vp.x);
            int py = Mathf.FloorToInt(pixel.y - vp.y);
            if (px < 0 || py < 0 || px >= w || py >= h) return null;

            if (!RenderPickBuffer(cam, w, h, ignore, filter)) return null;
            try
            {
                byte[] sample = Native.ReadPixels(s_PickRT.EnsureCreated(), px, py, 1, 1, false);
                if (sample == null || sample.Length < 4) return null;

                int id = sample[0] | (sample[1] << 8) | (sample[2] << 16) | (sample[3] << 24);
                if (id <= 0 || id > s_PickEntries.Count) return null;
                var (renderer, submesh) = s_PickEntries[id - 1];
                if (renderer == null) return null;
                GameObject hit = renderer.gameObject;
                if (selectPrefabRoot)
                {
                    GameObject pickedRoot = FindSelectionBaseForPickingCore(hit) ?? hit;
                    Transform activeTr = Selection.activeTransform;
                    GameObject selectionRoot = activeTr != null
                        ? (FindSelectionBaseForPickingCore(activeTr.gameObject) ?? activeTr.gameObject)
                        : null;
                    if (pickedRoot == selectionRoot)
                    {
                        materialIndex = submesh;
                        return hit;
                    }
                    materialIndex = 0;
                    return pickedRoot;
                }
                materialIndex = submesh;
                return hit;
            }
            finally
            {
                s_PickEntries.Clear();
            }
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static GameObject[] PickRectObjects(Rect rect) => PickRectObjects(rect, true);

        static void AddPickedRectObject(GameObject go, bool selectPrefabRootsOnly)
        {
            if (go == null) return;
            GameObject target = go;
            if (selectPrefabRootsOnly)
            {
                var prefabRoot = PrefabUtility.GetOutermostPrefabInstanceRoot(go);
                if (prefabRoot != null)
                {
                    Stubs.Ignored("HandleUtility.PickRectObjects.PrefabRoot",
                        "prefab-instance root selection in HandleUtility.PickRectObjects is not measured");
                    target = prefabRoot;
                }
            }
            if (target != null && s_RectSeen.Add(target)) s_RectResults.Add(target);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static GameObject[] PickRectObjects(Rect rect, bool selectPrefabRootsOnly)
        {
            if (!VisualMeasured(nameof(PickRectObjects))) return Array.Empty<GameObject>();
            Camera cam = Camera.current;
            if (cam == null) throw new NullReferenceException("Object reference not set to an instance of an object.");
            if (EditorGUIUtility.pixelsPerPoint != 1f)
                Stubs.Ignored("HandleUtility.PickRectObjects.PixelsPerPoint",
                    "HandleUtility.PickRectObjects with EditorGUIUtility.pixelsPerPoint != 1 is not measured");
            if (cam.orthographic)
                Stubs.Ignored("HandleUtility.PickRectObjects.Orthographic",
                    "HandleUtility.PickRectObjects with an orthographic camera is not measured");

            Rect px = EditorGUIUtility.PointsToPixels(rect);
            float w = Mathf.Max(1f, cam.pixelWidth);
            float h = Mathf.Max(1f, cam.pixelHeight);
            float xMin = Mathf.Min(px.xMin, px.xMax) / w;
            float xMax = Mathf.Max(px.xMin, px.xMax) / w;
            // GUI y goes top-down; viewport y goes bottom-up.
            float yMin = 1f - Mathf.Max(px.yMin, px.yMax) / h;
            float yMax = 1f - Mathf.Min(px.yMin, px.yMax) / h;
            if (xMax <= xMin || yMax <= yMin) return Array.Empty<GameObject>();

            var sv = SceneVisibilityManager.instance;
            GeometryUtility.CalculateFrustumPlanes(cam, s_FrustumPlanes);
            s_RectSeen.Clear();
            s_RectResults.Clear();
            s_WalkStack.Clear();
            try
            {
                // 1. Renderers (frustum-culled, no depth occlusion — matches Unity 6000.0 PickRectObjects).
                foreach (var renderer in RenderRegistry.Renderers)
                {
                    if (renderer == null || !renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
                    var go = renderer.gameObject;
                    if ((cam.cullingMask & (1 << go.layer)) == 0) continue;
                    if (sv.IsPickingDisabled(go) || sv.IsHidden(go)) continue;
                    if (!GeometryUtility.TestPlanesAABB(s_FrustumPlanes, renderer.bounds)) continue;
                    if (RendererIntersectsViewportRect(cam, renderer, xMin, xMax, yMin, yMax))
                        AddPickedRectObject(go, selectPrefabRootsOnly);
                }

                // 2. Built-in gizmo components (Camera, Light, AudioSource) in a zero-allocation loaded-scene walk.
                float minZ = cam.orthographic ? cam.nearClipPlane : 0f;
                float farClip = cam.farClipPlane;
                int cullingMask = cam.cullingMask;
                void VisitScene(SceneData scene)
                {
                    if (scene == null) return;
                    var roots = scene.Roots;
                    for (int r = 0; r < roots.Count; r++)
                    {
                        var root = roots[r];
                        if (root == null || root.m_Destroyed) continue;
                        s_WalkStack.Push(root.m_Transform);
                        while (s_WalkStack.Count > 0)
                        {
                            var tr = s_WalkStack.Pop();
                            var go = tr.m_GameObject;
                            if (go == null || go.m_Destroyed || !go.m_IsActive || go.m_AwaitingSceneAwake) continue;
                            var children = tr.m_Children;
                            for (int ci = children.Count - 1; ci >= 0; ci--)
                                s_WalkStack.Push(children[ci]);
                            if ((go.HideFlagsNoThrow & HideFlags.DontSave) == HideFlags.DontSave) continue;
                            if ((cullingMask & (1 << go.layer)) == 0) continue;
                            if (sv.IsPickingDisabled(go) || sv.IsHidden(go)) continue;
                            bool hasGizmo = false;
                            var comps = go.m_Components;
                            for (int i = 0; i < comps.Count; i++)
                            {
                                var c = comps[i];
                                if (c == null || c.m_Destroyed) continue;
                                if (c is Camera || c is Light || c is AudioSource)
                                    hasGizmo = true;
                                else if (c is RectTransform)
                                    Stubs.Ignored("HandleUtility.PickRectObjects.RectTransform",
                                        "RectTransform rect picking in HandleUtility.PickRectObjects is not measured");
                            }
                            if (!hasGizmo) continue;
                            Vector3 vp = cam.WorldToViewportPoint(tr.position);
                            if (vp.z >= minZ && vp.z <= farClip && vp.x >= xMin && vp.x < xMax && vp.y >= yMin && vp.y < yMax)
                                AddPickedRectObject(go, selectPrefabRootsOnly);
                        }
                    }
                }
                var loaded = SceneRegistry.Loaded;
                for (int si = 0; si < loaded.Count; si++) VisitScene(loaded[si]);
                VisitScene(SceneRegistry.ExistingDontDestroyOnLoad);

                return s_RectResults.ToArray();
            }
            finally
            {
                s_WalkStack.Clear();
                s_RectSeen.Clear();
                s_RectResults.Clear();
            }
        }

        static bool RendererIntersectsViewportRect(Camera cam, Renderer renderer, float xMin, float xMax, float yMin, float yMax)
        {
            Mesh mesh = null;
            Matrix4x4 l2w = renderer.transform.localToWorldMatrix;
            if (renderer is MeshRenderer)
            {
                if (renderer.TryGetComponent<MeshFilter>(out var mf))
                    mesh = mf.sharedMesh;
            }
            else if (renderer is SkinnedMeshRenderer smr)
            {
                mesh = smr.DrawGeometry(out l2w);
            }
            else
            {
                Stubs.Ignored("HandleUtility.PickRectObjects." + renderer.GetType().Name,
                    "does not rect-pick " + renderer.GetType().Name + " (only MeshRenderer and SkinnedMeshRenderer are measured)");
                return false;
            }

            if (mesh == null) return false;
            var verts = mesh.EngineVertices();
            if (verts == null || verts.Length == 0) return false;

            // Match Unity 6000.0.71f1 PickRectObjects (tests/projects/handlesvisual pick.rectHalfFront,
            // pick.rectSpanningQuad, pick.rectFarClipped, pick.rectDiagonalMiss):
            // all mesh vertices must project inside the marquee rect (in front of camera and within far clip).
            float minZ = cam.orthographic ? cam.nearClipPlane : 0f;
            float farClip = cam.farClipPlane;
            for (int i = 0; i < verts.Length; i++)
            {
                Vector3 vp = cam.WorldToViewportPoint(l2w.MultiplyPoint3x4(verts[i]));
                if (vp.z < minZ || vp.z > farClip) return false;
                if (vp.x < xMin || vp.x >= xMax || vp.y < yMin || vp.y >= yMax) return false;
            }
            return true;
        }

        internal static Mesh ResolvePickGameObjectMesh(Renderer renderer)
        {
            if (renderer is MeshRenderer)
            {
                return renderer.TryGetComponent<MeshFilter>(out var mf) ? mf.sharedMesh : null;
            }
            if (renderer is SkinnedMeshRenderer smr)
            {
                return smr.sharedMesh;
            }
            Stubs.Ignored("HandleUtility.PickGameObject." + renderer.GetType().Name,
                "does not pick " + renderer.GetType().Name + " (only MeshRenderer and SkinnedMeshRenderer are picked)");
            return null;
        }

        static bool RenderPickBuffer(Camera cam, int width, int height, GameObject[] ignore, GameObject[] filter)
        {
            var shader = BuiltinShaders.Internal("Hidden/OpaqueSelection");
            if (shader == null) return false;

            EnsurePickTargets(width, height);
            s_IgnoreSet.Clear();
            s_FilterSet.Clear();
            s_PickEntries.Clear();
            s_PickCmd ??= new CommandBuffer { name = "HandleUtility.Pick" };
            bool ok = false;
            try
            {
                if (ignore != null)
                    for (int i = 0; i < ignore.Length; i++)
                        if (ignore[i] != null) s_IgnoreSet.Add(ignore[i]);

                if (filter != null)
                    for (int i = 0; i < filter.Length; i++)
                        if (filter[i] != null) s_FilterSet.Add(filter[i]);
                bool hasFilter = s_FilterSet.Count > 0;

                GeometryUtility.CalculateFrustumPlanes(cam, s_FrustumPlanes);
                var sv = SceneVisibilityManager.instance;

                s_PickCmd.Clear();
                s_PickCmd.SetRenderTarget(s_PickRT);
                s_PickCmd.ClearRenderTarget(true, true, Color.clear);
                s_PickCmd.SetViewport(new Rect(0f, 0f, width, height));
                s_PickCmd.SetViewProjectionMatrices(cam.worldToCameraMatrix, cam.projectionMatrix);

                int nextId = 1;
                foreach (var renderer in RenderRegistry.Renderers)
                {
                    if (renderer == null || !renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
                    var go = renderer.gameObject;
                    if ((cam.cullingMask & (1 << go.layer)) == 0) continue;
                    if (sv.IsPickingDisabled(go) || sv.IsHidden(go)) continue;
                    if (s_IgnoreSet.Contains(go)) continue;
                    if (hasFilter && !s_FilterSet.Contains(go)) continue;
                    var mesh = ResolvePickGameObjectMesh(renderer);
                    if (mesh == null) continue;
                    if (!GeometryUtility.TestPlanesAABB(s_FrustumPlanes, renderer.bounds)) continue;

                    int matCount = renderer.m_Materials?.Length ?? 0;
                    int submeshes = Math.Max(1, Math.Min(mesh.subMeshCount, matCount));
                    for (int sub = 0; sub < submeshes; sub++)
                    {
                        int id = nextId++;
                        s_PickEntries.Add((renderer, sub));
                        while (s_PickMaterials.Count < id) s_PickMaterials.Add(null);
                        var mat = s_PickMaterials[id - 1];
                        if (mat == null || mat.shader != shader)
                        {
                            if (mat != null) UnityEngine.Object.DestroyImmediate(mat);
                            s_PickMaterials[id - 1] = mat = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
                        }
                        mat.SetVector(s_SelectionIdProp, EncodeSelectionId(id));
                        s_PickCmd.DrawRenderer(renderer, mat, sub, 0);
                    }
                }
                var savedStream = GfxStream.Current;
                try { Graphics.ExecuteCommandBuffer(s_PickCmd); }
                finally { GfxStream.Restore(savedStream); }
                ok = true;
                return true;
            }
            finally
            {
                s_PickCmd.Clear();
                s_IgnoreSet.Clear();
                s_FilterSet.Clear();
                if (!ok) s_PickEntries.Clear();
            }
        }

        static void EnsurePickTargets(int width, int height)
        {
            if (s_PickRT == null || s_PickRT.width != width || s_PickRT.height != height)
            {
                if (s_PickRT != null) { s_PickRT.Release(); UnityEngine.Object.DestroyImmediate(s_PickRT); }
                // Linear RGBA8 UNorm so raw selection ID bytes are never sRGB-encoded.
                s_PickRT = new RenderTexture(width, height, 24, GraphicsFormat.R8G8B8A8_UNorm)
                {
                    name = "HandleUtilityPickRT",
                    hideFlags = HideFlags.HideAndDontSave,
                };
                s_PickRT.Create();
            }
        }

        // ------------------------------------------------------------ FindNearestVertex

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static bool FindNearestVertex(Vector2 guiPoint, out Vector3 vertex, out GameObject gameObject) =>
            FindNearestVertex(guiPoint, null, ignoreRaySnapObjects, out vertex, out gameObject);

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static bool FindNearestVertex(Vector2 guiPoint, Transform[] objectsToSearch, out Vector3 vertex, out GameObject gameObject) =>
            FindNearestVertex(guiPoint, objectsToSearch, ignoreRaySnapObjects, out vertex, out gameObject);

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static bool FindNearestVertex(Vector2 guiPoint, out Vector3 vertex) =>
            FindNearestVertex(guiPoint, null, ignoreRaySnapObjects, out vertex, out _);

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static bool FindNearestVertex(Vector2 guiPoint, Transform[] objectsToSearch, out Vector3 vertex) =>
            FindNearestVertex(guiPoint, objectsToSearch, ignoreRaySnapObjects, out vertex, out _);

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static bool FindNearestVertex(Vector2 guiPoint, Transform[] objectsToSearch, Transform[] objectsToIgnore, out Vector3 vertex) =>
            FindNearestVertex(guiPoint, objectsToSearch, objectsToIgnore, out vertex, out _);

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static bool FindNearestVertex(Vector2 guiPoint, Transform[] objectsToSearch, Transform[] objectsToIgnore, out Vector3 vertex, out GameObject gameObject)
        {
            vertex = Vector3.zero;
            gameObject = null;
            if (!VisualMeasured(nameof(FindNearestVertex))) return false;
            Camera cam = Camera.current;
            if (cam == null) throw new NullReferenceException("Object reference not set to an instance of an object.");
            if (EditorGUIUtility.pixelsPerPoint != 1f)
                Stubs.Ignored("HandleUtility.FindNearestVertex.PixelsPerPoint",
                    "HandleUtility.FindNearestVertex with EditorGUIUtility.pixelsPerPoint != 1 is not measured");

            Vector2 screenTarget = EditorGUIUtility.PointsToPixels(guiPoint);
            screenTarget.y = cam.pixelRect.yMax - screenTarget.y;
            s_VertexIgnoreSet.Clear();
            if (objectsToIgnore != null)
                for (int i = 0; i < objectsToIgnore.Length; i++)
                    if (objectsToIgnore[i] != null) s_VertexIgnoreSet.Add(objectsToIgnore[i]);

            try
            {
            float bestDistSq = float.PositiveInfinity;
            Vector3 bestVertex = Vector3.zero;
            GameObject bestGo = null;
            bool found = false;
            var sv = SceneVisibilityManager.instance;
            GeometryUtility.CalculateFrustumPlanes(cam, s_FrustumPlanes);

            void SearchTransform(Transform tr)
            {
                if (tr == null || !tr.gameObject.activeInHierarchy || s_VertexIgnoreSet.Contains(tr)) return;
                if (sv.IsPickingDisabled(tr.gameObject) || sv.IsHidden(tr.gameObject)) return;
                Mesh mesh = null;
                Matrix4x4 l2w = tr.localToWorldMatrix;
                if (tr.TryGetComponent<MeshFilter>(out var mf))
                {
                    if (tr.TryGetComponent<MeshRenderer>(out var mr) && (!mr.enabled || !GeometryUtility.TestPlanesAABB(s_FrustumPlanes, mr.bounds)))
                        return;
                    mesh = mf.sharedMesh;
                }
                else if (tr.TryGetComponent<SkinnedMeshRenderer>(out var smr) && smr.enabled && GeometryUtility.TestPlanesAABB(s_FrustumPlanes, smr.bounds))
                {
                    mesh = smr.DrawGeometry(out l2w);
                }
                if (mesh == null) return;
                var verts = mesh.EngineVertices();
                if (verts == null || verts.Length == 0) return;
                for (int i = 0; i < verts.Length; i++)
                {
                    Vector3 world = l2w.MultiplyPoint3x4(verts[i]);
                    Vector3 sp = cam.WorldToScreenPoint(world);
                    if (sp.z < cam.nearClipPlane || sp.z > cam.farClipPlane) continue;
                    float dx = sp.x - screenTarget.x;
                    float dy = sp.y - screenTarget.y;
                    float d2 = dx * dx + dy * dy;
                    if (d2 < bestDistSq)
                    {
                        bestDistSq = d2;
                        bestVertex = world;
                        bestGo = tr.gameObject;
                        found = true;
                    }
                }
            }

            if (objectsToSearch != null)
            {
                for (int i = 0; i < objectsToSearch.Length; i++)
                    SearchTransform(objectsToSearch[i]);
            }
            else
            {
                foreach (var renderer in RenderRegistry.Renderers)
                {
                    if (renderer == null || !renderer.enabled) continue;
                    if ((cam.cullingMask & (1 << renderer.gameObject.layer)) == 0) continue;
                    SearchTransform(renderer.transform);
                }
            }
            vertex = bestVertex;
            gameObject = bestGo;
            return found;
            }
            finally
            {
                s_VertexIgnoreSet.Clear();
            }
        }
    }
}

using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Unbound.Editor
{
    internal static partial class EditModeView
    {
        internal enum PickHitSource : byte
        {
            Mesh = 0,
            SkinnedMesh = 1,
            Sprite = 2,
            MeshCollider = 3,
            BoxCollider = 4,
            SphereCollider = 5,
            Collider = 6,
            Collider2D = 7,
            Bounds = 8,
            RectTransform = 9,
        }

        internal readonly struct PickHit : IComparable<PickHit>
        {
            internal readonly GameObject GameObject;
            internal readonly float Distance;
            internal readonly Vector3 WorldPoint;
            internal readonly Vector3 WorldNormal;
            internal readonly bool ExactMeshHit;
            internal readonly PickHitSource Source;
            internal readonly long UiOrder;

            internal PickHit(GameObject gameObject, float distance, Vector3 worldPoint, bool exactMeshHit)
                : this(gameObject, distance, worldPoint, Vector3.up, exactMeshHit, exactMeshHit ? PickHitSource.Mesh : PickHitSource.Bounds, 0)
            {
            }

            internal PickHit(GameObject gameObject, float distance, Vector3 worldPoint, Vector3 worldNormal, bool exactMeshHit, PickHitSource source, long uiOrder = 0)
            {
                GameObject = gameObject;
                Distance = distance;
                WorldPoint = worldPoint;
                WorldNormal = worldNormal;
                ExactMeshHit = exactMeshHit;
                Source = source;
                UiOrder = uiOrder;
            }

            public int CompareTo(PickHit other)
            {
                int cmp = Distance.CompareTo(other.Distance);
                if (cmp != 0) return cmp;
                if (Source == PickHitSource.RectTransform && other.Source == PickHitSource.RectTransform)
                {
                    int uiCmp = other.UiOrder.CompareTo(UiOrder);
                    if (uiCmp != 0) return uiCmp;
                }
                int a = GameObject != null ? GameObject.GetInstanceID() : 0;
                int b = other.GameObject != null ? other.GameObject.GetInstanceID() : 0;
                return a.CompareTo(b);
            }
        }

        static readonly IComparer<PickHit> s_CoplanarUiComparer = Comparer<PickHit>.Create(static (a, b) =>
        {
            int uiCmp = b.UiOrder.CompareTo(a.UiOrder);
            if (uiCmp != 0) return uiCmp;
            int distCmp = a.Distance.CompareTo(b.Distance);
            if (distCmp != 0) return distCmp;
            int idA = a.GameObject != null ? a.GameObject.GetInstanceID() : 0;
            int idB = b.GameObject != null ? b.GameObject.GetInstanceID() : 0;
            return idA.CompareTo(idB);
        });

        /// <summary>Re-orders contiguous spans of near-coplanar UI RectTransform hits (within 1e-3
        /// world units of the span's frontmost hit) front-to-back by canvas/hierarchy draw order
        /// while keeping <see cref="PickHit.CompareTo"/> strictly transitive.</summary>
        static void SortCoplanarUiSpans(List<PickHit> results)
        {
            const float CoplanarEpsilon = 1e-3f;
            int count = results.Count;
            int i = 0;
            while (i < count)
            {
                if (results[i].Source != PickHitSource.RectTransform)
                {
                    i++;
                    continue;
                }
                float anchorDist = results[i].Distance;
                int end = i + 1;
                while (end < count
                    && results[end].Source == PickHitSource.RectTransform
                    && (results[end].Distance - anchorDist) <= CoplanarEpsilon)
                {
                    end++;
                }
                int spanLen = end - i;
                if (spanLen > 1)
                    results.Sort(i, spanLen, s_CoplanarUiComparer);
                i = end;
            }
        }

        const float PickCyclePixelToleranceSq = 16f; // 4 px radius
        static readonly List<PickHit> s_PickHits = new List<PickHit>(32);
        static readonly Dictionary<int, int> s_PickIndexById = new Dictionary<int, int>(32);
        static readonly List<Object> s_MultiSelectScratch = new List<Object>(16);
        static Vector2 s_LastPickScreenPos;
        static bool s_HasLastPickScreenPos;

        /// <summary>Double-sided Möller–Trumbore ray-triangle intersection, safe on degenerate
        /// triangles and NaN inputs.</summary>
        internal static bool RaycastTriangle(Ray ray, Vector3 v0, Vector3 v1, Vector3 v2, out float t) =>
            RaycastTriangle(ray, v0, v1, v2, out t, out _);

        /// <summary>Double-sided Möller–Trumbore ray-triangle intersection returning distance and
        /// unit surface normal facing against <paramref name="ray"/>.</summary>
        internal static bool RaycastTriangle(Ray ray, Vector3 v0, Vector3 v1, Vector3 v2, out float t, out Vector3 normal)
        {
            t = 0f;
            normal = Vector3.up;
            Vector3 e1 = v1 - v0;
            Vector3 e2 = v2 - v0;
            Vector3 pvec = Vector3.Cross(ray.direction, e2);
            float det = Vector3.Dot(e1, pvec);
            if (!float.IsFinite(det) || Mathf.Abs(det) < 1e-8f)
                return false;

            float invDet = 1f / det;
            Vector3 tvec = ray.origin - v0;
            float u = Vector3.Dot(tvec, pvec) * invDet;
            if (u < -1e-5f || u > 1f + 1e-5f)
                return false;

            Vector3 qvec = Vector3.Cross(tvec, e1);
            float v = Vector3.Dot(ray.direction, qvec) * invDet;
            if (v < -1e-5f || u + v > 1f + 1e-5f)
                return false;

            float hitT = Vector3.Dot(e2, qvec) * invDet;
            if (!float.IsFinite(hitT) || hitT < 0f)
                return false;

            Vector3 faceNormal = Vector3.Cross(e1, e2);
            float nSq = faceNormal.sqrMagnitude;
            if (nSq > 1e-16f && float.IsFinite(nSq))
            {
                faceNormal /= Mathf.Sqrt(nSq);
                if (Vector3.Dot(faceNormal, ray.direction) > 0f)
                    faceNormal = -faceNormal;
                normal = faceNormal;
            }
            else
            {
                Vector3 fallback = -ray.direction;
                normal = fallback.sqrMagnitude > 1e-12f ? fallback.normalized : Vector3.up;
            }

            t = hitT;
            return true;
        }

        /// <summary>Exact local-space raycast against all triangle/quad submeshes of a mesh with
        /// local AABB broadphase. Zero heap allocations.</summary>
        internal static bool TryRaycastMeshLocal(Ray localRay, Mesh mesh, out float bestLocalT) =>
            TryRaycastMeshLocal(localRay, mesh, out bestLocalT, out _);

        /// <summary>Exact local-space raycast returning the closest hit distance and local-space normal.</summary>
        internal static bool TryRaycastMeshLocal(Ray localRay, Mesh mesh, out float bestLocalT, out Vector3 bestLocalNormal)
        {
            bestLocalT = float.PositiveInfinity;
            bestLocalNormal = Vector3.up;
            if (mesh == null || mesh.m_Destroyed) return false;
            var verts = mesh.m_Vertices;
            if (verts == null || verts.Length < 3) return false;

            // Local AABB broadphase.
            var localBounds = mesh.bounds;
            if (!localBounds.Contains(localRay.origin) && !localBounds.IntersectRay(localRay, out _))
                return false;

            bool hitAny = false;
            var subMeshes = mesh.m_SubMeshes;
            for (int si = 0; si < subMeshes.Count; si++)
            {
                var sub = subMeshes[si];
                if (sub == null) continue;
                var indices = sub.Indices;
                if (indices == null || indices.Length == 0) continue;
                int baseV = sub.BaseVertex;

                if (sub.Topology == MeshTopology.Triangles)
                {
                    int limit = indices.Length - 2;
                    for (int i = 0; i < limit; i += 3)
                    {
                        int i0 = indices[i] + baseV;
                        int i1 = indices[i + 1] + baseV;
                        int i2 = indices[i + 2] + baseV;
                        if ((uint)i0 >= (uint)verts.Length || (uint)i1 >= (uint)verts.Length || (uint)i2 >= (uint)verts.Length)
                            continue;
                        if (RaycastTriangle(localRay, verts[i0], verts[i1], verts[i2], out float t, out Vector3 n) && t < bestLocalT)
                        {
                            bestLocalT = t;
                            bestLocalNormal = n;
                            hitAny = true;
                        }
                    }
                }
                else if (sub.Topology == MeshTopology.Quads)
                {
                    int limit = indices.Length - 3;
                    for (int i = 0; i < limit; i += 4)
                    {
                        int i0 = indices[i] + baseV;
                        int i1 = indices[i + 1] + baseV;
                        int i2 = indices[i + 2] + baseV;
                        int i3 = indices[i + 3] + baseV;
                        if ((uint)i0 >= (uint)verts.Length || (uint)i1 >= (uint)verts.Length
                            || (uint)i2 >= (uint)verts.Length || (uint)i3 >= (uint)verts.Length)
                            continue;
                        if (RaycastTriangle(localRay, verts[i0], verts[i1], verts[i2], out float t0, out Vector3 n0) && t0 < bestLocalT)
                        {
                            bestLocalT = t0;
                            bestLocalNormal = n0;
                            hitAny = true;
                        }
                        if (RaycastTriangle(localRay, verts[i0], verts[i2], verts[i3], out float t1, out Vector3 n1) && t1 < bestLocalT)
                        {
                            bestLocalT = t1;
                            bestLocalNormal = n1;
                            hitAny = true;
                        }
                    }
                }
            }
            return hitAny;
        }

        /// <summary>Ray-AABB slab intersection returning entry distance and outward face normal.</summary>
        internal static bool TryRaycastBoundsWithNormal(Ray ray, Bounds bounds, out float distance, out Vector3 normal)
        {
            distance = 0f;
            normal = Vector3.up;
            if (bounds.size.sqrMagnitude <= 1e-12f) return false;
            Vector3 bMin = bounds.min;
            Vector3 bMax = bounds.max;
            if (bounds.Contains(ray.origin))
            {
                distance = 0f;
                Vector3 rev = -ray.direction;
                normal = rev.sqrMagnitude > 1e-12f ? rev.normalized : Vector3.up;
                return true;
            }

            float tMin = float.NegativeInfinity;
            float tMax = float.PositiveInfinity;
            int hitAxis = -1;
            float hitSign = 1f;

            for (int axis = 0; axis < 3; axis++)
            {
                float o = ray.origin[axis];
                float d = ray.direction[axis];
                float mn = bMin[axis];
                float mx = bMax[axis];
                if (Mathf.Abs(d) < 1e-8f)
                {
                    if (o < mn || o > mx) return false;
                }
                else
                {
                    float invD = 1f / d;
                    float t1 = (mn - o) * invD;
                    float t2 = (mx - o) * invD;
                    float sign = -1f;
                    if (t1 > t2)
                    {
                        (t1, t2) = (t2, t1);
                        sign = 1f;
                    }
                    if (t1 > tMin)
                    {
                        tMin = t1;
                        hitAxis = axis;
                        hitSign = sign;
                    }
                    if (t2 < tMax) tMax = t2;
                    if (tMin > tMax) return false;
                }
            }

            if (!float.IsFinite(tMin) || tMin < 0f) return false;
            distance = tMin;
            normal = hitAxis switch
            {
                0 => new Vector3(hitSign, 0f, 0f),
                1 => new Vector3(0f, hitSign, 0f),
                2 => new Vector3(0f, 0f, hitSign),
                _ => (-ray.direction).normalized,
            };
            return true;
        }

        static Vector3 TransformNormalToWorld(Matrix4x4 w2l, Vector3 localNormal, Vector3 rayDir)
        {
            // Inverse-transpose of localToWorld is transpose of worldToLocal.
            Vector3 wn = new Vector3(
                w2l.m00 * localNormal.x + w2l.m10 * localNormal.y + w2l.m20 * localNormal.z,
                w2l.m01 * localNormal.x + w2l.m11 * localNormal.y + w2l.m21 * localNormal.z,
                w2l.m02 * localNormal.x + w2l.m12 * localNormal.y + w2l.m22 * localNormal.z);
            float sq = wn.sqrMagnitude;
            if (!float.IsFinite(sq) || sq <= 1e-12f)
            {
                Vector3 rev = -rayDir;
                return rev.sqrMagnitude > 1e-12f ? rev.normalized : Vector3.up;
            }
            wn /= Mathf.Sqrt(sq);
            if (Vector3.Dot(wn, rayDir) > 0f) wn = -wn;
            return wn;
        }

        static bool HasPickableTriangles(Mesh mesh)
        {
            if (mesh == null || mesh.m_Destroyed || !mesh.isReadable) return false;
            var verts = mesh.m_Vertices;
            if (verts == null || verts.Length < 3) return false;
            var subMeshes = mesh.m_SubMeshes;
            for (int i = 0; i < subMeshes.Count; i++)
            {
                var sub = subMeshes[i];
                if (sub != null && sub.Indices != null && sub.Indices.Length >= 3
                    && (sub.Topology == MeshTopology.Triangles || sub.Topology == MeshTopology.Quads))
                    return true;
            }
            return false;
        }

        internal static int PickAll(Ray worldRay, List<PickHit> results) =>
            RaycastAll(worldRay, float.PositiveInfinity, ~0, includeRenderers: true, includeColliders: true,
                includeInactive: false, colliderFallbackOnly: true, ignoreIds: null, results);

        internal static int RaycastAll(
            Ray worldRay,
            float maxDistance,
            int layerMask,
            bool includeRenderers,
            bool includeColliders,
            bool includeInactive,
            HashSet<int> ignoreIds,
            List<PickHit> results) =>
            RaycastAll(worldRay, maxDistance, layerMask, includeRenderers, includeColliders,
                includeInactive, colliderFallbackOnly: false, ignoreIds, results);

        static int RaycastAll(
            Ray worldRay,
            float maxDistance,
            int layerMask,
            bool includeRenderers,
            bool includeColliders,
            bool includeInactive,
            bool colliderFallbackOnly,
            HashSet<int> ignoreIds,
            List<PickHit> results)
        {
            results.Clear();
            s_PickIndexById.Clear();

            if (!IsFinite(worldRay.origin) || !IsFinite(worldRay.direction) || worldRay.direction.sqrMagnitude <= 1e-12f)
                return 0;
            if (float.IsNaN(maxDistance) || maxDistance <= 0f)
                return 0;

            var normalizedRay = new Ray(worldRay.origin, worldRay.direction.normalized);
            int uiOrderCounter = 0;

            var stage = UnityEditor.SceneManagement.StageNavigationManager.instance.currentStage;
            if (stage is UnityEditor.SceneManagement.PreviewSceneStage pss)
            {
                if (pss.isValid)
                {
                    var previewScene = pss.scene.Data;
                    if (previewScene != null && previewScene.IsLoaded)
                    {
                        var roots = previewScene.Roots;
                        for (int ri = 0; ri < roots.Count; ri++)
                        {
                            var root = roots[ri];
                            if (root == null || root.m_Destroyed) continue;
                            CollectPickHits(root.m_Transform, normalizedRay, maxDistance, layerMask,
                                includeRenderers, includeColliders, includeInactive, colliderFallbackOnly, ignoreIds,
                                activeCanvas: null, ref uiOrderCounter, results);
                        }
                    }
                }
            }
            else
            {
                var scenes = SceneRegistry.Loaded;
                for (int si = 0; si < scenes.Count; si++)
                {
                    var scene = scenes[si];
                    if (scene == null || !scene.IsLoaded || SceneRegistry.IsDontDestroyOnLoad(scene)) continue;
                    var roots = scene.Roots;
                    for (int ri = 0; ri < roots.Count; ri++)
                    {
                        var root = roots[ri];
                        if (root == null || root.m_Destroyed) continue;
                        CollectPickHits(root.m_Transform, normalizedRay, maxDistance, layerMask,
                            includeRenderers, includeColliders, includeInactive, colliderFallbackOnly, ignoreIds,
                            activeCanvas: null, ref uiOrderCounter, results);
                    }
                }
            }

            results.Sort();
            SortCoplanarUiSpans(results);
            return results.Count;
        }

        static void CollectPickHits(
            Transform t,
            Ray worldRay,
            float maxDistance,
            int layerMask,
            bool includeRenderers,
            bool includeColliders,
            bool includeInactive,
            bool colliderFallbackOnly,
            HashSet<int> ignoreIds,
            Canvas activeCanvas,
            ref int uiOrderCounter,
            List<PickHit> results)
        {
            var go = t.m_GameObject;
            if (go == null || go.m_Destroyed) return;
            if (!includeInactive && !go.m_IsActive) return;
            if ((go.hideFlags & HideFlags.HideAndDontSave) == HideFlags.HideAndDontSave) return;

            var components = go.m_Components;
            Canvas canvasHere = activeCanvas;
            for (int i = 0; i < components.Count; i++)
            {
                if (components[i] is Canvas cv && !cv.m_Destroyed)
                {
                    if (!includeInactive && !cv.m_Enabled)
                        canvasHere = null;
                    else
                        canvasHere = cv;
                    break;
                }
            }

            bool ignored = ignoreIds != null && ignoreIds.Contains(go.GetInstanceID());
            bool layerMatches = ((1 << go.layer) & layerMask) != 0;

            if (!ignored && layerMatches)
            {
                bool hasMeshRenderer = false;
                if (includeRenderers)
                {
                    for (int i = 0; i < components.Count; i++)
                    {
                        var c = components[i];
                        if (c == null || c.m_Destroyed) continue;

                        if (c is MeshRenderer mr && (includeInactive || mr.enabled))
                        {
                            hasMeshRenderer = true;
                            TryPickMeshRenderer(go, mr, worldRay, maxDistance, results);
                        }
                        else if (c is SkinnedMeshRenderer smr && (includeInactive || smr.enabled))
                        {
                            hasMeshRenderer = true;
                            TryPickSkinnedMeshRenderer(go, smr, worldRay, maxDistance, results);
                        }
                        else if (c is SpriteRenderer sr && (includeInactive || sr.enabled))
                        {
                            TryPickBounds(go, sr.bounds, worldRay, maxDistance, exact: false, PickHitSource.Sprite, results);
                        }
                        else if (c is CanvasRenderer cr && canvasHere != null && t is RectTransform rt)
                        {
                            if (!cr.m_Cull && cr.m_Mesh != null && cr.m_MaterialCount > 0 && cr.m_Color.a > 0f)
                            {
                                long order = ((long)canvasHere.sortingOrder << 32) + (++uiOrderCounter);
                                TryPickRectTransform(go, rt, worldRay, maxDistance, order, results);
                            }
                        }
                    }
                }

                if (includeColliders && (!colliderFallbackOnly || !hasMeshRenderer))
                {
                    for (int i = 0; i < components.Count; i++)
                    {
                        var c = components[i];
                        if (c == null || c.m_Destroyed) continue;
                        if (c is Collider col && (includeInactive || col.enabled))
                            TryPickCollider(go, col, worldRay, maxDistance, results);
                        else if (c is Collider2D col2d && (includeInactive || col2d.enabled))
                            TryPickBounds(go, col2d.bounds, worldRay, maxDistance, exact: false, PickHitSource.Collider2D, results);
                    }
                }
            }

            var children = t.m_Children;
            for (int i = 0; i < children.Count; i++)
                CollectPickHits(children[i], worldRay, maxDistance, layerMask,
                    includeRenderers, includeColliders, includeInactive, colliderFallbackOnly, ignoreIds,
                    canvasHere, ref uiOrderCounter, results);
        }

        static void TryPickRectTransform(GameObject go, RectTransform rt, Ray worldRay, float maxDistance, long uiOrder, List<PickHit> results)
        {
            var l2w = rt.localToWorldMatrix;
            if (Mathf.Abs(l2w.determinant) <= 1e-12f) return;
            var w2l = rt.worldToLocalMatrix;
            Vector3 localOrigin = w2l.MultiplyPoint3x4(worldRay.origin);
            Vector3 localDir = w2l.MultiplyVector(worldRay.direction);
            if (Mathf.Abs(localDir.z) <= 1e-8f) return;
            float localT = -localOrigin.z / localDir.z;
            if (!float.IsFinite(localT) || localT < 0f) return;
            float hx = localOrigin.x + localDir.x * localT;
            float hy = localOrigin.y + localDir.y * localT;
            var rect = rt.rect;
            if (hx < rect.xMin || hx > rect.xMax || hy < rect.yMin || hy > rect.yMax) return;
            Vector3 worldHit = l2w.MultiplyPoint3x4(new Vector3(hx, hy, 0f));
            float worldDist = Vector3.Dot(worldHit - worldRay.origin, worldRay.direction);
            if (worldDist < 0f || worldDist > maxDistance || !float.IsFinite(worldDist)) return;
            Vector3 worldNormal = TransformNormalToWorld(w2l, Vector3.back, worldRay.direction);
            RecordPickHit(go, worldDist, worldHit, worldNormal, exact: true, PickHitSource.RectTransform, results, uiOrder);
        }

        static void TryPickMeshRenderer(GameObject go, MeshRenderer mr, Ray worldRay, float maxDistance, List<PickHit> results)
        {
            var worldBounds = mr.bounds;
            if (!worldBounds.Contains(worldRay.origin) && !worldBounds.IntersectRay(worldRay, out _))
                return;

            var mf = go.GetComponent<MeshFilter>();
            var mesh = mf != null && !mf.m_Destroyed ? mf.sharedMesh : null;
            if (HasPickableTriangles(mesh))
            {
                if (TryRaycastMeshTransform(go, mesh, worldRay, maxDistance, PickHitSource.Mesh, results))
                    return;
                // Readable mesh with triangles: do not fall back to AABB on miss.
                return;
            }

            TryPickBounds(go, worldBounds, worldRay, maxDistance, exact: false, PickHitSource.Bounds, results);
        }

        static void TryPickSkinnedMeshRenderer(GameObject go, SkinnedMeshRenderer smr, Ray worldRay, float maxDistance, List<PickHit> results)
        {
            var worldBounds = smr.bounds;
            if (!worldBounds.Contains(worldRay.origin) && !worldBounds.IntersectRay(worldRay, out _))
                return;

            var mesh = smr.sharedMesh;
            bool hasBones = smr.m_Bones != null && smr.m_Bones.Length > 0;
            if (!hasBones && HasPickableTriangles(mesh))
            {
                TryRaycastMeshTransform(go, mesh, worldRay, maxDistance, PickHitSource.SkinnedMesh, results);
                return;
            }

            TryPickBounds(go, worldBounds, worldRay, maxDistance, exact: false, PickHitSource.Bounds, results);
        }

        static bool TryRaycastMeshTransform(GameObject go, Mesh mesh, Ray worldRay, float maxDistance, PickHitSource source, List<PickHit> results)
        {
            var l2w = go.transform.localToWorldMatrix;
            if (Mathf.Abs(l2w.determinant) <= 1e-12f) return false;
            var w2l = go.transform.worldToLocalMatrix;
            Vector3 localOrigin = w2l.MultiplyPoint3x4(worldRay.origin);
            Vector3 localDir = w2l.MultiplyVector(worldRay.direction);
            if (localDir.sqrMagnitude <= 1e-12f) return false;

            var localRay = new Ray(localOrigin, localDir.normalized);
            if (TryRaycastMeshLocal(localRay, mesh, out float localT, out Vector3 localNormal))
            {
                Vector3 localHit = localRay.GetPoint(localT);
                Vector3 worldHit = l2w.MultiplyPoint3x4(localHit);
                float worldDist = Vector3.Dot(worldHit - worldRay.origin, worldRay.direction);
                if (worldDist >= 0f && worldDist <= maxDistance && float.IsFinite(worldDist))
                {
                    Vector3 worldNormal = TransformNormalToWorld(w2l, localNormal, worldRay.direction);
                    RecordPickHit(go, worldDist, worldHit, worldNormal, exact: true, source, results);
                }
            }
            return true;
        }

        static void TryPickCollider(GameObject go, Collider col, Ray worldRay, float maxDistance, List<PickHit> results)
        {
            if (col is MeshCollider mc)
            {
                var mesh = mc.sharedMesh;
                if (HasPickableTriangles(mesh))
                {
                    var worldBounds = ComputeColliderBounds(col);
                    if (worldBounds.Contains(worldRay.origin) || worldBounds.IntersectRay(worldRay, out _))
                        TryRaycastMeshTransform(go, mesh, worldRay, maxDistance, PickHitSource.MeshCollider, results);
                    return;
                }
            }
            else if (col is BoxCollider box)
            {
                var l2w = go.transform.localToWorldMatrix;
                if (Mathf.Abs(l2w.determinant) > 1e-12f)
                {
                    var w2l = go.transform.worldToLocalMatrix;
                    Vector3 localOrigin = w2l.MultiplyPoint3x4(worldRay.origin);
                    Vector3 localDir = w2l.MultiplyVector(worldRay.direction);
                    if (localDir.sqrMagnitude > 1e-12f)
                    {
                        var localRay = new Ray(localOrigin, localDir.normalized);
                        var localBounds = new Bounds(box.center, new Vector3(Mathf.Abs(box.size.x), Mathf.Abs(box.size.y), Mathf.Abs(box.size.z)));
                        if (TryRaycastBoundsWithNormal(localRay, localBounds, out float localT, out Vector3 localNormal))
                        {
                            Vector3 worldHit = l2w.MultiplyPoint3x4(localRay.GetPoint(localT));
                            float worldDist = Vector3.Dot(worldHit - worldRay.origin, worldRay.direction);
                            if (worldDist >= 0f && worldDist <= maxDistance && float.IsFinite(worldDist))
                            {
                                Vector3 worldNormal = TransformNormalToWorld(w2l, localNormal, worldRay.direction);
                                RecordPickHit(go, worldDist, worldHit, worldNormal, exact: false, PickHitSource.BoxCollider, results);
                            }
                        }
                        return;
                    }
                }
            }
            else if (col is SphereCollider sphere)
            {
                var scale = go.transform.lossyScale;
                float maxScale = Mathf.Max(Mathf.Abs(scale.x), Mathf.Max(Mathf.Abs(scale.y), Mathf.Abs(scale.z)));
                float r = Mathf.Abs(sphere.radius) * maxScale;
                if (r > 1e-6f)
                {
                    Vector3 center = go.transform.TransformPoint(sphere.center);
                    Vector3 oc = worldRay.origin - center;
                    float b = Vector3.Dot(oc, worldRay.direction);
                    float c = Vector3.Dot(oc, oc) - r * r;
                    if (c <= 0f)
                    {
                        // Ray starts inside or on the sphere: consistent with BoxCollider/Bounds.
                        Vector3 rev = -worldRay.direction;
                        Vector3 insideNormal = rev.sqrMagnitude > 1e-12f ? rev.normalized : Vector3.up;
                        RecordPickHit(go, 0f, worldRay.origin, insideNormal, exact: false, PickHitSource.SphereCollider, results);
                        return;
                    }
                    float disc = b * b - c;
                    if (disc >= 0f)
                    {
                        float sqrtDisc = Mathf.Sqrt(disc);
                        float t = -b - sqrtDisc;
                        if (t >= 0f && t <= maxDistance && float.IsFinite(t))
                        {
                            Vector3 hitPt = worldRay.GetPoint(t);
                            Vector3 n = hitPt - center;
                            Vector3 worldNormal = n.sqrMagnitude > 1e-12f ? n.normalized : (-worldRay.direction);
                            if (Vector3.Dot(worldNormal, worldRay.direction) > 0f) worldNormal = -worldNormal;
                            RecordPickHit(go, t, hitPt, worldNormal, exact: false, PickHitSource.SphereCollider, results);
                        }
                    }
                    return;
                }
            }

            TryPickBounds(go, ComputeColliderBounds(col), worldRay, maxDistance, exact: false, PickHitSource.Collider, results);
        }

        static void TryPickBounds(GameObject go, Bounds bounds, Ray worldRay, float maxDistance, bool exact, PickHitSource source, List<PickHit> results)
        {
            if (TryRaycastBoundsWithNormal(worldRay, bounds, out float dist, out Vector3 normal)
                && dist >= 0f && dist <= maxDistance && float.IsFinite(dist))
            {
                RecordPickHit(go, dist, worldRay.GetPoint(dist), normal, exact, source, results);
            }
        }

        static void RecordPickHit(GameObject go, float dist, Vector3 worldPoint, Vector3 worldNormal, bool exact, PickHitSource source, List<PickHit> results, long uiOrder = 0)
        {
            int id = go.GetInstanceID();
            var hit = new PickHit(go, dist, worldPoint, worldNormal, exact, source, uiOrder);
            if (s_PickIndexById.TryGetValue(id, out int existingIdx))
            {
                var existing = results[existingIdx];
                // Preserve an exact mesh hit over a coarse AABB collider/bounds approximation on the same object.
                bool incomingIsCoarseFallback = !exact && (source == PickHitSource.Collider || source == PickHitSource.Bounds);
                if (existing.ExactMeshHit && incomingIsCoarseFallback)
                    return;
                bool existingIsCoarseFallback = !existing.ExactMeshHit && (existing.Source == PickHitSource.Collider || existing.Source == PickHitSource.Bounds);
                if ((exact && existingIsCoarseFallback) || dist < existing.Distance)
                    results[existingIdx] = hit;
            }
            else
            {
                s_PickIndexById[id] = results.Count;
                results.Add(hit);
            }
        }

        /// <summary>Picks scene objects under <paramref name="screenPos"/> (bottom-left screen pixels),
        /// supporting overlapping-hit cycling on repeated clicks, Shift/Cmd multi-select toggling,
        /// and empty-background deselection.</summary>
        internal static GameObject PickAndSelect(Camera cam, Vector2 screenPos, bool toggleMultiSelect)
        {
            if (cam == null || cam.m_Destroyed) return null;
            var ray = cam.ScreenPointToRay(new Vector3(screenPos.x, screenPos.y, 0f));
            PickAll(ray, s_PickHits);

            if (s_PickHits.Count == 0)
            {
                s_HasLastPickScreenPos = false;
                if (!toggleMultiSelect)
                    Selection.objects = Array.Empty<Object>();
                return null;
            }

            if (toggleMultiSelect)
            {
                s_HasLastPickScreenPos = false;
                var picked = s_PickHits[0].GameObject;
                ToggleSelectionObject(picked);
                UpdatePivotFromSelection();
                return Selection.activeGameObject;
            }

            GameObject chosen = s_PickHits[0].GameObject;
            bool sameSpot = s_HasLastPickScreenPos
                && (screenPos - s_LastPickScreenPos).sqrMagnitude <= PickCyclePixelToleranceSq;
            if (sameSpot && s_PickHits.Count > 1)
            {
                var currentActive = Selection.activeGameObject;
                if (currentActive != null && !currentActive.m_Destroyed)
                {
                    for (int i = 0; i < s_PickHits.Count; i++)
                    {
                        if (ReferenceEquals(s_PickHits[i].GameObject, currentActive))
                        {
                            chosen = s_PickHits[(i + 1) % s_PickHits.Count].GameObject;
                            break;
                        }
                    }
                }
            }

            s_LastPickScreenPos = screenPos;
            s_HasLastPickScreenPos = true;
            Selection.activeGameObject = chosen;
            UpdatePivotFromSelection();
            return chosen;
        }

        static void ToggleSelectionObject(GameObject target)
        {
            if (target == null || target.m_Destroyed) return;
            s_MultiSelectScratch.Clear();
            var ids = Selection.CurrentIdsSpan;
            bool removed = false;
            int targetId = target.GetInstanceID();
            for (int i = 0; i < ids.Length; i++)
            {
                int id = ids[i];
                if (id == targetId)
                {
                    removed = true;
                    continue;
                }
                var obj = ObjectRegistry.FindById(id);
                if (obj != null && !obj.m_Destroyed)
                    s_MultiSelectScratch.Add(obj);
            }
            if (!removed)
                s_MultiSelectScratch.Insert(0, target);

            if (s_MultiSelectScratch.Count == 0)
            {
                Selection.objects = Array.Empty<Object>();
                return;
            }

            // Selection.objects uses index 0 as the active object while keeping all entries selected.
            Selection.objects = s_MultiSelectScratch.ToArray();
        }
    }
}

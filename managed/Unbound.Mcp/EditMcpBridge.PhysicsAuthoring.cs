using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using UnityEditor;
using UnityEngine;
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
        // ── Section 26: Colliders, Rigidbodies & Physics Materials ────────────────────────────

        const int k_PhysicsMaterial2DClassId = 62;
        const long k_PhysicsMaterial2DMainFileId = 6200000L;

        // ── collider_configure ────────────────────────────────────────────────────────────────

        sealed class ColliderUndoSnapshot
        {
            internal bool Enabled;
            internal bool IsTrigger;
            internal Vector3 Center3D;
            internal Vector2 Offset2D;
            internal Vector3 Size3D;
            internal Vector2 Size2D;
            internal float Radius;
            internal float Height;
            internal int Direction3D;
            internal CapsuleDirection2D Direction2D;
            internal bool Convex;
            internal Mesh SharedMesh;
            internal PhysicsMaterial Material3D;
            internal PhysicsMaterial2D Material2D;
            internal Vector2[][] PolygonPaths;
        }

        static JsonNode HandleColliderConfigure(JsonElement args)
        {
            var col = ResolveTargetCollider(args);

            bool is3D = col is Collider;
            bool is2D = col is Collider2D;
            if (!is3D && !is2D)
                throw new McpError("type_mismatch", $"Component '{col.GetType().Name}' is not a supported 3D or 2D collider.");

            bool? enabled = GetBool(args, "enabled");
            bool? isTrigger = GetBool(args, "isTrigger");

            // Validate type-specific fields upfront before applying any mutation.
            Vector3? center3D = null;
            Vector2? offset2D = null;
            if (TryProp(args, "center", out var centerEl) && centerEl.ValueKind != JsonValueKind.Null)
            {
                if (col is BoxCollider || col is SphereCollider || col is CapsuleCollider)
                    center3D = ParseVector3(centerEl, "center");
                else if (is2D)
                    offset2D = ParseVector2(centerEl, "center");
                else
                    throw new McpError("invalid_argument", $"'center' is not supported on {col.GetType().Name}.");
            }
            if (TryProp(args, "offset", out var offsetEl) && offsetEl.ValueKind != JsonValueKind.Null)
            {
                if (!is2D)
                    throw new McpError("invalid_argument", $"'offset' is only supported on 2D colliders; use 'center' on {col.GetType().Name}.");
                if (offset2D.HasValue)
                    throw new McpError("invalid_argument", "Specify either 'offset' or 'center' on a 2D collider, not both.");
                offset2D = ParseVector2(offsetEl, "offset");
            }

            Vector3? size3D = null;
            Vector2? size2D = null;
            if (TryProp(args, "size", out var sizeEl) && sizeEl.ValueKind != JsonValueKind.Null)
            {
                if (col is BoxCollider)
                {
                    size3D = ParseVector3(sizeEl, "size");
                    if (size3D.Value.x < 0f || size3D.Value.y < 0f || size3D.Value.z < 0f)
                        throw new McpError("invalid_argument", "BoxCollider 'size' components must be >= 0.");
                }
                else if (col is BoxCollider2D || col is CapsuleCollider2D)
                {
                    size2D = ParseVector2(sizeEl, "size");
                    if (size2D.Value.x <= 0f || size2D.Value.y <= 0f)
                        throw new McpError("invalid_argument", $"{col.GetType().Name} 'size' components must be > 0.");
                }
                else
                {
                    throw new McpError("invalid_argument", $"'size' is not supported on {col.GetType().Name}.");
                }
            }

            float? radius = GetFloat(args, "radius");
            if (radius.HasValue)
            {
                if (col is not SphereCollider && col is not CapsuleCollider && col is not CircleCollider2D)
                    throw new McpError("invalid_argument", $"'radius' is not supported on {col.GetType().Name}.");
                if (radius.Value <= 0f)
                    throw new McpError("invalid_argument", $"'radius' must be > 0, got {radius.Value}.");
            }

            float? height = GetFloat(args, "height");
            if (height.HasValue)
            {
                if (col is not CapsuleCollider)
                    throw new McpError("invalid_argument", $"'height' is only supported on CapsuleCollider (got {col.GetType().Name}).");
                if (height.Value < 0f)
                    throw new McpError("invalid_argument", $"'height' must be >= 0, got {height.Value}.");
            }

            int? direction3D = null;
            CapsuleDirection2D? direction2D = null;
            if (TryProp(args, "direction", out var dirEl) && dirEl.ValueKind != JsonValueKind.Null)
            {
                if (col is CapsuleCollider)
                    direction3D = ParseCapsuleDirection3D(dirEl);
                else if (col is CapsuleCollider2D)
                    direction2D = ParseCapsuleDirection2D(dirEl);
                else
                    throw new McpError("invalid_argument", $"'direction' is only supported on CapsuleCollider and CapsuleCollider2D.");
            }

            bool? convex = GetBool(args, "convex");
            if (convex.HasValue && col is not MeshCollider)
                throw new McpError("invalid_argument", $"'convex' is only supported on MeshCollider.");

            bool hasSharedMesh = TryProp(args, "sharedMesh", out var meshEl);
            Mesh resolvedMesh = null;
            if (hasSharedMesh)
            {
                if (col is not MeshCollider)
                    throw new McpError("invalid_argument", $"'sharedMesh' is only supported on MeshCollider.");
                resolvedMesh = ResolveOptionalMeshArg(meshEl, "sharedMesh");
            }

            Vector2[][] polygonPaths = null;
            if (TryProp(args, "paths", out var pathsEl) && pathsEl.ValueKind != JsonValueKind.Null)
            {
                if (col is not PolygonCollider2D)
                    throw new McpError("invalid_argument", $"'paths' is only supported on PolygonCollider2D.");
                polygonPaths = ParsePolygonPaths(pathsEl, "paths");
            }
            if (TryProp(args, "points", out var pointsEl) && pointsEl.ValueKind != JsonValueKind.Null)
            {
                if (col is not PolygonCollider2D)
                    throw new McpError("invalid_argument", $"'points' is only supported on PolygonCollider2D.");
                if (polygonPaths != null)
                    throw new McpError("invalid_argument", "Specify either 'points' or 'paths' on PolygonCollider2D, not both.");
                polygonPaths = new[] { ParsePolygonPointList(pointsEl, "points") };
            }

            bool hasSharedMaterial = TryProp(args, "sharedMaterial", out var matEl);
            PhysicsMaterial resolvedMat3D = null;
            PhysicsMaterial2D resolvedMat2D = null;
            if (hasSharedMaterial)
            {
                if (is3D)
                    resolvedMat3D = ResolveOptionalPhysicsMaterial3D(matEl, "sharedMaterial");
                else
                    resolvedMat2D = ResolveOptionalPhysicsMaterial2D(matEl, "sharedMaterial");
            }

            if (col is MeshCollider mcCheck)
            {
                bool effectiveConvex = convex ?? mcCheck.convex;
                bool effectiveTrigger = isTrigger ?? mcCheck.isTrigger;
                if (effectiveTrigger && !effectiveConvex)
                    throw new McpError("invalid_argument", "MeshCollider cannot have isTrigger=true when convex=false. Set convex: true as well.");
            }

            bool hasWrites = enabled.HasValue || isTrigger.HasValue || center3D.HasValue || offset2D.HasValue
                || size3D.HasValue || size2D.HasValue || radius.HasValue || height.HasValue
                || direction3D.HasValue || direction2D.HasValue || convex.HasValue || hasSharedMesh
                || polygonPaths != null || hasSharedMaterial;

            if (hasWrites)
            {
                var before = CaptureColliderSnapshot(col);
                int undoGroup = 0;
                if (!EditorSession.IsPlaying)
                    undoGroup = BeginToolUndo(args, $"Configure {col.GetType().Name} {col.gameObject?.name}");

                if (col is Collider c3)
                {
                    if (enabled.HasValue) c3.enabled = enabled.Value;
                    if (c3 is MeshCollider mc)
                    {
                        if (hasSharedMesh) mc.sharedMesh = resolvedMesh;
                        // Clear isTrigger before setting convex=false, and set convex before isTrigger=true,
                        // so both transitions succeed atomically without concave-trigger rejection.
                        if (isTrigger == false) mc.isTrigger = false;
                        if (convex.HasValue) mc.convex = convex.Value;
                        if (isTrigger == true) mc.isTrigger = true;
                    }
                    else
                    {
                        if (isTrigger.HasValue) c3.isTrigger = isTrigger.Value;
                    }
                    if (hasSharedMaterial) c3.sharedMaterial = resolvedMat3D;

                    if (c3 is BoxCollider bc)
                    {
                        if (center3D.HasValue) bc.center = center3D.Value;
                        if (size3D.HasValue) bc.size = size3D.Value;
                    }
                    else if (c3 is SphereCollider sc)
                    {
                        if (center3D.HasValue) sc.center = center3D.Value;
                        if (radius.HasValue) sc.radius = radius.Value;
                    }
                    else if (c3 is CapsuleCollider cc)
                    {
                        if (center3D.HasValue) cc.center = center3D.Value;
                        if (radius.HasValue) cc.radius = radius.Value;
                        if (height.HasValue) cc.height = height.Value;
                        if (direction3D.HasValue) cc.direction = direction3D.Value;
                    }
                }
                else if (col is Collider2D c2)
                {
                    if (enabled.HasValue) c2.enabled = enabled.Value;
                    if (isTrigger.HasValue) c2.isTrigger = isTrigger.Value;
                    if (offset2D.HasValue) c2.offset = offset2D.Value;
                    if (hasSharedMaterial) c2.sharedMaterial = resolvedMat2D;

                    if (c2 is BoxCollider2D bc2)
                    {
                        if (size2D.HasValue) bc2.size = size2D.Value;
                    }
                    else if (c2 is CircleCollider2D cc2)
                    {
                        if (radius.HasValue) cc2.radius = radius.Value;
                    }
                    else if (c2 is CapsuleCollider2D cap2)
                    {
                        if (size2D.HasValue) cap2.size = size2D.Value;
                        if (direction2D.HasValue) cap2.direction = direction2D.Value;
                    }
                    else if (c2 is PolygonCollider2D poly2 && polygonPaths != null)
                    {
                        poly2.pathCount = polygonPaths.Length;
                        for (int i = 0; i < polygonPaths.Length; i++)
                            poly2.SetPath(i, polygonPaths[i]);
                    }
                }

                if (!EditorSession.IsPlaying)
                {
                    var after = CaptureColliderSnapshot(col);
                    string opName = EffectiveUndoName(args, $"Configure {col.GetType().Name} {col.gameObject?.name}");
                    Undo.RegisterOperation(
                        opName,
                        () => RestoreColliderSnapshot(col, before),
                        () => RestoreColliderSnapshot(col, after));
                    EndToolUndo(undoGroup);
                    PrefabUtility.RecordPrefabInstancePropertyModifications(col);
                    MarkObjectSceneDirty(col);
                }
            }

            var result = SerializeCollider(col);
            result["modified"] = hasWrites;
            return result;
        }

        // ── rigidbody_configure ───────────────────────────────────────────────────────────────

        sealed class RigidbodyUndoSnapshot
        {
            internal float Mass;
            internal float LinearDamping;
            internal float AngularDamping;
            internal bool UseGravity;
            internal float GravityScale;
            internal bool IsKinematic;
            internal RigidbodyType2D BodyType;
            internal bool Simulated;
            internal RigidbodyInterpolation Interpolation3D;
            internal RigidbodyInterpolation2D Interpolation2D;
            internal CollisionDetectionMode CollisionDetection3D;
            internal CollisionDetectionMode2D CollisionDetection2D;
            internal RigidbodyConstraints Constraints3D;
            internal RigidbodyConstraints2D Constraints2D;
        }

        static JsonNode HandleRigidbodyConfigure(JsonElement args)
        {
            var rbComp = ResolveTargetRigidbody(args);

            float? mass = GetFloat(args, "mass");
            if (mass.HasValue && mass.Value <= 0f)
                throw new McpError("invalid_argument", $"mass must be > 0, got {mass.Value}.");

            float? linearDampingArg = GetFloat(args, "linearDamping");
            float? dragArg = GetFloat(args, "drag");
            if (linearDampingArg.HasValue && dragArg.HasValue && MathF.Abs(linearDampingArg.Value - dragArg.Value) > 1e-5f)
                throw new McpError("invalid_argument", "Conflicting 'linearDamping' and 'drag' values supplied; specify only one.");
            float? linearDamping = linearDampingArg ?? dragArg;
            if (linearDamping.HasValue && linearDamping.Value < 0f)
                throw new McpError("invalid_argument", $"linearDamping must be >= 0, got {linearDamping.Value}.");

            float? angularDampingArg = GetFloat(args, "angularDamping");
            float? angularDragArg = GetFloat(args, "angularDrag");
            if (angularDampingArg.HasValue && angularDragArg.HasValue && MathF.Abs(angularDampingArg.Value - angularDragArg.Value) > 1e-5f)
                throw new McpError("invalid_argument", "Conflicting 'angularDamping' and 'angularDrag' values supplied; specify only one.");
            float? angularDamping = angularDampingArg ?? angularDragArg;
            if (angularDamping.HasValue && angularDamping.Value < 0f)
                throw new McpError("invalid_argument", $"angularDamping must be >= 0, got {angularDamping.Value}.");

            if (rbComp is Rigidbody rb3)
            {
                if (HasNonNullProp(args, "gravityScale") || HasNonNullProp(args, "bodyType") || HasNonNullProp(args, "simulated"))
                    throw new McpError("invalid_argument", "'gravityScale', 'bodyType', and 'simulated' are 2D Rigidbody2D properties, not supported on 3D Rigidbody.");

                bool? useGravity = GetBool(args, "useGravity");
                bool? isKinematic = GetBool(args, "isKinematic");
                RigidbodyInterpolation? interp = ParseOptionalEnumArg<RigidbodyInterpolation>(args, "interpolation");
                CollisionDetectionMode? cdm = ParseOptionalEnumArg<CollisionDetectionMode>(args, "collisionDetectionMode");
                RigidbodyConstraints? constraints = ParseOptionalConstraints3D(args, "constraints");

                bool hasWrites = mass.HasValue || linearDamping.HasValue || angularDamping.HasValue
                    || useGravity.HasValue || isKinematic.HasValue || interp.HasValue
                    || cdm.HasValue || constraints.HasValue;

                if (hasWrites)
                {
                    var before = CaptureRigidbody3DSnapshot(rb3);
                    int undoGroup = 0;
                    if (!EditorSession.IsPlaying)
                        undoGroup = BeginToolUndo(args, $"Configure Rigidbody {rb3.gameObject?.name}");

                    if (mass.HasValue) rb3.mass = mass.Value;
                    if (linearDamping.HasValue) rb3.linearDamping = linearDamping.Value;
                    if (angularDamping.HasValue) rb3.angularDamping = angularDamping.Value;
                    if (useGravity.HasValue) rb3.useGravity = useGravity.Value;
                    if (isKinematic.HasValue) rb3.isKinematic = isKinematic.Value;
                    if (interp.HasValue) rb3.interpolation = interp.Value;
                    if (cdm.HasValue) rb3.collisionDetectionMode = cdm.Value;
                    if (constraints.HasValue) rb3.constraints = constraints.Value;

                    if (!EditorSession.IsPlaying)
                    {
                        var after = CaptureRigidbody3DSnapshot(rb3);
                        string opName = EffectiveUndoName(args, $"Configure Rigidbody {rb3.gameObject?.name}");
                        Undo.RegisterOperation(
                            opName,
                            () => RestoreRigidbody3DSnapshot(rb3, before),
                            () => RestoreRigidbody3DSnapshot(rb3, after));
                        EndToolUndo(undoGroup);
                        PrefabUtility.RecordPrefabInstancePropertyModifications(rb3);
                        MarkObjectSceneDirty(rb3);
                    }
                }

                var result = SerializeRigidbody3D(rb3);
                result["modified"] = hasWrites;
                return result;
            }
            else if (rbComp is Rigidbody2D rb2)
            {
                if (HasNonNullProp(args, "useGravity"))
                    throw new McpError("invalid_argument", "'useGravity' is a 3D Rigidbody property; use 'gravityScale' on Rigidbody2D.");

                float? gravityScale = GetFloat(args, "gravityScale");
                RigidbodyType2D? bodyType = ParseOptionalEnumArg<RigidbodyType2D>(args, "bodyType");
                bool? isKinematic = GetBool(args, "isKinematic");
                if (bodyType.HasValue && isKinematic.HasValue)
                    throw new McpError("invalid_argument", "Specify either 'bodyType' or 'isKinematic' on Rigidbody2D, not both.");
                if (!bodyType.HasValue && isKinematic.HasValue)
                    bodyType = isKinematic.Value ? RigidbodyType2D.Kinematic : RigidbodyType2D.Dynamic;

                bool? simulated = GetBool(args, "simulated");
                RigidbodyInterpolation2D? interp2D = ParseOptionalEnumArg<RigidbodyInterpolation2D>(args, "interpolation");
                CollisionDetectionMode2D? cdm2D = ParseOptionalEnumArg<CollisionDetectionMode2D>(args, "collisionDetectionMode");
                RigidbodyConstraints2D? constraints2D = ParseOptionalConstraints2D(args, "constraints");

                bool hasWrites = mass.HasValue || linearDamping.HasValue || angularDamping.HasValue
                    || gravityScale.HasValue || bodyType.HasValue || simulated.HasValue
                    || interp2D.HasValue || cdm2D.HasValue || constraints2D.HasValue;

                if (hasWrites)
                {
                    var before = CaptureRigidbody2DSnapshot(rb2);
                    int undoGroup = 0;
                    if (!EditorSession.IsPlaying)
                        undoGroup = BeginToolUndo(args, $"Configure Rigidbody2D {rb2.gameObject?.name}");

                    if (bodyType.HasValue) rb2.bodyType = bodyType.Value;
                    if (simulated.HasValue) rb2.simulated = simulated.Value;
                    if (mass.HasValue) rb2.mass = mass.Value;
                    if (linearDamping.HasValue) rb2.linearDamping = linearDamping.Value;
                    if (angularDamping.HasValue) rb2.angularDamping = angularDamping.Value;
                    if (gravityScale.HasValue) rb2.gravityScale = gravityScale.Value;
                    if (interp2D.HasValue) rb2.interpolation = interp2D.Value;
                    if (cdm2D.HasValue) rb2.collisionDetectionMode = cdm2D.Value;
                    if (constraints2D.HasValue) rb2.constraints = constraints2D.Value;

                    if (!EditorSession.IsPlaying)
                    {
                        var after = CaptureRigidbody2DSnapshot(rb2);
                        string opName = EffectiveUndoName(args, $"Configure Rigidbody2D {rb2.gameObject?.name}");
                        Undo.RegisterOperation(
                            opName,
                            () => RestoreRigidbody2DSnapshot(rb2, before),
                            () => RestoreRigidbody2DSnapshot(rb2, after));
                        EndToolUndo(undoGroup);
                        PrefabUtility.RecordPrefabInstancePropertyModifications(rb2);
                        MarkObjectSceneDirty(rb2);
                    }
                }

                var result = SerializeRigidbody2D(rb2);
                result["modified"] = hasWrites;
                return result;
            }

            throw new McpError("type_mismatch", $"Expected Rigidbody or Rigidbody2D, got {rbComp.GetType().Name}.");
        }

        // ── physics_material_create ───────────────────────────────────────────────────────────

        static JsonNode HandlePhysicsMaterialCreate(JsonElement args)
        {
            RequireEditMode("physics_material_create");
            RequireWritableProject("physics_material_create");

            string path = ValidateProjectAssetPath(RequireString(args, "path"), "path");
            if (!path.StartsWith("Assets/", StringComparison.Ordinal))
                throw new McpError("invalid_argument", $"Physics material path '{path}' must be under 'Assets/'.");

            bool extIs3D = path.EndsWith(".physicMaterial", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".physicsMaterial", StringComparison.OrdinalIgnoreCase);
            bool extIs2D = path.EndsWith(".physicsMaterial2D", StringComparison.OrdinalIgnoreCase);
            if (!extIs3D && !extIs2D)
                throw new McpError("invalid_argument", $"Physics material path '{path}' must end with '.physicMaterial', '.physicsMaterial', or '.physicsMaterial2D'.");

            string dimArg = GetString(args, "dimension")?.ToLowerInvariant();
            if (!string.IsNullOrEmpty(dimArg))
            {
                if (dimArg != "3d" && dimArg != "2d")
                    throw new McpError("invalid_argument", $"dimension must be '3d' or '2d', got '{dimArg}'.");
                if (dimArg == "3d" && !extIs3D)
                    throw new McpError("invalid_argument", $"dimension='3d' requires '.physicMaterial' or '.physicsMaterial' extension, got '{path}'.");
                if (dimArg == "2d" && !extIs2D)
                    throw new McpError("invalid_argument", $"dimension='2d' requires '.physicsMaterial2D' extension, got '{path}'.");
            }

            bool overwrite = GetBool(args, "overwrite") ?? false;
            bool hasProjectDir = !string.IsNullOrEmpty(ProjectInfo.ProjectPath);
            if (!overwrite && (AssetDatabase.AssetPathExists(path) || (hasProjectDir && File.Exists(ResolveProjectFullPath(path)))))
                throw new McpError("already_exists", $"Physics material '{path}' already exists. Pass overwrite: true to replace it.");

            string name = Path.GetFileNameWithoutExtension(path);

            if (extIs3D)
            {
                float? frictionAlias = GetFloat(args, "friction");
                float dynFriction = GetFloat(args, "dynamicFriction") ?? frictionAlias ?? 0.6f;
                float statFriction = GetFloat(args, "staticFriction") ?? frictionAlias ?? 0.6f;
                float bounciness = GetFloat(args, "bounciness") ?? 0f;
                PhysicsMaterialCombine frictionCombine = ParseOptionalEnumArg<PhysicsMaterialCombine>(args, "frictionCombine") ?? PhysicsMaterialCombine.Average;
                PhysicsMaterialCombine bounceCombine = ParseOptionalEnumArg<PhysicsMaterialCombine>(args, "bounceCombine") ?? PhysicsMaterialCombine.Average;

                if (dynFriction < 0f) throw new McpError("invalid_argument", $"dynamicFriction must be >= 0, got {dynFriction}.");
                if (statFriction < 0f) throw new McpError("invalid_argument", $"staticFriction must be >= 0, got {statFriction}.");
                if (bounciness < 0f || bounciness > 1f) throw new McpError("invalid_argument", $"bounciness must be in [0, 1], got {bounciness}.");

                EnsureParentFolderExists(path);
                if (overwrite && AssetDatabase.AssetPathExists(path))
                    AssetDatabase.DeleteAsset(path);

                var mat = new PhysicsMaterial(name)
                {
                    dynamicFriction = dynFriction,
                    staticFriction = statFriction,
                    bounciness = bounciness,
                    frictionCombine = frictionCombine,
                    bounceCombine = bounceCombine,
                };
                AssetDatabase.CreateAsset(mat, path);
                AssetDatabase.SaveAssets();

                string guid = AssetDatabase.AssetPathToGUID(path);
                if (string.IsNullOrEmpty(guid))
                    guid = ResolveAssetGuidOrDiskMeta(path);

                return new JsonObject
                {
                    ["created"] = true,
                    ["dimension"] = "3d",
                    ["type"] = "UnityEngine.PhysicsMaterial",
                    ["path"] = path,
                    ["guid"] = guid,
                    ["name"] = name,
                    ["dynamicFriction"] = SafeFiniteFloat(mat.dynamicFriction),
                    ["staticFriction"] = SafeFiniteFloat(mat.staticFriction),
                    ["bounciness"] = SafeFiniteFloat(mat.bounciness),
                    ["frictionCombine"] = mat.frictionCombine.ToString(),
                    ["bounceCombine"] = mat.bounceCombine.ToString(),
                };
            }
            else
            {
                float friction = GetFloat(args, "friction") ?? GetFloat(args, "dynamicFriction") ?? 0.4f;
                float bounciness = GetFloat(args, "bounciness") ?? 0f;
                PhysicsMaterialCombine2D frictionCombine = ParseOptionalEnumArg<PhysicsMaterialCombine2D>(args, "frictionCombine") ?? PhysicsMaterialCombine2D.Mean;
                PhysicsMaterialCombine2D bounceCombine = ParseOptionalEnumArg<PhysicsMaterialCombine2D>(args, "bounceCombine") ?? PhysicsMaterialCombine2D.Maximum;

                if (friction < 0f || friction > 100000f) throw new McpError("invalid_argument", $"friction must be in [0, 100000], got {friction}.");
                if (bounciness < 0f || bounciness > 100000f) throw new McpError("invalid_argument", $"bounciness must be in [0, 100000], got {bounciness}.");

                EnsureParentFolderExists(path);
                string fullPath = ResolveProjectFullPath(path);
                string dir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                var sb = new StringBuilder(256);
                sb.Append("%YAML 1.1\n");
                sb.Append("%TAG !u! tag:unity3d.com,2011:\n");
                sb.Append("--- !u!").Append(k_PhysicsMaterial2DClassId).Append(" &").Append(k_PhysicsMaterial2DMainFileId).Append('\n');
                sb.Append("PhysicsMaterial2D:\n");
                sb.Append("  m_ObjectHideFlags: 0\n");
                sb.Append("  m_CorrespondingSourceObject: {fileID: 0}\n");
                sb.Append("  m_PrefabInstance: {fileID: 0}\n");
                sb.Append("  m_PrefabAsset: {fileID: 0}\n");
                sb.Append("  m_Name: ").Append(UnityYamlWriter.Scalar(name)).Append('\n');
                sb.Append("  serializedVersion: 2\n");
                sb.Append("  friction: ").Append(FmtFloat(friction)).Append('\n');
                sb.Append("  bounciness: ").Append(FmtFloat(bounciness)).Append('\n');
                sb.Append("  m_FrictionCombine: ").Append((int)frictionCombine).Append('\n');
                sb.Append("  m_BounceCombine: ").Append((int)bounceCombine).Append('\n');

                File.WriteAllText(fullPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                string guid = EnsureNativeFormatMetaAndImport(path, fullPath, k_PhysicsMaterial2DMainFileId);
                if (!string.IsNullOrEmpty(guid))
                {
                    if (Native.IsReady)
                    {
                        AssetDatabaseRuntime.Invalidate(guid);
                    }
                    else
                    {
                        AssetDatabaseRuntime.Invalidate(guid);
                        var pm2 = new PhysicsMaterial2D(name)
                        {
                            friction = friction,
                            bounciness = bounciness,
                            frictionCombine = frictionCombine,
                            bounceCombine = bounceCombine,
                        };
                        AssetDatabaseRuntime.Adopt(guid, path, pm2, k_PhysicsMaterial2DMainFileId);
                        EditorUtility.ClearDirty(pm2);
                    }
                }

                return new JsonObject
                {
                    ["created"] = true,
                    ["dimension"] = "2d",
                    ["type"] = "UnityEngine.PhysicsMaterial2D",
                    ["path"] = path,
                    ["guid"] = guid,
                    ["name"] = name,
                    ["friction"] = SafeFiniteFloat(friction),
                    ["bounciness"] = SafeFiniteFloat(bounciness),
                    ["frictionCombine"] = frictionCombine.ToString(),
                    ["bounceCombine"] = bounceCombine.ToString(),
                };
            }
        }

        // ── Physics Authoring Helpers ─────────────────────────────────────────────────────────

        static Component ResolveTargetCollider(JsonElement args)
        {
            string handle = RequireString(args, "id");
            string colliderType = GetString(args, "colliderType");
            int? index = GetInt(args, "index");
            if (index.HasValue && index.Value < 0)
                throw new McpError("invalid_argument", $"index must be >= 0, got {index.Value}.");

            var obj = RequireObject(handle, "id");
            if (obj is Collider || obj is Collider2D)
            {
                if (!string.IsNullOrEmpty(colliderType)
                    && !string.Equals(obj.GetType().Name, colliderType, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(obj.GetType().FullName, colliderType, StringComparison.OrdinalIgnoreCase))
                {
                    throw new McpError("type_mismatch", $"Handle '{handle}' is a {obj.GetType().Name}, expected {colliderType}.");
                }
                EnsureSupportedColliderType((Component)obj);
                return (Component)obj;
            }

            if (obj is GameObject go)
            {
                var matches = new List<Component>();
                foreach (var c in go.m_Components)
                {
                    if (c == null || c.m_Destroyed) continue;
                    if (!IsSupportedCollider(c)) continue;
                    if (!string.IsNullOrEmpty(colliderType)
                        && !string.Equals(c.GetType().Name, colliderType, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(c.GetType().FullName, colliderType, StringComparison.OrdinalIgnoreCase))
                        continue;
                    matches.Add(c);
                }

                if (matches.Count == 0)
                {
                    string desc = string.IsNullOrEmpty(colliderType) ? "supported Collider/Collider2D" : colliderType;
                    throw new McpError("not_found", $"GameObject '{go.name}' does not have a {desc} component.");
                }
                int idx = index ?? 0;
                if (idx >= matches.Count)
                    throw new McpError("invalid_argument", $"Collider index {idx} out of range (found {matches.Count}).");
                return matches[idx];
            }

            throw new McpError("type_mismatch", $"Handle '{handle}' is a {obj.GetType().Name}, expected GameObject or Collider/Collider2D.");
        }

        static bool IsSupportedCollider(Component c) =>
            c is BoxCollider || c is SphereCollider || c is CapsuleCollider || c is MeshCollider
            || c is BoxCollider2D || c is CircleCollider2D || c is CapsuleCollider2D || c is PolygonCollider2D;

        static void EnsureSupportedColliderType(Component c)
        {
            if (!IsSupportedCollider(c))
                throw new McpError("invalid_argument", $"Collider type '{c.GetType().Name}' is not supported by collider_configure. Supported: BoxCollider, SphereCollider, CapsuleCollider, MeshCollider, BoxCollider2D, CircleCollider2D, CapsuleCollider2D, PolygonCollider2D.");
        }

        static Component ResolveTargetRigidbody(JsonElement args)
        {
            string handle = RequireString(args, "id");
            string mode = GetString(args, "mode")?.ToLowerInvariant();
            if (!string.IsNullOrEmpty(mode) && mode != "3d" && mode != "2d")
                throw new McpError("invalid_argument", $"mode must be '3d' or '2d', got '{mode}'.");

            var obj = RequireObject(handle, "id");
            if (obj is Rigidbody rb3)
            {
                if (mode == "2d") throw new McpError("type_mismatch", $"Handle '{handle}' is a 3D Rigidbody, not Rigidbody2D.");
                return rb3;
            }
            if (obj is Rigidbody2D rb2)
            {
                if (mode == "3d") throw new McpError("type_mismatch", $"Handle '{handle}' is a 2D Rigidbody2D, not 3D Rigidbody.");
                return rb2;
            }
            if (obj is GameObject go)
            {
                var found3D = go.GetComponent<Rigidbody>();
                var found2D = go.GetComponent<Rigidbody2D>();
                if (mode == "3d")
                    return found3D != null ? found3D : throw new McpError("not_found", $"GameObject '{go.name}' does not have a Rigidbody component.");
                if (mode == "2d")
                    return found2D != null ? found2D : throw new McpError("not_found", $"GameObject '{go.name}' does not have a Rigidbody2D component.");
                if (found3D != null) return found3D;
                if (found2D != null) return found2D;
                throw new McpError("not_found", $"GameObject '{go.name}' does not have a Rigidbody or Rigidbody2D component.");
            }
            throw new McpError("type_mismatch", $"Handle '{handle}' is a {obj.GetType().Name}, expected GameObject, Rigidbody, or Rigidbody2D.");
        }

        static int ParseCapsuleDirection3D(JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int d) && d >= 0 && d <= 2)
                return d;
            if (el.ValueKind == JsonValueKind.String)
            {
                return (el.GetString() ?? "").Trim().ToUpperInvariant() switch
                {
                    "X" or "0" => 0,
                    "Y" or "1" => 1,
                    "Z" or "2" => 2,
                    _ => throw new McpError("invalid_argument", $"Invalid 3D CapsuleCollider direction '{el.GetString()}'. Expected 'X' (0), 'Y' (1), or 'Z' (2)."),
                };
            }
            throw new McpError("type_mismatch", "CapsuleCollider direction must be 'X', 'Y', 'Z', or integer 0..2.");
        }

        static CapsuleDirection2D ParseCapsuleDirection2D(JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int d) && (d == 0 || d == 1))
                return (CapsuleDirection2D)d;
            if (el.ValueKind == JsonValueKind.String)
            {
                if (Enum.TryParse<CapsuleDirection2D>(el.GetString(), ignoreCase: true, out var parsed)
                    && Enum.IsDefined(typeof(CapsuleDirection2D), parsed))
                    return parsed;
                throw new McpError("invalid_argument", $"Invalid CapsuleCollider2D direction '{el.GetString()}'. Expected 'Vertical' (0) or 'Horizontal' (1).");
            }
            throw new McpError("type_mismatch", "CapsuleCollider2D direction must be 'Vertical', 'Horizontal', or integer 0..1.");
        }

        static Mesh ResolveOptionalMeshArg(JsonElement el, string paramName)
        {
            if (el.ValueKind == JsonValueKind.Null) return null;
            if (el.ValueKind == JsonValueKind.String)
            {
                string s = el.GetString();
                if (string.IsNullOrWhiteSpace(s)) return null;
                if (!int.TryParse(s, out _)
                    && Enum.TryParse<PrimitiveType>(s, ignoreCase: true, out var prim)
                    && Enum.IsDefined(typeof(PrimitiveType), prim))
                    return Resources.GetBuiltinResource<Mesh>(prim + ".fbx") ?? CreateBuiltinPrimitiveMesh(prim);
                var obj = ResolveObjectReferenceValue(el, paramName);
                if (obj is Mesh m) return m;
                if (obj is GameObject go && go.GetComponentInChildren<MeshFilter>() is MeshFilter mf && mf.sharedMesh != null)
                    return mf.sharedMesh;
                throw new McpError("not_found", $"Mesh '{s}' for '{paramName}' could not be resolved.");
            }
            throw new McpError("type_mismatch", $"'{paramName}' must be a Mesh path/GUID/primitive name or null.");
        }

        static Mesh CreateBuiltinPrimitiveMesh(PrimitiveType prim)
        {
            var temp = GameObject.CreatePrimitive(prim);
            try { return temp.GetComponent<MeshFilter>()?.sharedMesh; }
            finally { Object.DestroyImmediate(temp); }
        }

        static PhysicsMaterial ResolveOptionalPhysicsMaterial3D(JsonElement el, string paramName)
        {
            if (el.ValueKind == JsonValueKind.Null) return null;
            if (el.ValueKind == JsonValueKind.String)
            {
                string s = el.GetString();
                if (string.IsNullOrWhiteSpace(s)) return null;
                var obj = ResolveObjectReferenceValue(el, paramName);
                if (obj == null)
                    throw new McpError("not_found", $"PhysicsMaterial '{s}' was not found.");
                if (obj is PhysicsMaterial pm) return pm;
                throw new McpError("type_mismatch", $"'{paramName}' resolved to {obj.GetType().Name}, expected PhysicsMaterial.");
            }
            throw new McpError("type_mismatch", $"'{paramName}' must be a PhysicsMaterial asset path/GUID string or null.");
        }

        static PhysicsMaterial2D ResolveOptionalPhysicsMaterial2D(JsonElement el, string paramName)
        {
            if (el.ValueKind == JsonValueKind.Null) return null;
            if (el.ValueKind == JsonValueKind.String)
            {
                string s = el.GetString();
                if (string.IsNullOrWhiteSpace(s)) return null;
                var obj = ResolveObjectReferenceValue(el, paramName);
                if (obj == null)
                    throw new McpError("not_found", $"PhysicsMaterial2D '{s}' was not found.");
                if (obj is PhysicsMaterial2D pm2) return pm2;
                throw new McpError("type_mismatch", $"'{paramName}' resolved to {obj.GetType().Name}, expected PhysicsMaterial2D.");
            }
            throw new McpError("type_mismatch", $"'{paramName}' must be a PhysicsMaterial2D asset path/GUID string or null.");
        }

        static Vector2[] ParsePolygonPointList(JsonElement el, string label)
        {
            if (el.ValueKind != JsonValueKind.Array)
                throw new McpError("type_mismatch", $"'{label}' must be an array of [x, y] points.");
            int len = el.GetArrayLength();
            if (len < 3)
                throw new McpError("invalid_argument", $"'{label}' must have at least 3 points, got {len}.");
            var pts = new Vector2[len];
            for (int i = 0; i < len; i++)
                pts[i] = ParseVector2(el[i], $"{label}[{i}]");
            return pts;
        }

        static Vector2[][] ParsePolygonPaths(JsonElement el, string label)
        {
            if (el.ValueKind != JsonValueKind.Array)
                throw new McpError("type_mismatch", $"'{label}' must be an array of point paths.");
            int count = el.GetArrayLength();
            if (count == 0)
                throw new McpError("invalid_argument", $"'{label}' must contain at least one path.");
            var paths = new Vector2[count][];
            for (int i = 0; i < count; i++)
                paths[i] = ParsePolygonPointList(el[i], $"{label}[{i}]");
            return paths;
        }

        static RigidbodyConstraints? ParseOptionalConstraints3D(JsonElement args, string name)
        {
            if (!TryProp(args, name, out var el) || el.ValueKind == JsonValueKind.Null) return null;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int bits))
                return (RigidbodyConstraints)bits;
            if (el.ValueKind == JsonValueKind.String)
                return ParseSingleConstraint3D(el.GetString());
            if (el.ValueKind == JsonValueKind.Array)
            {
                RigidbodyConstraints acc = RigidbodyConstraints.None;
                foreach (var item in el.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                        acc |= ParseSingleConstraint3D(item.GetString());
                    else if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out int b))
                        acc |= (RigidbodyConstraints)b;
                    else
                        throw new McpError("type_mismatch", $"Elements of '{name}' must be constraint names or integer masks.");
                }
                return acc;
            }
            throw new McpError("type_mismatch", $"'{name}' must be a constraint string, array of names, or integer bitmask.");
        }

        static RigidbodyConstraints ParseSingleConstraint3D(string token)
        {
            if (string.IsNullOrWhiteSpace(token)) return RigidbodyConstraints.None;
            if (Enum.TryParse<RigidbodyConstraints>(token.Trim(), ignoreCase: true, out var val))
                return val;
            throw new McpError("invalid_argument", $"Unknown RigidbodyConstraints value '{token}'.");
        }

        static RigidbodyConstraints2D? ParseOptionalConstraints2D(JsonElement args, string name)
        {
            if (!TryProp(args, name, out var el) || el.ValueKind == JsonValueKind.Null) return null;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int bits))
                return (RigidbodyConstraints2D)bits;
            if (el.ValueKind == JsonValueKind.String)
                return ParseSingleConstraint2D(el.GetString());
            if (el.ValueKind == JsonValueKind.Array)
            {
                RigidbodyConstraints2D acc = RigidbodyConstraints2D.None;
                foreach (var item in el.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                        acc |= ParseSingleConstraint2D(item.GetString());
                    else if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out int b))
                        acc |= (RigidbodyConstraints2D)b;
                    else
                        throw new McpError("type_mismatch", $"Elements of '{name}' must be constraint names or integer masks.");
                }
                return acc;
            }
            throw new McpError("type_mismatch", $"'{name}' must be a constraint string, array of names, or integer bitmask.");
        }

        static RigidbodyConstraints2D ParseSingleConstraint2D(string token)
        {
            if (string.IsNullOrWhiteSpace(token)) return RigidbodyConstraints2D.None;
            if (Enum.TryParse<RigidbodyConstraints2D>(token.Trim(), ignoreCase: true, out var val))
                return val;
            throw new McpError("invalid_argument", $"Unknown RigidbodyConstraints2D value '{token}'.");
        }

        static ColliderUndoSnapshot CaptureColliderSnapshot(Component col)
        {
            var s = new ColliderUndoSnapshot();
            if (col is Collider c3)
            {
                s.Enabled = c3.enabled;
                s.IsTrigger = c3.isTrigger;
                s.Material3D = c3.sharedMaterial;
                if (c3 is BoxCollider bc) { s.Center3D = bc.center; s.Size3D = bc.size; }
                else if (c3 is SphereCollider sc) { s.Center3D = sc.center; s.Radius = sc.radius; }
                else if (c3 is CapsuleCollider cc) { s.Center3D = cc.center; s.Radius = cc.radius; s.Height = cc.height; s.Direction3D = cc.direction; }
                else if (c3 is MeshCollider mc) { s.Convex = mc.convex; s.SharedMesh = mc.sharedMesh; }
            }
            else if (col is Collider2D c2)
            {
                s.Enabled = c2.enabled;
                s.IsTrigger = c2.isTrigger;
                s.Offset2D = c2.offset;
                s.Material2D = c2.sharedMaterial;
                if (c2 is BoxCollider2D bc2) { s.Size2D = bc2.size; }
                else if (c2 is CircleCollider2D cc2) { s.Radius = cc2.radius; }
                else if (c2 is CapsuleCollider2D cap2) { s.Size2D = cap2.size; s.Direction2D = cap2.direction; }
                else if (c2 is PolygonCollider2D poly2)
                {
                    s.PolygonPaths = new Vector2[poly2.pathCount][];
                    for (int i = 0; i < poly2.pathCount; i++)
                        s.PolygonPaths[i] = poly2.GetPath(i);
                }
            }
            return s;
        }

        static void RestoreColliderSnapshot(Component col, ColliderUndoSnapshot s)
        {
            if (col == null || col.m_Destroyed) return;
            if (col is Collider c3)
            {
                c3.enabled = s.Enabled;
                if (c3 is MeshCollider mc)
                {
                    mc.sharedMesh = s.SharedMesh;
                    if (!s.IsTrigger) mc.isTrigger = false;
                    mc.convex = s.Convex;
                    mc.isTrigger = s.IsTrigger;
                }
                else
                {
                    c3.isTrigger = s.IsTrigger;
                }
                c3.sharedMaterial = s.Material3D;
                if (c3 is BoxCollider bc) { bc.center = s.Center3D; bc.size = s.Size3D; }
                else if (c3 is SphereCollider sc) { sc.center = s.Center3D; sc.radius = s.Radius; }
                else if (c3 is CapsuleCollider cc) { cc.center = s.Center3D; cc.radius = s.Radius; cc.height = s.Height; cc.direction = s.Direction3D; }
            }
            else if (col is Collider2D c2)
            {
                c2.enabled = s.Enabled;
                c2.isTrigger = s.IsTrigger;
                c2.offset = s.Offset2D;
                c2.sharedMaterial = s.Material2D;
                if (c2 is BoxCollider2D bc2) { bc2.size = s.Size2D; }
                else if (c2 is CircleCollider2D cc2) { cc2.radius = s.Radius; }
                else if (c2 is CapsuleCollider2D cap2) { cap2.size = s.Size2D; cap2.direction = s.Direction2D; }
                else if (c2 is PolygonCollider2D poly2 && s.PolygonPaths != null)
                {
                    poly2.pathCount = s.PolygonPaths.Length;
                    for (int i = 0; i < s.PolygonPaths.Length; i++)
                        poly2.SetPath(i, s.PolygonPaths[i]);
                }
            }
            PrefabUtility.RecordPrefabInstancePropertyModifications(col);
            MarkObjectSceneDirty(col);
        }

        static JsonObject SerializeCollider(Component col)
        {
            var res = new JsonObject
            {
                ["id"] = MakeHandle(col),
                ["gameObjectId"] = MakeHandle(col.gameObject),
                ["name"] = col.gameObject?.name ?? "",
                ["colliderType"] = col.GetType().Name,
                ["dimension"] = col is Collider ? "3d" : "2d",
            };

            if (col is Collider c3)
            {
                res["enabled"] = c3.enabled;
                res["isTrigger"] = c3.isTrigger;
                res["sharedMaterial"] = SerializeObjectReference(c3.sharedMaterial);
                if (c3 is BoxCollider bc)
                {
                    res["center"] = ToJson(bc.center);
                    res["size"] = ToJson(bc.size);
                }
                else if (c3 is SphereCollider sc)
                {
                    res["center"] = ToJson(sc.center);
                    res["radius"] = SafeFiniteFloat(sc.radius);
                }
                else if (c3 is CapsuleCollider cc)
                {
                    res["center"] = ToJson(cc.center);
                    res["radius"] = SafeFiniteFloat(cc.radius);
                    res["height"] = SafeFiniteFloat(cc.height);
                    res["direction"] = cc.direction == 0 ? "X" : cc.direction == 2 ? "Z" : "Y";
                    res["directionIndex"] = cc.direction;
                }
                else if (c3 is MeshCollider mc)
                {
                    res["convex"] = mc.convex;
                    res["sharedMesh"] = SerializeObjectReference(mc.sharedMesh);
                }
            }
            else if (col is Collider2D c2)
            {
                res["enabled"] = c2.enabled;
                res["isTrigger"] = c2.isTrigger;
                res["offset"] = ToJson(c2.offset);
                res["sharedMaterial"] = SerializeObjectReference(c2.sharedMaterial);
                if (c2 is BoxCollider2D bc2)
                {
                    res["size"] = ToJson(bc2.size);
                }
                else if (c2 is CircleCollider2D cc2)
                {
                    res["radius"] = SafeFiniteFloat(cc2.radius);
                }
                else if (c2 is CapsuleCollider2D cap2)
                {
                    res["size"] = ToJson(cap2.size);
                    res["direction"] = cap2.direction.ToString();
                }
                else if (c2 is PolygonCollider2D poly2)
                {
                    res["pathCount"] = poly2.pathCount;
                    var pathsArr = new JsonArray();
                    for (int i = 0; i < poly2.pathCount; i++)
                    {
                        var ptsArr = new JsonArray();
                        foreach (var pt in poly2.GetPath(i))
                            ptsArr.Add(ToJson(pt));
                        pathsArr.Add(ptsArr);
                    }
                    res["paths"] = pathsArr;
                }
            }
            return res;
        }

        static RigidbodyUndoSnapshot CaptureRigidbody3DSnapshot(Rigidbody rb) => new RigidbodyUndoSnapshot
        {
            Mass = rb.mass,
            LinearDamping = rb.linearDamping,
            AngularDamping = rb.angularDamping,
            UseGravity = rb.useGravity,
            IsKinematic = rb.isKinematic,
            Interpolation3D = rb.interpolation,
            CollisionDetection3D = rb.collisionDetectionMode,
            Constraints3D = rb.constraints,
        };

        static void RestoreRigidbody3DSnapshot(Rigidbody rb, RigidbodyUndoSnapshot s)
        {
            if (rb == null || rb.m_Destroyed) return;
            rb.mass = s.Mass;
            rb.linearDamping = s.LinearDamping;
            rb.angularDamping = s.AngularDamping;
            rb.useGravity = s.UseGravity;
            rb.isKinematic = s.IsKinematic;
            rb.interpolation = s.Interpolation3D;
            rb.collisionDetectionMode = s.CollisionDetection3D;
            rb.constraints = s.Constraints3D;
            PrefabUtility.RecordPrefabInstancePropertyModifications(rb);
            MarkObjectSceneDirty(rb);
        }

        static RigidbodyUndoSnapshot CaptureRigidbody2DSnapshot(Rigidbody2D rb) => new RigidbodyUndoSnapshot
        {
            Mass = rb.mass,
            LinearDamping = rb.linearDamping,
            AngularDamping = rb.angularDamping,
            GravityScale = rb.gravityScale,
            BodyType = rb.bodyType,
            Simulated = rb.simulated,
            Interpolation2D = rb.interpolation,
            CollisionDetection2D = rb.collisionDetectionMode,
            Constraints2D = rb.constraints,
        };

        static void RestoreRigidbody2DSnapshot(Rigidbody2D rb, RigidbodyUndoSnapshot s)
        {
            if (rb == null || rb.m_Destroyed) return;
            rb.bodyType = s.BodyType;
            rb.simulated = s.Simulated;
            rb.mass = s.Mass;
            rb.linearDamping = s.LinearDamping;
            rb.angularDamping = s.AngularDamping;
            rb.gravityScale = s.GravityScale;
            rb.interpolation = s.Interpolation2D;
            rb.collisionDetectionMode = s.CollisionDetection2D;
            rb.constraints = s.Constraints2D;
            PrefabUtility.RecordPrefabInstancePropertyModifications(rb);
            MarkObjectSceneDirty(rb);
        }

        static bool HasNonNullProp(JsonElement obj, string name) =>
            TryProp(obj, name, out var el) && el.ValueKind != JsonValueKind.Null;

        static JsonObject SerializeRigidbody3D(Rigidbody rb) => new JsonObject
        {
            ["id"] = MakeHandle(rb),
            ["gameObjectId"] = MakeHandle(rb.gameObject),
            ["name"] = rb.gameObject?.name ?? "",
            ["dimension"] = "3d",
            ["componentType"] = "Rigidbody",
            ["mass"] = SafeFiniteFloat(rb.mass),
            ["linearDamping"] = SafeFiniteFloat(rb.linearDamping),
            ["drag"] = SafeFiniteFloat(rb.linearDamping),
            ["angularDamping"] = SafeFiniteFloat(rb.angularDamping),
            ["useGravity"] = rb.useGravity,
            ["isKinematic"] = rb.isKinematic,
            ["interpolation"] = rb.interpolation.ToString(),
            ["collisionDetectionMode"] = rb.collisionDetectionMode.ToString(),
            ["constraints"] = rb.constraints.ToString(),
            ["constraintsMask"] = (int)rb.constraints,
        };

        static JsonObject SerializeRigidbody2D(Rigidbody2D rb) => new JsonObject
        {
            ["id"] = MakeHandle(rb),
            ["gameObjectId"] = MakeHandle(rb.gameObject),
            ["name"] = rb.gameObject?.name ?? "",
            ["dimension"] = "2d",
            ["componentType"] = "Rigidbody2D",
            ["mass"] = SafeFiniteFloat(rb.mass),
            ["linearDamping"] = SafeFiniteFloat(rb.linearDamping),
            ["drag"] = SafeFiniteFloat(rb.linearDamping),
            ["angularDamping"] = SafeFiniteFloat(rb.angularDamping),
            ["gravityScale"] = SafeFiniteFloat(rb.gravityScale),
            ["bodyType"] = rb.bodyType.ToString(),
            ["isKinematic"] = rb.bodyType == RigidbodyType2D.Kinematic,
            ["simulated"] = rb.simulated,
            ["interpolation"] = rb.interpolation.ToString(),
            ["collisionDetectionMode"] = rb.collisionDetectionMode.ToString(),
            ["constraints"] = rb.constraints.ToString(),
            ["constraintsMask"] = (int)rb.constraints,
        };
    }
}

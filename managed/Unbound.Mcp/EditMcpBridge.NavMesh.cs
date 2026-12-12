using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DotRecast.Detour;
using UnityEditor;
using UnityEngine;
using UnityEngine.AI;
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
        // ── Section 21: NavMesh & Navigation ──────────────────────────────────────────────────

        const int k_NavMeshAreasClassId = 126;
        const int k_NavMeshDataClassId = 238;
        const long k_NavMeshDataMainFileId = 23800000L;
        const uint k_NavigationStaticFlag = 8u;
        const int k_NavMeshAreaCount = 32;
        const int k_DefaultLastAgentTypeId = -887442657;

        static readonly List<NavMeshDataInstance> s_McpExtraNavMeshInstances = new List<NavMeshDataInstance>();

        static JsonNode HandleNavMeshBake(JsonElement args)
        {
            string sceneArg = GetString(args, "scene");
            string rootId = GetString(args, "rootId");
            string geometryStr = GetString(args, "collectGeometry", "RenderMeshes");
            bool staticOnly = GetBool(args, "staticOnly") ?? false;
            int layerMask = GetInt(args, "layerMask") ?? -1;
            bool clearExisting = GetBool(args, "clearExisting") ?? true;

            if (!Enum.TryParse<NavMeshCollectGeometry>(geometryStr, ignoreCase: true, out var collectGeometry)
                || !Enum.IsDefined(typeof(NavMeshCollectGeometry), collectGeometry))
                throw new McpError("invalid_argument", $"Unknown collectGeometry '{geometryStr}'. Expected 'RenderMeshes' or 'PhysicsColliders'.");

            SceneData targetScene = ResolveScene(sceneArg, requireLoaded: true);
            GameObject rootGo = !string.IsNullOrEmpty(rootId) ? RequireGameObject(rootId, "rootId") : null;
            if (rootGo != null)
            {
                var rootScene = SceneRegistry.Get(rootGo.m_Scene);
                if (rootScene != null) targetScene = rootScene;
            }

            // Ensure project NavMeshAreas settings are loaded and synchronized.
            var loadedSettings = LoadNavMeshAreasState();
            SyncNavMeshAreasInMemory(loadedSettings);

            int defaultArea = 0;
            if (TryProp(args, "defaultArea", out var defaultAreaEl) && defaultAreaEl.ValueKind != JsonValueKind.Null)
                defaultArea = ParseNavMeshAreaArg(defaultAreaEl, loadedSettings, "defaultArea");

            // Resolve agent type settings from NavMeshAreas.
            int? agentTypeIdArg = GetInt(args, "agentTypeID");
            string agentTypeNameArg = GetString(args, "agentTypeName");
            int resolvedAgentTypeId = ResolveNavMeshAgentTypeId(loadedSettings, agentTypeIdArg, agentTypeNameArg, out var settings);

            // Apply build setting overrides (validate everything upfront before baking).
            if (GetFloat(args, "agentRadius") is float radius)
            {
                if (radius <= 0f) throw new McpError("invalid_argument", $"agentRadius must be > 0, got {radius}.");
                settings.agentRadius = radius;
            }
            if (GetFloat(args, "agentHeight") is float height)
            {
                if (height <= 0f) throw new McpError("invalid_argument", $"agentHeight must be > 0, got {height}.");
                settings.agentHeight = height;
            }
            if (GetFloat(args, "agentSlope") is float slope)
            {
                if (slope < 0f || slope > 60f) throw new McpError("invalid_argument", $"agentSlope must be in [0, 60], got {slope}.");
                settings.agentSlope = slope;
            }

            float? climbArg = GetFloat(args, "agentClimb");
            float? stepHeightArg = GetFloat(args, "stepHeight");
            if (climbArg.HasValue && stepHeightArg.HasValue && MathF.Abs(climbArg.Value - stepHeightArg.Value) > 1e-5f)
                throw new McpError("invalid_argument", "Conflicting 'agentClimb' and 'stepHeight' values supplied; specify only one or matching values.");
            float? effectiveClimb = climbArg ?? stepHeightArg;
            if (effectiveClimb.HasValue)
            {
                if (effectiveClimb.Value < 0f) throw new McpError("invalid_argument", $"agentClimb/stepHeight must be >= 0, got {effectiveClimb.Value}.");
                settings.agentClimb = effectiveClimb.Value;
            }
            if (GetFloat(args, "minRegionArea") is float minArea)
            {
                if (minArea < 0f) throw new McpError("invalid_argument", $"minRegionArea must be >= 0, got {minArea}.");
                settings.minRegionArea = minArea;
            }
            if (GetFloat(args, "voxelSize") is float voxelSize)
            {
                if (voxelSize <= 0f) throw new McpError("invalid_argument", $"voxelSize must be > 0, got {voxelSize}.");
                settings.overrideVoxelSize = true;
                settings.voxelSize = voxelSize;
            }
            if (GetInt(args, "tileSize") is int tileSize)
            {
                if (tileSize < 16) throw new McpError("invalid_argument", $"tileSize must be >= 16, got {tileSize}.");
                settings.overrideTileSize = true;
                settings.tileSize = tileSize;
            }
            if (GetBool(args, "buildHeightMesh") is bool buildHeightMesh)
                settings.buildHeightMesh = buildHeightMesh;

            Bounds? explicitBounds = null;
            if (TryProp(args, "bounds", out var boundsEl) && boundsEl.ValueKind != JsonValueKind.Null)
            {
                if (boundsEl.ValueKind != JsonValueKind.Object)
                    throw new McpError("type_mismatch", "'bounds' must be an object with 'center' and 'size'.");
                var center = GetVector3(boundsEl, "center") ?? Vector3.zero;
                var size = GetVector3(boundsEl, "size") ?? throw new McpError("invalid_argument", "'bounds' requires 'size'.");
                if (size.x <= 0f || size.y <= 0f || size.z <= 0f)
                    throw new McpError("invalid_argument", "'bounds.size' components must all be > 0.");
                explicitBounds = new Bounds(center, size);
            }

            var markups = new List<NavMeshBuildMarkup>();
            if (TryProp(args, "markups", out var markupsEl) && markupsEl.ValueKind != JsonValueKind.Null)
            {
                if (markupsEl.ValueKind != JsonValueKind.Array)
                    throw new McpError("type_mismatch", "'markups' must be an array.");
                foreach (var item in markupsEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        throw new McpError("type_mismatch", "Each markup entry must be an object.");
                    var mGo = RequireGameObject(RequireString(item, "rootId"), "rootId");
                    var markup = new NavMeshBuildMarkup
                    {
                        root = mGo.transform,
                        applyToChildren = GetBool(item, "applyToChildren") ?? true,
                    };
                    if (TryProp(item, "area", out var mAreaEl) && mAreaEl.ValueKind != JsonValueKind.Null)
                    {
                        markup.overrideArea = true;
                        markup.area = ParseNavMeshAreaArg(mAreaEl, loadedSettings, "area");
                    }
                    if (GetBool(item, "ignoreFromBuild") is bool ignore)
                    {
                        markup.overrideIgnore = true;
                        markup.ignoreFromBuild = ignore;
                    }
                    markups.Add(markup);
                }
            }

            string explicitAssetPath = GetString(args, "assetPath");
            bool? saveAssetArg = GetBool(args, "saveAsset");
            bool hasProjectDir = !string.IsNullOrEmpty(ProjectInfo.ProjectPath);
            string defaultAssetPath = DefaultSceneNavMeshAssetPath(targetScene);
            bool saveAsset = saveAssetArg ?? (!string.IsNullOrEmpty(explicitAssetPath)
                || (!EditorSession.IsPlaying && !ProjectInfo.ReadOnly && hasProjectDir && !string.IsNullOrEmpty(defaultAssetPath)));

            string outAssetPath = null;
            if (saveAsset)
            {
                RequireEditMode("navmesh_bake");
                RequireWritableProject("navmesh_bake");
                if (!hasProjectDir)
                    throw new McpError("invalid_operation", "Cannot persist NavMesh.asset without a project directory.");
                outAssetPath = !string.IsNullOrEmpty(explicitAssetPath)
                    ? ValidateProjectAssetPath(explicitAssetPath, "assetPath")
                    : defaultAssetPath;
                if (string.IsNullOrEmpty(outAssetPath))
                    throw new McpError("invalid_argument", "Scene has not been saved to an Assets/ path yet; pass 'assetPath' or save the scene first, or pass saveAsset: false.");
                if (!outAssetPath.StartsWith("Assets/", StringComparison.Ordinal) || !outAssetPath.EndsWith(".asset", StringComparison.OrdinalIgnoreCase))
                    throw new McpError("invalid_argument", $"NavMesh asset path '{outAssetPath}' must be under 'Assets/' and end with '.asset'.");
            }

            // Collect build sources from target scene (or root subtree).
            var sources = new List<NavMeshBuildSource>();
            Bounds collectedBounds = default;
            bool hasCollectedBounds = false;
            CollectNavMeshSources(targetScene, rootGo, layerMask, collectGeometry, defaultArea, staticOnly, markups, explicitBounds, sources, ref collectedBounds, ref hasCollectedBounds);

            Bounds buildBounds;
            if (explicitBounds.HasValue)
            {
                buildBounds = explicitBounds.Value;
            }
            else if (hasCollectedBounds)
            {
                float padXZ = MathF.Max(settings.agentRadius * 2f, settings.EffectiveVoxelSize * 4f);
                float padY = MathF.Max(settings.agentHeight, 1f);
                buildBounds = new Bounds(
                    collectedBounds.center,
                    new Vector3(
                        MathF.Max(collectedBounds.size.x, 0.1f) + padXZ * 2f,
                        MathF.Max(collectedBounds.size.y, 0.1f) + padY * 2f,
                        MathF.Max(collectedBounds.size.z, 0.1f) + padXZ * 2f));
            }
            else
            {
                buildBounds = new Bounds(Vector3.zero, Vector3.one);
            }

            var validation = settings.ValidationReport(buildBounds);
            if (validation.Length > 0)
                throw new McpError("invalid_argument", "Invalid NavMesh build settings: " + string.Join("; ", validation));

            var data = UnityEngine.AI.NavMeshBuilder.BuildNavMeshData(settings, sources, buildBounds, Vector3.zero, Quaternion.identity)
                ?? new NavMeshData(resolvedAgentTypeId);
            data.name = !string.IsNullOrEmpty(outAssetPath) ? Path.GetFileNameWithoutExtension(outAssetPath) : "NavMesh";

            if (clearExisting)
            {
                ClearTrackedMcpNavMeshInstances();
                SceneNavMesh.SetBakedData(targetScene, data);
            }
            else
            {
                var inst = NavMesh.AddNavMeshData(data);
                s_McpExtraNavMeshInstances.Add(inst);
            }
            NavWorld.RefreshNow();

            string savedGuid = null;
            if (saveAsset && !string.IsNullOrEmpty(outAssetPath))
                savedGuid = PersistNavMeshDataAsset(data, outAssetPath);

            ComputeNavMeshDataStats(data, out int tileCount, out int polyCount, out int vertCount, out int triCount, out Bounds bakedBounds);

            return new JsonObject
            {
                ["baked"] = true,
                ["scene"] = targetScene?.Path ?? targetScene?.Name ?? "",
                ["agentTypeID"] = resolvedAgentTypeId,
                ["collectGeometry"] = collectGeometry.ToString(),
                ["staticOnly"] = staticOnly,
                ["sourceCount"] = sources.Count,
                ["tileCount"] = tileCount,
                ["polygonCount"] = polyCount,
                ["vertexCount"] = vertCount,
                ["triangleCount"] = triCount,
                ["bounds"] = ToJson(bakedBounds),
                ["settings"] = SerializeNavMeshBuildSettings(settings),
                ["saved"] = saveAsset && !string.IsNullOrEmpty(outAssetPath),
                ["assetPath"] = saveAsset ? outAssetPath : null,
                ["assetGuid"] = savedGuid,
            };
        }

        static JsonNode HandleNavMeshClear(JsonElement args)
        {
            string sceneArg = GetString(args, "scene");
            bool clearAll = GetBool(args, "all") ?? string.IsNullOrEmpty(sceneArg);
            bool deleteAsset = GetBool(args, "deleteAsset") ?? false;
            string explicitAssetPath = GetString(args, "assetPath");

            if (deleteAsset)
            {
                RequireEditMode("navmesh_clear");
                RequireWritableProject("navmesh_clear");
            }

            SceneData targetScene = !string.IsNullOrEmpty(sceneArg)
                ? ResolveScene(sceneArg, requireLoaded: true)
                : SceneRegistry.Active;

            // Validate delete target upfront before clearing any live NavMesh state so invalid paths are atomic.
            string deleteCandidate = null;
            if (deleteAsset)
            {
                deleteCandidate = !string.IsNullOrEmpty(explicitAssetPath)
                    ? ValidateProjectAssetPath(explicitAssetPath, "assetPath")
                    : DefaultSceneNavMeshAssetPath(targetScene);
                if (!string.IsNullOrEmpty(deleteCandidate))
                {
                    if (!deleteCandidate.StartsWith("Assets/", StringComparison.Ordinal)
                        || !deleteCandidate.EndsWith(".asset", StringComparison.OrdinalIgnoreCase)
                        || AssetDatabase.IsValidFolder(deleteCandidate))
                        throw new McpError("invalid_argument", $"NavMesh asset path '{deleteCandidate}' must be an '.asset' file under 'Assets/'.");

                    var existingType = AssetDatabase.GetMainAssetTypeAtPath(deleteCandidate);
                    if (existingType != null && existingType != typeof(NavMeshData))
                        throw new McpError("type_mismatch", $"Asset '{deleteCandidate}' is a {existingType.Name}, not a NavMeshData asset.");
                    if (!string.IsNullOrEmpty(ProjectInfo.ProjectPath))
                    {
                        string fullCandidate = Path.Combine(ProjectInfo.ProjectPath, deleteCandidate);
                        if (File.Exists(fullCandidate))
                        {
                            var head = File.ReadAllText(fullCandidate);
                            if (head.StartsWith("%YAML", StringComparison.Ordinal) && !head.Contains("NavMeshData:", StringComparison.Ordinal))
                                throw new McpError("type_mismatch", $"Asset '{deleteCandidate}' is not a NavMeshData asset.");
                        }
                    }
                }
            }

            int beforeCount = NavWorld.Data.Count;
            if (clearAll)
            {
                ClearTrackedMcpNavMeshInstances();
                SceneNavMesh.ClearAll();
                NavMesh.RemoveAllNavMeshData();
            }
            else
            {
                SceneNavMesh.SetBakedData(targetScene, null);
            }
            NavWorld.RefreshNow();
            int afterCount = NavWorld.Data.Count;

            bool deletedAsset = false;
            string deletedPath = null;
            if (deleteAsset && !string.IsNullOrEmpty(deleteCandidate))
            {
                if (AssetDatabase.AssetPathExists(deleteCandidate))
                {
                    deletedAsset = AssetDatabase.DeleteAsset(deleteCandidate);
                    if (deletedAsset) deletedPath = deleteCandidate;
                }
                else if (!Native.IsReady && !string.IsNullOrEmpty(ProjectInfo.ProjectPath))
                {
                    string fullCandidate = Path.Combine(ProjectInfo.ProjectPath, deleteCandidate);
                    if (File.Exists(fullCandidate))
                    {
                        File.Delete(fullCandidate);
                        if (File.Exists(fullCandidate + ".meta")) File.Delete(fullCandidate + ".meta");
                        deletedAsset = true;
                        deletedPath = deleteCandidate;
                    }
                }
            }

            return new JsonObject
            {
                ["cleared"] = true,
                ["clearedAll"] = clearAll,
                ["clearedDataCount"] = Math.Max(0, beforeCount - afterCount),
                ["remainingDataCount"] = afterCount,
                ["deletedAsset"] = deletedAsset,
                ["deletedAssetPath"] = deletedPath,
            };
        }

        static JsonNode HandleNavMeshSettingsGet(JsonElement args)
        {
            bool includeUnnamed = GetBool(args, "includeUnnamedAreas") ?? false;
            var state = LoadNavMeshAreasState();
            SyncNavMeshAreasInMemory(state);
            return SerializeNavMeshAreasState(state, includeUnnamed);
        }

        static JsonNode HandleNavMeshSettingsSet(JsonElement args)
        {
            RequireEditMode("navmesh_settings_set");
            RequireWritableProject("navmesh_settings_set");

            var state = LoadNavMeshAreasState();
            bool includeUnnamed = GetBool(args, "includeUnnamedAreas") ?? false;

            // Validate and stage area edits upfront.
            var areaEdits = new List<(int Index, string Name, float? Cost)>();
            if (TryProp(args, "areas", out var areasEl) && areasEl.ValueKind != JsonValueKind.Null)
            {
                if (areasEl.ValueKind != JsonValueKind.Array)
                    throw new McpError("type_mismatch", "'areas' must be an array of {index, name?, cost?} objects.");
                foreach (var item in areasEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        throw new McpError("type_mismatch", "Each area entry must be an object.");
                    int? idx = GetInt(item, "index");
                    if (!idx.HasValue || idx.Value < 0 || idx.Value >= k_NavMeshAreaCount)
                        throw new McpError("invalid_argument", $"Area 'index' must be an integer in 0..{k_NavMeshAreaCount - 1}.");
                    bool hasName = TryProp(item, "name", out var nameEl) && nameEl.ValueKind != JsonValueKind.Null;
                    string name = hasName ? GetString(item, "name") : null;
                    if (hasName && idx.Value < 3 && !string.Equals(name, state.AreaNames[idx.Value], StringComparison.Ordinal))
                        throw new McpError("invalid_argument", $"Built-in NavMesh area {idx.Value} ('{state.AreaNames[idx.Value]}') cannot be renamed.");
                    float? cost = GetFloat(item, "cost");
                    if (cost.HasValue && cost.Value <= 0f)
                        throw new McpError("invalid_argument", $"NavMesh area {idx.Value} cost must be > 0, got {cost.Value}.");
                    areaEdits.Add((idx.Value, hasName ? name : null, cost));
                }
            }

            // Validate agent removals upfront.
            var removeIds = new List<int>();
            if (TryProp(args, "removeAgentTypeIDs", out var removeEl) && removeEl.ValueKind != JsonValueKind.Null)
            {
                if (removeEl.ValueKind != JsonValueKind.Array)
                    throw new McpError("type_mismatch", "'removeAgentTypeIDs' must be an array of integers.");
                foreach (var item in removeEl.EnumerateArray())
                {
                    int id = ReadInt(item, "removeAgentTypeIDs");
                    if (id == 0)
                        throw new McpError("invalid_argument", "Built-in agentTypeID 0 ('Humanoid') cannot be removed.");
                    if (!state.Agents.Exists(a => a.Settings.agentTypeID == id))
                        throw new McpError("not_found", $"Agent type ID {id} does not exist.");
                    removeIds.Add(id);
                }
            }

            // Validate and stage agent edits/additions upfront on a cloned list.
            var stagedAgents = new List<(string Name, NavMeshBuildSettings Settings)>(state.Agents);
            int stagedLastId = state.LastAgentTypeId;
            foreach (int rid in removeIds)
                stagedAgents.RemoveAll(a => a.Settings.agentTypeID == rid);

            if (TryProp(args, "agents", out var agentsEl) && agentsEl.ValueKind != JsonValueKind.Null)
            {
                if (agentsEl.ValueKind != JsonValueKind.Array)
                    throw new McpError("type_mismatch", "'agents' must be an array of agent setting objects.");
                foreach (var item in agentsEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        throw new McpError("type_mismatch", "Each agent entry must be an object.");

                    int? idArg = GetInt(item, "agentTypeID");
                    bool hasName = TryProp(item, "name", out var namePropEl) && namePropEl.ValueKind != JsonValueKind.Null;
                    string nameArg = hasName ? GetString(item, "name") : null;
                    bool createFlag = GetBool(item, "create") ?? false;

                    if (createFlag)
                    {
                        if (string.IsNullOrWhiteSpace(nameArg))
                            throw new McpError("invalid_argument", "Creating a new agent type requires a non-empty 'name'.");
                        if (idArg.HasValue && stagedAgents.Exists(a => a.Settings.agentTypeID == idArg.Value))
                            throw new McpError("already_exists", $"Agent type ID {idArg.Value} already exists.");
                        if (!idArg.HasValue && stagedAgents.Exists(a => string.Equals(a.Name, nameArg, StringComparison.OrdinalIgnoreCase)))
                            throw new McpError("already_exists", $"Agent type '{nameArg}' already exists.");

                        int newId = idArg ?? AllocateNextAgentTypeId(stagedAgents, ref stagedLastId);
                        var s = NavMeshBuildSettings.Default;
                        s.agentTypeID = newId;
                        ApplyAgentSettingsPatch(item, ref s);
                        stagedAgents.Add((nameArg.Trim(), s));
                    }
                    else
                    {
                        if (!idArg.HasValue && string.IsNullOrWhiteSpace(nameArg))
                            throw new McpError("invalid_argument", "Updating an agent type requires 'agentTypeID' or 'name'. Pass create: true to add a new agent type.");

                        int existingIdx = idArg.HasValue
                            ? stagedAgents.FindIndex(a => a.Settings.agentTypeID == idArg.Value)
                            : stagedAgents.FindIndex(a => string.Equals(a.Name, nameArg, StringComparison.OrdinalIgnoreCase));

                        if (existingIdx < 0)
                        {
                            string desc = idArg.HasValue ? $"ID {idArg.Value}" : $"'{nameArg}'";
                            throw new McpError("not_found", $"Agent type {desc} was not found. Pass create: true to add a new agent type.");
                        }

                        if (hasName && string.IsNullOrWhiteSpace(nameArg))
                            throw new McpError("invalid_argument", "Agent type 'name' must not be empty or whitespace.");

                        var cur = stagedAgents[existingIdx];
                        string nextName = hasName ? nameArg.Trim() : cur.Name;
                        var nextSettings = cur.Settings;
                        ApplyAgentSettingsPatch(item, ref nextSettings);
                        stagedAgents[existingIdx] = (nextName, nextSettings);
                    }
                }
            }

            // Apply all staged edits atomically.
            foreach (var (idx, name, cost) in areaEdits)
            {
                if (name != null) state.AreaNames[idx] = name;
                if (cost.HasValue) state.AreaCosts[idx] = cost.Value;
            }
            state.Agents.Clear();
            state.Agents.AddRange(stagedAgents);
            state.LastAgentTypeId = stagedLastId;

            WriteNavMeshAreasAsset(state);
            SyncNavMeshAreasInMemory(state);
            NavWorld.MarkPathsStale();

            return SerializeNavMeshAreasState(state, includeUnnamed);
        }

        static JsonNode HandleNavMeshQuery(JsonElement args)
        {
            string op = RequireString(args, "operation").Trim().ToLowerInvariant();
            int areaMask = GetInt(args, "areaMask") ?? NavMesh.AllAreas;
            int? agentTypeIdArg = GetInt(args, "agentTypeID");

            // Ensure live world reflects any recent bake/clear operations.
            NavWorld.RefreshNow();

            switch (op)
            {
                case "sample_position":
                {
                    Vector3 pos = GetVector3(args, "position")
                        ?? GetVector3(args, "sourcePosition")
                        ?? throw new McpError("invalid_argument", "sample_position requires 'position' (or 'sourcePosition').");
                    float maxDist = GetFloat(args, "maxDistance") ?? 2.0f;
                    if (maxDist <= 0f)
                        throw new McpError("invalid_argument", $"maxDistance must be > 0, got {maxDist}.");

                    bool hitOk;
                    NavMeshHit hit;
                    if (agentTypeIdArg.HasValue)
                    {
                        var filter = new NavMeshQueryFilter { agentTypeID = agentTypeIdArg.Value, areaMask = areaMask };
                        hitOk = NavMesh.SamplePosition(pos, out hit, maxDist, filter);
                    }
                    else
                    {
                        hitOk = NavMesh.SamplePosition(pos, out hit, maxDist, areaMask);
                    }

                    return new JsonObject
                    {
                        ["operation"] = "sample_position",
                        ["hit"] = hitOk,
                        ["position"] = hitOk && IsFiniteVector3(hit.position) ? ToJson(hit.position) : null,
                        ["normal"] = hitOk && IsFiniteVector3(hit.normal) ? ToJson(hit.normal) : null,
                        ["distance"] = hitOk && float.IsFinite(hit.distance) ? JsonValue.Create(hit.distance) : null,
                        ["mask"] = hitOk ? hit.mask : 0,
                    };
                }
                case "calculate_path":
                {
                    Vector3 src = GetVector3(args, "sourcePosition")
                        ?? GetVector3(args, "position")
                        ?? throw new McpError("invalid_argument", "calculate_path requires 'sourcePosition'.");
                    Vector3 dst = GetVector3(args, "targetPosition")
                        ?? throw new McpError("invalid_argument", "calculate_path requires 'targetPosition'.");

                    var path = new NavMeshPath();
                    bool found;
                    if (agentTypeIdArg.HasValue)
                    {
                        var filter = new NavMeshQueryFilter { agentTypeID = agentTypeIdArg.Value, areaMask = areaMask };
                        found = NavMesh.CalculatePath(src, dst, filter, path);
                    }
                    else
                    {
                        found = NavMesh.CalculatePath(src, dst, areaMask, path);
                    }

                    var corners = path.corners ?? Array.Empty<Vector3>();
                    var cornersArr = new JsonArray();
                    float totalLength = 0f;
                    for (int i = 0; i < corners.Length; i++)
                    {
                        cornersArr.Add(ToJson(corners[i]));
                        if (i > 0) totalLength += Vector3.Distance(corners[i - 1], corners[i]);
                    }

                    return new JsonObject
                    {
                        ["operation"] = "calculate_path",
                        ["found"] = found && path.status != NavMeshPathStatus.PathInvalid,
                        ["status"] = path.status.ToString(),
                        ["cornerCount"] = corners.Length,
                        ["corners"] = cornersArr,
                        ["totalLength"] = SafeFiniteFloat(totalLength),
                    };
                }
                case "raycast":
                {
                    Vector3 src = GetVector3(args, "sourcePosition")
                        ?? GetVector3(args, "position")
                        ?? throw new McpError("invalid_argument", "raycast requires 'sourcePosition'.");
                    Vector3 dst = GetVector3(args, "targetPosition")
                        ?? throw new McpError("invalid_argument", "raycast requires 'targetPosition'.");

                    bool hitOk;
                    NavMeshHit hit;
                    if (agentTypeIdArg.HasValue)
                    {
                        var filter = new NavMeshQueryFilter { agentTypeID = agentTypeIdArg.Value, areaMask = areaMask };
                        hitOk = NavMesh.Raycast(src, dst, out hit, filter);
                    }
                    else
                    {
                        hitOk = NavMesh.Raycast(src, dst, out hit, areaMask);
                    }

                    return new JsonObject
                    {
                        ["operation"] = "raycast",
                        ["hit"] = hitOk,
                        ["position"] = IsFiniteVector3(hit.position) ? ToJson(hit.position) : null,
                        ["normal"] = IsFiniteVector3(hit.normal) ? ToJson(hit.normal) : null,
                        ["distance"] = float.IsFinite(hit.distance) ? JsonValue.Create(hit.distance) : null,
                        ["mask"] = hit.mask,
                    };
                }
                case "find_closest_edge":
                {
                    Vector3 pos = GetVector3(args, "position")
                        ?? GetVector3(args, "sourcePosition")
                        ?? throw new McpError("invalid_argument", "find_closest_edge requires 'position'.");

                    bool hitOk;
                    NavMeshHit hit;
                    if (agentTypeIdArg.HasValue)
                    {
                        var filter = new NavMeshQueryFilter { agentTypeID = agentTypeIdArg.Value, areaMask = areaMask };
                        hitOk = NavMesh.FindClosestEdge(pos, out hit, filter);
                    }
                    else
                    {
                        hitOk = NavMesh.FindClosestEdge(pos, out hit, areaMask);
                    }

                    return new JsonObject
                    {
                        ["operation"] = "find_closest_edge",
                        ["hit"] = hitOk,
                        ["position"] = hitOk && IsFiniteVector3(hit.position) ? ToJson(hit.position) : null,
                        ["normal"] = hitOk && IsFiniteVector3(hit.normal) ? ToJson(hit.normal) : null,
                        ["distance"] = hitOk && float.IsFinite(hit.distance) ? JsonValue.Create(hit.distance) : null,
                        ["mask"] = hitOk ? hit.mask : 0,
                    };
                }
                default:
                    throw new McpError("invalid_argument", $"Unknown navmesh_query operation '{op}'. Expected 'sample_position', 'calculate_path', 'raycast', or 'find_closest_edge'.");
            }
        }

        // ── NavMesh Helpers ───────────────────────────────────────────────────────────────────

        sealed class NavMeshAreasState
        {
            internal readonly string[] AreaNames = new string[k_NavMeshAreaCount];
            internal readonly float[] AreaCosts = new float[k_NavMeshAreaCount];
            internal readonly List<(string Name, NavMeshBuildSettings Settings)> Agents = new List<(string, NavMeshBuildSettings)>();
            internal int LastAgentTypeId = k_DefaultLastAgentTypeId;
            internal bool ExistsOnDisk;
        }

        static bool IsFiniteVector3(Vector3 v) => float.IsFinite(v.x) && float.IsFinite(v.y) && float.IsFinite(v.z);

        static void ClearTrackedMcpNavMeshInstances()
        {
            for (int i = 0; i < s_McpExtraNavMeshInstances.Count; i++)
                NavMesh.RemoveNavMeshData(s_McpExtraNavMeshInstances[i]);
            s_McpExtraNavMeshInstances.Clear();
        }

        static string DefaultSceneNavMeshAssetPath(SceneData scene)
        {
            if (scene == null || string.IsNullOrEmpty(scene.Path)) return null;
            string scenePath = scene.Path.Replace('\\', '/');
            if (!scenePath.StartsWith("Assets/", StringComparison.Ordinal)) return null;
            string dir = Path.GetDirectoryName(scenePath)?.Replace('\\', '/') ?? "Assets";
            string sceneName = Path.GetFileNameWithoutExtension(scenePath);
            if (string.IsNullOrEmpty(sceneName)) return null;
            return $"{dir}/{sceneName}/NavMesh.asset";
        }

        static void CollectNavMeshSources(
            SceneData scene,
            GameObject rootGo,
            int layerMask,
            NavMeshCollectGeometry geometry,
            int defaultArea,
            bool staticOnly,
            List<NavMeshBuildMarkup> markups,
            Bounds? boundsFilter,
            List<NavMeshBuildSource> results,
            ref Bounds totalBounds,
            ref bool hasBounds)
        {
            var candidates = new List<GameObject>();
            if (rootGo != null)
            {
                CollectSubtreeGameObjects(rootGo.transform, candidates);
            }
            else if (scene != null)
            {
                for (int i = 0; i < scene.Roots.Count; i++)
                {
                    var root = scene.Roots[i];
                    if (root != null && !root.m_Destroyed)
                        CollectSubtreeGameObjects(root.transform, candidates);
                }
            }

            foreach (var go in candidates)
            {
                if (go == null || go.m_Destroyed || !go.activeInHierarchy) continue;
                if ((layerMask & (1 << go.layer)) == 0) continue;
                if (staticOnly && (go.m_StaticEditorFlags & k_NavigationStaticFlag) == 0) continue;

                var markup = FindApplicableNavMeshMarkup(go, markups);
                if (markup is NavMeshBuildMarkup ign && ign.overrideIgnore && ign.ignoreFromBuild) continue;

                int area = defaultArea;
                if (markup is NavMeshBuildMarkup areaM && areaM.overrideArea)
                {
                    area = areaM.area;
                }
                else
                {
                    #pragma warning disable 618
                    int goArea = GameObjectUtility.GetNavMeshArea(go);
                    #pragma warning restore 618
                    if (goArea != 0) area = goArea;
                }

                if (geometry == NavMeshCollectGeometry.RenderMeshes)
                {
                    var filter = go.GetComponent<MeshFilter>();
                    var renderer = go.GetComponent<MeshRenderer>();
                    if (filter != null && filter.sharedMesh != null && renderer != null && renderer.enabled)
                    {
                        var worldBounds = ComputeWorldBounds(filter.sharedMesh.bounds, go.transform.localToWorldMatrix);
                        if (boundsFilter.HasValue && !boundsFilter.Value.Intersects(worldBounds)) continue;
                        results.Add(new NavMeshBuildSource
                        {
                            shape = NavMeshBuildSourceShape.Mesh,
                            sourceObject = filter.sharedMesh,
                            transform = go.transform.localToWorldMatrix,
                            component = filter,
                            area = area,
                        });
                        Encapsulate(ref totalBounds, ref hasBounds, worldBounds);
                    }
                }
                else
                {
                    foreach (var col in go.GetComponents<Collider>())
                    {
                        if (col == null || !col.enabled || col.isTrigger) continue;
                        var world = go.transform.localToWorldMatrix;
                        switch (col)
                        {
                            case BoxCollider box:
                            {
                                var wb = ComputeWorldBounds(new Bounds(box.center, box.size), world);
                                if (boundsFilter.HasValue && !boundsFilter.Value.Intersects(wb)) continue;
                                results.Add(new NavMeshBuildSource
                                {
                                    shape = NavMeshBuildSourceShape.Box,
                                    size = box.size,
                                    transform = world * Matrix4x4.Translate(box.center),
                                    component = box,
                                    area = area,
                                });
                                Encapsulate(ref totalBounds, ref hasBounds, wb);
                                break;
                            }
                            case SphereCollider sphere:
                            {
                                var wb = ComputeWorldBounds(new Bounds(sphere.center, Vector3.one * (sphere.radius * 2f)), world);
                                if (boundsFilter.HasValue && !boundsFilter.Value.Intersects(wb)) continue;
                                results.Add(new NavMeshBuildSource
                                {
                                    shape = NavMeshBuildSourceShape.Sphere,
                                    size = Vector3.one * (sphere.radius * 2f),
                                    transform = world * Matrix4x4.Translate(sphere.center),
                                    component = sphere,
                                    area = area,
                                });
                                Encapsulate(ref totalBounds, ref hasBounds, wb);
                                break;
                            }
                            case CapsuleCollider capsule:
                            {
                                var sz = new Vector3(capsule.radius * 2f, capsule.height, capsule.radius * 2f);
                                var axis = capsule.direction == 0 ? Quaternion.Euler(0, 0, 90)
                                    : capsule.direction == 2 ? Quaternion.Euler(90, 0, 0)
                                    : Quaternion.identity;
                                var trs = world * Matrix4x4.TRS(capsule.center, axis, Vector3.one);
                                var wb = ComputeWorldBounds(new Bounds(Vector3.zero, sz), trs);
                                if (boundsFilter.HasValue && !boundsFilter.Value.Intersects(wb)) continue;
                                results.Add(new NavMeshBuildSource
                                {
                                    shape = NavMeshBuildSourceShape.Capsule,
                                    size = sz,
                                    transform = trs,
                                    component = capsule,
                                    area = area,
                                });
                                Encapsulate(ref totalBounds, ref hasBounds, wb);
                                break;
                            }
                            case MeshCollider mc when mc.sharedMesh != null:
                            {
                                var wb = ComputeWorldBounds(mc.sharedMesh.bounds, world);
                                if (boundsFilter.HasValue && !boundsFilter.Value.Intersects(wb)) continue;
                                results.Add(new NavMeshBuildSource
                                {
                                    shape = NavMeshBuildSourceShape.Mesh,
                                    sourceObject = mc.sharedMesh,
                                    transform = world,
                                    component = mc,
                                    area = area,
                                });
                                Encapsulate(ref totalBounds, ref hasBounds, wb);
                                break;
                            }
                        }
                    }
                }
            }
        }

        static void CollectSubtreeGameObjects(Transform t, List<GameObject> output)
        {
            if (t == null || t.m_GameObject == null || t.m_GameObject.m_Destroyed) return;
            output.Add(t.m_GameObject);
            for (int i = 0; i < t.m_Children.Count; i++)
                CollectSubtreeGameObjects(t.m_Children[i], output);
        }

        static NavMeshBuildMarkup? FindApplicableNavMeshMarkup(GameObject go, List<NavMeshBuildMarkup> markups)
        {
            if (markups == null || markups.Count == 0) return null;
            for (var cur = go.transform; cur != null; cur = cur.parent)
            {
                for (int i = 0; i < markups.Count; i++)
                {
                    if (markups[i].root == cur && (cur == go.transform || markups[i].applyToChildren))
                        return markups[i];
                }
            }
            return null;
        }

        static Bounds ComputeWorldBounds(Bounds localBounds, Matrix4x4 localToWorld)
        {
            var center = localToWorld.MultiplyPoint3x4(localBounds.center);
            var ext = localBounds.extents;
            var axisX = new Vector3(MathF.Abs(localToWorld.m00), MathF.Abs(localToWorld.m10), MathF.Abs(localToWorld.m20)) * ext.x;
            var axisY = new Vector3(MathF.Abs(localToWorld.m01), MathF.Abs(localToWorld.m11), MathF.Abs(localToWorld.m21)) * ext.y;
            var axisZ = new Vector3(MathF.Abs(localToWorld.m02), MathF.Abs(localToWorld.m12), MathF.Abs(localToWorld.m22)) * ext.z;
            var worldExt = axisX + axisY + axisZ;
            return new Bounds(center, worldExt * 2f);
        }

        static void Encapsulate(ref Bounds total, ref bool hasBounds, Bounds b)
        {
            if (!hasBounds) { total = b; hasBounds = true; }
            else total.Encapsulate(b);
        }

        static void ComputeNavMeshDataStats(NavMeshData data, out int tileCount, out int polyCount, out int vertCount, out int triCount, out Bounds bounds)
        {
            tileCount = data?.m_Tiles.Count ?? 0;
            polyCount = 0;
            vertCount = 0;
            triCount = 0;
            Vector3 min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            Vector3 max = new Vector3(float.MinValue, float.MinValue, float.MinValue);
            bool hasTileBounds = false;

            if (data != null)
            {
                for (int i = 0; i < data.m_Tiles.Count; i++)
                {
                    var tile = data.m_Tiles[i];
                    if (tile?.header == null) continue;
                    vertCount += tile.header.vertCount;
                    if (tile.polys != null)
                    {
                        for (int p = 0; p < tile.header.polyCount && p < tile.polys.Length; p++)
                        {
                            var poly = tile.polys[p];
                            if (poly == null || poly.GetPolyType() == DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION) continue;
                            polyCount++;
                            if (poly.vertCount >= 3) triCount += poly.vertCount - 2;
                        }
                    }
                    var bmin = new Vector3(tile.header.bmin.X, tile.header.bmin.Y, tile.header.bmin.Z);
                    var bmax = new Vector3(tile.header.bmax.X, tile.header.bmax.Y, tile.header.bmax.Z);
                    min = Vector3.Min(min, bmin);
                    max = Vector3.Max(max, bmax);
                    hasTileBounds = true;
                }
            }

            bounds = hasTileBounds
                ? new Bounds((min + max) * 0.5f, max - min)
                : (data != null ? data.sourceBounds : default);
        }

        static string PersistNavMeshDataAsset(NavMeshData data, string assetPath)
        {
            EnsureParentFolderExists(assetPath);
            string fullPath = Path.Combine(ProjectInfo.ProjectPath, assetPath);
            string parentDir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(parentDir))
                Directory.CreateDirectory(parentDir);
            string yaml = FormatNavMeshDataYaml(data);
            File.WriteAllText(fullPath, yaml, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            string metaPath = fullPath + ".meta";
            string guid = null;
            if (File.Exists(metaPath))
            {
                foreach (var line in File.ReadLines(metaPath))
                {
                    var trimmed = line.Trim();
                    if (trimmed.StartsWith("guid:", StringComparison.Ordinal))
                    {
                        guid = trimmed.Substring(5).Trim();
                        break;
                    }
                }
            }
            if (string.IsNullOrEmpty(guid))
            {
                guid = Guid.NewGuid().ToString("N");
                var metaSb = new StringBuilder();
                metaSb.Append("fileFormatVersion: 2\n");
                metaSb.Append("guid: ").Append(guid).Append('\n');
                metaSb.Append("NativeFormatImporter:\n");
                metaSb.Append("  externalObjects: {}\n");
                metaSb.Append("  mainObjectFileID: ").Append(k_NavMeshDataMainFileId).Append('\n');
                metaSb.Append("  userData: \n");
                metaSb.Append("  assetBundleName: \n");
                metaSb.Append("  assetBundleVariant: \n");
                File.WriteAllText(metaPath, metaSb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }

            try { AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceUpdate); }
            catch { }
            string dbGuid = AssetDatabase.AssetPathToGUID(assetPath);
            return !string.IsNullOrEmpty(dbGuid) ? dbGuid : guid;
        }

        static string FormatNavMeshDataYaml(NavMeshData data)
        {
            var sb = new StringBuilder();
            sb.Append("%YAML 1.1\n");
            sb.Append("%TAG !u! tag:unity3d.com,2011:\n");
            sb.Append("--- !u!").Append(k_NavMeshDataClassId).Append(" &").Append(k_NavMeshDataMainFileId).Append('\n');
            sb.Append("NavMeshData:\n");
            sb.Append("  m_ObjectHideFlags: 0\n");
            sb.Append("  m_CorrespondingSourceObject: {fileID: 0}\n");
            sb.Append("  m_PrefabInstance: {fileID: 0}\n");
            sb.Append("  m_PrefabAsset: {fileID: 0}\n");
            sb.Append("  m_Name: ").Append(UnityYamlWriter.Scalar(string.IsNullOrEmpty(data.name) ? "NavMesh" : data.name)).Append('\n');

            if (data.m_Tiles.Count == 0)
            {
                sb.Append("  m_NavMeshTiles: []\n");
            }
            else
            {
                sb.Append("  m_NavMeshTiles:\n");
                for (int i = 0; i < data.m_Tiles.Count; i++)
                {
                    byte[] tileBytes = EncodeUnityNavMeshTileV16(data.m_Tiles[i]);
                    string hex = Convert.ToHexString(tileBytes).ToLowerInvariant();
                    sb.Append("  - m_MeshData: ").Append(hex).Append('\n');
                    sb.Append("    m_Hash:\n");
                    sb.Append("      serializedVersion: 2\n");
                    sb.Append("      Hash: 00000000000000000000000000000000\n");
                }
            }

            var s = data.m_Settings;
            sb.Append("  m_NavMeshBuildSettings:\n");
            AppendNavMeshBuildSettingsYaml(sb, s, "    ");
            sb.Append("  m_HeightMeshes: []\n");
            sb.Append("  m_Heightmaps: []\n");
            sb.Append("  m_OffMeshLinks: []\n");
            var b = data.sourceBounds;
            sb.Append("  m_SourceBounds:\n");
            sb.Append("    m_Center: {x: ").Append(FmtFloat(b.center.x)).Append(", y: ").Append(FmtFloat(b.center.y)).Append(", z: ").Append(FmtFloat(b.center.z)).Append("}\n");
            sb.Append("    m_Extent: {x: ").Append(FmtFloat(b.extents.x)).Append(", y: ").Append(FmtFloat(b.extents.y)).Append(", z: ").Append(FmtFloat(b.extents.z)).Append("}\n");
            sb.Append("  m_Rotation: {x: ").Append(FmtFloat(data.rotation.x)).Append(", y: ").Append(FmtFloat(data.rotation.y)).Append(", z: ").Append(FmtFloat(data.rotation.z)).Append(", w: ").Append(FmtFloat(data.rotation.w)).Append("}\n");
            sb.Append("  m_Position: {x: ").Append(FmtFloat(data.position.x)).Append(", y: ").Append(FmtFloat(data.position.y)).Append(", z: ").Append(FmtFloat(data.position.z)).Append("}\n");
            sb.Append("  m_AgentTypeID: ").Append(s.agentTypeID).Append('\n');
            return sb.ToString();
        }

        static byte[] EncodeUnityNavMeshTileV16(DtMeshData tile)
        {
            const int magic = ('D' << 24) | ('N' << 16) | ('A' << 8) | 'V';
            const int version = 16;
            var h = tile.header;
            int bvCount = tile.bvTree != null ? Math.Min(h.bvNodeCount, tile.bvTree.Length) : 0;
            for (int i = 0; i < bvCount; i++)
            {
                if (tile.bvTree[i] == null)
                {
                    bvCount = i;
                    break;
                }
            }

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            bw.Write(magic);
            bw.Write(version);
            bw.Write(h.x);
            bw.Write(h.y);
            bw.Write(h.layer);
            bw.Write(h.polyCount);
            bw.Write(h.vertCount);
            bw.Write(h.detailMeshCount);
            bw.Write(h.detailVertCount);
            bw.Write(h.detailTriCount);
            bw.Write(bvCount);
            bw.Write(h.bmin.X);
            bw.Write(h.bmin.Y);
            bw.Write(h.bmin.Z);
            bw.Write(h.bmax.X);
            bw.Write(h.bmax.Y);
            bw.Write(h.bmax.Z);
            bw.Write(h.bvQuantFactor);

            int vertFloats = h.vertCount * 3;
            for (int i = 0; i < vertFloats; i++)
                bw.Write(i < (tile.verts?.Length ?? 0) ? tile.verts[i] : 0f);

            for (int i = 0; i < h.polyCount; i++)
            {
                var poly = tile.polys[i];
                for (int k = 0; k < 6; k++)
                    bw.Write((ushort)(k < poly.verts.Length ? poly.verts[k] : 0));
                for (int k = 0; k < 6; k++)
                    bw.Write((ushort)(k < poly.neis.Length ? poly.neis[k] : 0));
                bw.Write(poly.flags);
                bw.Write((byte)poly.vertCount);
                bw.Write((byte)poly.areaAndtype);
                bw.Write((ushort)0);
            }

            for (int i = 0; i < h.detailMeshCount; i++)
            {
                var dm = tile.detailMeshes[i];
                bw.Write(dm.vertBase);
                bw.Write(dm.triBase);
                bw.Write((ushort)dm.vertCount);
                bw.Write((ushort)dm.triCount);
            }

            int detailVertFloats = h.detailVertCount * 3;
            for (int i = 0; i < detailVertFloats; i++)
                bw.Write(i < (tile.detailVerts?.Length ?? 0) ? tile.detailVerts[i] : 0f);

            int detailTriVals = h.detailTriCount * 4;
            for (int i = 0; i < detailTriVals; i++)
                bw.Write((ushort)(i < (tile.detailTris?.Length ?? 0) ? tile.detailTris[i] : 0));

            for (int i = 0; i < bvCount; i++)
            {
                var node = tile.bvTree[i];
                bw.Write((ushort)node.bmin.X);
                bw.Write((ushort)node.bmin.Y);
                bw.Write((ushort)node.bmin.Z);
                bw.Write((ushort)node.bmax.X);
                bw.Write((ushort)node.bmax.Y);
                bw.Write((ushort)node.bmax.Z);
                bw.Write(node.i);
            }

            bw.Flush();
            return ms.ToArray();
        }

        static NavMeshAreasState LoadNavMeshAreasState()
        {
            var state = new NavMeshAreasState();
            for (int i = 0; i < k_NavMeshAreaCount; i++)
            {
                state.AreaNames[i] = "";
                state.AreaCosts[i] = 1f;
            }
            state.AreaNames[0] = "Walkable";
            state.AreaNames[1] = "Not Walkable";
            state.AreaNames[2] = "Jump";
            state.AreaCosts[2] = 2f;

            string filePath = NavMeshAreasAssetFullPath();
            if (!string.IsNullOrEmpty(filePath) && File.Exists(filePath))
            {
                state.ExistsOnDisk = true;
                var docs = UnityYamlText.Parse(File.ReadAllText(filePath));
                foreach (var doc in docs)
                {
                    if (doc.ClassId != k_NavMeshAreasClassId && doc.ClassName != "NavMeshProjectSettings") continue;
                    var body = doc.Body?.ToNode();
                    if (body == null) continue;
                    int i = 0;
                    foreach (var area in body.Get("areas")?.Seq() ?? Array.Empty<YNode>())
                    {
                        if (i >= k_NavMeshAreaCount) break;
                        state.AreaNames[i] = area.Str("name") ?? "";
                        state.AreaCosts[i] = area.Float("cost", 1f);
                        i++;
                    }
                    state.LastAgentTypeId = body.Int("m_LastAgentTypeID", k_DefaultLastAgentTypeId);
                    var names = new List<string>();
                    foreach (var n in body.Get("m_SettingNames")?.Seq() ?? Array.Empty<YNode>())
                        names.Add(n.Scalar ?? "");
                    int k = 0;
                    foreach (var s in body.Get("m_Settings")?.Seq() ?? Array.Empty<YNode>())
                    {
                        state.Agents.Add((k < names.Count ? names[k] : "", NavMeshBuildSettings.Read(s)));
                        k++;
                    }
                    break;
                }
            }
            else
            {
                NavMeshAreas.Ensure();
                for (int i = 0; i < k_NavMeshAreaCount; i++)
                {
                    state.AreaNames[i] = NavMeshAreas.Names[i] ?? "";
                    state.AreaCosts[i] = NavMeshAreas.Costs[i];
                }
                state.Agents.AddRange(NavMeshAreas.Agents);
            }

            if (state.Agents.Count == 0)
                state.Agents.Add(("Humanoid", NavMeshBuildSettings.Default));

            return state;
        }

        static string NavMeshAreasAssetFullPath() =>
            string.IsNullOrEmpty(ProjectInfo.ProjectPath)
                ? null
                : Path.Combine(ProjectInfo.ProjectPath, "ProjectSettings", "NavMeshAreas.asset");

        static void SyncNavMeshAreasInMemory(NavMeshAreasState state)
        {
            NavMeshAreas.Ensure();
            for (int i = 0; i < k_NavMeshAreaCount; i++)
            {
                NavMeshAreas.Names[i] = state.AreaNames[i] ?? "";
                NavMeshAreas.Costs[i] = state.AreaCosts[i];
            }
            NavMeshAreas.Agents.Clear();
            NavMeshAreas.Agents.AddRange(state.Agents);
        }

        static void WriteNavMeshAreasAsset(NavMeshAreasState state)
        {
            string fullPath = NavMeshAreasAssetFullPath();
            if (string.IsNullOrEmpty(fullPath))
                throw new McpError("invalid_operation", "ProjectPath is not configured.");
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath));

            var sb = new StringBuilder();
            sb.Append("%YAML 1.1\n");
            sb.Append("%TAG !u! tag:unity3d.com,2011:\n");
            sb.Append("--- !u!126 &1\n");
            sb.Append("NavMeshProjectSettings:\n");
            sb.Append("  m_ObjectHideFlags: 0\n");
            sb.Append("  serializedVersion: 2\n");
            sb.Append("  areas:\n");
            for (int i = 0; i < k_NavMeshAreaCount; i++)
            {
                string nm = state.AreaNames[i] ?? "";
                sb.Append("  - name: ");
                if (!string.IsNullOrEmpty(nm)) sb.Append(UnityYamlWriter.Scalar(nm));
                sb.Append('\n');
                sb.Append("    cost: ").Append(FmtFloat(state.AreaCosts[i])).Append('\n');
            }
            sb.Append("  m_LastAgentTypeID: ").Append(state.LastAgentTypeId).Append('\n');
            if (state.Agents.Count == 0)
            {
                sb.Append("  m_Settings: []\n");
                sb.Append("  m_SettingNames: []\n");
            }
            else
            {
                sb.Append("  m_Settings:\n");
                for (int i = 0; i < state.Agents.Count; i++)
                {
                    sb.Append("  - ");
                    AppendNavMeshBuildSettingsYaml(sb, state.Agents[i].Settings, "    ", firstLineIndented: true);
                }
                sb.Append("  m_SettingNames:\n");
                for (int i = 0; i < state.Agents.Count; i++)
                    sb.Append("  - ").Append(UnityYamlWriter.Scalar(state.Agents[i].Name ?? "")).Append('\n');
            }

            File.WriteAllText(fullPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            state.ExistsOnDisk = true;
        }

        static void AppendNavMeshBuildSettingsYaml(StringBuilder sb, NavMeshBuildSettings s, string indent, bool firstLineIndented = false)
        {
            void Line(string key, string val, bool isFirst = false)
            {
                if (!isFirst || !firstLineIndented) sb.Append(indent);
                sb.Append(key).Append(": ").Append(val).Append('\n');
            }
            Line("serializedVersion", "3", isFirst: true);
            Line("agentTypeID", s.agentTypeID.ToString(CultureInfo.InvariantCulture));
            Line("agentRadius", FmtFloat(s.agentRadius));
            Line("agentHeight", FmtFloat(s.agentHeight));
            Line("agentSlope", FmtFloat(s.agentSlope));
            Line("agentClimb", FmtFloat(s.agentClimb));
            Line("ledgeDropHeight", FmtFloat(s.ledgeDropHeight));
            Line("maxJumpAcrossDistance", FmtFloat(s.maxJumpAcrossDistance));
            Line("minRegionArea", FmtFloat(s.minRegionArea));
            Line("manualCellSize", s.overrideVoxelSize ? "1" : "0");
            Line("cellSize", FmtFloat(s.voxelSize));
            Line("manualTileSize", s.overrideTileSize ? "1" : "0");
            Line("tileSize", s.tileSize.ToString(CultureInfo.InvariantCulture));
            Line("buildHeightMesh", s.buildHeightMesh ? "1" : "0");
            Line("maxJobWorkers", s.maxJobWorkers.ToString(CultureInfo.InvariantCulture));
            Line("preserveTilesOutsideBounds", s.preserveTilesOutsideBounds ? "1" : "0");
            sb.Append(indent).Append("debug:\n");
            sb.Append(indent).Append("  m_Flags: ").Append(((int)s.debug.flags).ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        static string FmtFloat(float v) => float.IsFinite(v) ? v.ToString("G9", CultureInfo.InvariantCulture) : "0";

        static int AllocateNextAgentTypeId(List<(string Name, NavMeshBuildSettings Settings)> agents, ref int lastId)
        {
            int candidate = 1;
            while (agents.Exists(a => a.Settings.agentTypeID == candidate)) candidate++;
            lastId = candidate;
            return candidate;
        }

        static void ApplyAgentSettingsPatch(JsonElement item, ref NavMeshBuildSettings s)
        {
            if (GetFloat(item, "agentRadius") is float r)
            {
                if (r <= 0f) throw new McpError("invalid_argument", $"agentRadius must be > 0, got {r}.");
                s.agentRadius = r;
            }
            if (GetFloat(item, "agentHeight") is float h)
            {
                if (h <= 0f) throw new McpError("invalid_argument", $"agentHeight must be > 0, got {h}.");
                s.agentHeight = h;
            }
            if (GetFloat(item, "agentSlope") is float sl)
            {
                if (sl < 0f || sl > 60f) throw new McpError("invalid_argument", $"agentSlope must be in [0, 60], got {sl}.");
                s.agentSlope = sl;
            }
            float? climbArg = GetFloat(item, "agentClimb");
            float? stepArg = GetFloat(item, "stepHeight");
            if (climbArg.HasValue && stepArg.HasValue && MathF.Abs(climbArg.Value - stepArg.Value) > 1e-5f)
                throw new McpError("invalid_argument", "Conflicting 'agentClimb' and 'stepHeight' values supplied.");
            float? effectiveClimb = climbArg ?? stepArg;
            if (effectiveClimb.HasValue)
            {
                if (effectiveClimb.Value < 0f) throw new McpError("invalid_argument", $"agentClimb/stepHeight must be >= 0, got {effectiveClimb.Value}.");
                s.agentClimb = effectiveClimb.Value;
            }
            if (GetFloat(item, "ledgeDropHeight") is float ldh)
            {
                if (ldh < 0f) throw new McpError("invalid_argument", $"ledgeDropHeight must be >= 0, got {ldh}.");
                s.ledgeDropHeight = ldh;
            }
            if (GetFloat(item, "maxJumpAcrossDistance") is float mjad)
            {
                if (mjad < 0f) throw new McpError("invalid_argument", $"maxJumpAcrossDistance must be >= 0, got {mjad}.");
                s.maxJumpAcrossDistance = mjad;
            }
            if (GetFloat(item, "minRegionArea") is float mra)
            {
                if (mra < 0f) throw new McpError("invalid_argument", $"minRegionArea must be >= 0, got {mra}.");
                s.minRegionArea = mra;
            }
            if (GetBool(item, "overrideVoxelSize") is bool ovs) s.overrideVoxelSize = ovs;
            if (GetFloat(item, "voxelSize") is float vs)
            {
                if (vs <= 0f) throw new McpError("invalid_argument", $"voxelSize must be > 0, got {vs}.");
                s.voxelSize = vs;
                if (!(TryProp(item, "overrideVoxelSize", out var ovsEl) && ovsEl.ValueKind != JsonValueKind.Null))
                    s.overrideVoxelSize = true;
            }
            if (GetBool(item, "overrideTileSize") is bool ots) s.overrideTileSize = ots;
            if (GetInt(item, "tileSize") is int ts)
            {
                if (ts < 16) throw new McpError("invalid_argument", $"tileSize must be >= 16, got {ts}.");
                s.tileSize = ts;
                if (!(TryProp(item, "overrideTileSize", out var otsEl) && otsEl.ValueKind != JsonValueKind.Null))
                    s.overrideTileSize = true;
            }
            if (GetBool(item, "buildHeightMesh") is bool bhm) s.buildHeightMesh = bhm;
            if (GetInt(item, "maxJobWorkers") is int workers)
            {
                if (workers < 0) throw new McpError("invalid_argument", $"maxJobWorkers must be >= 0, got {workers}.");
                s.maxJobWorkers = (uint)workers;
            }
            if (GetBool(item, "preserveTilesOutsideBounds") is bool ptob) s.preserveTilesOutsideBounds = ptob;
        }

        static int ParseNavMeshAreaArg(JsonElement el, NavMeshAreasState state, string paramName)
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int idx))
            {
                if (idx < 0 || idx >= k_NavMeshAreaCount)
                    throw new McpError("invalid_argument", $"Parameter '{paramName}' area index {idx} out of range 0..{k_NavMeshAreaCount - 1}.");
                return idx;
            }
            if (el.ValueKind == JsonValueKind.String)
            {
                string name = el.GetString() ?? "";
                for (int i = 0; i < k_NavMeshAreaCount; i++)
                    if (string.Equals(state.AreaNames[i], name, StringComparison.OrdinalIgnoreCase))
                        return i;
                throw new McpError("not_found", $"NavMesh area '{name}' was not found in ProjectSettings/NavMeshAreas.asset.");
            }
            throw new McpError("type_mismatch", $"Parameter '{paramName}' must be an area index (0..31) or area name string.");
        }

        static int ResolveNavMeshAgentTypeId(NavMeshAreasState state, int? idArg, string nameArg, out NavMeshBuildSettings settings)
        {
            int byIdIdx = -1;
            int byNameIdx = -1;

            if (idArg.HasValue)
            {
                byIdIdx = state.Agents.FindIndex(a => a.Settings.agentTypeID == idArg.Value);
                if (byIdIdx < 0)
                    throw new McpError("not_found", $"NavMesh agentTypeID {idArg.Value} was not found.");
            }
            if (!string.IsNullOrEmpty(nameArg))
            {
                byNameIdx = state.Agents.FindIndex(a => string.Equals(a.Name, nameArg, StringComparison.OrdinalIgnoreCase));
                if (byNameIdx < 0)
                    throw new McpError("not_found", $"NavMesh agentTypeName '{nameArg}' was not found.");
            }
            if (byIdIdx >= 0 && byNameIdx >= 0 && byIdIdx != byNameIdx)
                throw new McpError("invalid_argument", $"Conflicting agentTypeID ({idArg.Value}) and agentTypeName ('{nameArg}').");

            int chosen = byIdIdx >= 0 ? byIdIdx : (byNameIdx >= 0 ? byNameIdx : 0);
            if (chosen >= 0 && chosen < state.Agents.Count)
            {
                settings = state.Agents[chosen].Settings;
                return settings.agentTypeID;
            }
            settings = NavMeshBuildSettings.Default;
            return 0;
        }

        static JsonObject SerializeNavMeshAreasState(NavMeshAreasState state, bool includeUnnamed)
        {
            var areasArr = new JsonArray();
            for (int i = 0; i < k_NavMeshAreaCount; i++)
            {
                string nm = state.AreaNames[i] ?? "";
                if (!includeUnnamed && i >= 3 && string.IsNullOrEmpty(nm)) continue;
                areasArr.Add(new JsonObject
                {
                    ["index"] = i,
                    ["name"] = nm,
                    ["cost"] = SafeFiniteFloat(state.AreaCosts[i]),
                    ["builtIn"] = i < 3,
                });
            }

            var agentsArr = new JsonArray();
            for (int i = 0; i < state.Agents.Count; i++)
            {
                var (name, s) = state.Agents[i];
                var obj = SerializeNavMeshBuildSettings(s);
                obj["index"] = i;
                obj["name"] = name ?? "";
                agentsArr.Add(obj);
            }

            return new JsonObject
            {
                ["assetPath"] = "ProjectSettings/NavMeshAreas.asset",
                ["exists"] = state.ExistsOnDisk,
                ["lastAgentTypeID"] = state.LastAgentTypeId,
                ["areas"] = areasArr,
                ["agents"] = agentsArr,
            };
        }

        static JsonObject SerializeNavMeshBuildSettings(NavMeshBuildSettings s) => new JsonObject
        {
            ["agentTypeID"] = s.agentTypeID,
            ["agentRadius"] = SafeFiniteFloat(s.agentRadius),
            ["agentHeight"] = SafeFiniteFloat(s.agentHeight),
            ["agentSlope"] = SafeFiniteFloat(s.agentSlope),
            ["agentClimb"] = SafeFiniteFloat(s.agentClimb),
            ["stepHeight"] = SafeFiniteFloat(s.agentClimb),
            ["ledgeDropHeight"] = SafeFiniteFloat(s.ledgeDropHeight),
            ["maxJumpAcrossDistance"] = SafeFiniteFloat(s.maxJumpAcrossDistance),
            ["minRegionArea"] = SafeFiniteFloat(s.minRegionArea),
            ["overrideVoxelSize"] = s.overrideVoxelSize,
            ["voxelSize"] = SafeFiniteFloat(s.voxelSize),
            ["effectiveVoxelSize"] = SafeFiniteFloat(s.EffectiveVoxelSize),
            ["overrideTileSize"] = s.overrideTileSize,
            ["tileSize"] = s.tileSize,
            ["effectiveTileSize"] = s.EffectiveTileSize,
            ["buildHeightMesh"] = s.buildHeightMesh,
            ["maxJobWorkers"] = (long)s.maxJobWorkers,
            ["preserveTilesOutsideBounds"] = s.preserveTilesOutsideBounds,
        };
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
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
        // ── Section 25: Terrain Authoring ─────────────────────────────────────────────────────

        const int k_TerrainDataClassId = 156;
        const long k_TerrainDataMainFileId = 15600000L;
        const int k_TerrainLayerClassId = 1953259897;
        const long k_TerrainLayerMainFileId = 8574412962073106934L;
        const long k_TerrainAlphaTextureBaseFileId = 2800000L;

        // Tracks TerrainData/TerrainLayer asset paths for objects created in-session (including managed-only test environments).
        static readonly Dictionary<int, string> s_TrackedTerrainAssetPaths = new Dictionary<int, string>();

        static string GetTrackedOrDbAssetPath(Object obj)
        {
            if (obj == null) return "";
            string p = TryGetAssetPathForObject(obj);
            if (!string.IsNullOrEmpty(p)) return p;
            return s_TrackedTerrainAssetPaths.TryGetValue(obj.GetInstanceID(), out var tracked) ? tracked : "";
        }

        static JsonNode HandleTerrainCreate(JsonElement args)
        {
            RequireEditMode("terrain_create");
            RequireWritableProject("terrain_create");

            string name = GetString(args, "name", "Terrain");
            if (string.IsNullOrWhiteSpace(name))
                throw new McpError("invalid_argument", "'name' must not be empty.");

            string assetPathArg = GetString(args, "assetPath");
            string defaultAssetPath = $"Assets/{SanitizeAssetFileName(name)}Data.asset";
            string assetPath = ValidateProjectAssetPath(string.IsNullOrEmpty(assetPathArg) ? defaultAssetPath : assetPathArg, "assetPath");
            if (!assetPath.StartsWith("Assets/", StringComparison.Ordinal))
                throw new McpError("invalid_argument", $"TerrainData path '{assetPath}' must be under 'Assets/'.");
            if (!assetPath.EndsWith(".asset", StringComparison.OrdinalIgnoreCase))
                throw new McpError("invalid_argument", $"TerrainData path '{assetPath}' must end with '.asset'.");

            bool overwrite = GetBool(args, "overwrite") ?? false;
            bool hasProjectDir = !string.IsNullOrEmpty(ProjectInfo.ProjectPath);
            if (!overwrite && (AssetDatabase.AssetPathExists(assetPath) || (hasProjectDir && File.Exists(ResolveProjectFullPath(assetPath)))))
                throw new McpError("already_exists", $"TerrainData asset '{assetPath}' already exists. Pass overwrite: true to replace it.");

            float width = GetFloat(args, "width") ?? 100f;
            float length = GetFloat(args, "length") ?? 100f;
            float height = GetFloat(args, "height") ?? 50f;
            if (width <= 0f) throw new McpError("invalid_argument", $"width must be > 0, got {width}.");
            if (length <= 0f) throw new McpError("invalid_argument", $"length must be > 0, got {length}.");
            if (height <= 0f) throw new McpError("invalid_argument", $"height must be > 0, got {height}.");

            int heightmapRes = GetInt(args, "heightmapResolution") ?? 129;
            if (heightmapRes < 33 || heightmapRes > TerrainData.k_MaximumResolution)
                throw new McpError("invalid_argument", $"heightmapResolution must be in [33, {TerrainData.k_MaximumResolution}], got {heightmapRes}.");

            int alphamapRes = GetInt(args, "alphamapResolution") ?? 128;
            if (alphamapRes < TerrainData.k_MinimumAlphamapResolution || alphamapRes > TerrainData.k_MaximumAlphamapResolution)
                throw new McpError("invalid_argument", $"alphamapResolution must be in [{TerrainData.k_MinimumAlphamapResolution}, {TerrainData.k_MaximumAlphamapResolution}], got {alphamapRes}.");

            int baseMapRes = GetInt(args, "baseMapResolution") ?? 256;
            if (baseMapRes < TerrainData.k_MinimumBaseMapResolution || baseMapRes > TerrainData.k_MaximumBaseMapResolution)
                throw new McpError("invalid_argument", $"baseMapResolution must be in [{TerrainData.k_MinimumBaseMapResolution}, {TerrainData.k_MaximumBaseMapResolution}], got {baseMapRes}.");

            bool addCollider = GetBool(args, "addCollider") ?? true;
            Vector3 position = GetVector3(args, "position") ?? Vector3.zero;

            GameObject parentGo = null;
            string parentId = GetString(args, "parentId");
            if (!string.IsNullOrEmpty(parentId))
                parentGo = RequireGameObject(parentId, "parentId");

            var td = new TerrainData
            {
                name = Path.GetFileNameWithoutExtension(assetPath),
            };
            td.heightmapResolution = heightmapRes;
            td.alphamapResolution = alphamapRes;
            td.baseMapResolution = baseMapRes;
            td.size = new Vector3(width, height, length);

            string guid = null;
            TerrainData persistentData = td;
            if (hasProjectDir)
            {
                guid = PersistTerrainDataAsset(td, assetPath);
                if (Native.IsReady)
                {
                    var loaded = AssetDatabase.LoadAssetAtPath<TerrainData>(assetPath);
                    if (loaded != null)
                    {
                        Object.DestroyImmediate(td);
                        persistentData = loaded;
                    }
                }
                else if (!string.IsNullOrEmpty(guid))
                {
                    AssetDatabaseRuntime.Adopt(guid, assetPath, persistentData, k_TerrainDataMainFileId);
                    EditorUtility.ClearDirty(persistentData);
                }
                s_TrackedTerrainAssetPaths[persistentData.GetInstanceID()] = assetPath;
            }

            int undoGroup = BeginToolUndo(args, $"Create Terrain {name}");
            var go = new GameObject(name);
            if (parentGo != null)
                go.transform.SetParent(parentGo.transform, worldPositionStays: false);
            go.transform.position = position;

            var terrain = go.AddComponent<Terrain>();
            terrain.terrainData = persistentData;

            TerrainCollider collider = null;
            if (addCollider)
            {
                collider = go.AddComponent<TerrainCollider>();
                collider.terrainData = persistentData;
            }

            Undo.RegisterCreatedObjectUndo(go, EffectiveUndoName(args, $"Create Terrain {name}"));
            EndToolUndo(undoGroup);
            MarkObjectSceneDirty(go);

            return new JsonObject
            {
                ["created"] = true,
                ["id"] = MakeHandle(go),
                ["gameObjectId"] = MakeHandle(go),
                ["terrainId"] = MakeHandle(terrain),
                ["colliderId"] = collider != null ? MakeHandle(collider) : null,
                ["name"] = go.name,
                ["position"] = ToJson(go.transform.position),
                ["assetPath"] = hasProjectDir ? assetPath : null,
                ["assetGuid"] = guid,
                ["size"] = ToJson(persistentData.size),
                ["heightmapResolution"] = persistentData.heightmapResolution,
                ["alphamapResolution"] = persistentData.alphamapResolution,
                ["baseMapResolution"] = persistentData.baseMapResolution,
            };
        }

        static JsonNode HandleTerrainHeightsGet(JsonElement args)
        {
            var (terrain, td) = RequireTerrainAndData(RequireString(args, "id"));
            int res = td.heightmapResolution;

            int x = GetInt(args, "x") ?? 0;
            int y = GetInt(args, "y") ?? 0;
            int width = GetInt(args, "width") ?? (res - x);
            int height = GetInt(args, "height") ?? (res - y);
            int maxGridSize = GetInt(args, "maxGridSize") ?? 33;
            bool includeGrid = GetBool(args, "includeGrid") ?? true;
            bool worldSpace = GetBool(args, "worldSpace") ?? false;

            if (x < 0 || x >= res)
                throw new McpError("invalid_argument", $"x ({x}) out of range [0, {res - 1}].");
            if (y < 0 || y >= res)
                throw new McpError("invalid_argument", $"y ({y}) out of range [0, {res - 1}].");
            if (width < 1 || x + width > res)
                throw new McpError("invalid_argument", $"width ({width}) with x={x} exceeds heightmapResolution ({res}).");
            if (height < 1 || y + height > res)
                throw new McpError("invalid_argument", $"height ({height}) with y={y} exceeds heightmapResolution ({res}).");
            if (maxGridSize < 1 || maxGridSize > 128)
                throw new McpError("invalid_argument", $"maxGridSize must be in [1, 128], got {maxGridSize}.");

            float[,] raw = td.GetHeights(x, y, width, height);
            float scaleY = td.size.y;
            ComputeHeightStats(raw, out float minH, out float maxH, out float avgH);

            int gridW = Math.Min(width, maxGridSize);
            int gridH = Math.Min(height, maxGridSize);
            bool downsampled = gridW < width || gridH < height;

            JsonArray gridNode = null;
            if (includeGrid)
            {
                gridNode = new JsonArray();
                for (int gy = 0; gy < gridH; gy++)
                {
                    int sy = gridH == 1 ? 0 : (int)Math.Round(gy * (double)(height - 1) / (gridH - 1));
                    var row = new JsonArray();
                    for (int gx = 0; gx < gridW; gx++)
                    {
                        int sx = gridW == 1 ? 0 : (int)Math.Round(gx * (double)(width - 1) / (gridW - 1));
                        float val = raw[sy, sx];
                        row.Add(SafeFiniteFloat(worldSpace ? val * scaleY : val));
                    }
                    gridNode.Add(row);
                }
            }

            string assetPath = GetTrackedOrDbAssetPath(td);
            return new JsonObject
            {
                ["id"] = MakeHandle(terrain),
                ["gameObjectId"] = MakeHandle(terrain.gameObject),
                ["assetPath"] = string.IsNullOrEmpty(assetPath) ? null : assetPath,
                ["size"] = ToJson(td.size),
                ["heightmapResolution"] = res,
                ["region"] = new JsonObject { ["x"] = x, ["y"] = y, ["width"] = width, ["height"] = height },
                ["worldSpace"] = worldSpace,
                ["min"] = SafeFiniteFloat(worldSpace ? minH * scaleY : minH),
                ["max"] = SafeFiniteFloat(worldSpace ? maxH * scaleY : maxH),
                ["avg"] = SafeFiniteFloat(worldSpace ? avgH * scaleY : avgH),
                ["worldMin"] = SafeFiniteFloat(minH * scaleY),
                ["worldMax"] = SafeFiniteFloat(maxH * scaleY),
                ["worldAvg"] = SafeFiniteFloat(avgH * scaleY),
                ["gridWidth"] = includeGrid ? gridW : 0,
                ["gridHeight"] = includeGrid ? gridH : 0,
                ["downsampled"] = downsampled,
                ["heights"] = gridNode,
            };
        }

        static JsonNode HandleTerrainHeightsSet(JsonElement args)
        {
            RequireEditMode("terrain_heights_set");

            var (terrain, td) = RequireTerrainAndData(RequireString(args, "id"));
            int res = td.heightmapResolution;
            float scaleY = td.size.y > 1e-6f ? td.size.y : 1f;
            bool worldSpace = GetBool(args, "worldSpace") ?? false;
            bool save = GetBool(args, "save") ?? true;

            string assetPath = GetTrackedOrDbAssetPath(td);
            bool shouldPersist = save && !string.IsNullOrEmpty(assetPath) && !string.IsNullOrEmpty(ProjectInfo.ProjectPath);
            if (shouldPersist)
            {
                RequireWritableProject("terrain_heights_set");
                EnsureMutableProjectAssetPath(assetPath, "terrain_heights_set");
                EnsureTerrainDataCanBeSafelySaved(td, assetPath, "terrain_heights_set");
            }

            string mode = GetString(args, "mode");
            if (string.IsNullOrEmpty(mode))
            {
                if (HasProp(args, "heights")) mode = "patch";
                else if (HasProp(args, "center") || HasProp(args, "brushOp")) mode = "brush";
                else mode = "flat";
            }
            mode = mode.ToLowerInvariant();

            // Validate and compute target region + updated height array upfront before mutating.
            int modX, modY, modW, modH;
            float[,] beforePatch;
            float[,] afterPatch;

            if (mode == "flat")
            {
                float rawVal = GetFloat(args, "value") ?? throw new McpError("invalid_argument", "mode='flat' requires numeric 'value'.");
                float normVal = worldSpace ? rawVal / scaleY : rawVal;
                if (normVal < 0f || normVal > 1f)
                    throw new McpError("invalid_argument", $"Height value ({rawVal}) must map into [0, 1] (normalized: {normVal}).");

                modX = GetInt(args, "x") ?? 0;
                modY = GetInt(args, "y") ?? 0;
                modW = GetInt(args, "width") ?? (res - modX);
                modH = GetInt(args, "height") ?? (res - modY);
                ValidateHeightRegion(modX, modY, modW, modH, res);

                beforePatch = td.GetHeights(modX, modY, modW, modH);
                afterPatch = new float[modH, modW];
                for (int r = 0; r < modH; r++)
                    for (int c = 0; c < modW; c++)
                        afterPatch[r, c] = normVal;
            }
            else if (mode == "patch")
            {
                if (!TryProp(args, "heights", out var heightsEl) || heightsEl.ValueKind != JsonValueKind.Array)
                    throw new McpError("invalid_argument", "mode='patch' requires 2D array 'heights'.");

                modH = heightsEl.GetArrayLength();
                if (modH == 0)
                    throw new McpError("invalid_argument", "'heights' must contain at least one row.");

                modW = -1;
                var parsed = new float[modH][];
                for (int r = 0; r < modH; r++)
                {
                    var rowEl = heightsEl[r];
                    if (rowEl.ValueKind != JsonValueKind.Array)
                        throw new McpError("type_mismatch", $"heights[{r}] must be a numeric array.");
                    int rowLen = rowEl.GetArrayLength();
                    if (rowLen == 0)
                        throw new McpError("invalid_argument", $"heights[{r}] must not be empty.");
                    if (modW < 0) modW = rowLen;
                    else if (rowLen != modW)
                        throw new McpError("invalid_argument", $"heights[{r}] has length {rowLen}, expected rectangular width {modW}.");

                    parsed[r] = new float[modW];
                    for (int c = 0; c < modW; c++)
                    {
                        float v = ReadFloat(rowEl[c], $"heights[{r}][{c}]");
                        float n = worldSpace ? v / scaleY : v;
                        parsed[r][c] = Mathf.Clamp01(n);
                    }
                }

                modX = GetInt(args, "x") ?? 0;
                modY = GetInt(args, "y") ?? 0;
                ValidateHeightRegion(modX, modY, modW, modH, res);

                beforePatch = td.GetHeights(modX, modY, modW, modH);
                afterPatch = new float[modH, modW];
                for (int r = 0; r < modH; r++)
                    for (int c = 0; c < modW; c++)
                        afterPatch[r, c] = parsed[r][c];
            }
            else if (mode == "brush")
            {
                string brushOp = GetString(args, "brushOp", "raise").ToLowerInvariant();
                if (brushOp != "raise" && brushOp != "lower" && brushOp != "smooth" && brushOp != "set")
                    throw new McpError("invalid_argument", $"Unknown brushOp '{brushOp}'. Expected 'raise', 'lower', 'smooth', or 'set'.");

                string coordSpace = GetString(args, "coordSpace", "normalized").ToLowerInvariant();
                if (coordSpace != "normalized" && coordSpace != "samples" && coordSpace != "world")
                    throw new McpError("invalid_argument", $"Unknown coordSpace '{coordSpace}'. Expected 'normalized', 'samples', or 'world'.");

                Vector2 centerArg = GetVector2(args, "center") ?? new Vector2(0.5f, 0.5f);
                float radiusArg = GetFloat(args, "radius") ?? (coordSpace == "normalized" ? 0.2f : coordSpace == "samples" ? 8f : td.size.x * 0.2f);
                if (radiusArg <= 0f)
                    throw new McpError("invalid_argument", $"radius must be > 0, got {radiusArg}.");

                float? brushValueArg = GetFloat(args, "value");
                float strengthArg = GetFloat(args, "strength") ?? (brushOp == "smooth" ? 0.5f : (brushOp == "set" && brushValueArg.HasValue ? 1.0f : 0.1f));
                if (strengthArg < 0f)
                    throw new McpError("invalid_argument", $"strength must be >= 0, got {strengthArg}.");
                if (brushOp == "set" && brushValueArg.HasValue)
                {
                    float checkNorm = worldSpace ? brushValueArg.Value / scaleY : brushValueArg.Value;
                    if (checkNorm < 0f || checkNorm > 1f)
                        throw new McpError("invalid_argument", $"Height value ({brushValueArg.Value}) must map into [0, 1] (normalized: {checkNorm}).");
                }

                string falloff = GetString(args, "falloff", "smooth").ToLowerInvariant();
                if (falloff != "smooth" && falloff != "linear" && falloff != "hard")
                    throw new McpError("invalid_argument", $"Unknown falloff '{falloff}'. Expected 'smooth', 'linear', or 'hard'.");

                float cx, cy, rx, ry;
                if (coordSpace == "normalized")
                {
                    cx = centerArg.x * (res - 1);
                    cy = centerArg.y * (res - 1);
                    rx = radiusArg * (res - 1);
                    ry = radiusArg * (res - 1);
                }
                else if (coordSpace == "world")
                {
                    Vector3 tPos = terrain.transform.position;
                    float sx = td.size.x > 1e-6f ? td.size.x : 1f;
                    float sz = td.size.z > 1e-6f ? td.size.z : 1f;
                    cx = ((centerArg.x - tPos.x) / sx) * (res - 1);
                    cy = ((centerArg.y - tPos.z) / sz) * (res - 1);
                    rx = (radiusArg / sx) * (res - 1);
                    ry = (radiusArg / sz) * (res - 1);
                }
                else
                {
                    cx = centerArg.x;
                    cy = centerArg.y;
                    rx = radiusArg;
                    ry = radiusArg;
                }

                modX = Math.Clamp((int)MathF.Floor(cx - rx), 0, res - 1);
                modY = Math.Clamp((int)MathF.Floor(cy - ry), 0, res - 1);
                int maxX = Math.Clamp((int)MathF.Ceiling(cx + rx), 0, res - 1);
                int maxY = Math.Clamp((int)MathF.Ceiling(cy + ry), 0, res - 1);
                modW = Math.Max(1, maxX - modX + 1);
                modH = Math.Max(1, maxY - modY + 1);

                beforePatch = td.GetHeights(modX, modY, modW, modH);
                afterPatch = (float[,])beforePatch.Clone();

                float normStrength = brushOp == "smooth"
                    ? Mathf.Clamp01(strengthArg)
                    : (brushOp == "set" && brushValueArg.HasValue)
                        ? Mathf.Clamp01(strengthArg)
                        : (worldSpace ? strengthArg / scaleY : strengthArg);
                float setTargetNorm = brushValueArg.HasValue
                    ? Mathf.Clamp01(worldSpace ? brushValueArg.Value / scaleY : brushValueArg.Value)
                    : Mathf.Clamp01(normStrength);
                float setOpacity = brushValueArg.HasValue ? Mathf.Clamp01(strengthArg) : 1f;

                float[,] fullForSmooth = brushOp == "smooth" ? td.GetHeights(0, 0, res, res) : null;

                for (int r = 0; r < modH; r++)
                {
                    int gy = modY + r;
                    for (int c = 0; c < modW; c++)
                    {
                        int gx = modX + c;
                        float dx = rx > 1e-6f ? (gx - cx) / rx : 0f;
                        float dy = ry > 1e-6f ? (gy - cy) / ry : 0f;
                        float dist = MathF.Sqrt(dx * dx + dy * dy);
                        if (dist > 1f) continue;

                        float w = EvaluateFalloff(dist, falloff);
                        float cur = beforePatch[r, c];
                        float next = cur;
                        if (brushOp == "raise")
                        {
                            next = Mathf.Clamp01(cur + normStrength * w);
                        }
                        else if (brushOp == "lower")
                        {
                            next = Mathf.Clamp01(cur - normStrength * w);
                        }
                        else if (brushOp == "set")
                        {
                            next = Mathf.Lerp(cur, setTargetNorm, w * setOpacity);
                        }
                        else if (brushOp == "smooth")
                        {
                            float sum = 0f;
                            int count = 0;
                            for (int oy = -1; oy <= 1; oy++)
                            {
                                int ny = Math.Clamp(gy + oy, 0, res - 1);
                                for (int ox = -1; ox <= 1; ox++)
                                {
                                    int nx = Math.Clamp(gx + ox, 0, res - 1);
                                    sum += fullForSmooth[ny, nx];
                                    count++;
                                }
                            }
                            float avg = sum / Math.Max(1, count);
                            next = Mathf.Clamp01(Mathf.Lerp(cur, avg, normStrength * w));
                        }
                        afterPatch[r, c] = next;
                    }
                }
            }
            else
            {
                throw new McpError("invalid_argument", $"Unknown mode '{mode}'. Expected 'flat', 'brush', or 'patch'.");
            }

            float[,] beforeCopy = (float[,])beforePatch.Clone();
            float[,] afterCopy = (float[,])afterPatch.Clone();
            string tdFullPath = shouldPersist ? ResolveProjectFullPath(assetPath) : null;
            byte[] beforeFileBytes = (shouldPersist && File.Exists(tdFullPath)) ? File.ReadAllBytes(tdFullPath) : null;

            int undoGroup = BeginToolUndo(args, $"Edit Terrain Heights ({mode})");
            td.SetHeights(modX, modY, afterCopy);
            EditorUtility.SetDirty(td);
            byte[] afterFileBytes = null;
            if (shouldPersist)
            {
                PersistTerrainDataAsset(td, assetPath);
                EditorUtility.ClearDirty(td);
                if (File.Exists(tdFullPath)) afterFileBytes = File.ReadAllBytes(tdFullPath);
            }

            string opName = EffectiveUndoName(args, $"Edit Terrain Heights ({mode})");
            Undo.RegisterOperation(
                opName,
                () =>
                {
                    if (td == null || td.m_Destroyed) return;
                    td.SetHeights(modX, modY, beforeCopy);
                    if (shouldPersist)
                    {
                        if (beforeFileBytes != null) RestoreFileBytesAndImport(assetPath, tdFullPath, beforeFileBytes);
                        else PersistTerrainDataAsset(td, assetPath);
                        EditorUtility.ClearDirty(td);
                    }
                    else
                    {
                        EditorUtility.SetDirty(td);
                    }
                },
                () =>
                {
                    if (td == null || td.m_Destroyed) return;
                    td.SetHeights(modX, modY, afterCopy);
                    if (shouldPersist)
                    {
                        if (afterFileBytes != null) RestoreFileBytesAndImport(assetPath, tdFullPath, afterFileBytes);
                        else PersistTerrainDataAsset(td, assetPath);
                        EditorUtility.ClearDirty(td);
                    }
                    else
                    {
                        EditorUtility.SetDirty(td);
                    }
                });
            EndToolUndo(undoGroup);
            MarkObjectSceneDirty(terrain);

            float[,] fullAfter = td.GetHeights(0, 0, res, res);
            ComputeHeightStats(fullAfter, out float minH, out float maxH, out float avgH);

            return new JsonObject
            {
                ["id"] = MakeHandle(terrain),
                ["gameObjectId"] = MakeHandle(terrain.gameObject),
                ["mode"] = mode,
                ["modifiedRegion"] = new JsonObject { ["x"] = modX, ["y"] = modY, ["width"] = modW, ["height"] = modH },
                ["min"] = SafeFiniteFloat(minH),
                ["max"] = SafeFiniteFloat(maxH),
                ["avg"] = SafeFiniteFloat(avgH),
                ["worldMin"] = SafeFiniteFloat(minH * td.size.y),
                ["worldMax"] = SafeFiniteFloat(maxH * td.size.y),
                ["worldAvg"] = SafeFiniteFloat(avgH * td.size.y),
                ["saved"] = shouldPersist,
                ["assetPath"] = string.IsNullOrEmpty(assetPath) ? null : assetPath,
            };
        }

        sealed class ParsedTerrainLayerSpec
        {
            internal string AssetPath;
            internal string Name;
            internal bool HasDiffuse;
            internal Texture2D Diffuse;
            internal bool HasNormal;
            internal Texture2D Normal;
            internal bool HasMask;
            internal Texture2D Mask;
            internal Vector2? TileSize;
            internal Vector2? TileOffset;
            internal float? Metallic;
            internal float? Smoothness;
            internal float? NormalScale;
        }

        sealed class ParsedSplatPaintOp
        {
            internal int LayerIndex;
            internal int X;
            internal int Y;
            internal int Width;
            internal int Height;
            internal float Weight;
            internal float[] ExplicitWeights;
            internal Vector2? CenterNorm;
            internal float? RadiusNorm;
            internal string Falloff;
        }

        static JsonNode HandleTerrainLayersSet(JsonElement args)
        {
            RequireEditMode("terrain_layers_set");

            var (terrain, td) = RequireTerrainAndData(RequireString(args, "id"));
            bool save = GetBool(args, "save") ?? true;
            string tdAssetPath = GetTrackedOrDbAssetPath(td);
            bool hasProjectDir = !string.IsNullOrEmpty(ProjectInfo.ProjectPath);

            bool hasLayersArg = TryProp(args, "layers", out var layersEl) && layersEl.ValueKind != JsonValueKind.Null;
            bool hasPaintArg = TryProp(args, "paint", out var paintEl) && paintEl.ValueKind != JsonValueKind.Null;
            if (!hasLayersArg && !hasPaintArg)
                throw new McpError("invalid_argument", "Provide 'layers' and/or 'paint' to terrain_layers_set.");

            if (hasLayersArg && layersEl.ValueKind != JsonValueKind.Array)
                throw new McpError("type_mismatch", "'layers' must be an array of TerrainLayer definitions.");

            // Validate and parse all layer definitions upfront before touching disk or TerrainData.
            List<ParsedTerrainLayerSpec> parsedLayers = null;
            if (hasLayersArg)
            {
                if (save && hasProjectDir)
                    RequireWritableProject("terrain_layers_set");
                parsedLayers = new List<ParsedTerrainLayerSpec>();
                int idx = 0;
                foreach (var item in layersEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        throw new McpError("type_mismatch", $"layers[{idx}] must be an object.");

                    string layerPath = GetString(item, "assetPath");
                    string layerName = GetString(item, "name");
                    if (!string.IsNullOrEmpty(layerPath))
                    {
                        layerPath = ValidateProjectAssetPath(layerPath, $"layers[{idx}].assetPath");
                        if (!layerPath.StartsWith("Assets/", StringComparison.Ordinal))
                            throw new McpError("invalid_argument", $"TerrainLayer path '{layerPath}' must be under 'Assets/'.");
                        if (!layerPath.EndsWith(".terrainlayer", StringComparison.OrdinalIgnoreCase))
                            throw new McpError("invalid_argument", $"TerrainLayer path '{layerPath}' must end with '.terrainlayer'.");
                    }
                    else
                    {
                        string baseName = !string.IsNullOrEmpty(layerName) ? SanitizeAssetFileName(layerName) : $"TerrainLayer_{idx}";
                        string folder = !string.IsNullOrEmpty(tdAssetPath)
                            ? (Path.GetDirectoryName(tdAssetPath)?.Replace('\\', '/') ?? "Assets")
                            : "Assets";
                        layerPath = $"{folder}/{baseName}.terrainlayer";
                    }

                    var spec = new ParsedTerrainLayerSpec
                    {
                        AssetPath = layerPath,
                        Name = !string.IsNullOrEmpty(layerName) ? layerName : Path.GetFileNameWithoutExtension(layerPath),
                        TileSize = GetVector2(item, "tileSize"),
                        TileOffset = GetVector2(item, "tileOffset"),
                        Metallic = GetFloat(item, "metallic"),
                        Smoothness = GetFloat(item, "smoothness"),
                        NormalScale = GetFloat(item, "normalScale"),
                    };

                    if (spec.TileSize.HasValue && (spec.TileSize.Value.x <= 0f || spec.TileSize.Value.y <= 0f))
                        throw new McpError("invalid_argument", $"layers[{idx}].tileSize components must be > 0.");
                    if (spec.Metallic.HasValue && (spec.Metallic.Value < 0f || spec.Metallic.Value > 1f))
                        throw new McpError("invalid_argument", $"layers[{idx}].metallic must be in [0, 1].");
                    if (spec.Smoothness.HasValue && (spec.Smoothness.Value < 0f || spec.Smoothness.Value > 1f))
                        throw new McpError("invalid_argument", $"layers[{idx}].smoothness must be in [0, 1].");

                    if (TryProp(item, "diffuseTexture", out var diffEl))
                    {
                        spec.HasDiffuse = true;
                        spec.Diffuse = ResolveOptionalTexture2DArg(diffEl, $"layers[{idx}].diffuseTexture");
                    }
                    if (TryProp(item, "normalMapTexture", out var normEl))
                    {
                        spec.HasNormal = true;
                        spec.Normal = ResolveOptionalTexture2DArg(normEl, $"layers[{idx}].normalMapTexture");
                    }
                    if (TryProp(item, "maskMapTexture", out var maskEl))
                    {
                        spec.HasMask = true;
                        spec.Mask = ResolveOptionalTexture2DArg(maskEl, $"layers[{idx}].maskMapTexture");
                    }

                    parsedLayers.Add(spec);
                    idx++;
                }
            }

            int expectedLayerCount = parsedLayers != null ? parsedLayers.Count : td.terrainLayers.Length;
            int alphaW = td.alphamapWidth;
            int alphaH = td.alphamapHeight;

            List<ParsedSplatPaintOp> paintOps = null;
            if (hasPaintArg)
            {
                if (expectedLayerCount == 0)
                    throw new McpError("invalid_operation", "Cannot paint alphamap weights on a terrain with 0 TerrainLayers. Configure 'layers' first.");

                paintOps = new List<ParsedSplatPaintOp>();
                if (paintEl.ValueKind == JsonValueKind.Object)
                {
                    paintOps.Add(ParseSplatPaintOp(paintEl, expectedLayerCount, alphaW, alphaH, "paint"));
                }
                else if (paintEl.ValueKind == JsonValueKind.Array)
                {
                    int pi = 0;
                    foreach (var pItem in paintEl.EnumerateArray())
                    {
                        if (pItem.ValueKind != JsonValueKind.Object)
                            throw new McpError("type_mismatch", $"paint[{pi}] must be an object.");
                        paintOps.Add(ParseSplatPaintOp(pItem, expectedLayerCount, alphaW, alphaH, $"paint[{pi}]"));
                        pi++;
                    }
                }
                else
                {
                    throw new McpError("type_mismatch", "'paint' must be a paint operation object or array of objects.");
                }
            }

            bool shouldPersist = save && !string.IsNullOrEmpty(tdAssetPath) && hasProjectDir;
            if (shouldPersist)
            {
                RequireWritableProject("terrain_layers_set");
                EnsureMutableProjectAssetPath(tdAssetPath, "terrain_layers_set");
                EnsureTerrainDataCanBeSafelySaved(td, tdAssetPath, "terrain_layers_set");
            }

            // Capture Undo snapshot BEFORE modifying TerrainData layers, existing TerrainLayer assets, or alphamaps.
            var beforeLayers = td.terrainLayers;
            float[,,] beforeAlpha = beforeLayers.Length > 0 ? td.GetAlphamaps(0, 0, alphaW, alphaH) : null;
            string tdFullPath = shouldPersist ? ResolveProjectFullPath(tdAssetPath) : null;
            byte[] beforeTdBytes = (shouldPersist && File.Exists(tdFullPath)) ? File.ReadAllBytes(tdFullPath) : null;
            var layerUndoRecords = new List<TerrainLayerUndoRecord>();

            TerrainLayer[] newLayers = null;
            if (parsedLayers != null)
            {
                newLayers = new TerrainLayer[parsedLayers.Count];
                for (int i = 0; i < parsedLayers.Count; i++)
                {
                    var spec = parsedLayers[i];
                    TerrainLayer layer = null;
                    if (hasProjectDir && AssetDatabase.AssetPathExists(spec.AssetPath))
                        layer = AssetDatabase.LoadAssetAtPath<TerrainLayer>(spec.AssetPath);

                    bool createdNew = layer == null;
                    TerrainLayerState beforeLayerState = default;
                    byte[] beforeLayerFileBytes = null;
                    string layerFullPath = hasProjectDir ? ResolveProjectFullPath(spec.AssetPath) : null;
                    if (!createdNew)
                    {
                        beforeLayerState = CaptureTerrainLayerState(layer);
                        if (save && hasProjectDir && File.Exists(layerFullPath))
                            beforeLayerFileBytes = File.ReadAllBytes(layerFullPath);
                    }
                    else
                    {
                        layer = new TerrainLayer
                        {
                            name = spec.Name,
                            tileSize = new Vector2(15f, 15f),
                        };
                    }

                    bool modifiedLayer = createdNew;
                    if (spec.HasDiffuse) { layer.diffuseTexture = spec.Diffuse; modifiedLayer = true; }
                    if (spec.HasNormal) { layer.normalMapTexture = spec.Normal; modifiedLayer = true; }
                    if (spec.HasMask) { layer.maskMapTexture = spec.Mask; modifiedLayer = true; }
                    if (spec.TileSize.HasValue) { layer.tileSize = spec.TileSize.Value; modifiedLayer = true; }
                    if (spec.TileOffset.HasValue) { layer.tileOffset = spec.TileOffset.Value; modifiedLayer = true; }
                    if (spec.Metallic.HasValue) { layer.metallic = spec.Metallic.Value; modifiedLayer = true; }
                    if (spec.Smoothness.HasValue) { layer.smoothness = spec.Smoothness.Value; modifiedLayer = true; }
                    if (spec.NormalScale.HasValue) { layer.normalScale = spec.NormalScale.Value; modifiedLayer = true; }

                    bool persistedLayer = false;
                    if (save && hasProjectDir && modifiedLayer)
                    {
                        string layerGuid = PersistTerrainLayerAsset(layer, spec.AssetPath);
                        persistedLayer = true;
                        if (Native.IsReady)
                        {
                            var loadedLayer = AssetDatabase.LoadAssetAtPath<TerrainLayer>(spec.AssetPath);
                            if (loadedLayer != null)
                            {
                                if (createdNew) Object.DestroyImmediate(layer);
                                layer = loadedLayer;
                            }
                        }
                        else if (!string.IsNullOrEmpty(layerGuid) && !layer.IsPersistentAsset)
                        {
                            AssetDatabaseRuntime.Adopt(layerGuid, spec.AssetPath, layer, k_TerrainLayerMainFileId);
                            EditorUtility.ClearDirty(layer);
                        }
                        s_TrackedTerrainAssetPaths[layer.GetInstanceID()] = spec.AssetPath;
                    }

                    if (!createdNew && modifiedLayer)
                    {
                        layerUndoRecords.Add(new TerrainLayerUndoRecord
                        {
                            Layer = layer,
                            AssetPath = spec.AssetPath,
                            FullPath = layerFullPath,
                            Before = beforeLayerState,
                            After = CaptureTerrainLayerState(layer),
                            BeforeFileBytes = beforeLayerFileBytes,
                            AfterFileBytes = (persistedLayer && File.Exists(layerFullPath)) ? File.ReadAllBytes(layerFullPath) : null,
                            Persisted = persistedLayer,
                        });
                    }

                    newLayers[i] = layer;
                }
            }

            int undoGroup = BeginToolUndo(args, $"Edit Terrain Layers {terrain.gameObject?.name}");
            if (newLayers != null)
                td.terrainLayers = newLayers;

            int paintedCount = 0;
            if (paintOps != null && paintOps.Count > 0)
            {
                int layerCount = td.terrainLayers.Length;
                float[,,] map = td.GetAlphamaps(0, 0, alphaW, alphaH);
                foreach (var op in paintOps)
                {
                    ApplySplatPaintOp(map, alphaW, alphaH, layerCount, op);
                    paintedCount++;
                }
                td.SetAlphamaps(0, 0, map);
            }

            var afterLayers = td.terrainLayers;
            float[,,] afterAlpha = afterLayers.Length > 0 ? td.GetAlphamaps(0, 0, alphaW, alphaH) : null;

            EditorUtility.SetDirty(td);
            byte[] afterTdBytes = null;
            if (shouldPersist)
            {
                PersistTerrainDataAsset(td, tdAssetPath);
                EditorUtility.ClearDirty(td);
                if (File.Exists(tdFullPath)) afterTdBytes = File.ReadAllBytes(tdFullPath);
            }

            string opName = EffectiveUndoName(args, $"Edit Terrain Layers {terrain.gameObject?.name}");
            Undo.RegisterOperation(
                opName,
                () =>
                {
                    foreach (var rec in layerUndoRecords)
                    {
                        if (rec.Layer != null && !rec.Layer.m_Destroyed)
                            ApplyTerrainLayerState(rec.Layer, rec.Before);
                        if (rec.Persisted && rec.BeforeFileBytes != null)
                            RestoreFileBytesAndImport(rec.AssetPath, rec.FullPath, rec.BeforeFileBytes);
                    }
                    if (td == null || td.m_Destroyed) return;
                    td.terrainLayers = beforeLayers;
                    if (beforeAlpha != null && beforeLayers.Length > 0)
                        td.SetAlphamaps(0, 0, beforeAlpha);
                    if (shouldPersist)
                    {
                        if (beforeTdBytes != null) RestoreFileBytesAndImport(tdAssetPath, tdFullPath, beforeTdBytes);
                        else PersistTerrainDataAsset(td, tdAssetPath);
                        EditorUtility.ClearDirty(td);
                    }
                    else
                    {
                        EditorUtility.SetDirty(td);
                    }
                },
                () =>
                {
                    foreach (var rec in layerUndoRecords)
                    {
                        if (rec.Layer != null && !rec.Layer.m_Destroyed)
                            ApplyTerrainLayerState(rec.Layer, rec.After);
                        if (rec.Persisted && rec.AfterFileBytes != null)
                            RestoreFileBytesAndImport(rec.AssetPath, rec.FullPath, rec.AfterFileBytes);
                    }
                    if (td == null || td.m_Destroyed) return;
                    td.terrainLayers = afterLayers;
                    if (afterAlpha != null && afterLayers.Length > 0)
                        td.SetAlphamaps(0, 0, afterAlpha);
                    if (shouldPersist)
                    {
                        if (afterTdBytes != null) RestoreFileBytesAndImport(tdAssetPath, tdFullPath, afterTdBytes);
                        else PersistTerrainDataAsset(td, tdAssetPath);
                        EditorUtility.ClearDirty(td);
                    }
                    else
                    {
                        EditorUtility.SetDirty(td);
                    }
                });
            EndToolUndo(undoGroup);
            MarkObjectSceneDirty(terrain);

            var layersOut = new JsonArray();
            for (int i = 0; i < afterLayers.Length; i++)
            {
                var l = afterLayers[i];
                if (l == null)
                {
                    layersOut.Add(null);
                    continue;
                }
                string lp = GetTrackedOrDbAssetPath(l);
                layersOut.Add(new JsonObject
                {
                    ["index"] = i,
                    ["name"] = l.name ?? "",
                    ["assetPath"] = string.IsNullOrEmpty(lp) ? null : lp,
                    ["guid"] = !string.IsNullOrEmpty(lp) ? ResolveAssetGuidOrDiskMeta(lp) : null,
                    ["diffuseTexture"] = SerializeObjectReference(l.diffuseTexture),
                    ["normalMapTexture"] = SerializeObjectReference(l.normalMapTexture),
                    ["maskMapTexture"] = SerializeObjectReference(l.maskMapTexture),
                    ["tileSize"] = ToJson(l.tileSize),
                    ["tileOffset"] = ToJson(l.tileOffset),
                    ["metallic"] = SafeFiniteFloat(l.metallic),
                    ["smoothness"] = SafeFiniteFloat(l.smoothness),
                    ["normalScale"] = SafeFiniteFloat(l.normalScale),
                });
            }

            return new JsonObject
            {
                ["id"] = MakeHandle(terrain),
                ["gameObjectId"] = MakeHandle(terrain.gameObject),
                ["assetPath"] = string.IsNullOrEmpty(tdAssetPath) ? null : tdAssetPath,
                ["layerCount"] = afterLayers.Length,
                ["alphamapWidth"] = alphaW,
                ["alphamapHeight"] = alphaH,
                ["layers"] = layersOut,
                ["paintedOps"] = paintedCount,
                ["saved"] = shouldPersist,
            };
        }

        // ── Terrain Helpers ───────────────────────────────────────────────────────────────────

        static (Terrain Terrain, TerrainData Data) RequireTerrainAndData(string handle)
        {
            var obj = RequireObject(handle, "id");
            Terrain terrain = obj as Terrain;
            if (terrain == null && obj is GameObject go)
                terrain = go.GetComponent<Terrain>();
            if (terrain == null)
                throw new McpError("not_found", $"Target '{handle}' does not have a Terrain component.");
            if (terrain.terrainData == null)
                throw new McpError("invalid_operation", $"Terrain on '{terrain.gameObject?.name}' has no TerrainData assigned.");
            return (terrain, terrain.terrainData);
        }

        static void ValidateHeightRegion(int x, int y, int width, int height, int res)
        {
            if (x < 0 || x >= res)
                throw new McpError("invalid_argument", $"x ({x}) out of range [0, {res - 1}].");
            if (y < 0 || y >= res)
                throw new McpError("invalid_argument", $"y ({y}) out of range [0, {res - 1}].");
            if (width < 1 || x + width > res)
                throw new McpError("invalid_argument", $"Region width ({width}) at x={x} exceeds heightmapResolution ({res}).");
            if (height < 1 || y + height > res)
                throw new McpError("invalid_argument", $"Region height ({height}) at y={y} exceeds heightmapResolution ({res}).");
        }

        static float EvaluateFalloff(float dist01, string falloff)
        {
            float t = Mathf.Clamp01(1f - dist01);
            return falloff switch
            {
                "hard" => 1f,
                "linear" => t,
                _ => t * t * (3f - 2f * t), // smoothstep
            };
        }

        struct TerrainLayerState
        {
            internal Texture2D Diffuse, Normal, Mask;
            internal Vector2 TileSize, TileOffset;
            internal float Metallic, Smoothness, NormalScale;
        }

        sealed class TerrainLayerUndoRecord
        {
            internal TerrainLayer Layer;
            internal string AssetPath;
            internal string FullPath;
            internal TerrainLayerState Before;
            internal TerrainLayerState After;
            internal byte[] BeforeFileBytes;
            internal byte[] AfterFileBytes;
            internal bool Persisted;
        }

        static TerrainLayerState CaptureTerrainLayerState(TerrainLayer l) => new TerrainLayerState
        {
            Diffuse = l.diffuseTexture,
            Normal = l.normalMapTexture,
            Mask = l.maskMapTexture,
            TileSize = l.tileSize,
            TileOffset = l.tileOffset,
            Metallic = l.metallic,
            Smoothness = l.smoothness,
            NormalScale = l.normalScale,
        };

        static void ApplyTerrainLayerState(TerrainLayer l, TerrainLayerState s)
        {
            l.diffuseTexture = s.Diffuse;
            l.normalMapTexture = s.Normal;
            l.maskMapTexture = s.Mask;
            l.tileSize = s.TileSize;
            l.tileOffset = s.TileOffset;
            l.metallic = s.Metallic;
            l.smoothness = s.Smoothness;
            l.normalScale = s.NormalScale;
        }

        static void EnsureTerrainDataCanBeSafelySaved(TerrainData td, string assetPath, string toolName)
        {
            if (td.HasHoles)
                throw new McpError("invalid_operation", $"{toolName}: cannot overwrite TerrainData '{assetPath}' because it contains terrain holes, which are not yet preserved on YAML rewrite. Pass save: false for in-memory edits.");
            if (td.treeInstanceCount > 0 || (td.treePrototypes != null && td.treePrototypes.Length > 0))
                throw new McpError("invalid_operation", $"{toolName}: cannot overwrite TerrainData '{assetPath}' because it contains trees or tree prototypes, which are not yet preserved on YAML rewrite. Pass save: false for in-memory edits.");
            if ((td.detailPrototypes != null && td.detailPrototypes.Length > 0) || td.detailResolution > 0)
                throw new McpError("invalid_operation", $"{toolName}: cannot overwrite TerrainData '{assetPath}' because it contains detail layers/prototypes, which are not yet preserved on YAML rewrite. Pass save: false for in-memory edits.");

            string fullPath = ResolveProjectFullPath(assetPath);
            if (File.Exists(fullPath) && !IsYamlHeaderOrBomFile(fullPath))
                throw new McpError("invalid_operation", $"{toolName}: cannot overwrite binary TerrainData '{assetPath}' with YAML. Pass save: false for in-memory edits or create a YAML TerrainData via terrain_create.");
        }

        static void RestoreFileBytesAndImport(string assetPath, string fullPath, byte[] bytes)
        {
            if (string.IsNullOrEmpty(fullPath) || bytes == null) return;
            try
            {
                File.WriteAllBytes(fullPath, bytes);
                AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceUpdate);
            }
            catch { }
        }

        static void ComputeHeightStats(float[,] heights, out float min, out float max, out float avg)
        {
            int h = heights.GetLength(0);
            int w = heights.GetLength(1);
            if (h == 0 || w == 0)
            {
                min = max = avg = 0f;
                return;
            }
            min = float.MaxValue;
            max = float.MinValue;
            double sum = 0.0;
            for (int r = 0; r < h; r++)
            {
                for (int c = 0; c < w; c++)
                {
                    float v = heights[r, c];
                    if (v < min) min = v;
                    if (v > max) max = v;
                    sum += v;
                }
            }
            avg = (float)(sum / (w * h));
        }

        static Texture2D ResolveOptionalTexture2DArg(JsonElement el, string paramName)
        {
            if (el.ValueKind == JsonValueKind.Null) return null;
            if (el.ValueKind == JsonValueKind.String)
            {
                string s = el.GetString();
                if (string.IsNullOrWhiteSpace(s)) return null;
                var obj = ResolveObjectReferenceValue(el, paramName);
                if (obj == null)
                    throw new McpError("not_found", $"Texture2D '{s}' for '{paramName}' was not found.");
                if (obj is Texture2D tex) return tex;
                throw new McpError("type_mismatch", $"'{paramName}' must resolve to a Texture2D, got {obj.GetType().Name}.");
            }
            throw new McpError("type_mismatch", $"'{paramName}' must be a Texture2D asset path/GUID string or null.");
        }

        static ParsedSplatPaintOp ParseSplatPaintOp(JsonElement el, int layerCount, int alphaW, int alphaH, string label)
        {
            float[] explicitWeights = null;
            int layerIndex = GetInt(el, "layerIndex") ?? 0;
            float weight = GetFloat(el, "weight") ?? 1f;

            if (TryProp(el, "weights", out var weightsEl) && weightsEl.ValueKind != JsonValueKind.Null)
            {
                if (weightsEl.ValueKind != JsonValueKind.Array)
                    throw new McpError("type_mismatch", $"'{label}.weights' must be an array of {layerCount} non-negative numbers.");
                int len = weightsEl.GetArrayLength();
                if (len != layerCount)
                    throw new McpError("invalid_argument", $"'{label}.weights' length ({len}) must match layer count ({layerCount}).");
                explicitWeights = new float[len];
                float sum = 0f;
                for (int i = 0; i < len; i++)
                {
                    float w = ReadFloat(weightsEl[i], $"{label}.weights[{i}]");
                    if (w < 0f) throw new McpError("invalid_argument", $"'{label}.weights[{i}]' must be >= 0.");
                    explicitWeights[i] = w;
                    sum += w;
                }
                if (sum <= 1e-6f)
                    throw new McpError("invalid_argument", $"'{label}.weights' sum must be > 0.");
                for (int i = 0; i < len; i++) explicitWeights[i] /= sum;
            }
            else
            {
                if (layerIndex < 0 || layerIndex >= layerCount)
                    throw new McpError("invalid_argument", $"'{label}.layerIndex' ({layerIndex}) out of range [0, {layerCount - 1}].");
                if (weight < 0f || weight > 1f)
                    throw new McpError("invalid_argument", $"'{label}.weight' must be in [0, 1], got {weight}.");
            }

            Vector2? centerNorm = GetVector2(el, "center");
            float? radiusNorm = GetFloat(el, "radius");
            string falloff = GetString(el, "falloff", "smooth").ToLowerInvariant();
            if (falloff != "smooth" && falloff != "linear" && falloff != "hard")
                throw new McpError("invalid_argument", $"Unknown falloff '{falloff}' in '{label}'.");
            if (radiusNorm.HasValue && radiusNorm.Value <= 0f)
                throw new McpError("invalid_argument", $"'{label}.radius' must be > 0.");

            int x = GetInt(el, "x") ?? 0;
            int y = GetInt(el, "y") ?? 0;
            int width = GetInt(el, "width") ?? (alphaW - x);
            int height = GetInt(el, "height") ?? (alphaH - y);
            if (x < 0 || x >= alphaW || y < 0 || y >= alphaH || width < 1 || x + width > alphaW || height < 1 || y + height > alphaH)
                throw new McpError("invalid_argument", $"Paint region ({x},{y},{width},{height}) out of alphamap bounds ({alphaW}x{alphaH}).");

            return new ParsedSplatPaintOp
            {
                LayerIndex = layerIndex,
                X = x,
                Y = y,
                Width = width,
                Height = height,
                Weight = weight,
                ExplicitWeights = explicitWeights,
                CenterNorm = centerNorm,
                RadiusNorm = radiusNorm,
                Falloff = falloff,
            };
        }

        static void ApplySplatPaintOp(float[,,] map, int alphaW, int alphaH, int layerCount, ParsedSplatPaintOp op)
        {
            bool useBrush = op.CenterNorm.HasValue || op.RadiusNorm.HasValue;
            float cx = (op.CenterNorm?.x ?? 0.5f) * (alphaW - 1);
            float cy = (op.CenterNorm?.y ?? 0.5f) * (alphaH - 1);
            float rPx = (op.RadiusNorm ?? 0.25f) * Math.Max(1, alphaW - 1);

            int x0 = op.X, y0 = op.Y, x1 = op.X + op.Width, y1 = op.Y + op.Height;
            for (int y = y0; y < y1; y++)
            {
                for (int x = x0; x < x1; x++)
                {
                    float factor = 1f;
                    if (useBrush)
                    {
                        float dx = (x - cx) / MathF.Max(1e-6f, rPx);
                        float dy = (y - cy) / MathF.Max(1e-6f, rPx);
                        float dist = MathF.Sqrt(dx * dx + dy * dy);
                        if (dist > 1f) continue;
                        factor = EvaluateFalloff(dist, op.Falloff);
                    }

                    if (op.ExplicitWeights != null)
                    {
                        float sum = 0f;
                        for (int l = 0; l < layerCount; l++)
                        {
                            float v = Mathf.Lerp(map[y, x, l], op.ExplicitWeights[l], factor);
                            map[y, x, l] = v;
                            sum += v;
                        }
                        if (sum > 1e-6f)
                            for (int l = 0; l < layerCount; l++) map[y, x, l] /= sum;
                    }
                    else
                    {
                        float targetW = Mathf.Clamp01(Mathf.Lerp(map[y, x, op.LayerIndex], op.Weight, factor));
                        float remaining = 1f - targetW;
                        float otherSum = 0f;
                        for (int l = 0; l < layerCount; l++)
                            if (l != op.LayerIndex) otherSum += map[y, x, l];

                        map[y, x, op.LayerIndex] = targetW;
                        if (layerCount > 1)
                        {
                            if (otherSum > 1e-6f)
                            {
                                float scale = remaining / otherSum;
                                for (int l = 0; l < layerCount; l++)
                                    if (l != op.LayerIndex) map[y, x, l] *= scale;
                            }
                            else
                            {
                                float even = remaining / (layerCount - 1);
                                for (int l = 0; l < layerCount; l++)
                                    if (l != op.LayerIndex) map[y, x, l] = even;
                            }
                        }
                        else
                        {
                            map[y, x, 0] = 1f;
                        }
                    }
                }
            }
        }

        static string TryGetAssetPathForObject(Object obj)
        {
            if (obj == null) return "";
            try { return AssetDatabase.GetAssetPath(obj) ?? ""; }
            catch { return ""; }
        }

        static string PersistTerrainLayerAsset(TerrainLayer layer, string assetPath)
        {
            string fullPath = ResolveProjectFullPath(assetPath);
            string dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var sb = new StringBuilder(512);
            sb.Append("%YAML 1.1\n");
            sb.Append("%TAG !u! tag:unity3d.com,2011:\n");
            sb.Append("--- !u!").Append(k_TerrainLayerClassId).Append(" &").Append(k_TerrainLayerMainFileId).Append('\n');
            sb.Append("TerrainLayer:\n");
            sb.Append("  m_ObjectHideFlags: 0\n");
            sb.Append("  m_CorrespondingSourceObject: {fileID: 0}\n");
            sb.Append("  m_PrefabInstance: {fileID: 0}\n");
            sb.Append("  m_PrefabAsset: {fileID: 0}\n");
            sb.Append("  m_Name: ").Append(UnityYamlWriter.Scalar(string.IsNullOrEmpty(layer.name) ? Path.GetFileNameWithoutExtension(assetPath) : layer.name)).Append('\n');
            sb.Append("  m_DiffuseTexture: ").Append(FormatExternalAssetRef(layer.diffuseTexture, 2800000L)).Append('\n');
            sb.Append("  m_NormalMapTexture: ").Append(FormatExternalAssetRef(layer.normalMapTexture, 2800000L)).Append('\n');
            sb.Append("  m_MaskMapTexture: ").Append(FormatExternalAssetRef(layer.maskMapTexture, 2800000L)).Append('\n');
            sb.Append("  m_TileSize: {x: ").Append(FmtFloat(layer.tileSize.x)).Append(", y: ").Append(FmtFloat(layer.tileSize.y)).Append("}\n");
            sb.Append("  m_TileOffset: {x: ").Append(FmtFloat(layer.tileOffset.x)).Append(", y: ").Append(FmtFloat(layer.tileOffset.y)).Append("}\n");
            sb.Append("  m_Specular: {r: ").Append(FmtFloat(layer.specular.r)).Append(", g: ").Append(FmtFloat(layer.specular.g)).Append(", b: ").Append(FmtFloat(layer.specular.b)).Append(", a: ").Append(FmtFloat(layer.specular.a)).Append("}\n");
            sb.Append("  m_Metallic: ").Append(FmtFloat(layer.metallic)).Append('\n');
            sb.Append("  m_Smoothness: ").Append(FmtFloat(layer.smoothness)).Append('\n');
            sb.Append("  m_NormalScale: ").Append(FmtFloat(layer.normalScale)).Append('\n');
            sb.Append("  m_DiffuseRemapMin: {x: ").Append(FmtFloat(layer.diffuseRemapMin.x)).Append(", y: ").Append(FmtFloat(layer.diffuseRemapMin.y)).Append(", z: ").Append(FmtFloat(layer.diffuseRemapMin.z)).Append(", w: ").Append(FmtFloat(layer.diffuseRemapMin.w)).Append("}\n");
            sb.Append("  m_DiffuseRemapMax: {x: ").Append(FmtFloat(layer.diffuseRemapMax.x)).Append(", y: ").Append(FmtFloat(layer.diffuseRemapMax.y)).Append(", z: ").Append(FmtFloat(layer.diffuseRemapMax.z)).Append(", w: ").Append(FmtFloat(layer.diffuseRemapMax.w)).Append("}\n");
            sb.Append("  m_MaskMapRemapMin: {x: ").Append(FmtFloat(layer.maskMapRemapMin.x)).Append(", y: ").Append(FmtFloat(layer.maskMapRemapMin.y)).Append(", z: ").Append(FmtFloat(layer.maskMapRemapMin.z)).Append(", w: ").Append(FmtFloat(layer.maskMapRemapMin.w)).Append("}\n");
            sb.Append("  m_MaskMapRemapMax: {x: ").Append(FmtFloat(layer.maskMapRemapMax.x)).Append(", y: ").Append(FmtFloat(layer.maskMapRemapMax.y)).Append(", z: ").Append(FmtFloat(layer.maskMapRemapMax.z)).Append(", w: ").Append(FmtFloat(layer.maskMapRemapMax.w)).Append("}\n");
            sb.Append("  m_SmoothnessSource: ").Append((int)layer.smoothnessSource).Append('\n');

            File.WriteAllText(fullPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return EnsureNativeFormatMetaAndImport(assetPath, fullPath, k_TerrainLayerMainFileId);
        }

        static string PersistTerrainDataAsset(TerrainData td, string assetPath)
        {
            string fullPath = ResolveProjectFullPath(assetPath);
            string dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            string yaml = FormatTerrainDataYaml(td, Path.GetFileNameWithoutExtension(assetPath));
            File.WriteAllText(fullPath, yaml, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return EnsureNativeFormatMetaAndImport(assetPath, fullPath, k_TerrainDataMainFileId);
        }

        static string FormatTerrainDataYaml(TerrainData td, string fallbackName)
        {
            var sb = new StringBuilder(65536);
            sb.Append("%YAML 1.1\n");
            sb.Append("%TAG !u! tag:unity3d.com,2011:\n");
            sb.Append("--- !u!").Append(k_TerrainDataClassId).Append(" &").Append(k_TerrainDataMainFileId).Append('\n');
            sb.Append("TerrainData:\n");
            sb.Append("  m_ObjectHideFlags: 0\n");
            sb.Append("  m_CorrespondingSourceObject: {fileID: 0}\n");
            sb.Append("  m_PrefabInstance: {fileID: 0}\n");
            sb.Append("  m_PrefabAsset: {fileID: 0}\n");
            sb.Append("  m_Name: ").Append(UnityYamlWriter.Scalar(string.IsNullOrEmpty(td.name) ? fallbackName : td.name)).Append('\n');

            // m_Heightmap
            int res = td.heightmapResolution;
            ushort[] raw = td.RawHeights;
            Vector3 scale = td.heightmapScale;
            sb.Append("  m_Heightmap:\n");
            sb.Append("    serializedVersion: 5\n");
            if (raw == null || raw.Length == 0)
            {
                sb.Append("    m_Heights: []\n");
            }
            else
            {
                sb.Append("    m_Heights:\n");
                for (int i = 0; i < raw.Length; i++)
                    sb.Append("    - ").Append(raw[i]).Append('\n');
            }
            sb.Append("    m_Holes: \n");
            sb.Append("    m_HolesLOD: \n");
            sb.Append("    m_EnableHolesTextureCompression: ").Append(td.enableHolesTextureCompression ? '1' : '0').Append('\n');
            sb.Append("    m_Resolution: ").Append(res).Append('\n');
            sb.Append("    m_Scale: {x: ").Append(FmtFloat(scale.x)).Append(", y: ").Append(FmtFloat(scale.y)).Append(", z: ").Append(FmtFloat(scale.z)).Append("}\n");

            // m_DetailDatabase
            sb.Append("  m_DetailDatabase:\n");
            sb.Append("    m_Patches: []\n");
            sb.Append("    m_DetailPrototypes: []\n");
            sb.Append("    m_PatchCount: 0\n");
            sb.Append("    m_PatchSamples: ").Append(td.detailResolutionPerPatch > 0 ? td.detailResolutionPerPatch : 32).Append('\n');
            sb.Append("    m_RandomRotations: []\n");
            sb.Append("    WavingGrassTint: {r: ").Append(FmtFloat(td.wavingGrassTint.r)).Append(", g: ").Append(FmtFloat(td.wavingGrassTint.g)).Append(", b: ").Append(FmtFloat(td.wavingGrassTint.b)).Append(", a: ").Append(FmtFloat(td.wavingGrassTint.a)).Append("}\n");
            sb.Append("    m_WavingGrassStrength: ").Append(FmtFloat(td.wavingGrassStrength)).Append('\n');
            sb.Append("    m_WavingGrassAmount: ").Append(FmtFloat(td.wavingGrassAmount)).Append('\n');
            sb.Append("    m_WavingGrassSpeed: ").Append(FmtFloat(td.wavingGrassSpeed)).Append('\n');
            sb.Append("    m_TreeInstances: []\n");
            sb.Append("    m_TreePrototypes: []\n");
            sb.Append("    m_PreloadTextureAtlasData: []\n");
            sb.Append("    m_DetailScatterMode: ").Append((int)td.detailScatterMode).Append('\n');

            // m_SplatDatabase
            var layers = td.Layers ?? Array.Empty<TerrainLayer>();
            var alphaTextures = td.alphamapTextures ?? Array.Empty<Texture2D>();
            sb.Append("  m_SplatDatabase:\n");
            sb.Append("    serializedVersion: 2\n");
            if (layers.Length == 0)
            {
                sb.Append("    m_TerrainLayers: []\n");
            }
            else
            {
                sb.Append("    m_TerrainLayers:\n");
                for (int i = 0; i < layers.Length; i++)
                    sb.Append("    - ").Append(FormatExternalAssetRef(layers[i], k_TerrainLayerMainFileId)).Append('\n');
            }

            var embeddedAlphaIds = new List<(Texture2D Tex, long FileId)>();
            if (alphaTextures.Length == 0)
            {
                sb.Append("    m_AlphaTextures: []\n");
            }
            else
            {
                sb.Append("    m_AlphaTextures:\n");
                for (int i = 0; i < alphaTextures.Length; i++)
                {
                    var tex = alphaTextures[i];
                    if (tex == null)
                    {
                        sb.Append("    - {fileID: 0}\n");
                    }
                    else
                    {
                        long fileId = k_TerrainAlphaTextureBaseFileId + i;
                        embeddedAlphaIds.Add((tex, fileId));
                        sb.Append("    - {fileID: ").Append(fileId).Append("}\n");
                    }
                }
            }
            sb.Append("    m_AlphamapResolution: ").Append(td.alphamapResolution).Append('\n');
            sb.Append("    m_BaseMapResolution: ").Append(td.baseMapResolution).Append('\n');
            sb.Append("    m_ColorSpace: 0\n");
            sb.Append("    m_MaterialRequiresMetallic: 0\n");
            sb.Append("    m_MaterialRequiresSmoothness: 0\n");

            // Embedded SplatAlpha Texture2D sub-asset documents
            if (embeddedAlphaIds.Count > 0)
            {
                var ids = new Dictionary<Object, long>();
                foreach (var (tex, fid) in embeddedAlphaIds)
                    ids[tex] = fid;
                var writer = new UnityYamlWriter.Writer(sb, ids);
                foreach (var (tex, fid) in embeddedAlphaIds)
                {
                    sb.Append("--- !u!28 &").Append(fid).Append('\n');
                    sb.Append("Texture2D:\n");
                    writer.Texture2DBody(tex);
                }
            }

            return sb.ToString();
        }

        static string FormatExternalAssetRef(Object asset, long defaultFileId)
        {
            if (asset == null) return "{fileID: 0}";
            string path = GetTrackedOrDbAssetPath(asset);
            int defaultType = IsImportedExternalAsset(asset, path) ? 3 : 2;
            if (AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset, out string guid, out long localId)
                && !string.IsNullOrEmpty(guid))
            {
                long fid = localId != 0 ? localId : defaultFileId;
                int refType = guid.StartsWith("0000000000000000", StringComparison.Ordinal) ? 0 : defaultType;
                return $"{{fileID: {fid}, guid: {guid}, type: {refType}}}";
            }
            if (!string.IsNullOrEmpty(path))
            {
                string diskGuid = ResolveAssetGuidOrDiskMeta(path);
                if (!string.IsNullOrEmpty(diskGuid))
                    return $"{{fileID: {defaultFileId}, guid: {diskGuid}, type: {defaultType}}}";
            }
            return "{fileID: 0}";
        }

        static bool IsImportedExternalAsset(Object asset, string path)
        {
            if (asset is Texture || asset is Sprite || asset is AudioClip) return true;
            if (string.IsNullOrEmpty(path)) return false;
            string ext = (Path.GetExtension(path) ?? "").ToLowerInvariant();
            return ext is ".png" or ".jpg" or ".jpeg" or ".tga" or ".psd" or ".exr" or ".hdr" or ".tif" or ".tiff" or ".bmp" or ".gif" or ".webp" or ".fbx" or ".obj" or ".prefab";
        }

        static string EnsureNativeFormatMetaAndImport(string assetPath, string fullPath, long mainObjectFileId)
        {
            string metaPath = fullPath + ".meta";
            string guid = null;
            if (File.Exists(metaPath))
            {
                foreach (var line in File.ReadLines(metaPath))
                {
                    if (line.StartsWith("guid:", StringComparison.Ordinal))
                    {
                        guid = line.Substring(5).Trim();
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
                metaSb.Append("  mainObjectFileID: ").Append(mainObjectFileId).Append('\n');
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
    }
}

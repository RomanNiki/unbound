using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using UnityEditor;
using UnityEngine;
using UnityEngine.Tilemaps;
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
        // ── Section 14: 2D Sprite Slicing & Tilemap Authoring ─────────────────────────────────

        internal static void SplitAssetAndSubAssetSpec(string raw, out string assetPath, out string subAssetName)
        {
            string normalized = (raw ?? "").Replace('\\', '/');
            assetPath = normalized;
            subAssetName = null;
            int colon = normalized.LastIndexOf(':');
            // Avoid splitting Windows drive letters (e.g., C:/) and only split when the prefix has a file extension.
            if (colon > 1 && colon < normalized.Length - 1)
            {
                string prefix = normalized.Substring(0, colon);
                if (Path.HasExtension(prefix))
                {
                    assetPath = prefix;
                    subAssetName = normalized.Substring(colon + 1);
                }
            }
        }

        internal static Sprite ResolveSpriteAsset(string spriteSpec, string paramName)
        {
            if (string.IsNullOrWhiteSpace(spriteSpec))
                throw new McpError("invalid_argument", $"Parameter '{paramName}' must not be empty.");

            SplitAssetAndSubAssetSpec(spriteSpec, out string assetPath, out string subName);
            if (!AssetDatabase.AssetPathExists(assetPath))
                throw new McpError("not_found", $"Sprite asset '{assetPath}' does not exist for '{paramName}'.");

            var all = AssetDatabase.LoadAllAssetsAtPath(assetPath);
            var sprites = new List<Sprite>();
            foreach (var obj in all)
                if (obj is Sprite sp && !sp.m_Destroyed) sprites.Add(sp);

            if (sprites.Count == 0)
            {
                var direct = AssetDatabase.LoadAssetAtPath<Sprite>(assetPath);
                if (direct != null && !direct.m_Destroyed) sprites.Add(direct);
            }

            if (sprites.Count == 0)
            {
                throw new McpError(
                    "not_found",
                    $"No Sprite sub-assets found at '{assetPath}' for '{paramName}'. Call 'sprite_slice_set' on the texture first.");
            }

            if (!string.IsNullOrEmpty(subName))
            {
                var exact = sprites.FirstOrDefault(s => string.Equals(s.name, subName, StringComparison.Ordinal));
                if (exact != null) return exact;
                var ci = sprites.FirstOrDefault(s => string.Equals(s.name, subName, StringComparison.OrdinalIgnoreCase));
                if (ci != null) return ci;
                string available = string.Join(", ", sprites.Take(12).Select(s => s.name));
                throw new McpError(
                    "not_found",
                    $"Sprite sub-asset '{subName}' was not found in '{assetPath}'. Available sprites: {available}.");
            }

            return sprites[0];
        }

        static Rect ParseRectArg(JsonElement el, string label)
        {
            if (el.ValueKind == JsonValueKind.Array && el.GetArrayLength() == 4)
            {
                return new Rect(
                    ReadFloat(el[0], label),
                    ReadFloat(el[1], label),
                    ReadFloat(el[2], label),
                    ReadFloat(el[3], label));
            }
            if (el.ValueKind == JsonValueKind.Object)
            {
                if (!TryProp(el, "x", out var xEl) || !TryProp(el, "y", out var yEl)
                    || !TryProp(el, "width", out var wEl) || !TryProp(el, "height", out var hEl))
                    throw new McpError("invalid_argument", $"'{label}' requires x, y, width, and height.");
                return new Rect(ReadFloat(xEl, label), ReadFloat(yEl, label), ReadFloat(wEl, label), ReadFloat(hEl, label));
            }
            throw new McpError("type_mismatch", $"'{label}' must be [x, y, width, height] or {{x, y, width, height}}.");
        }

        static Vector3Int ParseCellPos(JsonElement el, string label)
        {
            if (el.ValueKind == JsonValueKind.Array)
            {
                int len = el.GetArrayLength();
                if (len == 2) return new Vector3Int(ReadInt(el[0], label), ReadInt(el[1], label), 0);
                if (len == 3) return new Vector3Int(ReadInt(el[0], label), ReadInt(el[1], label), ReadInt(el[2], label));
                throw new McpError("type_mismatch", $"'{label}' array must have 2 or 3 integers.");
            }
            if (el.ValueKind == JsonValueKind.Object)
            {
                int? x = GetInt(el, "x");
                int? y = GetInt(el, "y");
                if (!x.HasValue || !y.HasValue)
                    throw new McpError("invalid_argument", $"'{label}' object requires integer 'x' and 'y'.");
                return new Vector3Int(x.Value, y.Value, GetInt(el, "z") ?? 0);
            }
            throw new McpError("type_mismatch", $"'{label}' must be [x, y], [x, y, z], or {{x, y, z?}}.");
        }

        static JsonNode HandleSpriteSliceSet(JsonElement args)
        {
            RequireEditMode("sprite_slice_set");
            string path = ValidateProjectAssetPath(RequireString(args, "path"));

            bool hasGrid = TryProp(args, "grid", out var gridEl) && gridEl.ValueKind != JsonValueKind.Null;
            bool hasSprites = TryProp(args, "sprites", out var spritesEl) && spritesEl.ValueKind != JsonValueKind.Null;
            if (hasGrid && hasSprites)
                throw new McpError("invalid_argument", "Specify either 'grid' or 'sprites', not both.");

            string modeStr = GetString(args, "mode");
            SpriteImportMode targetMode;
            if (!string.IsNullOrEmpty(modeStr))
            {
                if (string.Equals(modeStr, "Single", StringComparison.OrdinalIgnoreCase))
                    targetMode = SpriteImportMode.Single;
                else if (string.Equals(modeStr, "Multiple", StringComparison.OrdinalIgnoreCase))
                    targetMode = SpriteImportMode.Multiple;
                else
                    throw new McpError("invalid_argument", $"Parameter 'mode' must be 'Single' or 'Multiple', got '{modeStr}'.");
            }
            else
            {
                targetMode = (hasGrid || hasSprites) ? SpriteImportMode.Multiple : SpriteImportMode.Single;
            }

            if (targetMode == SpriteImportMode.Single && (hasGrid || hasSprites))
                throw new McpError("invalid_argument", "'grid' and 'sprites' require mode 'Multiple'.");
            if (targetMode == SpriteImportMode.Multiple && !hasGrid && !hasSprites)
                throw new McpError("invalid_argument", "Multiple sprite mode requires either 'grid' or 'sprites'.");

            if (!Compat.AssetDbTextureRestMeasured && targetMode == SpriteImportMode.Multiple)
            {
                throw new McpError(
                    "unsupported_release",
                    "Multiple sprite sheet slicing is only supported on measured Unity 6000.0 releases.");
            }

            if (!AssetDatabase.AssetPathExists(path))
                throw new McpError("not_found", $"Texture asset '{path}' does not exist.");

            var importer = AssetImporter.GetAtPath(path) as TextureImporter;
            if (importer == null)
                throw new McpError("type_mismatch", $"Asset '{path}' does not use a TextureImporter.");

            if (!Compat.AssetDbTextureRestMeasured && importer.spriteImportMode == SpriteImportMode.Multiple)
            {
                throw new McpError(
                    "unsupported_release",
                    "Multiple sprite sheet slicing is only supported on measured Unity 6000.0 releases.");
            }

            float? pixelsPerUnit = GetFloat(args, "pixelsPerUnit");
            if (pixelsPerUnit.HasValue && pixelsPerUnit.Value <= 0f)
                throw new McpError("invalid_argument", "Parameter 'pixelsPerUnit' must be > 0.");

            FilterMode? filterMode = null;
            if (TryProp(args, "filterMode", out var fmEl) && fmEl.ValueKind != JsonValueKind.Null)
                filterMode = ParseEnumArg<FilterMode>(fmEl, "filterMode");

            Vector2? defaultPivot = GetVector2(args, "pivot");
            Vector4? defaultBorder = GetVector4(args, "border");

            // Read source texture dimensions.
            int texWidth = 0;
            int texHeight = 0;
            try { importer.GetSourceTextureWidthAndHeight(out texWidth, out texHeight); }
            catch { /* fall back to loaded Texture2D below */ }
            if (texWidth <= 0 || texHeight <= 0)
            {
                var tex = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
                if (tex != null)
                {
                    texWidth = tex.width;
                    texHeight = tex.height;
                }
            }

            SpriteMetaData[] slices = null;
            if (targetMode == SpriteImportMode.Multiple)
            {
                if (hasGrid)
                {
                    if (gridEl.ValueKind != JsonValueKind.Object)
                        throw new McpError("type_mismatch", "Parameter 'grid' must be an object.");
                    int cellW = GetInt(gridEl, "cellWidth") ?? 0;
                    int cellH = GetInt(gridEl, "cellHeight") ?? 0;
                    if (cellW <= 0 || cellH <= 0)
                        throw new McpError("invalid_argument", "'grid.cellWidth' and 'grid.cellHeight' must be positive integers.");
                    int offsetX = GetInt(gridEl, "offsetX") ?? 0;
                    int offsetY = GetInt(gridEl, "offsetY") ?? 0;
                    int paddingX = GetInt(gridEl, "paddingX") ?? 0;
                    int paddingY = GetInt(gridEl, "paddingY") ?? 0;
                    if (offsetX < 0 || offsetY < 0 || paddingX < 0 || paddingY < 0)
                        throw new McpError("invalid_argument", "Grid offsets and paddings must be >= 0.");
                    if (texWidth <= 0 || texHeight <= 0)
                        throw new McpError("invalid_operation", $"Could not determine texture dimensions for '{path}'.");

                    string prefix = GetString(gridEl, "namePrefix");
                    if (string.IsNullOrEmpty(prefix))
                        prefix = Path.GetFileNameWithoutExtension(path);
                    Vector2 gridPivot = GetVector2(gridEl, "pivot") ?? defaultPivot ?? new Vector2(0.5f, 0.5f);
                    bool skipEmpty = GetBool(gridEl, "skipEmpty") ?? false;

                    Color32[] pixels = null;
                    int pixelW = texWidth;
                    int pixelH = texHeight;
                    if (skipEmpty)
                    {
                        var tex = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
                        if (tex != null && tex.isReadable && tex.width == texWidth && tex.height == texHeight)
                        {
                            pixels = tex.GetPixels32();
                            pixelW = tex.width;
                            pixelH = tex.height;
                        }
                        else
                        {
                            string fullFile = Path.Combine(ProjectInfo.ProjectPath, path);
                            if (File.Exists(fullFile))
                            {
                                var tempTex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                                try
                                {
                                    if (ImageConversion.LoadImage(tempTex, File.ReadAllBytes(fullFile), markNonReadable: false))
                                    {
                                        pixels = tempTex.GetPixels32();
                                        pixelW = tempTex.width;
                                        pixelH = tempTex.height;
                                    }
                                }
                                finally
                                {
                                    Object.DestroyImmediate(tempTex);
                                }
                            }
                        }
                    }

                    var generated = new List<SpriteMetaData>();
                    int stepX = cellW + paddingX;
                    int stepY = cellH + paddingY;
                    int idx = 0;
                    string prefixFormat = prefix.EndsWith("_", StringComparison.Ordinal) ? prefix : prefix + "_";
                    // Unity slices Grid By Cell Size top-to-bottom, left-to-right (Y=0 is bottom in Unity Texture2D).
                    for (int y = texHeight - offsetY - cellH; y >= 0; y -= stepY)
                    {
                        for (int x = offsetX; x + cellW <= texWidth; x += stepX)
                        {
                            if (skipEmpty && pixels != null && IsRectTransparent(pixels, pixelW, pixelH, x, y, cellW, cellH))
                                continue;
                            generated.Add(new SpriteMetaData
                            {
                                name = $"{prefixFormat}{idx}",
                                rect = new Rect(x, y, cellW, cellH),
                                alignment = PivotToAlignment(gridPivot),
                                pivot = gridPivot,
                                border = defaultBorder ?? Vector4.zero,
                            });
                            idx++;
                        }
                    }

                    if (generated.Count == 0)
                        throw new McpError("invalid_argument", $"Grid ({cellW}x{cellH}) produced 0 slices for texture '{path}' ({texWidth}x{texHeight}).");
                    slices = generated.ToArray();
                }
                else
                {
                    if (spritesEl.ValueKind != JsonValueKind.Array || spritesEl.GetArrayLength() == 0)
                        throw new McpError("invalid_argument", "Parameter 'sprites' must be a non-empty array.");
                    int count = spritesEl.GetArrayLength();
                    slices = new SpriteMetaData[count];
                    var seenNames = new HashSet<string>(StringComparer.Ordinal);
                    for (int i = 0; i < count; i++)
                    {
                        var item = spritesEl[i];
                        if (item.ValueKind != JsonValueKind.Object)
                            throw new McpError("invalid_argument", $"Sprite entry at index {i} must be an object.");
                        string spName = RequireString(item, "name");
                        if (!seenNames.Add(spName))
                            throw new McpError("invalid_argument", $"Duplicate sprite name '{spName}' in 'sprites'.");
                        if (!TryProp(item, "rect", out var rectEl))
                            throw new McpError("invalid_argument", $"Sprite '{spName}' is missing required 'rect'.");
                        var rect = ParseRectArg(rectEl, $"sprites[{i}].rect");
                        if (rect.width <= 0f || rect.height <= 0f)
                            throw new McpError("invalid_argument", $"Sprite '{spName}' rect width and height must be > 0.");
                        if (texWidth > 0 && texHeight > 0
                            && (rect.x < 0f || rect.y < 0f || rect.x + rect.width > texWidth + 0.01f || rect.y + rect.height > texHeight + 0.01f))
                        {
                            throw new McpError(
                                "invalid_argument",
                                $"Sprite '{spName}' rect ({rect.x}, {rect.y}, {rect.width}, {rect.height}) exceeds texture bounds ({texWidth}x{texHeight}).");
                        }
                        Vector2 piv = GetVector2(item, "pivot") ?? defaultPivot ?? new Vector2(0.5f, 0.5f);
                        Vector4 bor = GetVector4(item, "border") ?? defaultBorder ?? Vector4.zero;
                        int? explicitAlign = GetInt(item, "alignment");
                        if (explicitAlign.HasValue && (explicitAlign.Value < 0 || explicitAlign.Value > 9))
                            throw new McpError("invalid_argument", $"Sprite '{spName}' alignment {explicitAlign.Value} must be between 0 and 9.");
                        int align = explicitAlign ?? PivotToAlignment(piv);
                        slices[i] = new SpriteMetaData
                        {
                            name = spName,
                            rect = rect,
                            alignment = align,
                            pivot = piv,
                            border = bor,
                        };
                    }
                }
            }

            // Apply importer settings and reimport.
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = targetMode;
            if (pixelsPerUnit.HasValue) importer.spritePixelsPerUnit = pixelsPerUnit.Value;
            if (filterMode.HasValue) importer.filterMode = filterMode.Value;

            if (targetMode == SpriteImportMode.Multiple)
            {
#pragma warning disable CS0618
                importer.spritesheet = slices;
#pragma warning restore CS0618
            }
            else
            {
                if (defaultPivot.HasValue) importer.spritePivot = defaultPivot.Value;
                if (defaultBorder.HasValue) importer.spriteBorder = defaultBorder.Value;
                if (Compat.AssetDbTextureRestMeasured)
                {
#pragma warning disable CS0618
                    if (importer.spritesheet != null && importer.spritesheet.Length > 0)
                        importer.spritesheet = Array.Empty<SpriteMetaData>();
#pragma warning restore CS0618
                }
            }

            importer.SaveAndReimport();

            // Force reload of sub-assets so newly sliced sprites are immediately returned and addressable,
            // preserving the declared slice order instead of internal file ID order.
            var loadedSprites = AssetDatabase.LoadAllAssetsAtPath(path)
                .OfType<Sprite>()
                .Where(s => s != null && !s.m_Destroyed)
                .ToList();

            if (targetMode == SpriteImportMode.Multiple && slices != null && slices.Length > 0)
            {
                var orderIndex = new Dictionary<string, int>(slices.Length, StringComparer.Ordinal);
                for (int i = 0; i < slices.Length; i++)
                    if (!string.IsNullOrEmpty(slices[i].name) && !orderIndex.ContainsKey(slices[i].name))
                        orderIndex[slices[i].name] = i;
                loadedSprites.Sort((a, b) =>
                {
                    int ia = a?.name != null && orderIndex.TryGetValue(a.name, out int va) ? va : int.MaxValue;
                    int ib = b?.name != null && orderIndex.TryGetValue(b.name, out int vb) ? vb : int.MaxValue;
                    int cmp = ia.CompareTo(ib);
                    return cmp != 0 ? cmp : string.Compare(a?.name, b?.name, StringComparison.Ordinal);
                });
            }

            var spritesArr = new JsonArray();
            foreach (var sp in loadedSprites)
            {
                var r = sp.rect;
                Vector2 normPivot = r.width > 0f && r.height > 0f
                    ? new Vector2(sp.pivot.x / r.width, sp.pivot.y / r.height)
                    : new Vector2(0.5f, 0.5f);
                spritesArr.Add(new JsonObject
                {
                    ["name"] = sp.name ?? "",
                    ["rect"] = ToJson(r),
                    ["pivot"] = ToJson(normPivot),
                    ["border"] = ToJson(sp.border),
                    ["pixelsPerUnit"] = SafeFiniteFloat(sp.pixelsPerUnit),
                });
            }

            return new JsonObject
            {
                ["path"] = path,
                ["guid"] = AssetDatabase.AssetPathToGUID(path),
                ["mode"] = targetMode.ToString(),
                ["pixelsPerUnit"] = SafeFiniteFloat(importer.spritePixelsPerUnit),
                ["filterMode"] = importer.filterMode.ToString(),
                ["textureWidth"] = texWidth,
                ["textureHeight"] = texHeight,
                ["spriteCount"] = loadedSprites.Count,
                ["sprites"] = spritesArr,
            };
        }

        static bool IsRectTransparent(Color32[] pixels, int texW, int texH, int rx, int ry, int rw, int rh)
        {
            int xEnd = Math.Min(texW, rx + rw);
            int yEnd = Math.Min(texH, ry + rh);
            for (int y = Math.Max(0, ry); y < yEnd; y++)
            {
                int row = y * texW;
                for (int x = Math.Max(0, rx); x < xEnd; x++)
                    if (pixels[row + x].a > 0) return false;
            }
            return true;
        }

        static int PivotToAlignment(Vector2 p)
        {
            const float eps = 1e-4f;
            bool Is(float a, float b) => MathF.Abs(a - b) < eps;
            if (Is(p.x, 0.5f) && Is(p.y, 0.5f)) return 0; // Center
            if (Is(p.x, 0f) && Is(p.y, 1f)) return 1;     // TopLeft
            if (Is(p.x, 0.5f) && Is(p.y, 1f)) return 2;   // TopCenter
            if (Is(p.x, 1f) && Is(p.y, 1f)) return 3;     // TopRight
            if (Is(p.x, 0f) && Is(p.y, 0.5f)) return 4;   // LeftCenter
            if (Is(p.x, 1f) && Is(p.y, 0.5f)) return 5;   // RightCenter
            if (Is(p.x, 0f) && Is(p.y, 0f)) return 6;     // BottomLeft
            if (Is(p.x, 0.5f) && Is(p.y, 0f)) return 7;   // BottomCenter
            if (Is(p.x, 1f) && Is(p.y, 0f)) return 8;     // BottomRight
            return 9;                                     // Custom
        }

        // ── Tilemap Authoring ─────────────────────────────────────────────────────────────────

        static JsonNode HandleTilemapCreate(JsonElement args)
        {
            string tilemapName = GetString(args, "name", "Tilemap");
            if (string.IsNullOrWhiteSpace(tilemapName)) tilemapName = "Tilemap";
            string gridName = GetString(args, "gridName", "Grid");
            if (string.IsNullOrWhiteSpace(gridName)) gridName = "Grid";
            string gridId = GetString(args, "gridId");
            string parentId = GetString(args, "parentId");
            string sceneArg = GetString(args, "scene");

            Grid existingGrid = null;
            if (!string.IsNullOrEmpty(gridId))
            {
                var obj = RequireObject(gridId, "gridId");
                existingGrid = obj as Grid ?? (obj as GameObject)?.GetComponent<Grid>()
                    ?? throw new McpError("type_mismatch", $"Handle '{gridId}' does not have a Grid component.");
            }
            GameObject parentGo = !string.IsNullOrEmpty(parentId) ? RequireGameObject(parentId, "parentId") : null;
            SceneData targetScene = existingGrid != null
                ? SceneRegistry.Get(existingGrid.gameObject.m_Scene)
                : parentGo != null
                    ? SceneRegistry.Get(parentGo.m_Scene)
                    : ResolveScene(sceneArg, requireLoaded: true);

            bool hasCellSize = TryGetVector2Or3(args, "cellSize", out var cellSize);
            bool hasCellGap = TryGetVector2Or3(args, "cellGap", out var cellGap);
            GridLayout.CellLayout? cellLayout = null;
            if (TryProp(args, "cellLayout", out var clEl) && clEl.ValueKind != JsonValueKind.Null)
                cellLayout = ParseEnumArg<GridLayout.CellLayout>(clEl, "cellLayout");
            GridLayout.CellSwizzle? cellSwizzle = null;
            if (TryProp(args, "cellSwizzle", out var csEl) && csEl.ValueKind != JsonValueKind.Null)
                cellSwizzle = ParseEnumArg<GridLayout.CellSwizzle>(csEl, "cellSwizzle");
            bool hasTileAnchor = TryGetVector2Or3(args, "tileAnchor", out var tileAnchor);
            int? sortingOrder = GetInt(args, "sortingOrder");
            string sortingLayerName = GetString(args, "sortingLayerName");
            Color? color = GetColor(args, "color");
            bool addCollider = GetBool(args, "addCollider") ?? false;

            int undoGroup = BeginToolUndo(args, "Create Tilemap");
            GameObject gridGo;
            Grid grid;
            bool createdGrid = false;
            if (existingGrid != null)
            {
                grid = existingGrid;
                gridGo = existingGrid.gameObject;
                if (hasCellSize || hasCellGap || cellLayout.HasValue || cellSwizzle.HasValue)
                    Undo.RecordObject(grid, EffectiveUndoName(args, "Configure Grid"));
            }
            else
            {
                gridGo = new GameObject(gridName, typeof(Grid));
                if (targetScene != null && gridGo.m_Scene != targetScene.Handle)
                    SceneRegistry.MoveToScene(gridGo, targetScene);
                if (parentGo != null)
                    gridGo.transform.SetParent(parentGo.transform, worldPositionStays: false);
                grid = gridGo.GetComponent<Grid>();
                // Unity's 2D Tilemap menu creates Grid with cellSize (1, 1, 0).
                grid.cellSize = new Vector3(1f, 1f, 0f);
                createdGrid = true;
            }

            if (hasCellSize) grid.cellSize = cellSize;
            if (hasCellGap) grid.cellGap = cellGap;
            if (cellLayout.HasValue) grid.cellLayout = cellLayout.Value;
            if (cellSwizzle.HasValue) grid.cellSwizzle = cellSwizzle.Value;

            var tilemapGo = new GameObject(tilemapName, typeof(Tilemap), typeof(TilemapRenderer));
            if (targetScene != null && tilemapGo.m_Scene != targetScene.Handle)
                SceneRegistry.MoveToScene(tilemapGo, targetScene);
            tilemapGo.transform.SetParent(gridGo.transform, worldPositionStays: false);

            var tilemap = tilemapGo.GetComponent<Tilemap>();
            var renderer = tilemapGo.GetComponent<TilemapRenderer>();
            if (hasTileAnchor) tilemap.tileAnchor = tileAnchor;
            if (color.HasValue) tilemap.color = color.Value;
            if (sortingOrder.HasValue) renderer.sortingOrder = sortingOrder.Value;
            if (!string.IsNullOrEmpty(sortingLayerName)) renderer.sortingLayerName = sortingLayerName;

            TilemapCollider2D collider = addCollider ? tilemapGo.AddComponent<TilemapCollider2D>() : null;

            string undoLabel = EffectiveUndoName(args, "Create Tilemap");
            Undo.RegisterCreatedObjectUndo(createdGrid ? gridGo : tilemapGo, undoLabel);
            EndToolUndo(undoGroup);
            MarkObjectSceneDirty(tilemapGo);

            string tilemapHandle = MakeHandle(tilemapGo);
            var result = new JsonObject
            {
                ["id"] = tilemapHandle,
                ["gridId"] = MakeHandle(gridGo),
                ["gridComponentId"] = MakeHandle(grid),
                ["tilemapId"] = tilemapHandle,
                ["tilemapComponentId"] = MakeHandle(tilemap),
                ["rendererId"] = MakeHandle(renderer),
                ["name"] = tilemapGo.name,
                ["path"] = HierarchyPath(tilemapGo.transform),
                ["cellSize"] = ToJson(grid.cellSize),
                ["cellGap"] = ToJson(grid.cellGap),
                ["cellLayout"] = grid.cellLayout.ToString(),
                ["cellSwizzle"] = grid.cellSwizzle.ToString(),
                ["tileAnchor"] = ToJson(tilemap.tileAnchor),
                ["sortingOrder"] = renderer.sortingOrder,
            };
            if (collider != null) result["colliderId"] = MakeHandle(collider);
            return result;
        }

        static Tilemap RequireTilemap(string handle, string paramName = "id")
        {
            var obj = RequireObject(handle, paramName);
            if (obj is Tilemap tm) return tm;
            if (obj is GameObject go && go.GetComponent<Tilemap>() is Tilemap comp) return comp;
            throw new McpError("type_mismatch", $"Handle '{handle}' is not a Tilemap or a GameObject with a Tilemap component.");
        }

        static string SanitizeAssetFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "Tile";
            var chars = name.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                char c = chars[i];
                if (c == '/' || c == '\\' || c == ':' || c == '*' || c == '?' || c == '"' || c == '<' || c == '>' || c == '|')
                    chars[i] = '_';
            }
            return new string(chars).Trim();
        }

        static Tile GetOrCreateTileAssetForSprite(
            Sprite sprite,
            string explicitTileAssetPath,
            Tile.ColliderType colliderType,
            List<string> createdAssets)
        {
            string tilePath;
            bool isExplicit = !string.IsNullOrEmpty(explicitTileAssetPath);
            if (isExplicit)
            {
                tilePath = ValidateProjectAssetPath(explicitTileAssetPath, "tileAssetPath");
                if (!tilePath.EndsWith(".asset", StringComparison.OrdinalIgnoreCase))
                    throw new McpError("invalid_argument", "'tileAssetPath' must end with '.asset'.");
            }
            else
            {
                string spriteAssetPath = AssetDatabase.GetAssetPath(sprite);
                string baseDir = !string.IsNullOrEmpty(spriteAssetPath)
                    ? (Path.GetDirectoryName(spriteAssetPath)?.Replace('\\', '/') ?? "Assets")
                    : "Assets";
                if (!baseDir.StartsWith("Assets", StringComparison.OrdinalIgnoreCase))
                    baseDir = "Assets";
                string tilesDir = baseDir.TrimEnd('/') + "/Tiles";
                string baseName = SanitizeAssetFileName(sprite.name);
                string suffix = colliderType == Tile.ColliderType.Sprite ? "" : $"_{colliderType}";
                tilePath = $"{tilesDir}/{baseName}{suffix}.asset";
            }

            if (AssetDatabase.AssetPathExists(tilePath))
            {
                var existing = AssetDatabase.LoadAssetAtPath<Tile>(tilePath);
                if (existing != null && ReferenceEquals(existing.sprite, sprite) && existing.colliderType == colliderType)
                    return existing;
                if (isExplicit)
                {
                    throw new McpError(
                        "already_exists",
                        $"Asset '{tilePath}' already exists and is not a matching Tile for sprite '{sprite.name}' (colliderType={colliderType}). Pass a different 'tileAssetPath' or reference the existing asset with 'tilePath'.");
                }
                tilePath = AssetDatabase.GenerateUniqueAssetPath(tilePath);
            }

            if (EditorSession.IsPlaying)
            {
                throw new McpError(
                    "invalid_mode",
                    "Creating new persistent Tile assets from 'spritePath' is only allowed in Edit mode. Pass an existing 'tilePath' during Play mode.");
            }

            EnsureParentFolderExists(tilePath);
            var tile = ScriptableObject.CreateInstance<Tile>();
            tile.name = Path.GetFileNameWithoutExtension(tilePath);
            tile.sprite = sprite;
            tile.color = Color.white;
            tile.colliderType = colliderType;
            AssetDatabase.CreateAsset(tile, tilePath);
            AssetDatabase.SaveAssets();
            createdAssets.Add(tilePath);
            return AssetDatabase.LoadAssetAtPath<Tile>(tilePath) ?? tile;
        }

        readonly struct ParsedTileOp
        {
            internal readonly Vector3Int Position;
            internal readonly bool Clear;
            internal readonly TileBase TileAsset;
            internal readonly Sprite SpriteForNewTile;
            internal readonly string TileAssetPath;
            internal readonly Tile.ColliderType ColliderType;
            internal readonly Color? CellColor;
            internal readonly float? RotationZ;
            internal readonly bool FlipX;
            internal readonly bool FlipY;
            internal readonly bool HasTransformOverride;

            internal ParsedTileOp(
                Vector3Int position,
                bool clear,
                TileBase tileAsset,
                Sprite spriteForNewTile,
                string tileAssetPath,
                Tile.ColliderType colliderType,
                Color? cellColor,
                float? rotationZ,
                bool flipX,
                bool flipY,
                bool hasTransformOverride)
            {
                Position = position;
                Clear = clear;
                TileAsset = tileAsset;
                SpriteForNewTile = spriteForNewTile;
                TileAssetPath = tileAssetPath;
                ColliderType = colliderType;
                CellColor = cellColor;
                RotationZ = rotationZ;
                FlipX = flipX;
                FlipY = flipY;
                HasTransformOverride = hasTransformOverride;
            }
        }

        static JsonNode HandleTilemapSetTiles(JsonElement args)
        {
            var tilemap = RequireTilemap(RequireString(args, "id"));
            if (!TryProp(args, "tiles", out var tilesEl) || tilesEl.ValueKind != JsonValueKind.Array)
                throw new McpError("invalid_argument", "Parameter 'tiles' must be an array of tile placement objects.");

            bool clearAll = GetBool(args, "clearAll") ?? false;
            bool compressBounds = GetBool(args, "compressBounds") ?? true;

            int count = tilesEl.GetArrayLength();
            var ops = new List<ParsedTileOp>(count);
            for (int i = 0; i < count; i++)
            {
                var item = tilesEl[i];
                if (item.ValueKind != JsonValueKind.Object)
                    throw new McpError("invalid_argument", $"Tile entry at index {i} must be an object.");
                if (!TryProp(item, "position", out var posEl))
                    throw new McpError("invalid_argument", $"Tile entry at index {i} is missing required 'position'.");

                var pos = ParseCellPos(posEl, $"tiles[{i}].position");
                bool explicitClear = GetBool(item, "clear") ?? false;
                bool hasTilePathProp = TryProp(item, "tilePath", out var tilePathEl);
                string tilePath = hasTilePathProp && tilePathEl.ValueKind == JsonValueKind.String ? tilePathEl.GetString()?.Replace('\\', '/') : null;
                if (hasTilePathProp && tilePathEl.ValueKind != JsonValueKind.Null && tilePathEl.ValueKind != JsonValueKind.String)
                    throw new McpError("type_mismatch", $"tiles[{i}].tilePath must be a string path or null.");
                string spritePath = GetString(item, "spritePath");
                string tileAssetPath = GetString(item, "tileAssetPath");
                if (!string.IsNullOrEmpty(tileAssetPath))
                {
                    tileAssetPath = ValidateProjectAssetPath(tileAssetPath, $"tiles[{i}].tileAssetPath");
                    if (!tileAssetPath.EndsWith(".asset", StringComparison.OrdinalIgnoreCase))
                        throw new McpError("invalid_argument", $"tiles[{i}].tileAssetPath must end with '.asset'.");
                }
                Tile.ColliderType colliderType = Tile.ColliderType.Sprite;
                if (TryProp(item, "colliderType", out var ctEl) && ctEl.ValueKind != JsonValueKind.Null)
                    colliderType = ParseEnumArg<Tile.ColliderType>(ctEl, $"tiles[{i}].colliderType");

                Color? cellColor = GetColor(item, "color");
                float? rotZ = GetFloat(item, "rotationZ");
                bool flipX = GetBool(item, "flipX") ?? false;
                bool flipY = GetBool(item, "flipY") ?? false;
                bool hasTransform = rotZ.HasValue || flipX || flipY;

                if (explicitClear || (string.IsNullOrEmpty(tilePath) && string.IsNullOrEmpty(spritePath)))
                {
                    ops.Add(new ParsedTileOp(pos, clear: true, null, null, null, colliderType, null, null, false, false, false));
                    continue;
                }

                if (!string.IsNullOrEmpty(tilePath) && !string.IsNullOrEmpty(spritePath))
                    throw new McpError("invalid_argument", $"tiles[{i}]: specify either 'tilePath' or 'spritePath', not both.");

                if (!string.IsNullOrEmpty(tilePath))
                {
                    var tileObj = AssetDatabase.LoadAssetAtPath<TileBase>(tilePath);
                    if (tileObj == null)
                        throw new McpError("not_found", $"TileBase asset '{tilePath}' was not found for tiles[{i}].");
                    ops.Add(new ParsedTileOp(pos, clear: false, tileObj, null, null, colliderType, cellColor, rotZ, flipX, flipY, hasTransform));
                }
                else
                {
                    var sprite = ResolveSpriteAsset(spritePath, $"tiles[{i}].spritePath");
                    ops.Add(new ParsedTileOp(pos, clear: false, null, sprite, tileAssetPath, colliderType, cellColor, rotZ, flipX, flipY, hasTransform));
                }
            }

            // Resolve/create any Tile assets up front so asset creation failures never leave partial tilemap mutations.
            var createdTileAssets = new List<string>();
            var spriteTileCache = new Dictionary<(Sprite, string, Tile.ColliderType), Tile>();
            var batchPositions = new Vector3Int[ops.Count];
            var batchTiles = new TileBase[ops.Count];
            int paintedCount = 0;
            int clearedCount = 0;
            for (int i = 0; i < ops.Count; i++)
            {
                var op = ops[i];
                batchPositions[i] = op.Position;
                if (op.Clear)
                {
                    batchTiles[i] = null;
                    clearedCount++;
                    continue;
                }
                TileBase tileToPlace = op.TileAsset;
                if (tileToPlace == null)
                {
                    var cacheKey = (op.SpriteForNewTile, op.TileAssetPath ?? "", op.ColliderType);
                    if (!spriteTileCache.TryGetValue(cacheKey, out var cachedTile))
                    {
                        cachedTile = GetOrCreateTileAssetForSprite(op.SpriteForNewTile, op.TileAssetPath, op.ColliderType, createdTileAssets);
                        spriteTileCache[cacheKey] = cachedTile;
                    }
                    tileToPlace = cachedTile;
                }
                batchTiles[i] = tileToPlace;
                paintedCount++;
            }

            int undoGroup = BeginToolUndo(args, "Paint Tilemap");
            Undo.RecordObject(tilemap, EffectiveUndoName(args, "Paint Tilemap"));

            if (clearAll)
                tilemap.ClearAllTiles();

            if (batchPositions.Length > 0)
                tilemap.SetTiles(batchPositions, batchTiles);

            for (int i = 0; i < ops.Count; i++)
            {
                var op = ops[i];
                if (op.Clear || (!op.CellColor.HasValue && !op.HasTransformOverride))
                    continue;
                var flags = tilemap.GetTileFlags(op.Position);
                if (op.CellColor.HasValue) flags &= ~TileFlags.LockColor;
                if (op.HasTransformOverride) flags &= ~TileFlags.LockTransform;
                tilemap.SetTileFlags(op.Position, flags);
                if (op.CellColor.HasValue)
                    tilemap.SetColor(op.Position, op.CellColor.Value);
                if (op.HasTransformOverride)
                {
                    var rot = Quaternion.Euler(0f, 0f, op.RotationZ ?? 0f);
                    var scale = new Vector3(op.FlipX ? -1f : 1f, op.FlipY ? -1f : 1f, 1f);
                    tilemap.SetTransformMatrix(op.Position, Matrix4x4.TRS(Vector3.zero, rot, scale));
                }
            }

            if (compressBounds)
                tilemap.CompressBounds();

            EndToolUndo(undoGroup);
            MarkObjectSceneDirty(tilemap);

            var createdArr = new JsonArray();
            foreach (var p in createdTileAssets) createdArr.Add(p);

            return new JsonObject
            {
                ["id"] = MakeHandle(tilemap.gameObject),
                ["tilemapComponentId"] = MakeHandle(tilemap),
                ["paintedCount"] = paintedCount,
                ["clearedCount"] = clearedCount,
                ["createdTileAssets"] = createdArr,
                ["totalTiles"] = tilemap.m_Cells.Count,
                ["origin"] = ToJson(tilemap.origin),
                ["size"] = ToJson(tilemap.size),
            };
        }

        static JsonNode HandleTilemapGetTiles(JsonElement args)
        {
            var tilemap = RequireTilemap(RequireString(args, "id"));
            int offset = Math.Max(0, GetInt(args, "offset") ?? 0);
            int limit = Math.Clamp(GetInt(args, "limit") ?? 2000, 1, 10000);

            bool hasFilter = false;
            Vector3Int filterMin = default;
            Vector3Int filterMax = default;
            if (TryProp(args, "bounds", out var boundsEl) && boundsEl.ValueKind != JsonValueKind.Null)
            {
                if (boundsEl.ValueKind != JsonValueKind.Object)
                    throw new McpError("type_mismatch", "Parameter 'bounds' must be an object.");
                hasFilter = true;
                if (TryProp(boundsEl, "min", out var minEl) && TryProp(boundsEl, "max", out var maxEl))
                {
                    filterMin = ParseCellPos(minEl, "bounds.min");
                    filterMax = ParseCellPos(maxEl, "bounds.max");
                }
                else
                {
                    int x = GetInt(boundsEl, "x") ?? 0;
                    int y = GetInt(boundsEl, "y") ?? 0;
                    int z = GetInt(boundsEl, "z") ?? 0;
                    int w = GetInt(boundsEl, "width") ?? 0;
                    int h = GetInt(boundsEl, "height") ?? 0;
                    int d = GetInt(boundsEl, "depth") ?? 1;
                    if (w <= 0 || h <= 0 || d <= 0)
                        throw new McpError("invalid_argument", "'bounds' requires either {min, max} or positive width/height.");
                    filterMin = new Vector3Int(x, y, z);
                    filterMax = new Vector3Int(x + w - 1, y + h - 1, z + d - 1);
                }
            }

            var matched = new List<KeyValuePair<Vector3Int, Tilemap.Cell>>();
            foreach (var pair in tilemap.m_Cells)
            {
                if (pair.Value == null || pair.Value.Tile == null) continue;
                var p = pair.Key;
                if (hasFilter && (p.x < filterMin.x || p.x > filterMax.x || p.y < filterMin.y || p.y > filterMax.y || p.z < filterMin.z || p.z > filterMax.z))
                    continue;
                matched.Add(pair);
            }

            var tilesArr = new JsonArray();
            int end = Math.Min(matched.Count, offset + limit);
            for (int i = offset; i < end; i++)
            {
                var pos = matched[i].Key;
                var cell = matched[i].Value;
                string tileAssetPath = cell.Tile != null ? AssetDatabase.GetAssetPath(cell.Tile) : null;
                string spriteAssetPath = cell.Sprite != null ? AssetDatabase.GetAssetPath(cell.Sprite) : null;
                tilesArr.Add(new JsonObject
                {
                    ["position"] = ToJson(pos),
                    ["tileName"] = cell.Tile?.name ?? "",
                    ["tilePath"] = string.IsNullOrEmpty(tileAssetPath) ? null : tileAssetPath,
                    ["spriteName"] = cell.Sprite?.name,
                    ["spritePath"] = string.IsNullOrEmpty(spriteAssetPath) ? null : spriteAssetPath,
                    ["color"] = ToJson(cell.Color),
                    ["colliderType"] = cell.Collider.ToString(),
                });
            }

            return new JsonObject
            {
                ["id"] = MakeHandle(tilemap.gameObject),
                ["tilemapComponentId"] = MakeHandle(tilemap),
                ["origin"] = ToJson(tilemap.origin),
                ["size"] = ToJson(tilemap.size),
                ["totalTiles"] = matched.Count,
                ["offset"] = offset,
                ["limit"] = limit,
                ["tiles"] = tilesArr,
            };
        }
    }
}

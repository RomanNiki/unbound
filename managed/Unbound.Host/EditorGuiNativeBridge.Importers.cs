using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Unbound.Runtime;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Unbound.Host;

public static unsafe partial class EditorGuiNativeBridge
{
    const uint MagicImporter = 0x31494255; // "UBI1"

    const byte ImporterKindGeneric = 0;
    const byte ImporterKindTexture = 1;
    const byte ImporterKindModel = 2;
    const byte ImporterKindAudio = 3;
    const byte ImporterKindMaterial = 4;
    const byte ImporterKindAsmdef = 5;
    const byte ImporterKindScriptText = 6;
    const byte ImporterKindPrefabAsset = 7;
    const byte ImporterKindSceneAsset = 8;

    const byte ImporterActionApply = 0;
    const byte ImporterActionExtractMaterials = 1;
    const byte ImporterActionExtractTextures = 2;

    static readonly string[] s_TexturePlatforms =
    {
        TextureImporterPlatformSettings.DefaultPlatformName,
        "Standalone",
        "Android",
        "iOS",
        "WebGL",
    };

    static readonly string[] s_AudioPlatforms =
    {
        "Default",
        "Standalone",
        "Android",
        "iOS",
        "WebGL",
    };

    static readonly HashSet<string> s_TextAssetExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".shader", ".hlsl", ".cginc", ".compute", ".uss", ".uxml",
        ".txt", ".json", ".xml", ".yaml", ".yml", ".md", ".csv", ".ini", ".cfg",
        ".asmref", ".shadergraph", ".shadersubgraph",
    };

    static void ExecuteImporterGet(ReadOnlySpan<byte> req, ref int pos, byte** outPtr, int* outLen)
    {
        string path = ValidateGuiReadPath(ReadUtf8(req, ref pos), "assetPath");
        if (string.IsNullOrEmpty(path) || !AssetDatabase.AssetPathExists(path))
            throw new GuiOpError("not_found", $"Asset '{path}' does not exist.");

        WriteImporterUbi1(path, outPtr, outLen);
    }

    static void ExecuteImporterApply(ReadOnlySpan<byte> req, byte** outPtr, int* outLen)
    {
        RequireEditModeOp("importer_apply");
        RequireWritableProjectOp("importer_apply");

        int pos = 0;
        uint magic = ReadU32(req, ref pos);
        if (magic != MagicImporter)
            throw new GuiOpError("invalid_request", $"Invalid UBI1 magic 0x{magic:x8}.");

        byte action = ReadU8(req, ref pos);
        string path = ValidateGuiAssetPath(ReadUtf8(req, ref pos), "assetPath");
        _ = ReadUtf8(req, ref pos); // importerType (ignored on apply)
        _ = ReadUtf8(req, ref pos); // guid (ignored on apply)
        _ = ReadI32(req, ref pos);  // mainAssetInstanceId (ignored on apply)
        byte kind = ReadU8(req, ref pos);

        if (!AssetDatabase.AssetPathExists(path))
            throw new GuiOpError("not_found", $"Asset '{path}' does not exist.");

        switch (kind)
        {
            case ImporterKindTexture:
                ApplyTextureImporterUbi1(path, req, ref pos);
                break;
            case ImporterKindModel:
                ApplyModelImporterUbi1(path, action, req, ref pos);
                break;
            case ImporterKindAudio:
                ApplyAudioImporterUbi1(path, req, ref pos);
                break;
            case ImporterKindMaterial:
                ApplyMaterialUbi1(path, req, ref pos);
                break;
            case ImporterKindAsmdef:
                ApplyAsmdefUbi1(path, req, ref pos);
                break;
            default:
                throw new GuiOpError("invalid_argument", $"Importer kind {kind} does not support Apply.");
        }

        InvalidateAssetPreviewObjectCache(path);
        WriteImporterUbi1(path, outPtr, outLen);
    }

    static uint ReadBoundedCount(ReadOnlySpan<byte> req, ref int pos, uint maxCount, string fieldName)
    {
        uint count = ReadU32(req, ref pos);
        if (count > maxCount)
            throw new GuiOpError("invalid_request", $"UBI1 '{fieldName}' count {count} exceeds limit {maxCount}.");
        return count;
    }

    static void WriteImporterUbi1(string path, byte** outPtr, int* outLen)
    {
        string guid = AssetDatabase.AssetPathToGUID(path) ?? "";
        var importer = AssetImporter.GetAtPath(path);
        string importerType = importer?.GetType().FullName ?? "UnityEditor.DefaultImporter";
        Object? mainAsset = null;
        try { mainAsset = AssetDatabase.LoadMainAssetAtPath(path); } catch { }
        int mainId = mainAsset != null && !mainAsset.m_Destroyed ? mainAsset.GetInstanceID() : 0;
        string ext = Path.GetExtension(path);

        s_Scratch.SetLength(0);
        using (var w = new BinaryWriter(s_Scratch, Encoding.UTF8, leaveOpen: true))
        {
            w.Write(MagicImporter);
            w.Write((byte)0); // action = none
            WriteUtf8(w, path);
            WriteUtf8(w, importerType);
            WriteUtf8(w, guid);
            w.Write(mainId);

            if (importer is TextureImporter ti)
            {
                w.Write(ImporterKindTexture);
                WriteTextureImporterPayload(w, ti, mainAsset);
            }
            else if (importer is ModelImporter mi)
            {
                w.Write(ImporterKindModel);
                WriteModelImporterPayload(w, mi, path);
            }
            else if (importer is AudioImporter ai)
            {
                w.Write(ImporterKindAudio);
                WriteAudioImporterPayload(w, ai, mainAsset as AudioClip);
            }
            else if (mainAsset is Material mat)
            {
                w.Write(ImporterKindMaterial);
                WriteMaterialPayload(w, mat);
            }
            else if (ext.Equals(".asmdef", StringComparison.OrdinalIgnoreCase))
            {
                w.Write(ImporterKindAsmdef);
                WriteAsmdefPayload(w, path);
            }
            else if (ext.Equals(".prefab", StringComparison.OrdinalIgnoreCase))
            {
                w.Write(ImporterKindPrefabAsset);
                WritePrefabAssetPayload(w, path, mainAsset as GameObject);
            }
            else if (ext.Equals(".unity", StringComparison.OrdinalIgnoreCase))
            {
                w.Write(ImporterKindSceneAsset);
                WriteSceneAssetPayload(w, path);
            }
            else if (s_TextAssetExtensions.Contains(ext))
            {
                w.Write(ImporterKindScriptText);
                WriteScriptTextPayload(w, path, ext);
            }
            else
            {
                w.Write(ImporterKindGeneric);
            }

            w.Flush();
        }
        ExportBuffer(s_Scratch, outPtr, outLen);
    }

    // ── TextureImporter UBI1 ──────────────────────────────────────────────────────────────────

    static void WriteTextureImporterPayload(BinaryWriter w, TextureImporter ti, Object? mainAsset)
    {
        var settings = new TextureImporterSettings();
        ti.ReadTextureSettings(settings);

        w.Write((int)ti.textureType);
        w.Write((int)settings.textureShape);

        byte flags = 0;
        if (ti.sRGBTexture) flags |= 1 << 0;
        if (ti.alphaIsTransparency) flags |= 1 << 1;
        if (ti.isReadable) flags |= 1 << 2;
        if (ti.mipmapEnabled) flags |= 1 << 3;
        if (ti.streamingMipmaps) flags |= 1 << 4;
        if (ti.convertToNormalmap) flags |= 1 << 5;
        if (settings.flipGreenChannel) flags |= 1 << 6;
        if (settings.spriteGenerateFallbackPhysicsShape) flags |= 1 << 7;
        w.Write(flags);

        w.Write((int)ti.alphaSource);
        w.Write((int)ti.npotScale);
        w.Write((int)ti.wrapModeU);
        w.Write((int)ti.wrapModeV);
        w.Write((int)ti.wrapModeW);
        w.Write((int)ti.filterMode);
        w.Write(ti.anisoLevel);
        w.Write(ti.mipMapBias);
        w.Write(settings.heightmapScale);
        w.Write((int)ti.spriteImportMode);
        w.Write(ti.spritePixelsPerUnit);
        w.Write((int)settings.spriteMeshType);
        w.Write(settings.spriteExtrude);
        var pivot = ti.spritePivot;
        w.Write(pivot.x);
        w.Write(pivot.y);
        var border = ti.spriteBorder;
        w.Write(border.x);
        w.Write(border.y);
        w.Write(border.z);
        w.Write(border.w);

        int srcW = 0, srcH = 0;
        try { ti.GetSourceTextureWidthAndHeight(out srcW, out srcH); } catch { }
        if ((srcW <= 0 || srcH <= 0) && mainAsset is Texture tex)
        {
            srcW = tex.width;
            srcH = tex.height;
        }
        w.Write((uint)Math.Max(0, srcW));
        w.Write((uint)Math.Max(0, srcH));

        w.Write((uint)s_TexturePlatforms.Length);
        for (int i = 0; i < s_TexturePlatforms.Length; i++)
        {
            string pName = s_TexturePlatforms[i];
            var ps = i == 0 ? ti.GetDefaultPlatformTextureSettings() : ti.GetPlatformTextureSettings(pName);
            WriteUtf8(w, pName);
            w.Write(ps.overridden ? (byte)1 : (byte)0);
            w.Write(ps.maxTextureSize);
            w.Write((int)ps.resizeAlgorithm);
            w.Write((int)ps.format);
            w.Write((int)ps.textureCompression);
            w.Write(ps.compressionQuality);
            w.Write(ps.crunchedCompression ? (byte)1 : (byte)0);
        }
    }

    static void ApplyTextureImporterUbi1(string path, ReadOnlySpan<byte> req, ref int pos)
    {
        if (AssetImporter.GetAtPath(path) is not TextureImporter ti)
            throw new GuiOpError("type_mismatch", $"Asset '{path}' does not use TextureImporter.");

        int textureType = ReadI32(req, ref pos);
        int textureShape = ReadI32(req, ref pos);
        byte flags = ReadU8(req, ref pos);
        int alphaSource = ReadI32(req, ref pos);
        int npotScale = ReadI32(req, ref pos);
        int wrapU = ReadI32(req, ref pos);
        int wrapV = ReadI32(req, ref pos);
        int wrapW = ReadI32(req, ref pos);
        int filterMode = ReadI32(req, ref pos);
        int anisoLevel = ReadI32(req, ref pos);
        float mipMapBias = ReadF32(req, ref pos);
        float heightmapScale = ReadF32(req, ref pos);
        int spriteImportMode = ReadI32(req, ref pos);
        float spritePpu = ReadF32(req, ref pos);
        int spriteMeshType = ReadI32(req, ref pos);
        uint spriteExtrude = ReadU32(req, ref pos);
        float pivotX = ReadF32(req, ref pos);
        float pivotY = ReadF32(req, ref pos);
        float borderX = ReadF32(req, ref pos);
        float borderY = ReadF32(req, ref pos);
        float borderZ = ReadF32(req, ref pos);
        float borderW = ReadF32(req, ref pos);
        _ = ReadU32(req, ref pos); // sourceWidth
        _ = ReadU32(req, ref pos); // sourceHeight

        uint platCount = ReadBoundedCount(req, ref pos, 64, "platformOverrides");
        var platforms = new List<TextureImporterPlatformSettings>((int)platCount);
        for (uint i = 0; i < platCount; i++)
        {
            string pName = ReadUtf8(req, ref pos);
            bool overridden = ReadU8(req, ref pos) != 0;
            int maxSize = ReadI32(req, ref pos);
            int resizeAlg = ReadI32(req, ref pos);
            int fmt = ReadI32(req, ref pos);
            int comp = ReadI32(req, ref pos);
            int compQual = ReadI32(req, ref pos);
            bool crunched = ReadU8(req, ref pos) != 0;

            var ps = pName == TextureImporterPlatformSettings.DefaultPlatformName
                ? ti.GetDefaultPlatformTextureSettings()
                : ti.GetPlatformTextureSettings(pName);
            ps.name = pName;
            ps.overridden = overridden;
            ps.maxTextureSize = Math.Clamp(maxSize, 32, 16384);
            ps.resizeAlgorithm = (TextureResizeAlgorithm)resizeAlg;
            ps.format = (TextureImporterFormat)fmt;
            ps.textureCompression = (TextureImporterCompression)comp;
            ps.compressionQuality = Math.Clamp(compQual, 0, 100);
            ps.crunchedCompression = crunched;
            platforms.Add(ps);
        }

        // Apply settings via TextureImporterSettings so Unity 6000.0 .meta serialization stays canonical.
        var settings = new TextureImporterSettings();
        ti.ReadTextureSettings(settings);
        settings.textureType = (TextureImporterType)textureType;
        settings.textureShape = (TextureImporterShape)textureShape;
        settings.sRGBTexture = (flags & (1 << 0)) != 0;
        settings.alphaIsTransparency = (flags & (1 << 1)) != 0;
        settings.readable = (flags & (1 << 2)) != 0;
        settings.mipmapEnabled = (flags & (1 << 3)) != 0;
        settings.streamingMipmaps = (flags & (1 << 4)) != 0;
        settings.convertToNormalMap = (flags & (1 << 5)) != 0;
        settings.flipGreenChannel = (flags & (1 << 6)) != 0;
        settings.spriteGenerateFallbackPhysicsShape = (flags & (1 << 7)) != 0;
        settings.alphaSource = (TextureImporterAlphaSource)alphaSource;
        settings.npotScale = (TextureImporterNPOTScale)npotScale;
        settings.wrapModeU = (TextureWrapMode)wrapU;
        settings.wrapModeV = (TextureWrapMode)wrapV;
        settings.wrapModeW = (TextureWrapMode)wrapW;
        settings.filterMode = (FilterMode)filterMode;
        settings.aniso = Math.Clamp(anisoLevel, 0, 16);
        settings.mipmapBias = mipMapBias;
        settings.heightmapScale = heightmapScale;
        settings.spriteMode = spriteImportMode;
        settings.spritePixelsPerUnit = MathF.Max(0.001f, spritePpu);
        settings.spriteMeshType = (SpriteMeshType)spriteMeshType;
        settings.spriteExtrude = spriteExtrude;
        settings.spritePivot = new Vector2(pivotX, pivotY);
        settings.spriteBorder = new Vector4(borderX, borderY, borderZ, borderW);
        ti.SetTextureSettings(settings);

        for (int i = 0; i < platforms.Count; i++)
        {
            var ps = platforms[i];
            if (ps.name == TextureImporterPlatformSettings.DefaultPlatformName)
            {
                ti.SetPlatformTextureSettings(ps);
            }
            else if (ps.overridden)
            {
                ti.SetPlatformTextureSettings(ps);
            }
            else
            {
                // Preserve clean .meta without spurious overrides when cleared.
                var existing = ti.GetPlatformTextureSettings(ps.name);
                if (existing.overridden)
                {
                    ps.overridden = false;
                    ti.SetPlatformTextureSettings(ps);
                }
            }
        }

        ti.SaveAndReimport();
    }

    // ── ModelImporter UBI1 ────────────────────────────────────────────────────────────────────

    static void WriteModelImporterPayload(BinaryWriter w, ModelImporter mi, string path)
    {
        w.Write(mi.globalScale);

        uint flags = 0;
        if (mi.useFileScale) flags |= 1u << 0;
        if (mi.useFileUnits) flags |= 1u << 1;
        if (mi.bakeAxisConversion) flags |= 1u << 2;
        if (mi.importBlendShapes) flags |= 1u << 3;
        if (mi.importVisibility) flags |= 1u << 4;
        if (mi.importCameras) flags |= 1u << 5;
        if (mi.importLights) flags |= 1u << 6;
        if (mi.isReadable) flags |= 1u << 7;
        if (mi.addCollider) flags |= 1u << 8;
        if (mi.weldVertices) flags |= 1u << 9;
        if (mi.keepQuads) flags |= 1u << 10;
        if (mi.swapUVChannels) flags |= 1u << 11;
        if (mi.generateSecondaryUV) flags |= 1u << 12;
        if (mi.importAnimation) flags |= 1u << 13;
        if (mi.importConstraints) flags |= 1u << 14;
        if (mi.resampleCurves) flags |= 1u << 15;
        if (mi.optimizeGameObjects) flags |= 1u << 16;
        w.Write(flags);

        w.Write((int)mi.meshCompression);
        w.Write((int)mi.indexFormat);
        w.Write((int)mi.importNormals);
        w.Write((int)mi.importTangents);
        w.Write(mi.normalSmoothingAngle);

        w.Write((int)mi.animationType);
        w.Write((int)mi.avatarSetup);
        w.Write((int)mi.skinWeights);
        w.Write(mi.maxBonesPerVertex);

        w.Write((int)mi.animationCompression);

        var clips = mi.clipAnimations;
        if (clips == null || clips.Length == 0)
            clips = mi.defaultClipAnimations;
        int clipCount = clips?.Length ?? 0;
        w.Write((uint)clipCount);
        for (int i = 0; i < clipCount; i++)
        {
            var c = clips![i];
            WriteUtf8(w, c.name ?? "");
            w.Write(c.firstFrame);
            w.Write(c.lastFrame);
            w.Write(c.loopTime ? (byte)1 : (byte)0);
        }

        w.Write((int)mi.materialImportMode);
        w.Write((int)mi.materialLocation);
        w.Write((int)mi.materialName);
        w.Write((int)mi.materialSearch);

        var embeddedMats = new List<string>();
        try
        {
            var allReps = AssetDatabase.LoadAllAssetsAtPath(path);
            for (int i = 0; i < allReps.Length; i++)
            {
                if (allReps[i] is Material m && !AssetDatabase.IsMainAsset(m) && !string.IsNullOrEmpty(m.name))
                    embeddedMats.Add(m.name);
            }
        }
        catch { }

        w.Write((uint)embeddedMats.Count);
        for (int i = 0; i < embeddedMats.Count; i++)
            WriteUtf8(w, embeddedMats[i]);

        string parentFolder = Path.GetDirectoryName(path)?.Replace('\\', '/') ?? "Assets";
        WriteUtf8(w, parentFolder);
    }

    static void ApplyModelImporterUbi1(string path, byte action, ReadOnlySpan<byte> req, ref int pos)
    {
        if (AssetImporter.GetAtPath(path) is not ModelImporter mi)
            throw new GuiOpError("type_mismatch", $"Asset '{path}' does not use ModelImporter.");

        float globalScale = ReadF32(req, ref pos);
        uint flags = ReadU32(req, ref pos);
        int meshCompression = ReadI32(req, ref pos);
        int indexFormat = ReadI32(req, ref pos);
        int importNormals = ReadI32(req, ref pos);
        int importTangents = ReadI32(req, ref pos);
        float normalSmoothingAngle = ReadF32(req, ref pos);

        int animationType = ReadI32(req, ref pos);
        int avatarSetup = ReadI32(req, ref pos);
        int skinWeights = ReadI32(req, ref pos);
        int maxBonesPerVertex = ReadI32(req, ref pos);

        int animationCompression = ReadI32(req, ref pos);
        uint clipCount = ReadBoundedCount(req, ref pos, 2048, "clips");
        for (uint i = 0; i < clipCount; i++)
        {
            _ = ReadUtf8(req, ref pos);
            _ = ReadF32(req, ref pos);
            _ = ReadF32(req, ref pos);
            _ = ReadU8(req, ref pos);
        }

        int materialImportMode = ReadI32(req, ref pos);
        int materialLocation = ReadI32(req, ref pos);
        int materialName = ReadI32(req, ref pos);
        int materialSearch = ReadI32(req, ref pos);
        uint embeddedMatCount = ReadBoundedCount(req, ref pos, 2048, "embeddedMaterials");
        for (uint i = 0; i < embeddedMatCount; i++)
            _ = ReadUtf8(req, ref pos);
        string extractFolder = ReadUtf8(req, ref pos);

        if (action == ImporterActionExtractMaterials)
        {
            string targetFolder = string.IsNullOrWhiteSpace(extractFolder)
                ? (Path.GetDirectoryName(path)?.Replace('\\', '/') ?? "Assets")
                : ValidateGuiAssetPath(extractFolder, "extractFolder");
            EnsureGuiFolderPath(targetFolder);
            int extracted = 0;
            var allAssets = AssetDatabase.LoadAllAssetsAtPath(path);
            for (int i = 0; i < allAssets.Length; i++)
            {
                if (allAssets[i] is Material mat && !AssetDatabase.IsMainAsset(mat) && !string.IsNullOrEmpty(mat.name))
                {
                    string safeName = SanitizeAssetFileName(mat.name);
                    string dstPath = AssetDatabase.GenerateUniqueAssetPath($"{targetFolder.TrimEnd('/')}/{safeName}.mat");
                    string err = AssetDatabase.ExtractAsset(mat, dstPath);
                    if (!string.IsNullOrEmpty(err))
                        throw new GuiOpError("extract_failed", $"Failed to extract material '{mat.name}': {err}");
                    extracted++;
                }
            }
            if (extracted > 0)
            {
                AssetDatabase.WriteImportSettingsIfDirty(path);
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            }
            return;
        }

        if (action == ImporterActionExtractTextures)
        {
            string targetFolder = string.IsNullOrWhiteSpace(extractFolder)
                ? (Path.GetDirectoryName(path)?.Replace('\\', '/') ?? "Assets")
                : ValidateGuiAssetPath(extractFolder, "extractFolder");
            EnsureGuiFolderPath(targetFolder);
            mi.ExtractTextures(targetFolder);
            AssetDatabase.WriteImportSettingsIfDirty(path);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            return;
        }

        mi.globalScale = MathF.Max(0.0001f, globalScale);
        mi.useFileScale = (flags & (1u << 0)) != 0;
        mi.useFileUnits = (flags & (1u << 1)) != 0;
        mi.bakeAxisConversion = (flags & (1u << 2)) != 0;
        mi.importBlendShapes = (flags & (1u << 3)) != 0;
        mi.importVisibility = (flags & (1u << 4)) != 0;
        mi.importCameras = (flags & (1u << 5)) != 0;
        mi.importLights = (flags & (1u << 6)) != 0;
        mi.isReadable = (flags & (1u << 7)) != 0;
        mi.addCollider = (flags & (1u << 8)) != 0;
        mi.weldVertices = (flags & (1u << 9)) != 0;
        mi.keepQuads = (flags & (1u << 10)) != 0;
        mi.swapUVChannels = (flags & (1u << 11)) != 0;
        mi.generateSecondaryUV = (flags & (1u << 12)) != 0;
        mi.importAnimation = (flags & (1u << 13)) != 0;
        mi.importConstraints = (flags & (1u << 14)) != 0;
        mi.resampleCurves = (flags & (1u << 15)) != 0;
        mi.optimizeGameObjects = (flags & (1u << 16)) != 0;

        mi.meshCompression = (ModelImporterMeshCompression)meshCompression;
        mi.indexFormat = (ModelImporterIndexFormat)indexFormat;
        mi.importNormals = (ModelImporterNormals)importNormals;
        mi.importTangents = (ModelImporterTangents)importTangents;
        mi.normalSmoothingAngle = Math.Clamp(normalSmoothingAngle, 0f, 180f);

        mi.animationType = (ModelImporterAnimationType)animationType;
        mi.avatarSetup = (ModelImporterAvatarSetup)avatarSetup;
        mi.skinWeights = (ModelImporterSkinWeights)skinWeights;
        mi.maxBonesPerVertex = Math.Clamp(maxBonesPerVertex, 1, 32);

        mi.animationCompression = (ModelImporterAnimationCompression)animationCompression;
        mi.materialImportMode = (ModelImporterMaterialImportMode)materialImportMode;
        mi.materialLocation = (ModelImporterMaterialLocation)materialLocation;
        mi.materialName = (ModelImporterMaterialName)materialName;
        mi.materialSearch = (ModelImporterMaterialSearch)materialSearch;

        mi.SaveAndReimport();
    }

    static string SanitizeAssetFileName(string name)
    {
        var sb = new StringBuilder(name.Length);
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            sb.Append((c == '/' || c == '\\' || c == ':' || c == '*' || c == '?' || c == '"' || c == '<' || c == '>' || c == '|') ? '_' : c);
        }
        string s = sb.ToString().Trim();
        return string.IsNullOrEmpty(s) ? "Material" : s;
    }

    // ── AudioImporter UBI1 ────────────────────────────────────────────────────────────────────

    static void WriteAudioImporterPayload(BinaryWriter w, AudioImporter ai, AudioClip? clip)
    {
        byte flags = 0;
        if (ai.forceToMono) flags |= 1 << 0;
        if (ai.NormalizeSetting) flags |= 1 << 1;
        if (ai.loadInBackground) flags |= 1 << 2;
        if (ai.ambisonic) flags |= 1 << 3;
        w.Write(flags);

        w.Write(clip != null ? clip.length : 0f);
        w.Write(clip != null ? clip.channels : 0);
        w.Write(clip != null ? clip.frequency : 0);
        w.Write(clip != null ? clip.samples : 0);

        w.Write((uint)s_AudioPlatforms.Length);
        var defaultSettings = ai.defaultSampleSettings;
        for (int i = 0; i < s_AudioPlatforms.Length; i++)
        {
            string pName = s_AudioPlatforms[i];
            bool overridden = i > 0 && ai.ContainsSampleSettingsOverride(pName);
            var s = (i == 0 || !overridden) ? defaultSettings : ai.GetOverrideSampleSettings(pName);
            WriteUtf8(w, pName);
            w.Write(overridden ? (byte)1 : (byte)0);
            w.Write((int)s.loadType);
            w.Write(s.preloadAudioData ? (byte)1 : (byte)0);
            w.Write((int)s.compressionFormat);
            w.Write(Math.Clamp(s.quality, 0.01f, 1f));
            w.Write((int)s.sampleRateSetting);
            w.Write(s.sampleRateOverride == 0 ? 44100u : s.sampleRateOverride);
        }
    }

    static void ApplyAudioImporterUbi1(string path, ReadOnlySpan<byte> req, ref int pos)
    {
        if (AssetImporter.GetAtPath(path) is not AudioImporter ai)
            throw new GuiOpError("type_mismatch", $"Asset '{path}' does not use AudioImporter.");

        byte flags = ReadU8(req, ref pos);
        _ = ReadF32(req, ref pos); // duration
        _ = ReadI32(req, ref pos); // channels
        _ = ReadI32(req, ref pos); // frequency
        _ = ReadI32(req, ref pos); // samples

        uint platCount = ReadBoundedCount(req, ref pos, 64, "audioPlatformOverrides");
        ai.forceToMono = (flags & (1 << 0)) != 0;
        ai.NormalizeSetting = (flags & (1 << 1)) != 0;
        ai.loadInBackground = (flags & (1 << 2)) != 0;
        ai.ambisonic = (flags & (1 << 3)) != 0;

        for (uint i = 0; i < platCount; i++)
        {
            string pName = ReadUtf8(req, ref pos);
            bool overridden = ReadU8(req, ref pos) != 0;
            var s = new AudioImporterSampleSettings
            {
                loadType = (AudioClipLoadType)ReadI32(req, ref pos),
                preloadAudioData = ReadU8(req, ref pos) != 0,
                compressionFormat = (AudioCompressionFormat)ReadI32(req, ref pos),
                quality = Math.Clamp(ReadF32(req, ref pos), 0.01f, 1f),
                sampleRateSetting = (AudioSampleRateSetting)ReadI32(req, ref pos),
                sampleRateOverride = ReadU32(req, ref pos),
                conversionMode = 0,
            };
            if (pName == "Default")
            {
                ai.defaultSampleSettings = s;
            }
            else if (overridden)
            {
                ai.SetOverrideSampleSettings(pName, s);
            }
            else if (ai.ContainsSampleSettingsOverride(pName))
            {
                ai.ClearSampleSettingOverride(pName);
            }
        }

        ai.SaveAndReimport();
    }

    // ── Material UBI1 ─────────────────────────────────────────────────────────────────────────

    static void WriteMaterialPayload(BinaryWriter w, Material mat)
    {
        var shader = mat.shader;
        string shaderName = shader != null && !shader.m_Destroyed ? (shader.name ?? "") : "";
        string customGui = shader != null && !shader.m_Destroyed
            ? (ShaderUtil.GetCurrentCustomEditor(shader) ?? "")
            : "";

        WriteUtf8(w, shaderName);
        WriteUtf8(w, customGui);
        w.Write(mat.renderQueue);
        w.Write(mat.rawRenderQueue);
        w.Write(shader != null && !shader.m_Destroyed ? shader.renderQueue : 2000);

        byte flags = 0;
        if (mat.enableInstancing) flags |= 1 << 0;
        if (mat.doubleSidedGI) flags |= 1 << 1;
        if (!string.IsNullOrEmpty(customGui)) flags |= 1 << 2;
        w.Write(flags);
        w.Write((int)mat.globalIlluminationFlags);

        var keywords = mat.shaderKeywords ?? Array.Empty<string>();
        w.Write((uint)keywords.Length);
        for (int i = 0; i < keywords.Length; i++)
            WriteUtf8(w, keywords[i] ?? "");

        int propCount = shader != null && !shader.m_Destroyed ? shader.GetPropertyCount() : 0;
        w.Write((uint)propCount);
        for (int i = 0; i < propCount; i++)
        {
            string propName = shader!.GetPropertyName(i) ?? "";
            string desc = shader.GetPropertyDescription(i) ?? propName;
            var pType = shader.GetPropertyType(i);
            var pFlags = shader.GetPropertyFlags(i);
            var range = pType == ShaderPropertyType.Range ? shader.GetPropertyRangeLimits(i) : Vector2.zero;
            var attrs = shader.GetPropertyAttributes(i) ?? Array.Empty<string>();

            WriteUtf8(w, propName);
            WriteUtf8(w, desc);
            w.Write((byte)pType);
            w.Write((uint)pFlags);
            w.Write(range.x);
            w.Write(range.y);
            w.Write((uint)attrs.Length);
            for (int a = 0; a < attrs.Length; a++)
                WriteUtf8(w, attrs[a] ?? "");

            switch (pType)
            {
                case ShaderPropertyType.Color:
                {
                    var c = mat.GetColor(propName);
                    w.Write(c.r); w.Write(c.g); w.Write(c.b); w.Write(c.a);
                    break;
                }
                case ShaderPropertyType.Vector:
                {
                    var v = mat.GetVector(propName);
                    w.Write(v.x); w.Write(v.y); w.Write(v.z); w.Write(v.w);
                    break;
                }
                case ShaderPropertyType.Float:
                case ShaderPropertyType.Range:
                    w.Write(mat.GetFloat(propName));
                    break;
                case ShaderPropertyType.Int:
                    w.Write(mat.GetInteger(propName));
                    break;
                case ShaderPropertyType.Texture:
                {
                    var tex = mat.GetTexture(propName);
                    string texPath = "";
                    string texName = "";
                    int texId = 0;
                    if (tex != null && !tex.m_Destroyed)
                    {
                        texName = tex.name ?? "";
                        texId = tex.GetInstanceID();
                        try { texPath = AssetDatabase.GetAssetPath(tex) ?? ""; } catch { }
                    }
                    var scale = mat.GetTextureScale(propName);
                    var offset = mat.GetTextureOffset(propName);
                    WriteUtf8(w, texPath);
                    WriteUtf8(w, texName);
                    w.Write(texId);
                    w.Write(scale.x);
                    w.Write(scale.y);
                    w.Write(offset.x);
                    w.Write(offset.y);
                    break;
                }
            }
        }
    }

    static void ApplyMaterialUbi1(string path, ReadOnlySpan<byte> req, ref int pos)
    {
        if (AssetDatabase.LoadMainAssetAtPath(path) is not Material mat)
            throw new GuiOpError("type_mismatch", $"Asset '{path}' is not a Material.");

        string shaderName = ReadUtf8(req, ref pos);
        _ = ReadUtf8(req, ref pos); // customShaderGui
        int renderQueue = ReadI32(req, ref pos);
        int rawRenderQueue = ReadI32(req, ref pos);
        _ = ReadI32(req, ref pos); // shaderRenderQueue
        byte flags = ReadU8(req, ref pos);
        int giFlags = ReadI32(req, ref pos);

        uint kwCount = ReadBoundedCount(req, ref pos, 1024, "shaderKeywords");
        var keywords = new string[kwCount];
        for (uint i = 0; i < kwCount; i++)
            keywords[i] = ReadUtf8(req, ref pos);

        uint propCount = ReadBoundedCount(req, ref pos, 2048, "materialProperties");

        Undo.RecordObject(mat, $"Edit Material {mat.name}");
        if (!string.IsNullOrEmpty(shaderName) && (mat.shader == null || mat.shader.name != shaderName))
        {
            var sh = Shader.Find(shaderName);
            if (sh != null)
                mat.shader = sh;
        }
        mat.renderQueue = rawRenderQueue < 0 ? -1 : renderQueue;
        mat.enableInstancing = (flags & (1 << 0)) != 0;
        mat.doubleSidedGI = (flags & (1 << 1)) != 0;
        mat.globalIlluminationFlags = (MaterialGlobalIlluminationFlags)giFlags;
        mat.shaderKeywords = keywords;

        for (uint i = 0; i < propCount; i++)
        {
            string propName = ReadUtf8(req, ref pos);
            _ = ReadUtf8(req, ref pos); // displayName
            var pType = (ShaderPropertyType)ReadU8(req, ref pos);
            _ = ReadU32(req, ref pos); // flags
            _ = ReadF32(req, ref pos); // rangeMin
            _ = ReadF32(req, ref pos); // rangeMax
            uint attrCount = ReadBoundedCount(req, ref pos, 64, "propertyAttributes");
            for (uint a = 0; a < attrCount; a++)
                _ = ReadUtf8(req, ref pos);

            switch (pType)
            {
                case ShaderPropertyType.Color:
                    mat.SetColor(propName, new Color(ReadF32(req, ref pos), ReadF32(req, ref pos), ReadF32(req, ref pos), ReadF32(req, ref pos)));
                    break;
                case ShaderPropertyType.Vector:
                    mat.SetVector(propName, new Vector4(ReadF32(req, ref pos), ReadF32(req, ref pos), ReadF32(req, ref pos), ReadF32(req, ref pos)));
                    break;
                case ShaderPropertyType.Float:
                case ShaderPropertyType.Range:
                    mat.SetFloat(propName, ReadF32(req, ref pos));
                    break;
                case ShaderPropertyType.Int:
                    mat.SetInteger(propName, ReadI32(req, ref pos));
                    break;
                case ShaderPropertyType.Texture:
                {
                    string texPath = ReadUtf8(req, ref pos);
                    _ = ReadUtf8(req, ref pos); // texName
                    int texId = ReadI32(req, ref pos);
                    float sx = ReadF32(req, ref pos);
                    float sy = ReadF32(req, ref pos);
                    float ox = ReadF32(req, ref pos);
                    float oy = ReadF32(req, ref pos);
                    Texture? tex = null;
                    if (!string.IsNullOrEmpty(texPath))
                        tex = AssetDatabase.LoadAssetAtPath<Texture>(texPath);
                    else if (texId != 0)
                        tex = ObjectRegistry.FindById(texId) as Texture;
                    mat.SetTexture(propName, tex);
                    mat.SetTextureScale(propName, new Vector2(sx, sy));
                    mat.SetTextureOffset(propName, new Vector2(ox, oy));
                    break;
                }
                default:
                    throw new GuiOpError("invalid_request", $"Unknown Material ShaderPropertyType {(int)pType} for '{propName}'.");
            }
        }

        // Run StandardShaderGUI / custom ShaderGUI validation if present.
        if (mat.shader != null)
        {
            string customEditorName = ShaderUtil.GetCurrentCustomEditor(mat.shader);
            if (!string.IsNullOrEmpty(customEditorName))
            {
                try
                {
                    var gui = ShaderGUIUtility.CreateShaderGUI(customEditorName);
                    gui?.ValidateMaterial(mat);
                }
                catch { }
            }
        }

        EditorUtility.SetDirty(mat);
        AssetDatabase.SaveAssetIfDirty(mat);
    }

    // ── .asmdef UBI1 ──────────────────────────────────────────────────────────────────────────

    static string ResolveProjectAbsolutePath(string assetPath) =>
        AssetDatabase.FileOf(assetPath);

    static void WriteStringList(BinaryWriter w, List<string> items)
    {
        w.Write((uint)items.Count);
        for (int i = 0; i < items.Count; i++)
            WriteUtf8(w, items[i]);
    }

    static List<string> ReadStringList(ReadOnlySpan<byte> req, ref int pos)
    {
        uint count = ReadBoundedCount(req, ref pos, 1024, "stringList");
        var list = new List<string>((int)count);
        for (uint i = 0; i < count; i++)
            list.Add(ReadUtf8(req, ref pos));
        return list;
    }

    static List<string> ReadJsonStringArray(JsonObject obj, string key)
    {
        var list = new List<string>();
        if (obj[key] is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item?.GetValue<string>() is { } s)
                    list.Add(s);
            }
        }
        return list;
    }

    static void WriteAsmdefPayload(BinaryWriter w, string path)
    {
        string full = ResolveProjectAbsolutePath(path);
        string name = Path.GetFileNameWithoutExtension(path);
        string rootNs = "";
        var refs = new List<string>();
        var incPlats = new List<string>();
        var excPlats = new List<string>();
        var defineConstraints = new List<string>();
        var precompiled = new List<string>();
        bool allowUnsafe = false, overrideRefs = false, autoRef = true, noEngineRefs = false;

        if (File.Exists(full))
        {
            try
            {
                string raw = File.ReadAllText(full);
                if (JsonNode.Parse(raw) is JsonObject obj)
                {
                    name = obj["name"]?.GetValue<string>() ?? name;
                    rootNs = obj["rootNamespace"]?.GetValue<string>() ?? "";
                    refs = ReadJsonStringArray(obj, "references");
                    incPlats = ReadJsonStringArray(obj, "includePlatforms");
                    excPlats = ReadJsonStringArray(obj, "excludePlatforms");
                    allowUnsafe = obj["allowUnsafeCode"]?.GetValue<bool>() ?? false;
                    overrideRefs = obj["overrideReferences"]?.GetValue<bool>() ?? false;
                    autoRef = obj["autoReferenced"]?.GetValue<bool>() ?? true;
                    noEngineRefs = obj["noEngineReferences"]?.GetValue<bool>() ?? false;
                    defineConstraints = ReadJsonStringArray(obj, "defineConstraints");
                    precompiled = ReadJsonStringArray(obj, "precompiledReferences");
                }
            }
            catch { }
        }

        WriteUtf8(w, name);
        WriteUtf8(w, rootNs);
        WriteStringList(w, refs);
        WriteStringList(w, incPlats);
        WriteStringList(w, excPlats);
        byte flags = 0;
        if (allowUnsafe) flags |= 1 << 0;
        if (overrideRefs) flags |= 1 << 1;
        if (autoRef) flags |= 1 << 2;
        if (noEngineRefs) flags |= 1 << 3;
        w.Write(flags);
        WriteStringList(w, defineConstraints);
        WriteStringList(w, precompiled);
    }

    static void ApplyAsmdefUbi1(string path, ReadOnlySpan<byte> req, ref int pos)
    {
        string name = ReadUtf8(req, ref pos);
        string rootNs = ReadUtf8(req, ref pos);
        var refs = ReadStringList(req, ref pos);
        var incPlats = ReadStringList(req, ref pos);
        var excPlats = ReadStringList(req, ref pos);
        byte flags = ReadU8(req, ref pos);
        var defineConstraints = ReadStringList(req, ref pos);
        var precompiled = ReadStringList(req, ref pos);

        string full = ResolveProjectAbsolutePath(path);
        JsonObject doc;
        if (File.Exists(full))
        {
            try { doc = JsonNode.Parse(File.ReadAllText(full)) as JsonObject ?? new JsonObject(); }
            catch { doc = new JsonObject(); }
        }
        else
        {
            doc = new JsonObject();
        }

        static JsonArray ToJsonArray(List<string> list)
        {
            var arr = new JsonArray();
            for (int i = 0; i < list.Count; i++) arr.Add(list[i]);
            return arr;
        }

        doc["name"] = name;
        doc["rootNamespace"] = rootNs;
        doc["references"] = ToJsonArray(refs);
        doc["includePlatforms"] = ToJsonArray(incPlats);
        doc["excludePlatforms"] = ToJsonArray(excPlats);
        doc["allowUnsafeCode"] = (flags & (1 << 0)) != 0;
        doc["overrideReferences"] = (flags & (1 << 1)) != 0;
        doc["precompiledReferences"] = ToJsonArray(precompiled);
        doc["autoReferenced"] = (flags & (1 << 2)) != 0;
        doc["defineConstraints"] = ToJsonArray(defineConstraints);
        if (!doc.ContainsKey("versionDefines"))
            doc["versionDefines"] = new JsonArray();
        doc["noEngineReferences"] = (flags & (1 << 3)) != 0;

        var jsonOpts = new JsonSerializerOptions { WriteIndented = true };
        File.WriteAllText(full, doc.ToJsonString(jsonOpts) + "\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
    }

    // ── Script / Text / Prefab / Scene UBI1 ───────────────────────────────────────────────────

    static void WriteScriptTextPayload(BinaryWriter w, string path, string ext)
    {
        string full = ResolveProjectAbsolutePath(path);
        string preview = "";
        uint totalLines = 0;
        ulong fileSize = 0;
        bool truncated = false;
        const int MaxPreviewBytes = 16 * 1024;
        const int MaxLineCountScanBytes = 256 * 1024;

        if (File.Exists(full))
        {
            try
            {
                var fi = new FileInfo(full);
                fileSize = (ulong)Math.Max(0L, fi.Length);
                using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                var sb = new StringBuilder(Math.Min((int)Math.Min(fileSize, MaxPreviewBytes), MaxPreviewBytes));
                var chunk = new char[4096];
                int scannedChars = 0;
                bool sawAnyChar = false;
                bool lastWasNewline = false;
                while (scannedChars < MaxLineCountScanBytes)
                {
                    int toRead = Math.Min(chunk.Length, MaxLineCountScanBytes - scannedChars);
                    int n = sr.Read(chunk, 0, toRead);
                    if (n <= 0) break;
                    scannedChars += n;
                    sawAnyChar = true;
                    for (int i = 0; i < n; i++)
                    {
                        char c = chunk[i];
                        if (c == '\n')
                            totalLines++;
                        if (!truncated && c != '\r')
                        {
                            if (sb.Length < MaxPreviewBytes)
                                sb.Append(c);
                            else
                                truncated = true;
                        }
                    }
                    lastWasNewline = chunk[n - 1] == '\n';
                }
                if (sawAnyChar && !lastWasNewline)
                    totalLines++;
                if (fs.Position < fs.Length)
                    truncated = true;
                preview = sb.ToString();
            }
            catch { }
        }

        bool isScript = ext.Equals(".cs", StringComparison.OrdinalIgnoreCase);
        string className = isScript ? Path.GetFileNameWithoutExtension(path) : "";

        WriteUtf8(w, ext);
        WriteUtf8(w, preview);
        w.Write(totalLines);
        w.Write(fileSize);
        w.Write(truncated ? (byte)1 : (byte)0);
        w.Write(isScript ? (byte)1 : (byte)0);
        WriteUtf8(w, className);
    }

    static void WritePrefabAssetPayload(BinaryWriter w, string path, GameObject? root)
    {
        string rootName = root != null ? (root.name ?? "") : Path.GetFileNameWithoutExtension(path);
        int childCount = 0;
        bool isVariant = false;
        string basePrefabPath = "";
        var comps = new List<string>();

        if (root != null && !root.m_Destroyed)
        {
            childCount = CountDescendants(root.transform);
            isVariant = PrefabUtility.GetPrefabAssetType(root) == PrefabAssetType.Variant;
            if (isVariant)
            {
                var src = PrefabUtility.GetCorrespondingObjectFromSource(root);
                if (src != null)
                    basePrefabPath = AssetDatabase.GetAssetPath(src) ?? "";
            }
            var allComps = root.GetComponents<Component>();
            for (int i = 0; i < allComps.Length; i++)
            {
                if (allComps[i] != null)
                    comps.Add(allComps[i].GetType().Name);
            }
        }

        WriteUtf8(w, rootName);
        w.Write((uint)Math.Max(0, childCount));
        w.Write(isVariant ? (byte)1 : (byte)0);
        WriteUtf8(w, basePrefabPath);
        WriteStringList(w, comps);
    }

    static int CountDescendants(Transform t)
    {
        int n = t.childCount;
        int total = n;
        for (int i = 0; i < n; i++)
            total += CountDescendants(t.GetChild(i));
        return total;
    }

    static void WriteSceneAssetPayload(BinaryWriter w, string path)
    {
        bool inBuild = false;
        int buildIndex = -1;
        var scenes = EditorBuildSettings.scenes;
        if (scenes != null)
        {
            int enabledIdx = 0;
            for (int i = 0; i < scenes.Length; i++)
            {
                if (string.Equals(scenes[i].path, path, StringComparison.OrdinalIgnoreCase))
                {
                    inBuild = scenes[i].enabled;
                    buildIndex = scenes[i].enabled ? enabledIdx : -1;
                    break;
                }
                if (scenes[i].enabled) enabledIdx++;
            }
        }
        w.Write(inBuild ? (byte)1 : (byte)0);
        w.Write(buildIndex);
    }

    // ── ShaderListGet & MaterialSetShader ─────────────────────────────────────────────────────

    static BinVal OpShaderListGet()
    {
        var infos = ShaderUtil.GetAllShaderInfo() ?? Array.Empty<ShaderInfo>();
        Array.Sort(infos, static (a, b) => string.Compare(a.name, b.name, StringComparison.OrdinalIgnoreCase));
        var list = new List<BinVal>(infos.Length);
        for (int i = 0; i < infos.Length; i++)
        {
            var info = infos[i];
            if (string.IsNullOrEmpty(info.name)) continue;
            list.Add(BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["name"] = BinVal.Str(info.name),
                ["supported"] = BinVal.Bool(info.supported),
                ["hidden"] = BinVal.Bool(info.name.StartsWith("Hidden/", StringComparison.OrdinalIgnoreCase)),
            }));
        }
        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["shaders"] = BinVal.Arr(list),
        });
    }

    static BinVal? OpMaterialSetShader(ReadOnlySpan<byte> req, ref int pos)
    {
        RequireEditModeOp("material_set_shader");
        RequireWritableProjectOp("material_set_shader");
        string path = ValidateGuiAssetPath(ReadUtf8(req, ref pos), "assetPath");
        string shaderName = ReadUtf8(req, ref pos);
        if (string.IsNullOrEmpty(shaderName))
            throw new GuiOpError("invalid_argument", "Shader name cannot be empty.");

        if (AssetDatabase.LoadMainAssetAtPath(path) is not Material mat)
            throw new GuiOpError("not_found", $"Material asset '{path}' not found.");

        var shader = Shader.Find(shaderName);
        if (shader == null)
            throw new GuiOpError("not_found", $"Shader '{shaderName}' not found.");

        var entry = GetOrCreateCustomEditor(mat, typeof(MaterialEditor));
        if (entry?.Editor is MaterialEditor me)
        {
            me.SetShader(shader, registerUndo: true);
        }
        else
        {
            Undo.RecordObject(mat, "Assign shader");
            mat.shader = shader;
        }

        EditorUtility.SetDirty(mat);
        AssetDatabase.SaveAssetIfDirty(mat);
        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["shaderName"] = BinVal.Str(mat.shader != null ? mat.shader.name : shaderName),
        });
    }
}

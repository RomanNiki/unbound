using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace UnityEngine
{
    public sealed partial class Texture2D
    {
        internal enum ArtifactPixelStorage : byte
        {
            Unsupported = 0,
            Blocks = 1,
            RawBytes = 2,
            HdrFloat = 3,
        }

        internal sealed class ArtifactCacheData
        {
            internal ArtifactPixelStorage Storage;
            internal int Width;
            internal int Height;
            internal int MipCount;
            internal TextureFormat Format;
            internal TextureFormat SourceFormat;
            internal int SourceMips;
            internal bool Linear;
            internal bool IsReadable;
            internal int UsageMode;
            internal bool AlphaIsTransparency;
            internal bool IgnoreMipmapLimit;
            internal string MipmapLimitGroupName;
            internal FilterMode FilterMode;
            internal TextureWrapMode WrapU;
            internal TextureWrapMode WrapV;
            internal TextureWrapMode WrapW;
            internal int AnisoLevel;
            internal float MipMapBias;
            internal byte[] Bytes;
            internal Color[][] HdrMips;
        }

        internal bool TryCaptureForArtifactCache(out ArtifactCacheData data, out string reason)
        {
            data = null;
            reason = null;
            if (IsExternalTexture)
            {
                reason = "external native texture";
                return false;
            }
            if (SourceCrunch)
            {
                reason = "crunch-compressed texture";
                return false;
            }
            if (m_Width <= 0 || m_Height <= 0)
            {
                reason = "invalid texture dimensions";
                return false;
            }
            EnsureImportedMipmapLimitGroup();
            var result = new ArtifactCacheData
            {
                Width = m_Width,
                Height = m_Height,
                MipCount = m_MipCount,
                Format = m_Format,
                Linear = m_Linear,
                IsReadable = m_IsReadable,
                UsageMode = m_UsageMode,
                AlphaIsTransparency = alphaIsTransparency,
                IgnoreMipmapLimit = m_IgnoreMipmapLimit,
                MipmapLimitGroupName = m_MipmapLimitGroupName ?? "",
                FilterMode = filterMode,
                WrapU = wrapModeU,
                WrapV = wrapModeV,
                WrapW = wrapModeW,
                AnisoLevel = anisoLevel,
                MipMapBias = mipMapBias,
            };

            if (SourceBlocks)
            {
                var blocks = CurrentBlocks();
                if (blocks == null || blocks.Length == 0)
                {
                    reason = "block-compressed texture without retained blocks";
                    return false;
                }
                result.Storage = ArtifactPixelStorage.Blocks;
                result.SourceFormat = m_SourceFormat.Value;
                result.SourceMips = m_SourceMips;
                result.Bytes = blocks;
                data = result;
                return true;
            }

            if (Texture2DTexels.FloatStored(m_Format))
            {
                if (m_Hdr == null && m_AssetGuid != null) FetchImportedPixels();
                if (m_Hdr == null && m_Raw != null) DecodeRaw();
                if (m_Hdr == null)
                {
                    reason = $"HDR texture '{m_Name}' has no retained float pixels";
                    return false;
                }
                int mips = Math.Max(1, m_MipCount);
                var levels = new Color[mips][];
                levels[0] = m_Hdr;
                for (int m = 1; m < mips; m++)
                    levels[m] = m_MipHdr != null && m < m_MipHdr.Length && m_MipHdr[m] != null ? m_MipHdr[m] : Array.Empty<Color>();
                result.Storage = ArtifactPixelStorage.HdrFloat;
                result.HdrMips = levels;
                data = result;
                return true;
            }

            byte[] raw;
            try
            {
                raw = GetRawTextureData();
            }
            catch (Exception e)
            {
                reason = $"raw texture read failed ({e.Message})";
                return false;
            }
            if (raw == null || raw.Length == 0)
            {
                reason = $"texture '{m_Name}' has no raw bytes";
                return false;
            }
            result.Storage = ArtifactPixelStorage.RawBytes;
            result.Bytes = raw;
            data = result;
            return true;
        }

        internal static Texture2D RestoreFromArtifactCache(string name, HideFlags flags, ArtifactCacheData d)
        {
            Texture2D tex;
            using (ObjectRegistry.AsAssets())
            {
                tex = new Texture2D
                {
                    m_Name = name ?? "",
                    hideFlags = flags,
                    IsPersistentAsset = true,
                    m_Width = d.Width,
                    m_Height = d.Height,
                    m_MipCount = Math.Max(1, d.MipCount),
                    m_GpuMipCount = Math.Max(1, d.MipCount),
                    m_Linear = d.Linear,
                    m_IsReadable = d.IsReadable,
                    m_UsageMode = d.UsageMode,
                    m_FrozenMipmapLimit = -1,
                    alphaIsTransparency = d.AlphaIsTransparency,
                    m_IgnoreMipmapLimit = d.IgnoreMipmapLimit,
                    m_MipmapLimitGroupLoaded = true,
                    m_PixelsDirty = true,
                };
            }
            tex.SetMipmapLimitGroupInternal(string.IsNullOrEmpty(d.MipmapLimitGroupName) ? null : d.MipmapLimitGroupName);
            tex.SetSamplerQuietly(d.FilterMode, d.WrapU, d.WrapV, d.WrapW, d.AnisoLevel, d.MipMapBias);
            switch (d.Storage)
            {
                case ArtifactPixelStorage.Blocks:
                    tex.m_SourceFormat = d.SourceFormat;
                    tex.m_SourceMips = Math.Max(1, d.SourceMips);
                    tex.m_SourceRaw = d.Bytes;
                    tex.m_Format = d.SourceFormat == TextureFormat.BC6H || BlockFormats.IsAstcHdr(d.SourceFormat)
                        ? TextureFormat.RGBAHalf
                        : TextureFormat.RGBA32;
                    tex.m_BlockCellsDirty = d.IsReadable;
                    break;
                case ArtifactPixelStorage.RawBytes:
                    tex.m_Format = d.Format;
                    tex.m_Raw = d.Bytes;
                    break;
                case ArtifactPixelStorage.HdrFloat:
                    tex.m_Format = d.Format;
                    tex.m_Hdr = d.HdrMips != null && d.HdrMips.Length > 0 ? d.HdrMips[0] : Array.Empty<Color>();
                    if (d.HdrMips != null && d.HdrMips.Length > 1)
                    {
                        tex.m_MipHdr = new Color[d.HdrMips.Length][];
                        tex.m_MipHdr[0] = tex.m_Hdr;
                        for (int m = 1; m < d.HdrMips.Length; m++)
                            tex.m_MipHdr[m] = d.HdrMips[m] is { Length: > 0 } lvl ? lvl : null;
                    }
                    break;
                default:
                    Object.DestroyImmediate(tex, true);
                    return null;
            }
            TextureStreamingManager.OnTextureCreatedOrChanged(tex);
            tex.EnsureUploaded();
            tex.m_ImportUpdateCount = tex.updateCount;
            return tex;
        }
    }

    public sealed partial class Sprite
    {
        internal sealed class ArtifactCacheData
        {
            internal Texture2D Texture;
            internal Rect Rect;
            internal Vector2 Pivot;
            internal float PixelsPerUnit;
            internal Vector4 Border;
            internal SpriteMeshType MeshType;
            internal uint Extrude;
            internal bool IsPolygon;
            internal Vector2[] Vertices;
            internal Vector2[] UV;
            internal ushort[] Triangles;
            internal Vector2[][] PhysicsShape;
            internal Rect? TextureRect;
            internal bool GeometryOverridden;
            internal bool DrawnWithoutTexture;
            internal Vector2? SerializedTextureRectOffset;
            internal AssetGuid SpriteID;
            internal UnityEngine.U2D.SpriteBone[] Bones;
            internal BoneWeight[] BoneWeights;
            internal Matrix4x4[] BindPoses;
            internal Vector3[] Normals;
            internal Vector4[] Tangents;
            internal Color32[] Colors;
            internal Vector2[][] TexCoords;
            internal bool TexCoordsWritten;
            internal SecondarySpriteTexture[] SecondaryTextures;
            internal (string Name, string Guid)[] SecondaryGuids;
            internal SecondarySpriteTexture[] OwnSecondaryTextures;
            internal (string Name, string Guid)[] OwnSecondaryGuids;
            internal bool SecondaryBound;
            internal List<ScriptableObject> ScriptableObjects;
            internal SpritePackingMode PackingMode;
            internal SpritePackingRotation PackingRotation;
            internal float AtlasScale;
        }

        internal ArtifactCacheData CaptureForArtifactCache() => new ArtifactCacheData
        {
            Texture = m_State.m_Texture,
            Rect = m_State.m_Rect,
            Pivot = m_State.m_Pivot,
            PixelsPerUnit = m_State.m_PixelsPerUnit,
            Border = m_State.m_Border,
            MeshType = m_State.m_MeshType,
            Extrude = m_State.m_Extrude,
            IsPolygon = m_State.m_IsPolygon,
            Vertices = m_State.m_Vertices,
            UV = m_State.m_UV,
            Triangles = m_State.m_Triangles,
            PhysicsShape = m_State.m_PhysicsShape,
            TextureRect = m_State.m_TextureRect,
            GeometryOverridden = m_State.m_GeometryOverridden,
            DrawnWithoutTexture = m_State.m_DrawnWithoutTexture,
            SerializedTextureRectOffset = m_State.m_SerializedTextureRectOffset,
            SpriteID = m_State.m_SpriteID,
            Bones = m_State.m_Bones,
            BoneWeights = m_State.m_BoneWeights,
            BindPoses = m_State.m_BindPoses,
            Normals = m_State.m_Normals,
            Tangents = m_State.m_Tangents,
            Colors = m_State.m_Colors,
            TexCoords = m_State.m_TexCoords,
            TexCoordsWritten = m_State.m_TexCoordsWritten,
            SecondaryTextures = m_State.m_SecondaryTextures,
            SecondaryGuids = m_State.m_SecondaryGuids,
            OwnSecondaryTextures = m_State.m_OwnSecondaryTextures,
            OwnSecondaryGuids = m_State.m_OwnSecondaryGuids,
            SecondaryBound = m_State.m_SecondaryBound,
            ScriptableObjects = m_State.m_ScriptableObjects,
            PackingMode = m_State.m_PackingMode,
            PackingRotation = m_State.m_PackingRotation,
            AtlasScale = m_State.m_AtlasScale,
        };

        internal static Sprite CreateShellForArtifactCache(string name, HideFlags flags)
        {
            using (ObjectRegistry.AsAssets())
                return new Sprite { m_Name = name ?? "", hideFlags = flags, IsPersistentAsset = true };
        }

        internal void PopulateFromArtifactCache(ArtifactCacheData d)
        {
            m_State.m_Texture = d.Texture;
            m_State.m_Rect = d.Rect;
            m_State.m_Pivot = d.Pivot;
            m_State.m_PixelsPerUnit = d.PixelsPerUnit;
            m_State.m_Border = d.Border;
            m_State.m_MeshType = d.MeshType;
            m_State.m_Extrude = d.Extrude;
            m_State.m_IsPolygon = d.IsPolygon;
            m_State.m_Vertices = d.Vertices;
            m_State.m_UV = d.UV;
            m_State.m_Triangles = d.Triangles;
            m_State.m_PhysicsShape = d.PhysicsShape;
            m_State.m_TextureRect = d.TextureRect;
            m_State.m_GeometryOverridden = d.GeometryOverridden;
            m_State.m_DrawnWithoutTexture = d.DrawnWithoutTexture;
            m_State.m_SerializedTextureRectOffset = d.SerializedTextureRectOffset;
            m_State.m_SpriteID = d.SpriteID;
            m_State.m_Bones = d.Bones ?? Array.Empty<UnityEngine.U2D.SpriteBone>();
            m_State.m_BoneWeights = d.BoneWeights;
            m_State.m_BindPoses = d.BindPoses ?? Array.Empty<Matrix4x4>();
            m_State.m_Normals = d.Normals;
            m_State.m_Tangents = d.Tangents;
            m_State.m_Colors = d.Colors;
            m_State.m_TexCoords = d.TexCoords;
            m_State.m_TexCoordsWritten = d.TexCoordsWritten;
            m_State.m_SecondaryTextures = d.SecondaryTextures;
            m_State.m_SecondaryGuids = d.SecondaryGuids;
            m_State.m_OwnSecondaryTextures = d.OwnSecondaryTextures;
            m_State.m_OwnSecondaryGuids = d.OwnSecondaryGuids;
            m_State.m_SecondaryBound = d.SecondaryBound;
            m_State.m_ScriptableObjects = d.ScriptableObjects;
            m_State.m_PackingMode = d.PackingMode;
            m_State.m_PackingRotation = d.PackingRotation;
            m_State.m_AtlasScale = d.AtlasScale;
        }
    }

    public partial class Material
    {
        internal static Material CreateShellForArtifactCache(string name, HideFlags flags)
        {
            using (ObjectRegistry.AsAssets())
            {
                var mat = new Material { m_Name = name ?? "", hideFlags = flags, IsPersistentAsset = true };
                return mat;
            }
        }

        internal bool HasUncacheableRuntimeState => m_Buffers.Count > 0 || m_Arrays.Count > 0 || m_Matrices.Count > 0;

        internal void ReadFromArtifactCache(YNode body, IReferenceResolver resolver)
        {
            ReadSerialized(body, resolver);
        }
    }

    public partial class SpeedTreeWindAsset
    {
        internal unsafe bool TryCaptureConfig9Bytes(out int version, out byte[] bytes)
        {
            version = m_Version;
            if (IsSpeedTree8)
            {
                bytes = null;
                return false;
            }
            int size = sizeof(SpeedTreeWindConfig9);
            bytes = new byte[size];
            var cfg = Config;
            fixed (byte* dst = bytes)
                Buffer.MemoryCopy(&cfg, dst, size, size);
            return true;
        }

        internal static unsafe SpeedTreeWindAsset RestoreFromArtifactCache(string name, HideFlags flags, int version, byte[] bytes)
        {
            if (bytes == null || bytes.Length != sizeof(SpeedTreeWindConfig9)) return null;
            SpeedTreeWindConfig9 cfg = default;
            fixed (byte* src = bytes)
                Buffer.MemoryCopy(src, &cfg, sizeof(SpeedTreeWindConfig9), sizeof(SpeedTreeWindConfig9));
            SpeedTreeWindAsset asset;
            using (ObjectRegistry.AsAssets())
            {
                asset = new SpeedTreeWindAsset(version, cfg);
                asset.m_Name = name ?? "";
                asset.SetHideFlagsQuietly(flags);
                asset.IsPersistentAsset = true;
            }
            return asset;
        }
    }

    public sealed partial class Mesh
    {
        internal bool PrepareForArtifactCache(out string skipReason)
        {
            EnsureModelLoaded();
            if (RuntimeSkinWeights != null || m_RawFixedBoneWeights != null || m_RuntimeSkinLayout != null)
            {
                skipReason = $"mesh '{m_Name}' has variable/runtime bone weight layout";
                return false;
            }
            if (m_IndexBuffer != null)
            {
                skipReason = $"mesh '{m_Name}' has custom index buffer";
                return false;
            }
            skipReason = null;
            return true;
        }

        internal void CaptureExtraMetadata(
            out VertexAttributeDescriptor[] layout,
            out bool hasPositionChannel,
            out uint[] boneNameHashes,
            out uint rootBoneNameHash,
            out int compression,
            out (int Slot, VertexAttributeDescriptor Descriptor, int Count, byte[] Bytes)[] packedChannels)
        {
            layout = m_Layout;
            hasPositionChannel = m_HasPositionChannel;
            boneNameHashes = m_BoneNameHashes;
            rootBoneNameHash = m_RootBoneNameHash;
            compression = m_MeshCompression;
            if (m_PackedChannels == null)
            {
                packedChannels = null;
            }
            else
            {
                var list = new List<(int, VertexAttributeDescriptor, int, byte[])>();
                for (int i = 0; i < m_PackedChannels.Length; i++)
                {
                    var ch = m_PackedChannels[i];
                    if (ch != null) list.Add((i, ch.Descriptor, ch.Count, ch.Bytes ?? Array.Empty<byte>()));
                }
                packedChannels = list.Count > 0 ? list.ToArray() : null;
            }
        }

        internal void RestoreExtraMetadata(
            VertexAttributeDescriptor[] layout,
            bool hasPositionChannel,
            uint[] boneNameHashes,
            uint rootBoneNameHash,
            int compression,
            (int Slot, VertexAttributeDescriptor Descriptor, int Count, byte[] Bytes)[] packedChannels)
        {
            m_Layout = layout;
            m_HasPositionChannel = hasPositionChannel;
            m_BoneNameHashes = boneNameHashes;
            m_RootBoneNameHash = rootBoneNameHash;
            m_MeshCompression = compression;
            if (packedChannels == null || packedChannels.Length == 0)
            {
                m_PackedChannels = null;
            }
            else
            {
                m_PackedChannels = new PackedChannel[MaxVertexAttributes];
                foreach (var (slot, desc, count, bytes) in packedChannels)
                {
                    if ((uint)slot < (uint)m_PackedChannels.Length)
                        m_PackedChannels[slot] = new PackedChannel { Descriptor = desc, Count = count, Bytes = bytes };
                }
            }
        }
    }
}

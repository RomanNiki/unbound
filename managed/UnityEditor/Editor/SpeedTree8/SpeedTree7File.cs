using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using UnityEngine;

namespace Unbound.SpeedTree
{
    /// <summary>
    /// A SpeedTree 7 (<c>.spm</c>) file: a gzip-compressed XML model followed immediately by an
    /// uncompressed <c>SRT 07.0.0</c> runtime trailer and a trailing 16-bit one's-complement
    /// checksum. The layout is the one of the Unity 6000.0.71f1 Editor's measured trees
    /// (little-endian, Unity Y-up left-handed coordinate system, float32 vertex attributes); other
    /// signatures, endianness, coordinate systems or packed vertex formats are refused.
    /// </summary>
    internal sealed class SpeedTree7File
    {
        internal static readonly byte[] Signature = Encoding.ASCII.GetBytes("SRT 07.0.0\0\0\0\0\0\0");

        const int HeaderSize = 64;
        const int WindFloatsCount = 333;
        const int WindOptionsOffset = 1396;
        const int StringTableOffset = 1440;
        const int CollisionSize = 36;
        const int HorizontalAndCustomSize = 4 + 32 + 48 + 20;
        const int RenderStateSize = 720;
        const int VertexPropertyCount = 19;
        const int VertexPropertiesOffset = 465;
        const int VertexPropertyStride = 13;
        const int VertexSizeOffset = 712;

        // Vertex property indices in each render state's 19-entry vertex declaration table.
        internal const int PropPosition = 0;
        internal const int PropDiffuseTexCoords = 1;
        internal const int PropNormal = 2;
        internal const int PropLodPosition = 3;
        internal const int PropGeometryTypeHint = 4;
        internal const int PropLeafCardCorner = 5;
        internal const int PropLeafCardLodScalar = 6;
        internal const int PropWindBranchData = 8;
        internal const int PropWindExtraData = 9;
        internal const int PropWindFlags = 10;
        internal const int PropLeafAnchorPoint = 11;
        internal const int PropBranchSeamDiffuse = 13;
        internal const int PropBranchSeamDetail = 14;
        internal const int PropDetailTexCoords = 15;
        internal const int PropTangent = 16;
        internal const int PropLightmapTexCoords = 17;
        internal const int PropAmbientOcclusion = 18;

        internal enum GeometryKind
        {
            Branch,
            Frond,
            Leaf,
            FacingLeaf,
            Mesh,
            Billboard,
        }

        internal struct VertexProperty
        {
            internal byte Format;
            internal byte Count;
            internal byte Offset0, Offset1, Offset2, Offset3;

            internal int Offset(int component) => component switch
            {
                0 => Offset0,
                1 => Offset1,
                2 => Offset2,
                3 => Offset3,
                _ => throw new ArgumentOutOfRangeException(nameof(component)),
            };
        }

        internal sealed class RenderState
        {
            internal int Index;
            internal string[] Textures;
            internal bool HasDetailLayer;
            internal bool HasBranchSeamBlending;
            internal GeometryKind Kind;
            internal int VertexStride;
            internal VertexProperty[] Properties;
        }

        internal sealed class DrawCall
        {
            internal int RenderStateIndex;
            internal int VertexCount;
            internal byte[] VertexBuffer;
            internal uint[] Indices;
        }

        internal sealed class Lod
        {
            internal DrawCall[] DrawCalls;
        }

        internal sealed class Collision
        {
            internal string Name;
            internal SpeedTreeVector3 Position, Position2;
            internal float Radius;
        }

        internal sealed class VerticalBillboard
        {
            internal float Width, Top, Bottom;
            internal Vector4[] TexCoords;
            internal bool[] Rotated;
            internal Vector2[] Vertices;
            internal ushort[] Indices;

            internal bool Present => TexCoords.Length > 0 && Vertices.Length > 0 && Indices.Length > 0;
        }

        internal sealed class LeafGroup
        {
            internal float[] RippleDistance, TumbleFlip, TumbleTwist, TumbleDirectionAdherence, TwitchThrow;
            internal float TwitchSharpness, RollMaxScale, RollMinScale, RollSpeed, RollSeparation, LeewardScalar;
        }

        /// <summary>The wind as an <c>SRT 07.0.0</c> trailer stores it (unscaled file units).</summary>
        internal sealed class Wind
        {
            internal float StrengthResponse, DirectionResponse, AnchorOffset, AnchorDistanceScale,
                GustFrequency, GustStrengthMin, GustStrengthMax, GustDurationMin, GustDurationMax, GustRiseScalar, GustFallScalar;
            internal float[][] Oscillation;
            internal float GlobalHeight, GlobalHeightExponent;
            internal float[] GlobalDistance, GlobalDirectionAdherence;
            internal SpeedTree8File.BranchLevel[] BranchLevels;
            internal LeafGroup[] LeafGroups;
            internal float[] FrondRippleDistance;
            internal float FrondRippleTile, FrondRippleLightingScalar;
            internal float RollingNoiseSize, RollingNoiseTwist, RollingNoiseTurbulence, RollingNoisePeriod,
                RollingNoiseSpeed, RollingBranchFieldMin, RollingBranchLightingAdjust,
                RollingBranchVerticalOffset, RollingLeafRippleMin, RollingLeafTumbleMin;
            internal SpeedTreeVector3 BranchWindAnchor;
            internal float MaxBranchLevel1Length;
            internal bool[] Options;

            internal bool this[SpeedTree8File.WindOption option] => Options[(int)option];

            /// <summary>Best wind quality (<c>0..5</c>) the Unity 6000.0.71f1 Editor computes from
            /// the 28 wind option flags.</summary>
            internal int BestWindQuality
            {
                get
                {
                    if (!this[SpeedTree8File.WindOption.GlobalWind]) return 0;
                    if (this[SpeedTree8File.WindOption.BranchDirectionalFrond1]) return 5;
                    if (this[SpeedTree8File.WindOption.LeafTumble1]) return 4;
                    if (this[SpeedTree8File.WindOption.BranchSimple1]) return 3;
                    if (this[SpeedTree8File.WindOption.LeafRippleVertexNormal1]) return 2;
                    return 1;
                }
            }
        }

        internal SpeedTreeVector3 BoundsMin, BoundsMax;
        internal Wind WindConfig;
        internal string[] Strings;
        internal Collision[] Collisions;
        internal VerticalBillboard Billboard;
        internal RenderState[] RenderStates;
        internal RenderState BillboardRenderState;
        internal Lod[] Lods;

        internal bool HasBillboard => Billboard != null && Billboard.Present;

        /// <summary>16-bit one's-complement checksum over <paramref name="body"/> with 32-bit
        /// wrapping accumulation, matching the 2-byte trailer at the end of an embedded
        /// <c>SRT 07.0.0</c> block.</summary>
        internal static ushort Checksum(ReadOnlySpan<byte> body)
        {
            uint sum = 0;
            int i = 0;
            for (; i + 1 < body.Length; i += 2)
                sum = unchecked(sum + (uint)(body[i] | (body[i + 1] << 8)));
            if (i < body.Length)
                sum = unchecked(sum + body[i]);
            while ((sum >> 16) != 0)
                sum = (sum & 0xffffu) + (sum >> 16);
            return (ushort)~sum;
        }

        /// <summary>Whether <paramref name="data"/> starts with a gzip header (a candidate
        /// <c>.spm</c> file).</summary>
        internal static bool HasGzipHeader(byte[] data) =>
            data != null && data.Length >= 18 && data[0] == 0x1f && data[1] == 0x8b && data[2] == 0x08;

        /// <summary>Locates and validates the embedded <c>SRT 07.0.0</c> block after the gzipped
        /// XML member of a <c>.spm</c> file.</summary>
        internal static ReadOnlySpan<byte> ExtractSrt(byte[] data)
        {
            if (!HasGzipHeader(data))
                throw new FormatException("SpeedTree 7 file does not start with a gzip stream");
            var span = data.AsSpan();
            var sig = Signature.AsSpan();
            int searchFrom = 18;
            while (searchFrom + StringTableOffset + 2 <= data.Length)
            {
                int rel = span.Slice(searchFrom).IndexOf(sig);
                if (rel < 0) break;
                int srtStart = searchFrom + rel;
                int srtLen = data.Length - srtStart;
                if (srtLen >= StringTableOffset + 2)
                {
                    int bodyLen = srtLen - 2;
                    ushort stored = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(srtStart + bodyLen, 2));
                    if (Checksum(span.Slice(srtStart, bodyLen)) == stored && IsValidGzipMember(data, srtStart))
                        return span.Slice(srtStart, bodyLen);
                }
                searchFrom = srtStart + 1;
            }
            throw new FormatException("Embedded SpeedTree 7 data is corrupt or missing a valid SRT 07.0.0 trailer");
        }

        static bool IsValidGzipMember(byte[] data, int length)
        {
            try
            {
                using var ms = new MemoryStream(data, 0, length, writable: false);
                using var gz = new GZipStream(ms, CompressionMode.Decompress);
                var scratch = new byte[4096];
                while (gz.Read(scratch, 0, scratch.Length) > 0) { }
                return true;
            }
            catch (InvalidDataException)
            {
                return false;
            }
        }

        /// <summary>Reads a SpeedTree 7 (<c>.spm</c>) file's bytes.</summary>
        internal static SpeedTree7File Read(byte[] data)
        {
            var srt = ExtractSrt(data);
            return ReadSrtBody(srt);
        }

        /// <summary>Parses a validated <c>SRT 07.0.0</c> body (without the 2-byte trailing checksum).</summary>
        internal static SpeedTree7File ReadSrtBody(ReadOnlySpan<byte> srt)
        {
            if (srt.Length < StringTableOffset || !srt.Slice(0, Signature.Length).SequenceEqual(Signature))
                throw new FormatException("SRT 07.0.0 trailer is truncated or has an invalid signature");
            byte bigEndian = srt[16];
            byte coordSys = srt[17];
            byte texCoordFlip = srt[18];
            if (bigEndian != 0)
                throw new NotSupportedException("Big-endian SpeedTree 7 files are not supported");
            if (coordSys != 3)
                throw new NotSupportedException($"SpeedTree 7 coordinate system {coordSys} is not supported (only Unity Y-up left-handed system 3 is measured)");
            if (texCoordFlip != 0)
                throw new NotSupportedException($"SpeedTree 7 texcoord flip flag {texCoordFlip} is not supported (only 0 is measured)");

            var file = new SpeedTree7File();
            int pos = 20;
            file.BoundsMin = Vec3(srt, ref pos);
            file.BoundsMax = Vec3(srt, ref pos);
            // Skip LOD profile flag + 4 LOD distances (20 bytes) to reach offset 64.
            pos = HeaderSize;
            file.WindConfig = ReadWind(srt, ref pos);
            if (pos != StringTableOffset)
                throw new InvalidOperationException($"Wind parser ended at {pos}, expected {StringTableOffset}");

            file.Strings = ReadStringTable(srt, ref pos);
            file.Collisions = ReadCollisions(srt, ref pos, file.Strings);
            file.Billboard = ReadVerticalBillboard(srt, ref pos);

            // Skip horizontal billboard (4 + 32 + 48) and custom data (20).
            Ensure(srt, pos, HorizontalAndCustomSize);
            pos += HorizontalAndCustomSize;

            // Render states: nRs 3D render states + 1 billboard render state.
            int nRs = CheckedCount(UInt(srt, ref pos), RenderStateSize, srt.Length - pos, "render state count");
            if (nRs == int.MaxValue) throw new FormatException("SpeedTree 7 render state count overflow");
            Ensure(srt, pos, (long)(nRs + 1) * RenderStateSize);
            file.RenderStates = new RenderState[nRs];
            for (int i = 0; i < nRs; i++)
                file.RenderStates[i] = ReadRenderState(srt.Slice(pos + i * RenderStateSize, RenderStateSize), i, isBillboard: false, file.Strings);
            file.BillboardRenderState = ReadRenderState(srt.Slice(pos + nRs * RenderStateSize, RenderStateSize), nRs, isBillboard: true, file.Strings);
            pos += (nRs + 1) * RenderStateSize;

            // Geometry.
            file.Lods = ReadGeometry(srt, ref pos, file.RenderStates);
            return file;
        }

        static float NextFloat(ReadOnlySpan<byte> srt, ref int p)
        {
            float v = BinaryPrimitives.ReadSingleLittleEndian(srt.Slice(p, 4));
            p += 4;
            return v;
        }

        static float[] NextCurve(ReadOnlySpan<byte> srt, ref int p)
        {
            var c = new float[SpeedTree8File.CurveSamples];
            for (int i = 0; i < c.Length; i++) c[i] = NextFloat(srt, ref p);
            return c;
        }

        static Wind ReadWind(ReadOnlySpan<byte> srt, ref int pos)
        {
            Ensure(srt, pos, WindFloatsCount * 4 + SpeedTree8File.WindOptionCount + 16);
            int p = pos;
            var w = new Wind
            {
                StrengthResponse = NextFloat(srt, ref p),
                DirectionResponse = NextFloat(srt, ref p),
                AnchorOffset = NextFloat(srt, ref p),
                AnchorDistanceScale = NextFloat(srt, ref p),
                Oscillation = new float[SpeedTree8File.CurveSamples][],
            };
            for (int i = 0; i < w.Oscillation.Length; i++) w.Oscillation[i] = NextCurve(srt, ref p);
            w.GlobalHeight = NextFloat(srt, ref p);
            w.GlobalHeightExponent = NextFloat(srt, ref p);
            w.GlobalDistance = NextCurve(srt, ref p);
            w.GlobalDirectionAdherence = NextCurve(srt, ref p);
            w.BranchLevels = new SpeedTree8File.BranchLevel[2];
            for (int i = 0; i < 2; i++)
                w.BranchLevels[i] = new SpeedTree8File.BranchLevel
                {
                    Distance = NextCurve(srt, ref p),
                    DirectionAdherence = NextCurve(srt, ref p),
                    Whip = NextCurve(srt, ref p),
                    Turbulence = NextFloat(srt, ref p),
                    Twitch = NextFloat(srt, ref p),
                    TwitchFreqScale = NextFloat(srt, ref p),
                };
            w.LeafGroups = new LeafGroup[2];
            for (int i = 0; i < 2; i++)
                w.LeafGroups[i] = new LeafGroup
                {
                    RippleDistance = NextCurve(srt, ref p),
                    TumbleFlip = NextCurve(srt, ref p),
                    TumbleTwist = NextCurve(srt, ref p),
                    TumbleDirectionAdherence = NextCurve(srt, ref p),
                    TwitchThrow = NextCurve(srt, ref p),
                    TwitchSharpness = NextFloat(srt, ref p),
                    RollMaxScale = NextFloat(srt, ref p),
                    RollMinScale = NextFloat(srt, ref p),
                    RollSpeed = NextFloat(srt, ref p),
                    RollSeparation = NextFloat(srt, ref p),
                    LeewardScalar = NextFloat(srt, ref p),
                };
            w.FrondRippleDistance = NextCurve(srt, ref p);
            w.FrondRippleTile = NextFloat(srt, ref p);
            w.FrondRippleLightingScalar = NextFloat(srt, ref p);
            w.RollingNoiseSize = NextFloat(srt, ref p);
            w.RollingNoiseTwist = NextFloat(srt, ref p);
            w.RollingNoiseTurbulence = NextFloat(srt, ref p);
            w.RollingNoisePeriod = NextFloat(srt, ref p);
            w.RollingNoiseSpeed = NextFloat(srt, ref p);
            w.RollingBranchFieldMin = NextFloat(srt, ref p);
            w.RollingBranchLightingAdjust = NextFloat(srt, ref p);
            w.RollingBranchVerticalOffset = NextFloat(srt, ref p);
            w.RollingLeafRippleMin = NextFloat(srt, ref p);
            w.RollingLeafTumbleMin = NextFloat(srt, ref p);
            w.GustFrequency = NextFloat(srt, ref p);
            w.GustStrengthMin = NextFloat(srt, ref p);
            w.GustStrengthMax = NextFloat(srt, ref p);
            w.GustDurationMin = NextFloat(srt, ref p);
            w.GustDurationMax = NextFloat(srt, ref p);
            w.GustRiseScalar = NextFloat(srt, ref p);
            w.GustFallScalar = NextFloat(srt, ref p);

            w.Options = new bool[SpeedTree8File.WindOptionCount];
            for (int i = 0; i < w.Options.Length; i++) w.Options[i] = srt[p++] != 0;
            w.BranchWindAnchor = new SpeedTreeVector3 { X = NextFloat(srt, ref p), Y = NextFloat(srt, ref p), Z = NextFloat(srt, ref p) };
            w.MaxBranchLevel1Length = NextFloat(srt, ref p);
            pos = p;
            return w;
        }

        static string[] ReadStringTable(ReadOnlySpan<byte> srt, ref int pos)
        {
            int count = CheckedCount(UInt(srt, ref pos), 8, srt.Length - pos, "string table count");
            var lens = new int[count];
            long totalBytes = 0;
            for (int i = 0; i < count; i++)
            {
                UInt(srt, ref pos); // pad
                uint paddedLen = UInt(srt, ref pos);
                if (paddedLen > int.MaxValue) throw new FormatException("SpeedTree 7 string length overflow");
                lens[i] = (int)paddedLen;
                totalBytes += paddedLen;
            }
            Ensure(srt, pos, totalBytes);
            var strings = new string[count];
            for (int i = 0; i < count; i++)
            {
                var raw = srt.Slice(pos, lens[i]);
                int nul = raw.IndexOf((byte)0);
                if (nul >= 0) raw = raw.Slice(0, nul);
                strings[i] = Encoding.UTF8.GetString(raw);
                pos += lens[i];
            }
            return strings;
        }

        static Collision[] ReadCollisions(ReadOnlySpan<byte> srt, ref int pos, string[] strings)
        {
            int count = CheckedCount(UInt(srt, ref pos), CollisionSize, srt.Length - pos, "collision count");
            var list = new Collision[count];
            for (int i = 0; i < count; i++)
            {
                UInt(srt, ref pos); // pad
                uint sidx = UInt(srt, ref pos);
                var p1 = Vec3(srt, ref pos);
                var p2 = Vec3(srt, ref pos);
                float radius = Float(srt, ref pos);
                list[i] = new Collision
                {
                    Name = sidx < strings.Length ? strings[sidx] : "",
                    Position = p1,
                    Position2 = p2,
                    Radius = radius,
                };
            }
            return list;
        }

        static VerticalBillboard ReadVerticalBillboard(ReadOnlySpan<byte> srt, ref int pos)
        {
            Ensure(srt, pos, 16);
            float width = Float(srt, ref pos);
            float top = Float(srt, ref pos);
            float bottom = Float(srt, ref pos);
            int nImages = CheckedCount(UInt(srt, ref pos), 16, srt.Length - pos, "billboard image count");
            var texCoords = new Vector4[nImages];
            for (int i = 0; i < nImages; i++)
                texCoords[i] = new Vector4(Float(srt, ref pos), Float(srt, ref pos), Float(srt, ref pos), Float(srt, ref pos));
            int rotPadded = (nImages + 3) & ~3;
            Ensure(srt, pos, rotPadded);
            var rotated = new bool[nImages];
            for (int i = 0; i < nImages; i++) rotated[i] = srt[pos + i] != 0;
            pos += rotPadded;

            Ensure(srt, pos, 8);
            int nVerts = CheckedCount(UInt(srt, ref pos), 8, srt.Length - pos, "billboard vertex count");
            int nInds = CheckedCount(UInt(srt, ref pos), 2, srt.Length - pos, "billboard index count");
            var verts = new Vector2[nVerts];
            for (int i = 0; i < nVerts; i++)
                verts[i] = new Vector2(Float(srt, ref pos), Float(srt, ref pos));
            int indsPadded = (nInds * 2 + 3) & ~3;
            Ensure(srt, pos, indsPadded);
            var inds = new ushort[nInds];
            for (int i = 0; i < nInds; i++)
            {
                ushort idx = BinaryPrimitives.ReadUInt16LittleEndian(srt.Slice(pos + i * 2, 2));
                if (idx >= nVerts)
                    throw new FormatException($"SpeedTree 7 billboard index {idx} exceeds vertex count {nVerts}");
                inds[i] = idx;
            }
            pos += indsPadded;

            return new VerticalBillboard
            {
                Width = width,
                Top = top,
                Bottom = bottom,
                TexCoords = texCoords,
                Rotated = rotated,
                Vertices = verts,
                Indices = inds,
            };
        }

        static RenderState ReadRenderState(ReadOnlySpan<byte> rs, int index, bool isBillboard, string[] strings)
        {
            var textures = new string[8];
            for (int t = 0; t < 8; t++)
            {
                uint sidx = BinaryPrimitives.ReadUInt32LittleEndian(rs.Slice(8 + 8 * t + 4, 4));
                if (sidx >= strings.Length)
                    throw new FormatException($"SpeedTree 7 render state {index} texture slot {t} references string {sidx} of {strings.Length}");
                textures[t] = strings[sidx];
            }
            bool hasDetail = BinaryPrimitives.ReadUInt32LittleEndian(rs.Slice(124, 4)) != 0;
            bool hasSeam = BinaryPrimitives.ReadUInt32LittleEndian(rs.Slice(172, 4)) != 0;
            GeometryKind kind;
            if (isBillboard) kind = GeometryKind.Billboard;
            else if (rs[236] != 0) kind = GeometryKind.Branch;
            else if (rs[237] != 0) kind = GeometryKind.Frond;
            else if (rs[238] != 0) kind = GeometryKind.Leaf;
            else if (rs[239] != 0) kind = GeometryKind.FacingLeaf;
            else if (rs[240] != 0) kind = GeometryKind.Mesh;
            else throw new NotSupportedException($"SpeedTree 7 render state {index} has an unrecognized geometry kind");

            int stride = rs[VertexSizeOffset];
            var props = new VertexProperty[VertexPropertyCount];
            for (int p = 0; p < VertexPropertyCount; p++)
            {
                int b = VertexPropertiesOffset + p * VertexPropertyStride;
                byte fmt = rs[b];
                byte count = 0;
                for (int c = 0; c < 4; c++)
                    if (rs[b + 1 + c] != 255) count++;
                if (count > 0 && !isBillboard)
                {
                    if (fmt != 0)
                        throw new NotSupportedException($"SpeedTree 7 render state {index} property {p} uses unsupported vertex format {fmt} (only float32 format 0 is measured)");
                    for (int c = 0; c < count; c++)
                    {
                        byte off = rs[b + 9 + c];
                        if (off + 4 > stride)
                            throw new FormatException($"SpeedTree 7 render state {index} property {p} component {c} offset {off}+4 exceeds vertex stride {stride}");
                    }
                }
                props[p] = new VertexProperty
                {
                    Format = fmt,
                    Count = count,
                    Offset0 = rs[b + 9],
                    Offset1 = rs[b + 10],
                    Offset2 = rs[b + 11],
                    Offset3 = rs[b + 12],
                };
            }
            return new RenderState
            {
                Index = index,
                Textures = textures,
                HasDetailLayer = hasDetail,
                HasBranchSeamBlending = hasSeam,
                Kind = kind,
                VertexStride = stride,
                Properties = props,
            };
        }

        static Lod[] ReadGeometry(ReadOnlySpan<byte> srt, ref int pos, RenderState[] renderStates)
        {
            Ensure(srt, pos, 16);
            pos += 12; // 3 reserved u32s
            int nLods = CheckedCount(UInt(srt, ref pos), 24, srt.Length - pos, "LOD count");
            var lodDrawCounts = new int[nLods];
            long totalDraws = 0;
            for (int i = 0; i < nLods; i++)
            {
                uint ndc = UInt(srt, ref pos);
                pos += 20;
                if (ndc > int.MaxValue) throw new FormatException("SpeedTree 7 draw call count overflow");
                lodDrawCounts[i] = (int)ndc;
                totalDraws += ndc;
            }
            Ensure(srt, pos, totalDraws * 40);
            var headers = new (int Lod, int RsIdx, int NVerts, int NInds, bool Is32)[totalDraws];
            int cursor = 0;
            for (int li = 0; li < nLods; li++)
            {
                for (int di = 0; di < lodDrawCounts[li]; di++)
                {
                    uint rsIdx = BinaryPrimitives.ReadUInt32LittleEndian(srt.Slice(pos + 8, 4));
                    uint nVerts = BinaryPrimitives.ReadUInt32LittleEndian(srt.Slice(pos + 12, 4));
                    uint nInds = BinaryPrimitives.ReadUInt32LittleEndian(srt.Slice(pos + 24, 4));
                    bool is32 = srt[pos + 28] != 0;
                    pos += 40;
                    if (rsIdx >= renderStates.Length)
                        throw new FormatException($"SpeedTree 7 LOD {li} draw call {di} uses render state {rsIdx} of {renderStates.Length}");
                    if (nVerts > int.MaxValue || nInds > int.MaxValue)
                        throw new FormatException($"SpeedTree 7 LOD {li} draw call {di} vertex/index count overflow");
                    headers[cursor++] = (li, (int)rsIdx, (int)nVerts, (int)nInds, is32);
                }
            }

            var lods = new Lod[nLods];
            for (int li = 0; li < nLods; li++) lods[li] = new Lod { DrawCalls = new DrawCall[lodDrawCounts[li]] };
            var lodCursors = new int[nLods];
            for (int h = 0; h < headers.Length; h++)
            {
                var (li, rsIdx, nv, ni, is32) = headers[h];
                int stride = renderStates[rsIdx].VertexStride;
                long vbBytes = (long)nv * stride;
                Ensure(srt, pos, vbBytes);
                var vb = srt.Slice(pos, (int)vbBytes).ToArray();
                pos += (int)vbBytes;

                int idxStride = is32 ? 4 : 2;
                long ibBytes = (long)ni * idxStride;
                Ensure(srt, pos, ibBytes);
                var indices = new uint[ni];
                for (int k = 0; k < ni; k++)
                {
                    uint idx = is32
                        ? BinaryPrimitives.ReadUInt32LittleEndian(srt.Slice(pos + k * 4, 4))
                        : BinaryPrimitives.ReadUInt16LittleEndian(srt.Slice(pos + k * 2, 2));
                    if (idx >= (uint)nv)
                        throw new FormatException($"SpeedTree 7 LOD {li} indexes vertex {idx} of {nv}");
                    indices[k] = idx;
                }
                pos += (int)ibBytes;
                int rem = pos & 3;
                if (rem != 0 && pos + (4 - rem) <= srt.Length)
                    pos += 4 - rem;

                lods[li].DrawCalls[lodCursors[li]++] = new DrawCall
                {
                    RenderStateIndex = rsIdx,
                    VertexCount = nv,
                    VertexBuffer = vb,
                    Indices = indices,
                };
            }
            return lods;
        }

        static void Ensure(ReadOnlySpan<byte> srt, int pos, long needed)
        {
            if (needed < 0 || pos < 0 || (long)pos + needed > srt.Length)
                throw new FormatException($"SpeedTree 7 trailer truncated at offset {pos} (need {needed} bytes, length {srt.Length})");
        }

        static int CheckedCount(uint count, int itemBytes, int remaining, string label)
        {
            if (count > int.MaxValue || (long)count * itemBytes > remaining)
                throw new FormatException($"SpeedTree 7 {label} ({count}) exceeds trailer length");
            return (int)count;
        }

        static uint UInt(ReadOnlySpan<byte> srt, ref int pos)
        {
            Ensure(srt, pos, 4);
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(srt.Slice(pos, 4));
            pos += 4;
            return v;
        }

        static float Float(ReadOnlySpan<byte> srt, ref int pos)
        {
            Ensure(srt, pos, 4);
            float v = BinaryPrimitives.ReadSingleLittleEndian(srt.Slice(pos, 4));
            pos += 4;
            return v;
        }

        static SpeedTreeVector3 Vec3(ReadOnlySpan<byte> srt, ref int pos) =>
            new SpeedTreeVector3 { X = Float(srt, ref pos), Y = Float(srt, ref pos), Z = Float(srt, ref pos) };
    }
}

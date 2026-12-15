using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Unbound.Runtime;
using UnityEngine.Rendering;

namespace UnityEngine
{
    /// <summary>
    /// Light probes and the tetrahedralization that interpolates them: a point inside the
    /// probes' hull blends the four probes of its tetrahedron by barycentric weights; a point
    /// outside blends the three of the hull triangle that, moved along its probes' hull rays,
    /// passes through it (Unity's scheme, Cupisz, "Light probe interpolation using tetrahedral
    /// tessellations", GDC 2012). Immutable once built, except for the coefficients, which
    /// LightProbes.bakedProbes replaces as a whole; a LightProbesQuery keeps the set it was
    /// created with.
    /// </summary>
    internal sealed class ProbeSet
    {
        internal struct Cell
        {
            internal int I0, I1, I2, I3;
            internal int N0, N1, N2, N3;
            /// <summary>Inner cells: rows of the matrix taking a point less the fourth probe to
            /// the first three barycentric coordinates. Outer cells: first three columns of the
            /// 3x4 polynomial matrix.</summary>
            internal Vector3 R0, R1, R2;
            /// <summary>Outer cells: fourth column of the 3x4 polynomial matrix (zero for inner
            /// cells).</summary>
            internal Vector3 T;
        }

        internal Vector3[] Positions = Array.Empty<Vector3>();
        internal SphericalHarmonicsL2[] Probes = Array.Empty<SphericalHarmonicsL2>();
        /// <summary>Whether the probes hold baked coefficients. Probes precomputed for realtime GI
        /// only have none: LightProbes.bakedProbes is empty while count is the number of probes
        /// (tests/projects/realtimegi), <see cref="Probes"/> holds zeros and interpolation gives
        /// nothing (<see cref="Evaluate"/>).</summary>
        internal bool Baked = true;
        /// <summary>Whether <see cref="Probes"/> holds the lighting precomputed realtime GI gives
        /// the probes (<see cref="RealtimeGI"/>): alone, or added to their baked lighting.</summary>
        internal bool Realtime;
        /// <summary>The baked coefficients alone while <see cref="Probes"/> holds them with the
        /// realtime lighting added (LightProbes.bakedProbes reads these); else null.</summary>
        internal SphericalHarmonicsL2[] BakedAlone;
        /// <summary>Per probe, the occlusion of the mixed lights by shadow mask channel.</summary>
        internal Vector4[] Occlusion = Array.Empty<Vector4>();
        /// <summary>Channels present in each baked probe. A missing channel contributes zero
        /// when another vertex supplies it; a channel absent from the whole cell returns one.
        /// Null means every channel is present, for sets supplied directly by the runtime.</summary>
        internal byte[] OcclusionChannels;
        internal Cell[] Cells = Array.Empty<Cell>();
        internal Vector3[] HullRays = Array.Empty<Vector3>();
        Vector3 m_Min, m_Max;
        bool m_HasBounds;

        internal void UpdateBounds()
        {
            m_HasBounds = Positions.Length > 0;
            if (!m_HasBounds) return;
            m_Min = m_Max = Positions[0];
            for (int i = 1; i < Positions.Length; i++)
            {
                m_Min = Vector3.Min(m_Min, Positions[i]);
                m_Max = Vector3.Max(m_Max, Positions[i]);
            }
            // The stored bounds use a center and half-size. Their single-precision round trip
            // can put an extremal probe just outside the query bounds (6000.0.71f1 geometry
            // controls). Use the reconstructed extrema for query bounds.
            Vector3 center = (m_Min + m_Max) * 0.5f;
            Vector3 extent = (m_Max - m_Min) * 0.5f;
            m_Min = center - extent;
            m_Max = center + extent;
            // Invalid bounds cannot rule out the finite cells or nearest probes still present.
            m_HasBounds = float.IsFinite(m_Min.x) && float.IsFinite(m_Min.y) && float.IsFinite(m_Min.z)
                && float.IsFinite(m_Max.x) && float.IsFinite(m_Max.y) && float.IsFinite(m_Max.z);
        }

        bool OutsideBounds(Vector3 p) => m_HasBounds &&
            !(p.x >= m_Min.x && p.x <= m_Max.x && p.y >= m_Min.y && p.y <= m_Max.y && p.z >= m_Min.z && p.z <= m_Max.z);

        internal bool UseAmbientOutsideBounds(Vector3 p) =>
            GraphicsSettings.lightProbeOutsideHullStrategy != LightProbeOutsideHullStrategy.kLightProbeSearchTetrahedralHull
            && OutsideBounds(p);

        internal static readonly ProbeSet Empty = new ProbeSet();
        internal int Version;

        /// <summary>Gives the probes baked coefficients (LightProbes.bakedProbes): what
        /// interpolation reads is these plus the lighting realtime GI gives the probes, at once
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/realtimegi
        /// roombakedenvironment-bakedset-now).</summary>
        internal void SetBaked(SphericalHarmonicsL2[] coefficients)
        {
            // The set's own arrays are written in place when they fit (a script may give
            // coefficients in every frame); the caller's array is never kept.
            int count = coefficients.Length;
            var lit = Probes.Length == count ? Probes : new SphericalHarmonicsL2[count];
            if (Realtime)
            {
                var alone = BakedAlone != null && BakedAlone.Length == count ? BakedAlone : new SphericalHarmonicsL2[count];
                for (int i = 0; i < count; i++)
                {
                    // The realtime part: what the probe holds beyond its baked coefficients.
                    SphericalHarmonicsL2 realtime = default;
                    if (i < Probes.Length)
                        realtime = !Baked ? Probes[i] : BakedAlone != null && i < BakedAlone.Length ? Probes[i] + BakedAlone[i] * -1f : default;
                    lit[i] = coefficients[i] + realtime;
                    alone[i] = coefficients[i];
                }
                BakedAlone = alone;
            }
            else
            {
                Array.Copy(coefficients, lit, count);
                BakedAlone = null;
            }
            Probes = lit;
            Baked = true;
            Version++;
        }

        /// <summary>A copy whose coefficients do not change with the original's: what
        /// interpolation reads (not the baked part alone of probes realtime GI lights too).</summary>
        internal ProbeSet Snapshot() => new ProbeSet
        {
            Positions = Positions,
            Probes = (SphericalHarmonicsL2[])Probes.Clone(),
            Baked = Baked,
            Realtime = Realtime,
            Occlusion = Occlusion,
            OcclusionChannels = OcclusionChannels,
            Cells = Cells,
            HullRays = HullRays,
            m_Min = m_Min,
            m_Max = m_Max,
            m_HasBounds = m_HasBounds,
        };

        /// <summary>A deep copy of positions, baked coefficients and occlusion for scene probe
        /// instantiation or async tetrahedralization snapshots.</summary>
        internal ProbeSet CloneData() => new ProbeSet
        {
            Positions = (Vector3[])Positions.Clone(),
            Probes = (SphericalHarmonicsL2[])Probes.Clone(),
            Baked = Baked,
            Realtime = Realtime,
            BakedAlone = BakedAlone != null ? (SphericalHarmonicsL2[])BakedAlone.Clone() : null,
            Occlusion = (Vector4[])Occlusion.Clone(),
            OcclusionChannels = OcclusionChannels != null ? (byte[])OcclusionChannels.Clone() : null,
            Cells = (Cell[])Cells.Clone(),
            HullRays = (Vector3[])HullRays.Clone(),
            m_Min = m_Min,
            m_Max = m_Max,
            m_HasBounds = m_HasBounds,
        };

        /// <summary>
        /// The probes' lighting and occlusion at <paramref name="p"/> as LightProbes'
        /// interpolation queries give it: the cell containing it is walked to from
        /// <paramref name="cell"/> (any index out of range starts at the first) and becomes the
        /// new hint. Outside the probes' axis-aligned bounds, or without probes, there is none: the hint
        /// becomes -1 and false is returned (measured: tests/projects/lightprobes, queries outside
        /// the bounds give the ambient probe, occlusion 1 and index -1). Inside the bounds,
        /// an open hull cell can supply the probe. Probes without baked
        /// lighting (precomputed for realtime GI only) give none either until realtime GI has lit
        /// them (<see cref="Realtime"/>): callers keep the ambient probe.
        /// </summary>
        internal bool Evaluate(Vector3 p, ref int cell, out SphericalHarmonicsL2 sh, out Vector4 occlusion)
        {
            sh = default;
            occlusion = Vector4.one;
            if (Probes.Length == 0 || !(Baked || Realtime) || UseAmbientOutsideBounds(p))
            {
                cell = -1;
                return false;
            }
            if (Cells.Length == 0)
            {
                if (Compat.LightProbesRuntimeMeasured)
                {
                    cell = -1;
                    return false;
                }
                int nearest = Nearest(p);
                sh = Probes[nearest];
                occlusion = OcclusionOf(nearest);
                cell = -1;
                return true;
            }
            Span<float> w = stackalloc float[4];
            int found = Locate(p, cell, w);
            if (found < 0)
            {
                cell = -1;
                return false;
            }
            cell = found;
            Blend(found, w, out sh);
            occlusion = BlendOcclusion(found, w);
            return true;
        }

        /// <summary>The probes blended at <paramref name="p"/> as a renderer gets them, walking the
        /// cells from <paramref name="cell"/> (a renderer's last cell) toward it, outer cells
        /// extrapolating along the hull rays; false without probes or without baked lighting
        /// (see <see cref="Evaluate"/>).</summary>
        internal bool Interpolate(Vector3 p, ref int cell, out SphericalHarmonicsL2 sh) => Interpolate(p, ref cell, out sh, out _);

        /// <summary>As <see cref="Interpolate(Vector3, ref int, out SphericalHarmonicsL2)"/>, with
        /// the probes' occlusion blended the same way (same cell, same fallbacks). Outside the
        /// probes' bounds the occlusion is 1, as <see cref="Evaluate"/> answers it; inside them an
        /// outer cell blends it as it blends the lighting. Both match the Unity 6000.0.71f1 Editor,
        /// tests/projects/shadowmaskmix: a renderer centred on a probe whose baked occlusion is 0,
        /// just outside the stored bounds, is lit unoccluded and
        /// LightProbes.CalculateInterpolatedLightAndOcclusionProbes answers 1 there; a renderer
        /// outside the hull but inside the bounds takes its outer cell's blend (0.13, forward_outer).
        /// Where no cell takes the point (degenerate cells) the nearest probe's occlusion stands in,
        /// unmeasured.</summary>
        internal bool Interpolate(Vector3 p, ref int cell, out SphericalHarmonicsL2 sh, out Vector4 occlusion)
        {
            sh = default;
            occlusion = Vector4.one;
            if (Probes.Length == 0 || !(Baked || Realtime)) return false;
            if (Cells.Length == 0)
            {
                int nearest = Nearest(p);
                sh = Probes[nearest];
                if (!OutsideBounds(p)) occlusion = OcclusionOf(nearest);
                return true;
            }
            Span<float> w = stackalloc float[4];
            int found = Locate(p, cell, w);
            if (found < 0)
            {
                int nearest = Nearest(p);
                sh = Probes[nearest];
                if (!OutsideBounds(p)) occlusion = OcclusionOf(nearest);
                return true;
            }
            cell = found;
            Blend(found, w, out sh);
            if (!OutsideBounds(p)) occlusion = BlendOcclusion(found, w);
            return true;
        }

        /// <summary>Whether a cell lies outside the probes' hull (a hull triangle extended).</summary>
        internal bool IsOuterCell(int cell) => cell >= 0 && cell < Cells.Length && Cells[cell].I3 < 0;

        /// <summary>The cell whose weights of <paramref name="p"/> (in <paramref name="w"/>) are all
        /// non-negative, walked to from <paramref name="start"/>; -1 when none is.</summary>
        int Locate(Vector3 p, int start, Span<float> w)
        {
            int cell = start < 0 || start >= Cells.Length ? 0 : start;
            int previous = -1, beforePrevious = -1;
            for (int steps = 0; steps < Cells.Length; steps++)
            {
                int next = Step(p, cell, w);
                // Every step writes its own weight state, including an open-cell plane rejection,
                // so a two-step cycle cannot blend weights belonging to another cell.
                if (next == cell || cell == beforePrevious) return cell;
                if (next < 0) break;
                beforePrevious = previous;
                previous = cell;
                cell = next;
            }
            // The walk cycled (degenerate cells): try each cell.
            for (int c = 0; c < Cells.Length; c++)
                if (Step(p, c, w) == c) return c;
            return -1;
        }

        int Nearest(Vector3 p)
        {
            int best = 0;
            float bestDistance = float.MaxValue;
            for (int i = 0; i < Positions.Length; i++)
            {
                float d = (Positions[i] - p).sqrMagnitude;
                if (d < bestDistance) { bestDistance = d; best = i; }
            }
            return best;
        }

        Vector4 OcclusionOf(int probe) => probe < Occlusion.Length ? Occlusion[probe] : Vector4.one;

        void Blend(int cell, ReadOnlySpan<float> w, out SphericalHarmonicsL2 sh)
        {
            var c = Cells[cell];
            sh = Probes[c.I0] * w[0] + Probes[c.I1] * w[1] + Probes[c.I2] * w[2];
            if (c.I3 >= 0) sh += Probes[c.I3] * w[3];
        }

        Vector4 BlendOcclusion(int cell, ReadOnlySpan<float> w)
        {
            var c = Cells[cell];
            Vector4 result = Vector4.zero;
            int present = 0;
            for (int k = 0; k < 4; k++)
            {
                int probe = k switch { 0 => c.I0, 1 => c.I1, 2 => c.I2, _ => c.I3 };
                if (probe < 0 || probe >= Occlusion.Length) continue;
                int channels = OcclusionChannels == null ? 15 : OcclusionChannels[probe];
                Vector4 value = Occlusion[probe];
                for (int channel = 0; channel < 4; channel++)
                    if ((channels & (1 << channel)) != 0) result[channel] += value[channel] * w[k];
                present |= channels;
            }
            for (int channel = 0; channel < 4; channel++)
                if ((present & (1 << channel)) == 0) result[channel] = 1f;
            return result;
        }

        /// <summary>The weights of <paramref name="p"/> in a cell: the cell itself when they are
        /// all non-negative, else the neighbor across the face of the most negative one.</summary>
        int Step(Vector3 p, int index, Span<float> w)
        {
            var c = Cells[index];
            if (c.I3 >= 0)
            {
                var d = p - Positions[c.I3];
                w[0] = Vector3.Dot(c.R0, d);
                w[1] = Vector3.Dot(c.R1, d);
                w[2] = Vector3.Dot(c.R2, d);
                w[3] = 1f - w[0] - w[1] - w[2];
                if (w[0] >= 0f && w[1] >= 0f && w[2] >= 0f && w[3] >= 0f) return index;
                int worst = w[0] < w[1] && w[0] < w[2] && w[0] < w[3] ? 0
                    : w[1] < w[2] && w[1] < w[3] ? 1 : w[2] < w[3] ? 2 : 3;
                return worst switch { 0 => c.N0, 1 => c.N1, 2 => c.N2, _ => c.N3 };
            }
            // An outer cell: the hull triangle, its probes moved along their rays.
            Vector3 a = Positions[c.I0], b = Positions[c.I1], e = Positions[c.I2];
            Vector3 ra = Ray(c.I0), rb = Ray(c.I1), re = Ray(c.I2);
            Vector3 e1 = b - a, e2 = e - a;
            // For outward-oriented hull triangles, (e2 x e1) points outward.
            Vector3 normal = new Vector3(
                e1.z * e2.y - e1.y * e2.z,
                e2.z * e1.x - e1.z * e2.x,
                e2.x * e1.y - e2.y * e1.x);
            if (Vector3.Dot(normal, ra + rb + re) < 0f) normal = -normal;
            // Inside the hull: the inner cell across the triangle.
            if (Vector3.Dot(normal, p - a) < 0f)
            {
                w[0] = w[1] = w[2] = 0f;
                w[3] = -1f;
                return c.N3;
            }
            float t = HasOuterMatrix(in c)
                ? OuterRayParameter(in c, p)
                : RayParameter(p, a, b, e, ra, rb, re);
            Vector3 ta = a + ra * t, tb = b + rb * t, te = e + re * t;
            Barycentric(p, ta, tb, te, out w[0], out w[1], out w[2]);
            w[3] = 0f;
            int least = w[0] < w[1] && w[0] < w[2] ? 0 : w[1] < w[2] ? 1 : 2;
            if (w[least] >= 0f) return index;
            return least switch { 0 => c.N0, 1 => c.N1, _ => c.N2 };
        }

        static bool IsFinite(Vector3 v) => float.IsFinite(v.x) && float.IsFinite(v.y) && float.IsFinite(v.z);

        static bool HasOuterMatrix(in Cell c) =>
            (c.R0 != Vector3.zero || c.R1 != Vector3.zero || c.R2 != Vector3.zero || c.T != Vector3.zero)
            && IsFinite(c.R0) && IsFinite(c.R1) && IsFinite(c.R2) && IsFinite(c.T);

        /// <summary>Evaluates an outer cell's precomputed 3x4 polynomial matrix at
        /// <paramref name="p"/> and solves for the ray parameter t (matches the Unity 6000.0.71f1
        /// Editor, tests/projects/lightprobes).</summary>
        internal static float OuterRayParameter(in Cell c, Vector3 p)
        {
            float c0 = ((c.R0.x * p.x + c.R0.y * p.y) + c.R0.z * p.z) + c.T.x;
            float c1 = ((c.R1.x * p.x + c.R1.y * p.y) + c.R1.z * p.z) + c.T.y;
            float c2 = ((c.R2.x * p.x + c.R2.y * p.y) + c.R2.z * p.z) + c.T.z;
            if (c.I3 == -1)
            {
                const double OneThird = 1.0 / 3.0;
                const double TwoPi = 6.2831854820251465;
                const double FourPi = 12.566370964050293;
                double a = c0 * OneThird;
                double pCoeff = c1 * OneThird - a * a;
                double qCoeff = c2 * 0.5 + (a * a * a - a * c1 * 0.5);
                double disc = pCoeff * pCoeff * pCoeff + qCoeff * qCoeff;
                if (disc > 0.0)
                {
                    double sqrtDisc = Math.Sqrt(disc);
                    double r = qCoeff > 0.0 ? -(sqrtDisc + qCoeff) : sqrtDisc - qCoeff;
                    double u = r > 0.0 ? Math.Pow(r, OneThird) : r < 0.0 ? -Math.Pow(-r, OneThird) : 0.0;
                    double root = u != 0.0 ? (-a - pCoeff / u) + u : -a;
                    return (float)root;
                }
                double rad = Math.Sqrt(Math.Max(0.0, -pCoeff * pCoeff * pCoeff));
                double phi = rad != 0.0 ? Math.Acos(Math.Clamp(-qCoeff / rad, -1.0, 1.0)) : 0.0;
                double s = Math.Pow(rad, OneThird);
                double factor = s != 0.0 ? s - pCoeff / s : 0.0;
                double r0 = factor * Math.Cos(phi * OneThird) - a;
                double r1 = factor * Math.Cos((phi + TwoPi) * OneThird) - a;
                double r2 = factor * Math.Cos((phi + FourPi) * OneThird) - a;
                double best = double.MaxValue;
                if (r0 >= 0.0 && r0 < best) best = r0;
                if (r1 >= 0.0 && r1 < best) best = r1;
                if (r2 >= 0.0 && r2 < best) best = r2;
                if (best == double.MaxValue) best = Math.Max(r0, Math.Max(r1, r2));
                return (float)best;
            }
            if (MathF.Abs(c0) >= 1e-5f)
            {
                float d = c1 * c1 - 4f * c0 * c2;
                return d >= 0f ? (MathF.Sqrt(d) - c1) * (0.5f / c0) : 0f;
            }
            if (MathF.Abs(c1) > 1e-5f) return -c2 / c1;
            return 0f;
        }

        Vector3 Ray(int probe) => probe < HullRays.Length ? HullRays[probe] : Vector3.zero;

        /// <summary>The smallest t ≥ 0 at which the triangle (a + t·ra, b + t·rb, c + t·rc)
        /// passes through p: a root of the cubic det(b(t) − a(t), c(t) − a(t), p − a(t)).</summary>
        static float RayParameter(Vector3 p, Vector3 a, Vector3 b, Vector3 c, Vector3 ra, Vector3 rb, Vector3 rc)
        {
            // u = u0 + t·u1, v = v0 + t·v1, w = w0 + t·w1; det = u · (v × w).
            Vector3 u0 = b - a, u1 = rb - ra, v0 = c - a, v1 = rc - ra, w0 = p - a, w1 = -ra;
            Vector3 x0 = Vector3.Cross(v0, w0);
            Vector3 x1 = Vector3.Cross(v0, w1) + Vector3.Cross(v1, w0);
            Vector3 x2 = Vector3.Cross(v1, w1);
            double k0 = Vector3.Dot(u0, x0);
            double k1 = Vector3.Dot(u0, x1) + Vector3.Dot(u1, x0);
            double k2 = Vector3.Dot(u0, x2) + Vector3.Dot(u1, x1);
            double k3 = Vector3.Dot(u1, x2);
            double best = double.MaxValue;
            Span<double> roots = stackalloc double[3];
            int count = CubicRoots(k3, k2, k1, k0, roots);
            for (int i = 0; i < count; i++)
                if (roots[i] >= -1e-6 && roots[i] < best) best = roots[i];
            return best == double.MaxValue ? 0f : (float)Math.Max(best, 0.0);
        }

        static int CubicRoots(double a, double b, double c, double d, Span<double> roots)
        {
            double scale = Math.Max(Math.Max(Math.Abs(a), Math.Abs(b)), Math.Max(Math.Abs(c), Math.Abs(d)));
            if (scale == 0) return 0;
            if (Math.Abs(a) < 1e-9 * scale)
            {
                if (Math.Abs(b) < 1e-9 * scale)
                {
                    if (Math.Abs(c) <= 1e-12 * scale) return 0;
                    roots[0] = -d / c;
                    return 1;
                }
                double disc = c * c - 4 * b * d;
                if (disc < 0) return 0;
                double s = Math.Sqrt(disc);
                roots[0] = (-c - s) / (2 * b);
                roots[1] = (-c + s) / (2 * b);
                return 2;
            }
            // Depressed cubic t³ + pt + q by t = x − b/3a.
            double bn = b / a, cn = c / a, dn = d / a;
            double p = cn - bn * bn / 3, q = 2 * bn * bn * bn / 27 - bn * cn / 3 + dn;
            double shift = -bn / 3;
            double disc3 = q * q / 4 + p * p * p / 27;
            if (disc3 > 0)
            {
                double s = Math.Sqrt(disc3);
                roots[0] = Math.Cbrt(-q / 2 + s) + Math.Cbrt(-q / 2 - s) + shift;
                return 1;
            }
            else if (p == 0)
            {
                roots[0] = shift;
                return 1;
            }
            else
            {
                double r = 2 * Math.Sqrt(-p / 3);
                double phi = Math.Acos(Math.Clamp(3 * q / (p * r), -1, 1)) / 3;
                for (int k = 0; k < 3; k++) roots[k] = r * Math.Cos(phi - 2 * Math.PI * k / 3) + shift;
                return 3;
            }
        }

        /// <summary>Barycentric coordinates of <paramref name="p"/> on 3D triangle
        /// (<paramref name="a"/>, <paramref name="b"/>, <paramref name="c"/>) by projecting onto
        /// the coordinate plane orthogonal to the triangle normal's dominant axis (matches the
        /// Unity 6000.0.71f1 Editor, tests/projects/lightprobes).</summary>
        static void Barycentric(Vector3 p, Vector3 a, Vector3 b, Vector3 c, out float wa, out float wb, out float wc)
        {
            Vector3 e1 = b - a, e2 = c - a;
            float nx = e1.y * e2.z - e1.z * e2.y;
            float ny = e1.z * e2.x - e1.x * e2.z;
            float nz = e1.x * e2.y - e1.y * e2.x;
            float ax = MathF.Abs(nx), ay = MathF.Abs(ny), az = MathF.Abs(nz);
            float den, u0, u1;
            if (ax >= ay && ax >= az)
            {
                den = nx;
                u0 = (p.y - b.y) * (b.z - c.z) - (b.y - c.y) * (p.z - b.z);
                u1 = (p.y - c.y) * (c.z - a.z) - (c.y - a.y) * (p.z - c.z);
            }
            else if (ay >= az)
            {
                den = -ny;
                u0 = (p.x - b.x) * (b.z - c.z) - (b.x - c.x) * (p.z - b.z);
                u1 = (p.x - c.x) * (c.z - a.z) - (c.x - a.x) * (p.z - c.z);
            }
            else
            {
                den = nz;
                u0 = (p.x - b.x) * (b.y - c.y) - (b.x - c.x) * (p.y - b.y);
                u1 = (p.x - c.x) * (c.y - a.y) - (c.x - a.x) * (p.y - c.y);
            }
            if (MathF.Abs(den) < 1e-12f)
            {
                wa = 1f; wb = wc = 0f;
                return;
            }
            float inv = 1f / den;
            wa = u0 * inv;
            wb = u1 * inv;
            wc = (1f - wa) - wb;
        }

        /// <summary>The probe set of a lighting data's `probes`.</summary>
        internal static ProbeSet FromJson(JsonElement json)
        {
            var set = new ProbeSet();
            var positions = LightingDataReply.Singles(json.GetProperty("positions"));
            var coefficients = LightingDataReply.Singles(json.GetProperty("coefficients"));
            int count = positions.Length / 3;
            set.Positions = new Vector3[count];
            set.Probes = new SphericalHarmonicsL2[count];
            set.Occlusion = new Vector4[count];
            set.OcclusionChannels = new byte[count];
            set.Baked = coefficients.Length > 0;
            for (int i = 0; i < count; i++)
            {
                set.Positions[i] = new Vector3(positions[3 * i], positions[3 * i + 1], positions[3 * i + 2]);
                if (set.Baked)
                    for (int k = 0; k < 27; k++) set.Probes[i][k / 9, k % 9] = coefficients[27 * i + k];
                set.Occlusion[i] = Vector4.one;
            }
            if (json.TryGetProperty("occlusion", out var occlusion))
            {
                int i = 0;
                foreach (var o in occlusion.EnumerateArray())
                {
                    if (i >= count) break;
                    var channels = Ints(o.GetProperty("channels"));
                    set.Occlusion[i] = ProbeOcclusion(Ints(o.GetProperty("lights")), LightingDataReply.Singles(o.GetProperty("values")), channels);
                    foreach (int channel in channels)
                        if (channel >= 0 && channel < 4) set.OcclusionChannels[i] |= (byte)(1 << channel);
                    i++;
                }
            }
            var rays = LightingDataReply.Singles(json.GetProperty("hullRays"));
            set.HullRays = new Vector3[rays.Length / 3];
            for (int i = 0; i < set.HullRays.Length; i++)
                set.HullRays[i] = new Vector3(rays[3 * i], rays[3 * i + 1], rays[3 * i + 2]);
            var cells = new List<Cell>();
            foreach (var t in json.GetProperty("tetrahedra").EnumerateArray())
            {
                var idx = Ints(t.GetProperty("indices"));
                var n = Ints(t.GetProperty("neighbors"));
                var m = LightingDataReply.Singles(t.GetProperty("matrix"));
                cells.Add(new Cell
                {
                    I0 = idx[0], I1 = idx[1], I2 = idx[2], I3 = idx[3],
                    N0 = n[0], N1 = n[1], N2 = n[2], N3 = n[3],
                    R0 = new Vector3(m[0], m[1], m[2]),
                    R1 = new Vector3(m[4], m[5], m[6]),
                    R2 = new Vector3(m[8], m[9], m[10]),
                    T = new Vector3(m[3], m[7], m[11]),
                });
            }
            set.Cells = cells.ToArray();
            set.UpdateBounds();
            return set;
        }

        /// <summary>A probe's occlusion vector: by shadow mask channel, the occlusion of the mixed
        /// light baked into it; channels no light uses are 1.</summary>
        internal static Vector4 ProbeOcclusion(int[] lights, float[] values, int[] channels)
        {
            var v = Vector4.zero;
            int present = 0;
            for (int k = 0; k < 4 && k < channels.Length && k < values.Length; k++)
                if (channels[k] >= 0 && channels[k] < 4)
                {
                    v[channels[k]] += values[k];
                    present |= 1 << channels[k];
                }
            for (int channel = 0; channel < 4; channel++)
                if ((present & (1 << channel)) == 0) v[channel] = 1f;
            return v;
        }

        static int[] Ints(JsonElement array)
        {
            var values = new int[array.GetArrayLength()];
            int i = 0;
            foreach (var v in array.EnumerateArray()) values[i++] = v.GetInt32();
            return values;
        }
    }

    /// <summary>
    /// A scene's baked light probes. The first loaded scene's are LightmapSettings.lightProbes;
    /// the probes of scenes loaded additively join them, and those of unloaded scenes leave them,
    /// only when they are tetrahedralized again (Tetrahedralize, TetrahedralizeAsync), as in the
    /// Editor: a load or unload raises needsRetetrahedralization and the interpolation keeps the
    /// previous set until then (measured: tests/projects/lightprobes).
    /// </summary>
    [ClassId(258)]
    public sealed partial class LightProbes : Object
    {
        internal void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            var set = new ProbeSet { Baked = false };
            var data = body.Get("m_Data");
            var posList = new List<Vector3>();
            if (data?.Get("m_Positions") is { } posNode)
                foreach (var p in posNode.Seq())
                    posList.Add(new Vector3(p.Float("x"), p.Float("y"), p.Float("z")));
            int count = posList.Count;
            set.Positions = count > 0 ? posList.ToArray() : Array.Empty<Vector3>();
            set.Probes = count > 0 ? new SphericalHarmonicsL2[count] : Array.Empty<SphericalHarmonicsL2>();
            set.Occlusion = count > 0 ? new Vector4[count] : Array.Empty<Vector4>();
            set.OcclusionChannels = count > 0 ? new byte[count] : Array.Empty<byte>();
            for (int i = 0; i < count; i++) set.Occlusion[i] = Vector4.one;

            if (body.Get("m_BakedCoefficients") is { } coeffNode)
            {
                int i = 0;
                foreach (var shNode in coeffNode.Seq())
                {
                    set.Baked = true;
                    if (i >= count) break;
                    var sh = new SphericalHarmonicsL2();
                    for (int k = 0; k < SphericalHarmonicsL2.CoefficientCount; k++)
                        sh.SetCoefficient(k, shNode.Float($"sh[{k,2}]"));
                    set.Probes[i++] = sh;
                }
            }
            if (body.Get("m_BakedLightOcclusion") is { } occNode)
            {
                int i = 0;
                int[] lights = new int[4];
                float[] values = new float[4];
                int[] channels = new int[4];
                foreach (var o in occNode.Seq())
                {
                    if (i >= count) break;
                    ReadFourInts(o.Get("m_ProbeOcclusionLightIndex"), lights);
                    ReadFourFloats(o.Get("m_Occlusion"), values);
                    ReadFourInts(o.Get("m_OcclusionMaskChannel"), channels);
                    set.Occlusion[i] = ProbeSet.ProbeOcclusion(lights, values, channels);
                    byte mask = 0;
                    for (int k = 0; k < 4; k++)
                        if (channels[k] >= 0 && channels[k] < 4) mask |= (byte)(1 << channels[k]);
                    set.OcclusionChannels[i] = mask;
                    i++;
                }
            }
            var tetRoot = data?.Get("m_Tetrahedralization");
            var rayList = new List<Vector3>();
            if (tetRoot?.Get("m_HullRays") is { } rayNode)
                foreach (var r in rayNode.Seq())
                    rayList.Add(new Vector3(r.Float("x"), r.Float("y"), r.Float("z")));
            set.HullRays = rayList.Count > 0 ? rayList.ToArray() : Array.Empty<Vector3>();
            if (tetRoot?.Get("m_Tetrahedra") is { } tetNode)
            {
                var cells = new List<ProbeSet.Cell>();
                foreach (var t in tetNode.Seq())
                {
                    var m = t.Get("matrix");
                    cells.Add(new ProbeSet.Cell
                    {
                        I0 = t.Int("indices[0]"), I1 = t.Int("indices[1]"),
                        I2 = t.Int("indices[2]"), I3 = t.Int("indices[3]"),
                        N0 = t.Int("neighbors[0]"), N1 = t.Int("neighbors[1]"),
                        N2 = t.Int("neighbors[2]"), N3 = t.Int("neighbors[3]"),
                        R0 = m != null ? new Vector3(m.Float("e00"), m.Float("e01"), m.Float("e02")) : Vector3.zero,
                        R1 = m != null ? new Vector3(m.Float("e10"), m.Float("e11"), m.Float("e12")) : Vector3.zero,
                        R2 = m != null ? new Vector3(m.Float("e20"), m.Float("e21"), m.Float("e22")) : Vector3.zero,
                        T = m != null ? new Vector3(m.Float("e03"), m.Float("e13"), m.Float("e23")) : Vector3.zero,
                    });
                }
                set.Cells = cells.Count > 0 ? cells.ToArray() : Array.Empty<ProbeSet.Cell>();
            }
            set.UpdateBounds();
            m_Self = set;
            m_Set = set;
        }

        static void ReadFourInts(YNode node, int[] dst)
        {
            dst[0] = dst[1] = dst[2] = dst[3] = -1;
            if (node == null) return;
            if (node.Kind == YKind.Seq)
            {
                int k = 0;
                foreach (var item in node.Seq())
                {
                    if (k >= 4) break;
                    dst[k++] = item.AsInt(-1);
                }
                return;
            }
            if (node.Kind == YKind.Scalar && node.Scalar is { Length: 8 } hex)
            {
                for (int k = 0; k < 4; k++)
                {
                    if (byte.TryParse(hex.AsSpan(2 * k, 2), System.Globalization.NumberStyles.HexNumber,
                        System.Globalization.CultureInfo.InvariantCulture, out byte b))
                        dst[k] = (sbyte)b;
                }
            }
        }

        static void ReadFourFloats(YNode node, float[] dst)
        {
            dst[0] = dst[1] = dst[2] = dst[3] = 0f;
            if (node == null || node.Kind != YKind.Seq) return;
            int k = 0;
            foreach (var item in node.Seq())
            {
                if (k >= 4) break;
                dst[k++] = item.AsFloat();
            }
        }
        /// <summary>The scene's own probes and cells.</summary>
        internal ProbeSet m_Self = ProbeSet.Empty;
        /// <summary>The non-active or legacy set for this object (starts as <see cref="m_Self"/>;
        /// cleared to empty on Single-load replacement).</summary>
        internal ProbeSet m_Set = ProbeSet.Empty;
        /// <summary>True after <see cref="SetPositionsSelf"/> changed <see cref="m_Self"/>'s
        /// positions so the next tetrahedralization rebuilds cells even when this scene is alone.</summary>
        bool m_PositionsDirty;

        /// <summary>The global tetrahedralized render probe set used by interpolation queries,
        /// renderers and the active scene's <see cref="LightmapSettings.lightProbes"/>
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/lightprobes async-perscene.jsonl).</summary>
        static ProbeSet s_RenderSet = ProbeSet.Empty;

        static readonly Queue<Task<ProbeSet>> s_PendingAsync = new Queue<Task<ProbeSet>>();
        static int s_AsyncEpoch;

        static void ClearPendingAsync()
        {
            s_PendingAsync.Clear();
            s_AsyncEpoch++;
        }

        internal static ProbeSet CurrentRenderSet
        {
            get
            {
                if (!Compat.LightProbesRuntimeMeasured) return LightmapSettings.lightProbes?.m_Set ?? ProbeSet.Empty;
                // Honor direct ProbeSet replacement on the active LightProbes object (e.g. ProbeGeometry).
                if (LightmapSettings.lightProbes is { } active
                    && !ReferenceEquals(active.m_Set, active.m_Self)
                    && !ReferenceEquals(active.m_Set, ProbeSet.Empty))
                    return active.m_Set;
                return s_RenderSet;
            }
        }

        internal static void SetRenderProbes(LightProbes probes) =>
            s_RenderSet = probes != null ? probes.m_Set : ProbeSet.Empty;

        ProbeSet ActiveSet => Compat.LightProbesRuntimeMeasured && ReferenceEquals(this, LightmapSettings.lightProbes)
            ? CurrentRenderSet
            : m_Set;

        LightProbes() { }

        public Vector3[] positions => (Vector3[])ActiveSet.Positions.Clone();
        public int count => ActiveSet.Positions.Length;
        public int countSelf => m_Self.Positions.Length;
        public int cellCount => ActiveSet.Cells.Length;
        public int cellCountSelf => m_Self.Cells.Length;

        public SphericalHarmonicsL2[] bakedProbes
        {
            get
            {
                var set = ActiveSet;
                return set.Baked ? (SphericalHarmonicsL2[])(set.BakedAlone ?? set.Probes).Clone() : Array.Empty<SphericalHarmonicsL2>();
            }
            set
            {
                var target = ActiveSet;
                if (value == null || value.Length != target.Positions.Length)
                {
                    Debug.LogError($"Coefficients array must have probeCount ({target.Positions.Length}) elements.");
                    return;
                }
                if (!ReferenceEquals(target, ProbeSet.Empty))
                    target.SetBaked(value);
            }
        }

        [global::System.ComponentModel.@EditorBrowsableAttribute((global::System.ComponentModel.EditorBrowsableState)1)] [global::System.@ObsoleteAttribute("Use bakedProbes instead.", true)]
        public float[] coefficients
        {
            get
            {
                var probes = bakedProbes;
                var flat = new float[probes.Length * 27];
                for (int i = 0; i < probes.Length; i++)
                    for (int k = 0; k < 27; k++) flat[i * 27 + k] = probes[i][k / 9, k % 9];
                return flat;
            }
            set
            {
                var target = ActiveSet;
                if (value == null || value.Length != target.Probes.Length * 27)
                {
                    Debug.LogError($"Coefficients array must have 27*probeCount ({target.Probes.Length * 27}) elements.");
                    return;
                }
                var probes = new SphericalHarmonicsL2[target.Probes.Length];
                for (int i = 0; i < probes.Length; i++)
                    for (int k = 0; k < 27; k++) probes[i][k / 9, k % 9] = value[i * 27 + k];
                bakedProbes = probes;
            }
        }

        public Vector3[] GetPositionsSelf() => (Vector3[])m_Self.Positions.Clone();

        /// <summary>Replaces this object's own probe positions, optionally rejecting pairs closer
        /// than 0.05 m, and raises <see cref="needsRetetrahedralization"/> on success (matches the
        /// Unity 6000.0.71f1 Editor, tests/projects/lightprobes async-perscene.jsonl).</summary>
        public bool SetPositionsSelf(Vector3[] positions, bool checkForDuplicatePositions)
        {
            var next = positions ?? Array.Empty<Vector3>();
            if (checkForDuplicatePositions && ProbeTetrahedralization.HasDuplicatePositions(next))
            {
                Debug.LogError("LightProbes.SetPositionsSelf failed because duplicate probe positions were found.");
                return false;
            }
            if (next.Length != m_Self.Positions.Length)
            {
                Debug.LogError($"LightProbes.SetPositionsSelf failed because the number of positions ({next.Length}) does not match the number of light probes ({m_Self.Positions.Length}).");
                return false;
            }
            var prevSelf = m_Self;
            var updated = prevSelf.CloneData();
            updated.Positions = (Vector3[])next.Clone();
            updated.UpdateBounds();
            m_Self = updated;
            if (Compat.LightProbesRuntimeMeasured && ReferenceEquals(m_Set, prevSelf))
                m_Set = updated;
            m_PositionsDirty = true;
            needsRetetrahedralization?.Invoke();
            return true;
        }

        public static event Action lightProbesUpdated;
        public static event Action tetrahedralizationCompleted;
        public static event Action needsRetetrahedralization;

        internal static void RaiseUpdated() => lightProbesUpdated?.Invoke();

        /// <summary>The loaded scenes with baked probes (by scene handle), in load order: the sets
        /// a tetrahedralization combines.</summary>
        static readonly List<(int Scene, LightProbes Probes)> s_Scenes = new List<(int, LightProbes)>();
        /// <summary>Each scene's own probes object, by scene handle. It outlives the scene's load
        /// membership: GetSharedLightProbesForScene answers it while the scene is valid, also during
        /// its sceneUnloaded (measured: tests/projects/lightprobes lifecycle.jsonl).</summary>
        static readonly Dictionary<int, LightProbes> s_Own = new Dictionary<int, LightProbes>();
        /// <summary>Each scene's instantiated clone created by
        /// <see cref="GetInstantiatedLightProbesForScene"/>, by scene handle.</summary>
        static readonly Dictionary<int, LightProbes> s_Instantiated = new Dictionary<int, LightProbes>();

        /// <summary>
        /// The probes object last given to a project Lighting Data asset's baked probes, keyed by
        /// the scene's m_LightingDataAsset reference (guid and fileID), held only weakly.
        /// <para>Documented (Scripting API 6000.0, LightProbes.GetSharedLightProbesForScene): modifying
        /// the returned object "may affect all currently loaded versions of the scene, or change
        /// the light probe data stored in Lighting Data assets". That remark is a hazard, not an
        /// identity guarantee. Keying the object by its Lighting Data asset, and so giving every
        /// loaded version of a scene and every scene naming that asset one object, is an Unbound
        /// mechanism inferred from it (not measured). The reply carries no fileID of the probes
        /// sub-object, so the Lighting Data reference stands for it one to one.</para>
        /// <para>Measured (Unity 6000.0.71f1 only, tests/projects/lightprobes Reference
        /// lifecycle.jsonl rows 23-29 and creation-ownership.jsonl seq 69-80, Single loads whose
        /// witnesses still hold the earlier object): the load gives that same object back with the
        /// scene's whole set.</para>
        /// <para>Not measured, Unbound's behaviour: an object nothing references any more is reused
        /// only until the CLR collects it, so whether its instance id comes back depends on GC
        /// timing (Unity's unused-asset unloading follows reachability instead, Scripting API
        /// 6000.0 Resources.UnloadUnusedAssets); no test asserts it.
        /// References outside the project (null, local, built-in resources, AssetBundle files),
        /// AssetBundle scenes, scenes without a registered handle or project path (run-time
        /// scenes, handle 0) are not keyed: they get the object their read gives, as before.</para>
        /// <para>It outlives ResetScenes (LightmapSettings.Reset), which every Single load's first
        /// lighting data runs before its probes arrive; tests isolate it with
        /// <see cref="SaveSources"/> and <see cref="RestoreSources"/>.</para>
        /// </summary>
        static readonly Dictionary<(string Guid, long FileId), WeakReference<LightProbes>> s_BySource =
            new Dictionary<(string, long), WeakReference<LightProbes>>();

        /// <summary>Test isolation: the identity map as it is, for <see cref="RestoreSources"/>.</summary>
        internal static KeyValuePair<(string Guid, long FileId), WeakReference<LightProbes>>[] SaveSources() =>
            new List<KeyValuePair<(string, long), WeakReference<LightProbes>>>(s_BySource).ToArray();

        /// <summary>Test isolation: puts back a map <see cref="SaveSources"/> returned (an empty
        /// array clears it).</summary>
        internal static void RestoreSources(KeyValuePair<(string Guid, long FileId), WeakReference<LightProbes>>[] saved)
        {
            s_BySource.Clear();
            foreach (var entry in saved) s_BySource[entry.Key] = entry.Value;
        }

        internal static void ResetScenes()
        {
            s_Scenes.Clear();
            s_Own.Clear();
            s_Instantiated.Clear();
            s_RenderSet = ProbeSet.Empty;
            ClearPendingAsync();
        }

        internal static bool TryGetSharedForScene(int scene, out LightProbes probes) =>
            s_Own.TryGetValue(scene, out probes);

        /// <summary>Updates the active scene's shared light probes entry after a live
        /// <c>Lightmapping.SetLightingDataAssetForScene</c> reload (matches Unity 6000.0.71f1,
        /// tests/projects/lightingdatasetter).</summary>
        internal static void SetActiveReloadProbes(int activeScene, LightProbes probes)
        {
            if (probes != null) s_Own[activeScene] = probes;
            else s_Own.Remove(activeScene);
        }

        /// <summary>A scene's baked probes as its lighting data (<paramref name="lightingData"/>,
        /// the scene's m_LightingDataAsset) gives them: the object is made here, so the one
        /// <see cref="Kept"/> may drop has never been handed out (the production entry,
        /// BakedLighting.Read).</summary>
        internal static void SceneLoaded(int scene, Unbound.Runtime.ObjectRef lightingData, JsonElement probes) =>
            SceneLoaded(scene, lightingData, FromJson(probes));

        /// <summary>A scene's baked probes without a Lighting Data identity: the object is the
        /// scene's as given (no reuse).</summary>
        internal static void SceneLoaded(int scene, LightProbes probes) => SceneLoaded(scene, default, probes);

        /// <summary>A scene's baked probes, loaded: the first become the current probes; those of
        /// a scene loaded beside them wait for the next tetrahedralization.
        /// <paramref name="fresh"/> must be an object made for this call and not handed out yet
        /// (as FromJson's in the overload above); <see cref="Kept"/> unregisters it when the
        /// identity already has an object, and never unregisters one this API has handed out.</summary>
        internal static void SceneLoaded(int scene, Unbound.Runtime.ObjectRef lightingData, LightProbes fresh)
        {
            var probes = Kept(scene, lightingData, fresh);
            bool alreadyStaged = s_Scenes.Exists(s => s.Scene != scene && ReferenceEquals(s.Probes, probes));
            s_Scenes.RemoveAll(s => s.Scene == scene);
            s_Scenes.Add((scene, probes));
            s_Own[scene] = probes;
            s_Instantiated.Remove(scene);
            if (LightmapSettings.FallbackLightProbes == null)
            {
                s_RenderSet = probes.m_Self;
                LightmapSettings.SetLightProbes(probes, ownedByRegisteredScene: SceneRegistry.Get(new SceneHandle(scene)) != null);
                return;
            }
            if (Compat.LightProbesRuntimeMeasured && alreadyStaged) return;
            needsRetetrahedralization?.Invoke();
        }

        /// <summary>The key a scene's Lighting Data reference gives its probes object, or null when
        /// it is not keyed (see <see cref="s_BySource"/>). Only project assets are keyed: a project
        /// GUID names one asset of the project's AssetDb, the resolver of every keyed read, so
        /// guid and fileID cannot collide with built-in resources or AssetBundle files.</summary>
        static (string Guid, long FileId)? IdentityOf(int scene, Unbound.Runtime.ObjectRef lightingData)
        {
            string guid = lightingData.Guid;
            if (lightingData.IsNull || guid == null) return null;
            // The ':' check is defensive; no current project-reference producer emits it.
            // Bundle scenes are excluded by LoadKey below, independently of this check.
            if (guid.StartsWith("0000000000000000", StringComparison.Ordinal) || guid.IndexOf(':') >= 0) return null;
            var data = Unbound.Runtime.SceneRegistry.Get(new Unbound.Runtime.SceneHandle(scene));
            if (data == null || data.LoadKey != null || string.IsNullOrEmpty(data.Path)) return null;
            return (guid.ToLowerInvariant(), lightingData.FileId);
        }

        /// <summary>
        /// The probes object a scene's just-read probes belong to: the one its Lighting Data
        /// identity already has while that object is still referenced, neither destroyed nor
        /// pending destruction, else <paramref name="read"/>. One still in use (the current
        /// probes, a loaded scene's set or a scene lookup) keeps its data, so an additive load
        /// changes no current set before the next tetrahedralization. A loaded asset's object in
        /// s_Scenes twice is combined twice (its positions repeat), as two equal objects were
        /// before keying.
        /// <para>Data adoption is Unbound's preservation policy, not measured: a kept object
        /// nothing uses takes the freshly read own/whole set, as the previous new-object load did.
        /// In-memory edits may be replaced. Native persistence of such edits and reimport are
        /// unresolved; no test or API guarantee is inferred from the captured unmodified bakes.</para>
        /// <para>The unused <paramref name="read"/> object leaves the object registry: an internal
        /// cleanup of a never handed-out duplicate (its instance id stays consumed), not an object
        /// enumeration rule. It stays registered if this API has handed it out.</para>
        /// </summary>
        static LightProbes Kept(int scene, Unbound.Runtime.ObjectRef lightingData, LightProbes read)
        {
            if (!(IdentityOf(scene, lightingData) is { } key)) return read;
            if (s_BySource.TryGetValue(key, out var weak) && weak.TryGetTarget(out var kept)
                && !kept.m_Destroyed && !kept.m_PendingDestroy && !ReferenceEquals(kept, read))
            {
                if (!InUse(kept))
                {
                    kept.m_Self = read.m_Self;
                    kept.m_Set = read.m_Set;
                    kept.m_PositionsDirty = false;
                }
                if (!HandedOut(read)) Unbound.Runtime.ObjectRegistry.Unregister(read);
                return kept;
            }
            s_BySource[key] = new WeakReference<LightProbes>(read);
            return read;
        }

        static bool InUse(LightProbes probes)
        {
            if (ReferenceEquals(LightmapSettings.lightProbes, probes) || ReferenceEquals(LightmapSettings.FallbackLightProbes, probes)) return true;
            foreach (var (_, loaded) in s_Scenes)
                if (ReferenceEquals(loaded, probes)) return true;
            foreach (var own in s_Own.Values)
                if (ReferenceEquals(own, probes)) return true;
            foreach (var inst in s_Instantiated.Values)
                if (ReferenceEquals(inst, probes)) return true;
            return false;
        }

        /// <summary>Whether this API has given <paramref name="probes"/> out: in use, or kept for a
        /// Lighting Data identity.</summary>
        static bool HandedOut(LightProbes probes)
        {
            if (InUse(probes)) return true;
            foreach (var weak in s_BySource.Values)
                if (weak.TryGetTarget(out var kept) && ReferenceEquals(kept, probes)) return true;
            return false;
        }

        /// <summary>A scene unloaded on its own (UnloadScene, UnloadSceneAsync): its probes leave
        /// the loaded set and needsRetetrahedralization is raised, before its sceneUnloaded; the
        /// current probes keep the combined set until the next tetrahedralization, and the scene's
        /// own object stays readable while the scene is valid (measured, Unity 6000.0.71f1:
        /// tests/projects/lightprobes Reference lifecycle.jsonl, published on branch
        /// t3/light-probes-lifecycle-2, commit f8516528). Unity raises this group after
        /// UnloadSceneAsync has returned; Unbound unloads within the call (an open gap).</summary>
        internal static void SceneUnloaded(int scene)
        {
            LightProbes removed = null;
            int removedCount = 0;
            for (int i = s_Scenes.Count - 1; i >= 0; i--)
            {
                if (s_Scenes[i].Scene != scene) continue;
                removed = s_Scenes[i].Probes;
                s_Scenes.RemoveAt(i);
                removedCount++;
            }
            if (removedCount == 0) return;
            if (Compat.LightProbesRuntimeMeasured && removed != null && s_Scenes.Exists(s => ReferenceEquals(s.Probes, removed)))
                return;
            needsRetetrahedralization?.Invoke();
        }

        /// <summary>Release the scene lookup after sceneUnloaded, without changing probe objects
        /// a caller kept or the current combined set.</summary>
        internal static void SceneForgotten(int scene)
        {
            s_Own.Remove(scene);
            s_Instantiated.Remove(scene);
            LightmapSettings.SceneForgotten(scene);
        }

        /// <summary>The probes object of loaded scene <paramref name="scene"/>, or null.</summary>
        internal static LightProbes OwnOf(int scene) => s_Own.TryGetValue(scene, out var own) ? own : null;

        /// <summary>
        /// A SceneManager Single load replaces the loaded scenes, once the first of them has
        /// destroyed its objects and before its sceneUnloaded (SceneManagerInternal.UnloadForSingleLoad):
        /// their probes leave the loaded set without needsRetetrahedralization, and the current
        /// probes, when they are one of those scenes' own, lose their combined set (count and
        /// cellCount 0) but keep their own (countSelf, cellCountSelf).
        /// </summary>
        internal static void SingleLoadReplacing()
        {
            ClearPendingAsync();
            var current = LightmapSettings.lightProbes ?? LightmapSettings.FallbackLightProbes;
            if (current != null && (s_Scenes.Exists(s => ReferenceEquals(s.Probes, current))
                || s_Scenes.Exists(s => s_Own.TryGetValue(s.Scene, out var own) && ReferenceEquals(own, current))))
            {
                current.m_Set = ProbeSet.Empty;
            }
            s_RenderSet = ProbeSet.Empty;
            s_Scenes.Clear();
        }

        static List<LightProbes> CollectStaged(bool deduplicateObjects)
        {
            var list = new List<LightProbes>(s_Scenes.Count);
            for (int i = 0; i < s_Scenes.Count; i++)
            {
                var p = s_Scenes[i].Probes;
                if (deduplicateObjects && list.Contains(p)) continue;
                list.Add(p);
            }
            return list;
        }

        static ProbeSet BuildStaged(bool deduplicate)
        {
            var staged = CollectStaged(deduplicate);
            if (staged.Count == 0)
            {
                var current = LightmapSettings.lightProbes;
                return current != null ? current.m_Self : ProbeSet.Empty;
            }
            if (staged.Count == 1 && !staged[0].m_PositionsDirty)
                return staged[0].m_Self;
            var sets = new List<ProbeSet>(staged.Count);
            for (int i = 0; i < staged.Count; i++) sets.Add(staged[i].m_Self);
            return ProbeTetrahedralization.Combine(sets, deduplicate);
        }

        /// <summary>The current probes take those of every loaded scene: a scene's own baked cells
        /// when it is the only one (and its positions are unmodified), else all probes
        /// tetrahedralized together.</summary>
        static void Retetrahedralize()
        {
            if (!Compat.LightProbesRuntimeMeasured)
            {
                ClearPendingAsync();
                var current = LightmapSettings.lightProbes;
                if (current == null) return;
                if (s_Scenes.Count == 0 || (s_Scenes.Count == 1 && s_Scenes[0].Probes == current && !current.m_PositionsDirty))
                {
                    current.m_Set = current.m_Self;
                    s_RenderSet = current.m_Self;
                    return;
                }
                var sets = new List<ProbeSet>(s_Scenes.Count);
                foreach (var (_, probes) in s_Scenes) sets.Add(probes.m_Self);
                var combined = ProbeTetrahedralization.Combine(sets, deduplicate: false);
                current.m_Set = combined;
                s_RenderSet = combined;
                return;
            }
            if (LightmapSettings.lightProbes is { } active) active.m_Set = active.m_Self;
            s_RenderSet = BuildStaged(deduplicate: true);
        }

        public static void Tetrahedralize()
        {
            Retetrahedralize();
            tetrahedralizationCompleted?.Invoke();
        }

        /// <summary>Snapshots the currently staged scene probe sets at call time, builds their
        /// tetrahedralization off the main thread, and applies the result and raises
        /// <see cref="tetrahedralizationCompleted"/> during
        /// <see cref="UnityEngine.PlayerLoop.EarlyUpdate.ExecuteMainThreadJobs"/>
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/lightprobes
        /// async-perscene.jsonl). Other release families keep the previous next-frame
        /// fallback.</summary>
        public static void TetrahedralizeAsync()
        {
            if (!Compat.LightProbesRuntimeMeasured)
            {
                CompleteLater();
                return;
            }
            var staged = CollectStaged(deduplicateObjects: true);
            if (staged.Count == 0)
            {
                var current = LightmapSettings.lightProbes;
                s_PendingAsync.Enqueue(Task.FromResult(current != null ? current.m_Self : ProbeSet.Empty));
                return;
            }
            if (staged.Count == 1 && !staged[0].m_PositionsDirty)
            {
                s_PendingAsync.Enqueue(Task.FromResult(staged[0].m_Self));
                return;
            }
            var snapshots = new List<ProbeSet>(staged.Count);
            for (int i = 0; i < staged.Count; i++) snapshots.Add(staged[i].m_Self.CloneData());
            s_PendingAsync.Enqueue(Task.Run(() => ProbeTetrahedralization.Combine(snapshots, deduplicate: true)));
        }

        /// <summary>Drains async tetrahedralization jobs queued before this point during
        /// <see cref="UnityEngine.PlayerLoop.EarlyUpdate.ExecuteMainThreadJobs"/>.</summary>
        internal static void ExecuteMainThreadJobs()
        {
            if (!Compat.LightProbesRuntimeMeasured || s_PendingAsync.Count == 0) return;
            int pending = s_PendingAsync.Count;
            int epoch = s_AsyncEpoch;
            for (int i = 0; i < pending && s_AsyncEpoch == epoch && s_PendingAsync.Count > 0; i++)
            {
                var task = s_PendingAsync.Dequeue();
                if (LightmapSettings.lightProbes is { } active) active.m_Set = active.m_Self;
                s_RenderSet = task.GetAwaiter().GetResult();
                tetrahedralizationCompleted?.Invoke();
            }
        }

        static async void CompleteLater()
        {
            await Awaitable.NextFrameAsync();
            Retetrahedralize();
            tetrahedralizationCompleted?.Invoke();
        }

        /// <summary>A scene's shared probes while the scene is valid, also once it left the loaded
        /// set; null for an invalid scene, a scene still loading, or a scene without its own baked
        /// probes under 6000.0 (measured: tests/projects/lightprobes lifecycle.jsonl and
        /// async-perscene.jsonl). Unmeasured families keep the previous fallback.</summary>
        public static LightProbes GetSharedLightProbesForScene(SceneManagement.Scene scene)
        {
            if (!scene.IsValid()) return null;
            if (s_Own.TryGetValue(scene.handle, out var own)) return own;
            if (Compat.LightProbesRuntimeMeasured) return null;
            var data = scene.Data;
            return data != null && data.IsLoaded && data.LoadingState != SceneManagement.Scene.LoadingState.Loading
                ? LightmapSettings.lightProbes : null;
        }

        /// <summary>Returns a per-scene clone of <paramref name="scene"/>'s light probes, creating
        /// and silently staging it on the first call without raising
        /// <see cref="needsRetetrahedralization"/> or <see cref="lightProbesUpdated"/> and without
        /// changing <see cref="GetSharedLightProbesForScene"/> or
        /// <see cref="LightmapSettings.lightProbes"/> (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/lightprobes async-perscene.jsonl). Unmeasured families forward to
        /// <see cref="GetSharedLightProbesForScene"/>.</summary>
        public static LightProbes GetInstantiatedLightProbesForScene(SceneManagement.Scene scene)
        {
            if (!Compat.LightProbesRuntimeMeasured) return GetSharedLightProbesForScene(scene);
            if (!scene.IsValid()) return null;
            if (s_Instantiated.TryGetValue(scene.handle, out var existing)) return existing;
            if (!s_Own.TryGetValue(scene.handle, out var shared) || shared == null) return null;
            var clonedSet = shared.m_Self.CloneData();
            var clone = new LightProbes
            {
                name = shared.name,
                m_Self = clonedSet,
                m_Set = clonedSet,
                m_PositionsDirty = shared.m_PositionsDirty,
            };
            s_Instantiated[scene.handle] = clone;
            for (int i = 0; i < s_Scenes.Count; i++)
                if (s_Scenes[i].Scene == scene.handle)
                    s_Scenes[i] = (scene.handle, clone);
            return clone;
        }

        /// <summary>The lighting at a point: the current render probes interpolated, or the ambient
        /// probe outside their bounds (also for a renderer: measured).</summary>
        public static void GetInterpolatedProbe(Vector3 position, Renderer renderer, out SphericalHarmonicsL2 probe)
        {
            int hint = renderer != null ? renderer.m_ProbeCell : -1;
            if (!CurrentRenderSet.Evaluate(position, ref hint, out probe, out _)) probe = RenderSettings.ambientProbe;
            if (renderer != null) renderer.m_ProbeCell = hint;
        }

        public static void CalculateInterpolatedLightAndOcclusionProbes(Vector3[] positions, SphericalHarmonicsL2[] lightProbes, Vector4[] occlusionProbes)
        {
            if (positions == null) throw new ArgumentNullException(nameof(positions));
            if (lightProbes == null && occlusionProbes == null) throw new ArgumentException("Argument lightProbes and occlusionProbes cannot both be null.");
            if (lightProbes != null && lightProbes.Length < positions.Length)
                throw new ArgumentException(nameof(lightProbes), "Argument lightProbes has less elements than positions");
            if (occlusionProbes != null && occlusionProbes.Length < positions.Length)
                throw new ArgumentException(nameof(occlusionProbes), "Argument occlusionProbes has less elements than positions");
            var set = CurrentRenderSet;
            var ambient = RenderSettings.ambientProbe;
            int hint = -1;
            for (int i = 0; i < positions.Length; i++)
            {
                if (!set.Evaluate(positions[i], ref hint, out var sh, out var occlusion)) sh = ambient;
                if (lightProbes != null) lightProbes[i] = sh;
                if (occlusionProbes != null) occlusionProbes[i] = occlusion;
            }
        }

        public static void CalculateInterpolatedLightAndOcclusionProbes(List<Vector3> positions, List<SphericalHarmonicsL2> lightProbes, List<Vector4> occlusionProbes)
        {
            if (positions == null) throw new ArgumentNullException(nameof(positions));
            if (lightProbes == null && occlusionProbes == null) throw new ArgumentException("Argument lightProbes and occlusionProbes cannot both be null.");
            int count = positions.Count;
            if (lightProbes != null)
            {
                lightProbes.Clear();
                if (lightProbes.Capacity < count) lightProbes.Capacity = count;
            }
            if (occlusionProbes != null)
            {
                occlusionProbes.Clear();
                if (occlusionProbes.Capacity < count) occlusionProbes.Capacity = count;
            }
            var set = CurrentRenderSet;
            var ambient = RenderSettings.ambientProbe;
            int hint = -1;
            for (int i = 0; i < count; i++)
            {
                if (!set.Evaluate(positions[i], ref hint, out var sh, out var occlusion)) sh = ambient;
                lightProbes?.Add(sh);
                occlusionProbes?.Add(occlusion);
            }
        }

        [global::System.@ObsoleteAttribute("Use GetInterpolatedProbe instead.", true)] [global::System.ComponentModel.@EditorBrowsableAttribute((global::System.ComponentModel.EditorBrowsableState)1)]
        public void GetInterpolatedLightProbe(Vector3 position, Renderer renderer, float[] coefficients)
        {
            if (coefficients == null || coefficients.Length < 27) throw new ArgumentException("Coefficients array must have 27 elements.", nameof(coefficients));
            int hint = -1;
            if (!ActiveSet.Evaluate(position, ref hint, out var sh, out _)) sh = RenderSettings.ambientProbe;
            for (int k = 0; k < 27; k++) coefficients[k] = sh[k / 9, k % 9];
        }

        /// <summary>The probes blended at <paramref name="p"/> as a renderer gets them
        /// (<see cref="ProbeSet.Interpolate"/>).</summary>
        internal bool Interpolate(Vector3 p, ref int cell, out SphericalHarmonicsL2 sh) => ActiveSet.Interpolate(p, ref cell, out sh);

        internal bool Interpolate(Vector3 p, ref int cell, out SphericalHarmonicsL2 sh, out Vector4 occlusion) => ActiveSet.Interpolate(p, ref cell, out sh, out occlusion);

        internal bool IsOuterCell(int cell) => ActiveSet.IsOuterCell(cell);

        internal static LightProbes FromJson(JsonElement json) => FromSet(ProbeSet.FromJson(json));

        /// <summary>Probes of a set made at runtime (Unbound's realtime GI bake).</summary>
        internal static LightProbes FromSet(ProbeSet set) => new LightProbes { name = "LightProbes", m_Self = set, m_Set = set };
    }
}

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace UnityEngine
{
    /// <summary>A color key of a Gradient.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public partial struct GradientColorKey
    {
        public Color color;
        public float time;

        public GradientColorKey(Color col, float time)
        {
            color = col;
            this.time = time;
        }
    }

    /// <summary>An alpha key of a Gradient.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public partial struct GradientAlphaKey
    {
        public float alpha;
        public float time;

        public GradientAlphaKey(float alpha, float time)
        {
            this.alpha = alpha;
            this.time = time;
        }
    }

    /// <summary>How a Gradient interpolates between its keys.</summary>
    public enum GradientMode
    {
        Blend = 0,
        Fixed = 1,
        PerceptualBlend = 2,
    }

    /// <summary>
    /// A color gradient over [0, 1] made of up to 8 color keys and 8 alpha keys. Unity backs this
    /// class with a native object; in Unbound it is plain managed state.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public partial class Gradient : IEquatable<Gradient>
    {
        internal const int kMaxKeys = 8;

        // Fixed 8-slot backing storage matching Unity 6000.0.71f1's serialized layout:
        // key0..key7 (RGB = color key, A = alpha key), ctime0..ctime7, atime0..atime7.
        // Unused tail slots beyond m_ColorKeyCount / m_AlphaKeyCount are preserved across
        // serialization and key mutations.
        private readonly Color[] m_Slots = new Color[kMaxKeys];
        private readonly ushort[] m_ColorTimes = new ushort[kMaxKeys];
        private readonly ushort[] m_AlphaTimes = new ushort[kMaxKeys];
        private int m_ColorKeyCount;
        private int m_AlphaKeyCount;
        private GradientMode m_Mode = GradientMode.Blend;
        // A new gradient's colour space is not set (Unity 6000.0.71f1, tests/projects/uitkpainter).
        private ColorSpace m_ColorSpace = ColorSpace.Uninitialized;

        /// <summary>A white, opaque gradient (keys at 0 and 1).</summary>
        public Gradient()
        {
            ResetToDefaultWhite();
        }

        public GradientColorKey[] colorKeys
        {
            get
            {
                var keys = new GradientColorKey[m_ColorKeyCount];
                for (int i = 0; i < m_ColorKeyCount; i++)
                    keys[i] = ColorKeyAt(i);
                return keys;
            }
            set
            {
                ValidateColorKeys(value);
                ApplyColorKeys(value);
            }
        }

        public GradientAlphaKey[] alphaKeys
        {
            get
            {
                var keys = new GradientAlphaKey[m_AlphaKeyCount];
                for (int i = 0; i < m_AlphaKeyCount; i++)
                    keys[i] = AlphaKeyAt(i);
                return keys;
            }
            set
            {
                ValidateAlphaKeys(value);
                ApplyAlphaKeys(value);
            }
        }

        internal int ColorKeyCount => m_ColorKeyCount;
        internal GradientColorKey ColorKeyAt(int index) =>
            new GradientColorKey(new Color(m_Slots[index].r, m_Slots[index].g, m_Slots[index].b, 1f), m_ColorTimes[index] / KeySteps);
        internal int AlphaKeyCount => m_AlphaKeyCount;
        internal GradientAlphaKey AlphaKeyAt(int index) =>
            new GradientAlphaKey(m_Slots[index].a, m_AlphaTimes[index] / KeySteps);

        internal Color RawKeyAt(int index) => m_Slots[index];
        internal ushort RawColorTimeAt(int index) => m_ColorTimes[index];
        internal ushort RawAlphaTimeAt(int index) => m_AlphaTimes[index];

        internal void SetRawSlot(int index, Color rgba, ushort colorTime, ushort alphaTime)
        {
            m_Slots[index] = rgba;
            m_ColorTimes[index] = colorTime;
            m_AlphaTimes[index] = alphaTime;
        }

        internal void SetRawCountsAndMetadata(int colorCount, int alphaCount, GradientMode mode, ColorSpace colorSpace)
        {
            m_ColorKeyCount = Math.Clamp(colorCount, 0, kMaxKeys);
            m_AlphaKeyCount = Math.Clamp(alphaCount, 0, kMaxKeys);
            m_Mode = mode;
            m_ColorSpace = colorSpace;
        }

        internal Gradient Clone()
        {
            var copy = new Gradient();
            Array.Copy(m_Slots, copy.m_Slots, kMaxKeys);
            Array.Copy(m_ColorTimes, copy.m_ColorTimes, kMaxKeys);
            Array.Copy(m_AlphaTimes, copy.m_AlphaTimes, kMaxKeys);
            copy.m_ColorKeyCount = m_ColorKeyCount;
            copy.m_AlphaKeyCount = m_AlphaKeyCount;
            copy.m_Mode = m_Mode;
            copy.m_ColorSpace = m_ColorSpace;
            return copy;
        }

        internal void CopyKeysAndModeFrom(Gradient other)
        {
            if (other == null) throw new ArgumentNullException(nameof(other));
            if (ReferenceEquals(this, other)) return;
            Array.Copy(other.m_Slots, m_Slots, kMaxKeys);
            Array.Copy(other.m_ColorTimes, m_ColorTimes, kMaxKeys);
            Array.Copy(other.m_AlphaTimes, m_AlphaTimes, kMaxKeys);
            m_ColorKeyCount = other.m_ColorKeyCount;
            m_AlphaKeyCount = other.m_AlphaKeyCount;
            m_Mode = other.m_Mode;
        }

        internal void ResetToDefaultWhite()
        {
            m_Slots[0] = Color.white;
            m_Slots[1] = Color.white;
            for (int i = 2; i < kMaxKeys; i++) m_Slots[i] = default;
            m_ColorTimes[0] = 0;
            m_ColorTimes[1] = 65535;
            m_AlphaTimes[0] = 0;
            m_AlphaTimes[1] = 65535;
            for (int i = 2; i < kMaxKeys; i++)
            {
                m_ColorTimes[i] = 0;
                m_AlphaTimes[i] = 0;
            }
            m_ColorKeyCount = 2;
            m_AlphaKeyCount = 2;
            m_Mode = GradientMode.Blend;
        }

        public GradientMode mode
        {
            get => m_Mode;
            set => m_Mode = value;
        }

        /// <summary>The color space the color keys are expressed in (affects PerceptualBlend).</summary>
        public ColorSpace colorSpace
        {
            get => m_ColorSpace;
            set => m_ColorSpace = value;
        }

        public void SetKeys(GradientColorKey[] colorKeys, GradientAlphaKey[] alphaKeys)
        {
            ValidateColorKeys(colorKeys);
            ValidateAlphaKeys(alphaKeys);
            ApplyColorKeys(colorKeys);
            ApplyAlphaKeys(alphaKeys);
        }

        private static void ValidateColorKeys(GradientColorKey[] keys)
        {
            if (keys == null)
                throw new ArgumentNullException("colorKeys");
            if (keys.Length > kMaxKeys)
                throw new ArgumentException("Gradient can have at most " + kMaxKeys + " color keys.", "colorKeys");
        }

        private static void ValidateAlphaKeys(GradientAlphaKey[] keys)
        {
            if (keys == null)
                throw new ArgumentNullException("alphaKeys");
            if (keys.Length > kMaxKeys)
                throw new ArgumentException("Gradient can have at most " + kMaxKeys + " alpha keys.", "alphaKeys");
        }

        private void ApplyColorKeys(GradientColorKey[] keys)
        {
            int count = keys.Length;
            for (int i = 0; i < count; i++)
            {
                Color c = keys[i].color;
                m_Slots[i].r = c.r;
                m_Slots[i].g = c.g;
                m_Slots[i].b = c.b;
                m_ColorTimes[i] = QuantizeTime(keys[i].time);
            }
            for (int i = 1; i < count; i++)
            {
                float r = m_Slots[i].r, g = m_Slots[i].g, b = m_Slots[i].b;
                ushort t = m_ColorTimes[i];
                int j = i - 1;
                while (j >= 0 && m_ColorTimes[j] > t)
                {
                    m_Slots[j + 1].r = m_Slots[j].r;
                    m_Slots[j + 1].g = m_Slots[j].g;
                    m_Slots[j + 1].b = m_Slots[j].b;
                    m_ColorTimes[j + 1] = m_ColorTimes[j];
                    j--;
                }
                m_Slots[j + 1].r = r;
                m_Slots[j + 1].g = g;
                m_Slots[j + 1].b = b;
                m_ColorTimes[j + 1] = t;
            }
            m_ColorKeyCount = count;
        }

        private void ApplyAlphaKeys(GradientAlphaKey[] keys)
        {
            int count = keys.Length;
            for (int i = 0; i < count; i++)
            {
                m_Slots[i].a = keys[i].alpha;
                m_AlphaTimes[i] = QuantizeTime(keys[i].time);
            }
            for (int i = 1; i < count; i++)
            {
                float a = m_Slots[i].a;
                ushort t = m_AlphaTimes[i];
                int j = i - 1;
                while (j >= 0 && m_AlphaTimes[j] > t)
                {
                    m_Slots[j + 1].a = m_Slots[j].a;
                    m_AlphaTimes[j + 1] = m_AlphaTimes[j];
                    j--;
                }
                m_Slots[j + 1].a = a;
                m_AlphaTimes[j + 1] = t;
            }
            m_AlphaKeyCount = count;
        }

        private static ushort QuantizeTime(float time)
        {
            if (!(time > 0f)) return 0;
            if (time >= 1f) return 65535;
            return (ushort)(int)(time * KeySteps + 0.5f);
        }

        /// <summary>
        /// The color at <paramref name="time"/>. Blend interpolates linearly between the
        /// surrounding keys, PerceptualBlend interpolates in Oklab, and Fixed takes the first key at
        /// or after <paramref name="time"/>. Times outside the keys take the nearest end key.
        /// </summary>
        public Color Evaluate(float time)
        {
            Color rgb = EvaluateColor(time, true);
            rgb.a = EvaluateAlpha(time);
            return rgb;
        }

        /// <summary>The color at <paramref name="time"/> before a PerceptualBlend result is put in
        /// 8-bit steps: what the engine's own drawing reads (Painter2D stroke gradients; Unity
        /// 6000.0.71f1, tests/projects/uitkpainter gradient-line-perceptual).</summary>
        internal Color EvaluateUnrounded(float time)
        {
            Color rgb = EvaluateColor(time, false);
            rgb.a = EvaluateAlpha(time);
            return rgb;
        }

        private Color EvaluateColor(float time, bool rounded)
        {
            int count = m_ColorKeyCount;
            if (count == 0)
                return Color.white;
            int last = count - 1;
            Color k0, k1;
            float t;
            float firstTime = m_ColorTimes[0] / KeySteps;
            float lastTime = m_ColorTimes[last] / KeySteps;
            if (time <= firstTime || time >= lastTime)
            {
                int idx = time <= firstTime ? 0 : last;
                k0 = k1 = new Color(m_Slots[idx].r, m_Slots[idx].g, m_Slots[idx].b, 1f);
                t = 0f;
            }
            else
            {
                float step = Step(time, m_ColorTimes[0], m_ColorTimes[last]);
                int i = 1;
                while (i < last && m_ColorTimes[i] < step)
                    i++;
                k0 = new Color(m_Slots[i - 1].r, m_Slots[i - 1].g, m_Slots[i - 1].b, 1f);
                k1 = new Color(m_Slots[i].r, m_Slots[i].g, m_Slots[i].b, 1f);
                if (m_Mode == GradientMode.Fixed)
                    return k1;
                t = Fraction(step, m_ColorTimes[i - 1], m_ColorTimes[i]);
            }
            // PerceptualBlend goes through Oklab also at and beyond the end keys (6000.0.71f1,
            // tests/projects/particlecurves gradient/struct/perceptual); Blend and Fixed return the
            // keys' own values.
            if (m_Mode == GradientMode.PerceptualBlend)
                return PerceptualLerp(k0, k1, t, m_ColorSpace == ColorSpace.Linear, rounded);
            return Color.LerpUnclamped(k0, k1, t);
        }

        private float EvaluateAlpha(float time)
        {
            int count = m_AlphaKeyCount;
            if (count == 0)
                return 1f;
            if (time <= m_AlphaTimes[0] / KeySteps)
                return m_Slots[0].a;
            int last = count - 1;
            if (time >= m_AlphaTimes[last] / KeySteps)
                return m_Slots[last].a;

            float step = Step(time, m_AlphaTimes[0], m_AlphaTimes[last]);
            int i = 1;
            while (i < last && m_AlphaTimes[i] < step)
                i++;
            float a0 = m_Slots[i - 1].a, a1 = m_Slots[i].a;
            if (m_Mode == GradientMode.Fixed)
                return a1;
            return a0 + (a1 - a0) * Fraction(step, m_AlphaTimes[i - 1], m_AlphaTimes[i]);
        }

        // Key times are kept in steps of 1/65535 and a time is looked up in those steps: the
        // segment is the first key at or after the time's step, also when two keys share a step
        // (matches the Unity 6000.0.71f1 Editor, tests/projects/particlecurves gradient/particles/*
        // and tests/projects/lines edge.gradient.closeKeys.*).

        /// <summary>The time in key steps, within the first and last keys' steps.</summary>
        static float Step(float time, float first, float last) => Math.Min(Math.Max(time * KeySteps, first), last);

        /// <summary>How far <paramref name="step"/> is from one key to the next, at most 1.</summary>
        static float Fraction(float step, float a, float b) =>
            Math.Min((step - a) / Math.Max(b - a, MinKeySpan), 1f);

        const float KeySteps = 65535f;
        /// <summary>The smallest step span a fraction divides by.</summary>
        const float MinKeySpan = 1e-6f;

        // Interpolation in Oklab (Bjorn Ottosson, 2020) between colors given in sRGB or linear, in
        // single precision as the 6000.0.71f1 Editor computes it: the cube-rooted LMS values are
        // interpolated (Oklab's L, a, b are a linear map of them), and a result for sRGB keys
        // comes back in 8-bit steps (tests/projects/particlecurves gradient/struct/perceptual).
        private static Color PerceptualLerp(Color a, Color b, float t, bool linearKeys, bool rounded)
        {
            Vector3 la = CubeRootLms(a, linearKeys), lb = CubeRootLms(b, linearKeys);
            float l = la.x + (lb.x - la.x) * t, m = la.y + (lb.y - la.y) * t, s = la.z + (lb.z - la.z) * t;
            l = l * l * l;
            m = m * m * m;
            s = s * s * s;
            float r = s * 0.230969936f + m * -3.3077116f + l * 4.0767417f;
            float g = s * -0.341319382f + m * 2.60975742f + l * -1.26843798f;
            float bl = s * 1.70761466f + m * -0.703418612f + l * -0.00419608643f;
            if (linearKeys) return new Color(r, g, bl, 1f);
            return new Color(LinearToSrgb(r, rounded), LinearToSrgb(g, rounded), LinearToSrgb(bl, rounded), 1f);
        }

        private static Vector3 CubeRootLms(Color c, bool linear)
        {
            float r = linear ? c.r : SrgbToLinear(c.r), g = linear ? c.g : SrgbToLinear(c.g), b = linear ? c.b : SrgbToLinear(c.b);
            float l = g * 0.536332548f + b * 0.0514459945f + r * 0.412221462f;
            float m = g * 0.680699527f + b * 0.10739696f + r * 0.211903498f;
            float s = g * 0.28171885f + b * 0.629978716f + r * 0.0883024633f;
            return new Vector3(MathF.Cbrt(l), MathF.Cbrt(m), MathF.Cbrt(s));
        }

        private static float SrgbToLinear(float c)
        {
            c = Math.Max(c, 0f);
            if (c < 0.04045f) return c * 0.0773993805f;
            return c < 1f ? MathF.Pow((c + 0.055f) * 0.947867334f, 2.4f) : MathF.Pow(c, 2.2f);
        }

        /// <summary>To sRGB: in 8-bit steps up to 1, by the power 1/2.2 above.</summary>
        private static float LinearToSrgb(float x, bool rounded)
        {
            x = Math.Max(x, 0f);
            if (x > 1f) return MathF.Pow(x, 0.454545468f);
            float srgb = x <= 0.0031308f ? x * 12.92f : 1.055f * MathF.Pow(x, 0.416666687f) - 0.055f;
            return rounded ? MathF.Floor(srgb * 255f + 0.5f) / 255f : srgb;
        }

        public override bool Equals(object o)
        {
            if (o is null)
                return false;
            if (ReferenceEquals(this, o))
                return true;
            return o is Gradient other && Equals(other);
        }

        /// <summary>True if both gradients have the same keys, mode and color space.</summary>
        public bool Equals(Gradient other)
        {
            if (other is null)
                return false;
            if (ReferenceEquals(this, other))
                return true;
            if (m_Mode != other.m_Mode || m_ColorSpace != other.m_ColorSpace ||
                m_ColorKeyCount != other.m_ColorKeyCount || m_AlphaKeyCount != other.m_AlphaKeyCount)
                return false;
            for (int i = 0; i < m_ColorKeyCount; i++)
                if (m_ColorTimes[i] != other.m_ColorTimes[i]
                    || !m_Slots[i].r.Equals(other.m_Slots[i].r)
                    || !m_Slots[i].g.Equals(other.m_Slots[i].g)
                    || !m_Slots[i].b.Equals(other.m_Slots[i].b))
                    return false;
            for (int i = 0; i < m_AlphaKeyCount; i++)
                if (m_AlphaTimes[i] != other.m_AlphaTimes[i]
                    || !m_Slots[i].a.Equals(other.m_Slots[i].a))
                    return false;
            return true;
        }

        /// <summary>Identity-based, like Unity's (which hashes the native pointer).</summary>
        public override int GetHashCode() => RuntimeHelpers.GetHashCode(this);
    }
}

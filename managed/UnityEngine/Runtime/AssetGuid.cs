using System;

namespace Unbound.Runtime
{
    /// <summary>
    /// Pure runtime 128-bit Unity asset GUID (four 32-bit words, nibble-swapped hex format
    /// matching Unity's serialized <c>UnityEditor.GUID</c>), so runtime assets such as
    /// <see cref="UnityEngine.Sprite"/> and <see cref="UnityEngine.U2D.SpriteAtlas"/> do not
    /// depend on <c>UnityEditor.CoreModule</c>.
    /// </summary>
    internal struct AssetGuid : IEquatable<AssetGuid>, IComparable<AssetGuid>
    {
        internal uint m_Value0;
        internal uint m_Value1;
        internal uint m_Value2;
        internal uint m_Value3;

        internal AssetGuid(string hexRepresentation)
        {
            m_Value0 = 0;
            m_Value1 = 0;
            m_Value2 = 0;
            m_Value3 = 0;
            TryParseWords(hexRepresentation, out this);
        }

        internal AssetGuid(uint v0, uint v1, uint v2, uint v3)
        {
            m_Value0 = v0;
            m_Value1 = v1;
            m_Value2 = v2;
            m_Value3 = v3;
        }

        internal bool Empty() => m_Value0 == 0 && m_Value1 == 0 && m_Value2 == 0 && m_Value3 == 0;

        internal static bool TryParseWords(string hex, out AssetGuid result)
        {
            result = default;
            if (hex == null || hex.Length != 32) return false;
            Span<uint> words = stackalloc uint[4];
            for (int w = 0; w < 4; w++)
            {
                uint word = 0;
                for (int b = 0; b < 8; b++)
                {
                    int n = HexValue(hex[w * 8 + b]);
                    if (n < 0) return false;
                    word |= (uint)n << ((b ^ 1) * 4);
                }
                words[w] = word;
            }
            result = new AssetGuid(words[0], words[1], words[2], words[3]);
            return true;
        }

        static int HexValue(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }

        public override string ToString()
        {
            const string hex = "0123456789abcdef";
            Span<char> chars = stackalloc char[32];
            WriteWord(chars, 0, m_Value0, hex);
            WriteWord(chars, 8, m_Value1, hex);
            WriteWord(chars, 16, m_Value2, hex);
            WriteWord(chars, 24, m_Value3, hex);
            return new string(chars);
        }

        static void WriteWord(Span<char> chars, int offset, uint word, string hex)
        {
            for (int b = 0; b < 8; b++)
                chars[offset + b] = hex[(int)((word >> ((b ^ 1) * 4)) & 0xFu)];
        }

        public bool Equals(AssetGuid other) =>
            m_Value0 == other.m_Value0 && m_Value1 == other.m_Value1
            && m_Value2 == other.m_Value2 && m_Value3 == other.m_Value3;

        public override bool Equals(object obj) => obj is AssetGuid other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(m_Value0, m_Value1, m_Value2, m_Value3);

        public int CompareTo(AssetGuid other)
        {
            int c = m_Value0.CompareTo(other.m_Value0);
            if (c != 0) return c;
            c = m_Value1.CompareTo(other.m_Value1);
            if (c != 0) return c;
            c = m_Value2.CompareTo(other.m_Value2);
            if (c != 0) return c;
            return m_Value3.CompareTo(other.m_Value3);
        }

        public static bool operator ==(AssetGuid a, AssetGuid b) => a.Equals(b);
        public static bool operator !=(AssetGuid a, AssetGuid b) => !a.Equals(b);
    }
}

using System;
using System.IO;
using System.Text;
using Unbound.Runtime;
using Xunit;

namespace UnityEngine.Tests
{
    public class YNodeDecodingTests
    {
        [Fact]
        public void AsLongFastPathMatchesFallbackAcrossEdgeCases()
        {
            Assert.Equal(0L, YNode.MakeScalar("0").AsLong(-1));
            Assert.Equal(9L, YNode.MakeScalar("9").AsLong(-1));
            Assert.Equal(-1L, YNode.MakeScalar("-1").AsLong(0));
            Assert.Equal(919132149155446097L, YNode.MakeScalar("919132149155446097").AsLong(0));
            Assert.Equal(-999999999999999999L, YNode.MakeScalar("-999999999999999999").AsLong(0));
            Assert.Equal(long.MaxValue, YNode.MakeScalar(long.MaxValue.ToString()).AsLong(0));
            Assert.Equal(long.MinValue, YNode.MakeScalar(long.MinValue.ToString()).AsLong(0));
            Assert.Equal(unchecked((long)18446744073709551615UL), YNode.MakeScalar("18446744073709551615").AsLong(0));
            Assert.Equal(0L, YNode.MakeScalar("-0").AsLong(7));
            Assert.Equal(42L, YNode.MakeScalar("42.7").AsLong(0));
            Assert.Equal(7L, YNode.MakeScalar("-").AsLong(7));
            Assert.Equal(7L, YNode.MakeScalar("").AsLong(7));
            Assert.Equal(7L, YNode.MakeScalar("not-a-number").AsLong(7));
        }

        [Fact]
        public void AsDoubleFastPathPreservesNegativeZeroAndSpecials()
        {
            Assert.Equal(-1.0, YNode.MakeScalar("-1").AsDouble());
            Assert.Equal(0.5, YNode.MakeScalar("0.5").AsDouble());
            Assert.Equal(-0.5, YNode.MakeScalar("-0.5").AsDouble());
            Assert.True(double.IsNegative(YNode.MakeScalar("-0").AsDouble()));
            Assert.True(double.IsNegative(YNode.MakeScalar("-0.0").AsDouble()));
            Assert.True(double.IsPositiveInfinity(YNode.MakeScalar("Infinity").AsDouble()));
            Assert.True(double.IsNegativeInfinity(YNode.MakeScalar("-inf").AsDouble()));
            Assert.True(double.IsNaN(YNode.MakeScalar("NaN").AsDouble()));
        }

        [Fact]
        public unsafe void Uyb2DecodeInternsCommonKeysAndDecodesHexBlob()
        {
            string hexPayload = new string('a', 1024);
            using var ms = new MemoryStream();
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                void WriteStr(string s)
                {
                    var b = Encoding.UTF8.GetBytes(s);
                    bw.Write((uint)b.Length);
                    bw.Write(b);
                }

                // Magic "UYB2"
                bw.Write(0x32425955u);
                // String table: 0="GameObject", 1="m_Name", 2="Hero", 3="_typelessdata", 4="CustomField"
                bw.Write(5u);
                WriteStr("GameObject");
                WriteStr("m_Name");
                WriteStr("Hero");
                WriteStr("_typelessdata");
                WriteStr("CustomField");

                // 1 document
                bw.Write(1u);
                bw.Write(1);       // ClassId
                bw.Write(123456L); // FileId
                bw.Write((byte)0); // Stripped
                bw.Write(0u);      // TypeName = "GameObject"

                // Body: Map with 3 entries
                bw.Write((byte)YKind.Map);
                bw.Write(3u);

                // Entry 0: "m_Name" -> Scalar(2 = "Hero")
                bw.Write(1u);
                bw.Write((byte)YKind.Scalar);
                bw.Write(2u);

                // Entry 1: "_typelessdata" -> InlineScalar(4) hex blob
                bw.Write(3u);
                bw.Write((byte)4);
                var hexBytes = Encoding.UTF8.GetBytes(hexPayload);
                bw.Write((uint)hexBytes.Length);
                bw.Write(hexBytes);

                // Entry 2: "CustomField" -> Scalar(2 = "Hero")
                bw.Write(4u);
                bw.Write((byte)YKind.Scalar);
                bw.Write(2u);
            }

            var buf = ms.ToArray();
            fixed (byte* ptr = buf)
            {
                var docs = YBinary.DecodeDocuments(ptr, buf.Length);
                Assert.Single(docs);
                var body = docs[0].Body;
                Assert.Equal("Hero", body.Str("m_Name"));
                Assert.Equal("Hero", body.Str("CustomField"));
                // Common key "m_Name" is interned to the compile-time literal reference.
                Assert.True(ReferenceEquals(body.Keys[0], "m_Name"));
                // Hex blob key "_typelessdata" decoded directly into RawBytes.
                var raw = body.HexBytes("_typelessdata");
                Assert.Equal(512, raw.Length);
                Assert.Equal(0xAA, raw[0]);
                Assert.Equal(0xAA, raw[511]);
            }
        }
    }
}

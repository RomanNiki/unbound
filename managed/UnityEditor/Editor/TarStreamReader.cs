using System;
using System.IO;
using System.Text;

namespace UnityEditor
{
    /// <summary>
    /// Sequential reader for POSIX tar streams supporting V7, USTAR (<c>prefix</c> + <c>name</c>),
    /// GNU long names (<c>'L'</c>) / base-256 sizes, and POSIX PAX per-entry (<c>'x'</c>) and
    /// global (<c>'g'</c>) extended headers.
    /// <para>PAX records are framed strictly by their leading ASCII byte length
    /// (<c>&lt;len&gt; &lt;key&gt;=&lt;raw_bytes&gt;\n</c>) so binary extended attributes such as
    /// <c>SCHILY.xattr.*</c> containing embedded newlines or non-UTF-8 bytes are skipped safely
    /// while <c>path</c> and <c>size</c> overrides are honored.</para>
    /// </summary>
    internal sealed class TarStreamReader
    {
        const int BlockSize = 512;
        const int MaxMetadataPayloadBytes = 16 * 1024 * 1024;
        const int SkipBufferSize = 8192;

        static ReadOnlySpan<byte> PaxKeyPath => "path"u8;
        static ReadOnlySpan<byte> PaxKeySize => "size"u8;

        readonly Stream m_Stream;
        readonly byte[] m_Header = new byte[BlockSize];
        readonly byte[] m_SkipBuffer = new byte[SkipBufferSize];

        string m_GlobalPaxPath;
        long? m_GlobalPaxSize;
        bool m_HasPendingPax;
        bool m_HasPendingPaxPath;
        string m_PendingPaxPath;
        bool m_HasPendingPaxSize;
        long? m_PendingPaxSize;
        string m_PendingGnuLongName;
        bool m_HasPendingGnuLongLink;

        long m_RemainingPayload;
        int m_RemainingPadding;
        bool m_EndOfArchive;

        internal TarStreamReader(Stream stream)
        {
            m_Stream = stream ?? throw new ArgumentNullException(nameof(stream));
        }

        internal string Name { get; private set; }
        internal byte TypeFlag { get; private set; }
        internal long Size { get; private set; }
        internal bool IsRegularFile => TypeFlag == 0 || TypeFlag == (byte)'0';

        /// <summary>Advances to the next archive entry (skipping any unread bytes of the previous
        /// entry and consuming GNU/PAX metadata headers). Returns <c>false</c> at end of archive
        /// and throws <see cref="InvalidDataException"/> on malformed or truncated data.</summary>
        internal bool MoveNext()
        {
            if (m_EndOfArchive) return false;

            if (m_RemainingPayload > 0)
            {
                SkipExact(m_RemainingPayload);
                m_RemainingPayload = 0;
            }
            if (m_RemainingPadding > 0)
            {
                SkipExact(m_RemainingPadding);
                m_RemainingPadding = 0;
            }

            while (true)
            {
                int headerRead = ReadExactOrEof(m_Header, BlockSize);
                if (headerRead == 0)
                {
                    if (HasPendingEntryMetadata())
                        throw new InvalidDataException("Truncated tar archive after extended header.");
                    m_EndOfArchive = true;
                    return false;
                }
                if (headerRead < BlockSize)
                    throw new InvalidDataException("Truncated tar header.");

                if (IsAllZero(m_Header))
                {
                    if (HasPendingEntryMetadata())
                        throw new InvalidDataException("Unexpected end of tar archive after extended header.");
                    // Consume the optional second zero EOF block and reject a truncated trailing block.
                    int second = ReadExactOrEof(m_Header, BlockSize);
                    if (second > 0 && second < BlockSize)
                        throw new InvalidDataException("Truncated tar end-of-archive block.");
                    m_EndOfArchive = true;
                    return false;
                }

                ValidateChecksum(m_Header);

                byte typeFlag = m_Header[156];
                long headerSize = ParseSize(m_Header, 124, 12);

                if (typeFlag == (byte)'x' || typeFlag == (byte)'g')
                {
                    byte[] paxPayload = ReadMetadataPayload(headerSize);
                    bool isGlobal = typeFlag == (byte)'g';
                    if (!isGlobal) m_HasPendingPax = true;
                    ParsePaxRecords(paxPayload, isGlobal);
                    continue;
                }

                if (typeFlag == (byte)'L')
                {
                    byte[] nameBytes = ReadMetadataPayload(headerSize);
                    int len = Array.IndexOf(nameBytes, (byte)0);
                    if (len < 0) len = nameBytes.Length;
                    m_PendingGnuLongName = Encoding.UTF8.GetString(nameBytes, 0, len);
                    continue;
                }

                if (typeFlag == (byte)'K')
                {
                    SkipMetadataPayload(headerSize);
                    m_HasPendingGnuLongLink = true;
                    continue;
                }

                long effectiveSize = m_HasPendingPaxSize
                    ? (m_PendingPaxSize ?? headerSize)
                    : (m_GlobalPaxSize ?? headerSize);
                string effectiveName = m_HasPendingPaxPath
                    ? (m_PendingPaxPath ?? m_PendingGnuLongName ?? ParseHeaderName(m_Header))
                    : (m_PendingGnuLongName ?? m_GlobalPaxPath ?? ParseHeaderName(m_Header));

                m_HasPendingPax = false;
                m_HasPendingPaxPath = false;
                m_PendingPaxPath = null;
                m_HasPendingPaxSize = false;
                m_PendingPaxSize = null;
                m_PendingGnuLongName = null;
                m_HasPendingGnuLongLink = false;

                Name = effectiveName;
                TypeFlag = typeFlag;
                Size = effectiveSize;
                m_RemainingPayload = effectiveSize;
                m_RemainingPadding = (int)((BlockSize - (effectiveSize % BlockSize)) % BlockSize);
                return true;
            }
        }

        /// <summary>Reads the full payload of the current entry. Throws
        /// <see cref="InvalidDataException"/> if the stream ends before <see cref="Size"/> bytes
        /// are read or if the entry exceeds <see cref="int.MaxValue"/> bytes.</summary>
        internal byte[] ReadEntryBytes()
        {
            if (m_RemainingPayload != Size)
                throw new InvalidOperationException("Tar entry payload has already been read.");
            if (Size > Array.MaxLength)
                throw new InvalidDataException("Tar entry exceeds maximum supported size.");
            if (Size == 0)
                return Array.Empty<byte>();

            var data = new byte[(int)Size];
            int read = ReadExactOrEof(data, data.Length);
            m_RemainingPayload -= read;
            if (read != data.Length)
                throw new InvalidDataException("Truncated tar entry payload.");
            return data;
        }

        bool HasPendingEntryMetadata() =>
            m_HasPendingPax || m_PendingGnuLongName != null || m_HasPendingGnuLongLink;

        byte[] ReadMetadataPayload(long size)
        {
            if (size < 0 || size > MaxMetadataPayloadBytes)
                throw new InvalidDataException("Tar metadata header payload size is out of range.");
            var payload = size == 0 ? Array.Empty<byte>() : new byte[(int)size];
            if (payload.Length > 0 && ReadExactOrEof(payload, payload.Length) != payload.Length)
                throw new InvalidDataException("Truncated tar metadata header payload.");
            int pad = (int)((BlockSize - (size % BlockSize)) % BlockSize);
            if (pad > 0) SkipExact(pad);
            return payload;
        }

        void SkipMetadataPayload(long size)
        {
            if (size < 0)
                throw new InvalidDataException("Negative tar metadata header payload size.");
            if (size > 0) SkipExact(size);
            int pad = (int)((BlockSize - (size % BlockSize)) % BlockSize);
            if (pad > 0) SkipExact(pad);
        }

        void ParsePaxRecords(byte[] payload, bool isGlobal)
        {
            int pos = 0;
            while (pos < payload.Length)
            {
                int digitStart = pos;
                if (payload[pos] < (byte)'1' || payload[pos] > (byte)'9')
                    throw new InvalidDataException("Invalid PAX extended header record length.");

                int recordLen = 0;
                while (pos < payload.Length && payload[pos] >= (byte)'0' && payload[pos] <= (byte)'9')
                {
                    int digit = payload[pos] - (byte)'0';
                    if (recordLen > (int.MaxValue - digit) / 10)
                        throw new InvalidDataException("PAX extended header record length overflow.");
                    recordLen = recordLen * 10 + digit;
                    pos++;
                }

                if (pos >= payload.Length || payload[pos] != (byte)' ')
                    throw new InvalidDataException("Invalid PAX extended header record format.");

                if (recordLen > payload.Length - digitStart)
                    throw new InvalidDataException("PAX extended header record length exceeds payload.");

                int recordEnd = digitStart + recordLen;
                int keyStart = pos + 1;
                int valueEnd = recordEnd - 1;
                if (keyStart >= valueEnd || payload[valueEnd] != (byte)'\n')
                    throw new InvalidDataException("Invalid PAX extended header record terminator.");

                int eqIdx = Array.IndexOf(payload, (byte)'=', keyStart, valueEnd - keyStart);
                if (eqIdx <= keyStart)
                    throw new InvalidDataException("Invalid PAX extended header record key.");

                ReadOnlySpan<byte> key = payload.AsSpan(keyStart, eqIdx - keyStart);
                ReadOnlySpan<byte> val = payload.AsSpan(eqIdx + 1, valueEnd - (eqIdx + 1));

                if (key.SequenceEqual(PaxKeyPath))
                {
                    string path = val.Length == 0 ? null : Encoding.UTF8.GetString(val);
                    if (isGlobal) m_GlobalPaxPath = path;
                    else
                    {
                        m_HasPendingPaxPath = true;
                        m_PendingPaxPath = path;
                    }
                }
                else if (key.SequenceEqual(PaxKeySize))
                {
                    long? parsedSize = val.Length == 0 ? null : ParseDecimalNonNegative(val);
                    if (isGlobal) m_GlobalPaxSize = parsedSize;
                    else
                    {
                        m_HasPendingPaxSize = true;
                        m_PendingPaxSize = parsedSize;
                    }
                }

                pos = recordEnd;
            }
        }

        static long ParseDecimalNonNegative(ReadOnlySpan<byte> bytes)
        {
            long value = 0;
            for (int i = 0; i < bytes.Length; i++)
            {
                byte b = bytes[i];
                if (b < (byte)'0' || b > (byte)'9')
                    throw new InvalidDataException("Invalid PAX size value.");
                int digit = b - (byte)'0';
                if (value > (long.MaxValue - digit) / 10)
                    throw new InvalidDataException("PAX size value overflow.");
                value = value * 10 + digit;
            }
            return value;
        }

        static void ValidateChecksum(byte[] header)
        {
            long stored = ParseChecksumField(header, 148, 8);
            long unsignedSum = 0;
            long signedSum = 0;
            for (int i = 0; i < BlockSize; i++)
            {
                byte b = (i >= 148 && i < 156) ? (byte)' ' : header[i];
                unsignedSum += b;
                signedSum += (sbyte)b;
            }
            if (stored != unsignedSum && stored != signedSum)
                throw new InvalidDataException("Invalid tar header checksum.");
        }

        static long ParseChecksumField(byte[] header, int offset, int length)
        {
            int end = offset + length;
            int idx = offset;
            while (idx < end && (header[idx] == (byte)' ' || header[idx] == 0)) idx++;

            bool anyDigit = false;
            long value = 0;
            while (idx < end && header[idx] >= (byte)'0' && header[idx] <= (byte)'7')
            {
                anyDigit = true;
                value = (value << 3) + (header[idx] - (byte)'0');
                idx++;
            }

            if (!anyDigit)
                throw new InvalidDataException("Invalid tar header checksum field.");

            while (idx < end)
            {
                byte b = header[idx++];
                if (b == 0) break;
                if (b != (byte)' ')
                    throw new InvalidDataException("Invalid tar header checksum field.");
            }
            return value;
        }

        static long ParseSize(byte[] header, int offset, int length)
        {
            if ((header[offset] & 0x80) != 0)
            {
                // GNU/POSIX base-256 encoding: bit 7 marks binary mode, bit 6 is two's-complement sign.
                if ((header[offset] & 0x40) != 0)
                    throw new InvalidDataException("Invalid negative tar entry size.");
                if ((header[offset] & 0x3F) != 0)
                    throw new InvalidDataException("Tar entry size overflow.");

                long value = 0;
                for (int i = 1; i < length; i++)
                {
                    if (value > (long.MaxValue >> 8))
                        throw new InvalidDataException("Tar entry size overflow.");
                    value = (value << 8) | header[offset + i];
                }
                return value;
            }

            int end = offset + length;
            int idx = offset;
            while (idx < end && (header[idx] == (byte)' ' || header[idx] == 0)) idx++;

            long result = 0;
            while (idx < end && header[idx] >= (byte)'0' && header[idx] <= (byte)'7')
            {
                if (result > (long.MaxValue >> 3))
                    throw new InvalidDataException("Tar entry size overflow.");
                result = (result << 3) + (header[idx] - (byte)'0');
                idx++;
            }

            while (idx < end)
            {
                byte b = header[idx++];
                if (b == 0) break;
                if (b != (byte)' ')
                    throw new InvalidDataException("Invalid tar entry size.");
            }
            return result;
        }

        static string ParseHeaderName(byte[] header)
        {
            string name = ReadNullTerminatedUtf8(header, 0, 100);
            bool ustar = header[257] == (byte)'u' && header[258] == (byte)'s' && header[259] == (byte)'t'
                && header[260] == (byte)'a' && header[261] == (byte)'r' && header[262] == 0;
            if (!ustar) return name;
            string prefix = ReadNullTerminatedUtf8(header, 345, 155);
            return prefix.Length > 0 ? prefix + "/" + name : name;
        }

        static string ReadNullTerminatedUtf8(byte[] buffer, int offset, int maxLength)
        {
            int len = 0;
            while (len < maxLength && buffer[offset + len] != 0) len++;
            return len == 0 ? string.Empty : Encoding.UTF8.GetString(buffer, offset, len);
        }

        static bool IsAllZero(byte[] block)
        {
            for (int i = 0; i < BlockSize; i++)
            {
                if (block[i] != 0) return false;
            }
            return true;
        }

        int ReadExactOrEof(byte[] buffer, int count)
        {
            int total = 0;
            while (total < count)
            {
                int n = m_Stream.Read(buffer, total, count - total);
                if (n <= 0) break;
                total += n;
            }
            return total;
        }

        void SkipExact(long count)
        {
            while (count > 0)
            {
                int chunk = count > m_SkipBuffer.Length ? m_SkipBuffer.Length : (int)count;
                int n = m_Stream.Read(m_SkipBuffer, 0, chunk);
                if (n <= 0)
                    throw new InvalidDataException("Truncated tar entry.");
                count -= n;
            }
        }
    }
}

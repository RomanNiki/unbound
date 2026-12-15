using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using System.Text;

namespace Unbound
{
    /// <summary>
    /// Lightweight, AOT-safe MS-NRBF (.NET Remoting Binary Format) serializer and deserializer used
    /// by <see cref="MonoBinaryFormatter"/> on zero-JIT NativeAOT hosts where
    /// <c>System.Runtime.Serialization.Formatters.BinaryFormatter</c> cannot run without triggering
    /// massive <c>ISerializable.GetObjectData</c> / <c>IDeserializationCallback</c> generic-vtable
    /// instantiation across every <c>Dictionary&lt;TKey, TValue&gt;</c> in the application.
    /// </summary>
    internal static class NrbfBinaryFormatter
    {
        const byte RecSerializedStreamHeader = 0;
        const byte RecClassWithId = 1;
        const byte RecSystemClassWithMembers = 2;
        const byte RecClassWithMembers = 3;
        const byte RecSystemClassWithMembersAndTypes = 4;
        const byte RecClassWithMembersAndTypes = 5;
        const byte RecBinaryObjectString = 6;
        const byte RecBinaryArray = 7;
        const byte RecMemberPrimitiveTyped = 8;
        const byte RecMemberReference = 9;
        const byte RecObjectNull = 10;
        const byte RecMessageEnd = 11;
        const byte RecBinaryLibrary = 12;
        const byte RecObjectNullMultiple256 = 13;
        const byte RecObjectNullMultiple = 14;
        const byte RecArraySinglePrimitive = 15;
        const byte RecArraySingleObject = 16;
        const byte RecArraySingleString = 17;

        const byte BinTypePrimitive = 0;
        const byte BinTypeString = 1;
        const byte BinTypeObject = 2;
        const byte BinTypeSystemClass = 3;
        const byte BinTypeClass = 4;
        const byte BinTypeObjectArray = 5;
        const byte BinTypeStringArray = 6;
        const byte BinTypePrimitiveArray = 7;

        const byte PrimBoolean = 1;
        const byte PrimByte = 2;
        const byte PrimChar = 3;
        const byte PrimDecimal = 5;
        const byte PrimDouble = 6;
        const byte PrimInt16 = 7;
        const byte PrimInt32 = 8;
        const byte PrimInt64 = 9;
        const byte PrimSByte = 10;
        const byte PrimSingle = 11;
        const byte PrimTimeSpan = 12;
        const byte PrimDateTime = 13;
        const byte PrimUInt16 = 14;
        const byte PrimUInt32 = 15;
        const byte PrimUInt64 = 16;
        const byte PrimNull = 17;
        const byte PrimString = 18;

        const byte ArrSingle = 0;
        const byte ArrJagged = 1;
        const byte ArrRectangular = 2;
        const byte ArrSingleOffset = 3;
        const byte ArrJaggedOffset = 4;
        const byte ArrRectangularOffset = 5;

        public static object Deserialize(Stream stream, SerializationBinder binder = null)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            var reader = new NrbfReader(stream, binder);
            return reader.ReadAll();
        }

        public static void Serialize(Stream stream, object graph, SerializationBinder binder = null)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            if (graph == null) throw new ArgumentNullException(nameof(graph));
            var writer = new NrbfWriter(stream, binder);
            writer.WriteAll(graph);
        }

        // ------------------------------------------------------------------
        // Deserializer (two-phase: parse all NRBF records, then materialize)
        // ------------------------------------------------------------------

        sealed class MemberRef
        {
            public readonly int Id;
            public MemberRef(int id) => Id = id;
        }

        sealed class ClassTypeInfo
        {
            public string TypeName;
            public int LibraryId;
        }

        sealed class ClassSchema
        {
            public string Name;
            public int LibraryId; // 0 for SystemClass*
            public string[] MemberNames;
            public byte[] BinaryTypes;     // null for *WithMembers (untyped)
            public object[] AdditionalInfo; // PrimitiveType byte, string, or ClassTypeInfo
        }

        abstract class ParsedRecord
        {
            public int ObjectId;
        }

        sealed class ParsedStringRecord : ParsedRecord
        {
            public string Value;
        }

        sealed class ParsedPrimitiveRecord : ParsedRecord
        {
            public object Value;
        }

        sealed class ParsedClassRecord : ParsedRecord
        {
            public ClassSchema Schema;
            public object[] Values;
        }

        sealed class ParsedArrayRecord : ParsedRecord
        {
            public byte ArrayType;
            public int Rank;
            public int[] Lengths;
            public int[] LowerBounds;
            public byte ElementBinaryType;
            public object ElementAdditionalInfo;
            public Array PrimitiveArray; // non-null for 1D ArraySinglePrimitive
            public object[] Elements;    // raw parsed elements (may contain MemberRef / ParsedRecord)
        }

        sealed class NrbfReader
        {
            const int MaxDepth = 256;

            readonly BinaryReader _br;
            readonly SerializationBinder _binder;
            readonly Dictionary<int, string> _libraries = new Dictionary<int, string>();
            readonly Dictionary<int, ClassSchema> _schemas = new Dictionary<int, ClassSchema>();
            readonly Dictionary<int, ParsedRecord> _records = new Dictionary<int, ParsedRecord>();
            readonly Dictionary<int, object> _resolved = new Dictionary<int, object>();
            readonly HashSet<int> _resolving = new HashSet<int>();
            readonly Dictionary<string, Type> _typeCache = new Dictionary<string, Type>(StringComparer.Ordinal);
            int _rootId;
            int _readDepth;
            int _resolveDepth;

            byte[] ReadExactBytes(int count)
            {
                if (count < 0)
                    throw new SerializationException($"Invalid negative NRBF length: {count}");
                if (count == 0)
                    return Array.Empty<byte>();
                byte[] bytes = _br.ReadBytes(count);
                if (bytes.Length != count)
                    throw new EndOfStreamException($"Unexpected end of NRBF stream: expected {count} bytes, got {bytes.Length}");
                return bytes;
            }

            public NrbfReader(Stream stream, SerializationBinder binder)
            {
                _br = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
                _binder = binder;
            }

            public object ReadAll()
            {
                byte first = _br.ReadByte();
                if (first != RecSerializedStreamHeader)
                    throw new SerializationException($"Invalid NRBF stream header record type: {first}");

                _rootId = _br.ReadInt32();
                _br.ReadInt32(); // headerId
                _br.ReadInt32(); // majorVersion
                _br.ReadInt32(); // minorVersion

                while (true)
                {
                    int next = _br.BaseStream.ReadByte();
                    if (next < 0 || next == RecMessageEnd)
                        break;

                    byte recType = (byte)next;
                    if (recType == RecBinaryLibrary)
                    {
                        ReadBinaryLibrary();
                        continue;
                    }

                    ReadTopLevelRecord(recType);
                }

                if (_rootId == 0)
                    return null;

                return ResolveObjectId(_rootId);
            }

            void ReadBinaryLibrary()
            {
                int libId = _br.ReadInt32();
                string libName = _br.ReadString();
                _libraries[libId] = libName;
            }

            void ReadTopLevelRecord(byte recType)
            {
                switch (recType)
                {
                    case RecClassWithId:
                        RegisterRecord(ReadClassWithId());
                        break;
                    case RecSystemClassWithMembers:
                        RegisterRecord(ReadClassWithMembers(isSystem: true, hasTypes: false));
                        break;
                    case RecClassWithMembers:
                        RegisterRecord(ReadClassWithMembers(isSystem: false, hasTypes: false));
                        break;
                    case RecSystemClassWithMembersAndTypes:
                        RegisterRecord(ReadClassWithMembers(isSystem: true, hasTypes: true));
                        break;
                    case RecClassWithMembersAndTypes:
                        RegisterRecord(ReadClassWithMembers(isSystem: false, hasTypes: true));
                        break;
                    case RecBinaryObjectString:
                        RegisterRecord(ReadBinaryObjectString());
                        break;
                    case RecBinaryArray:
                        RegisterRecord(ReadBinaryArray());
                        break;
                    case RecArraySinglePrimitive:
                        RegisterRecord(ReadArraySinglePrimitive());
                        break;
                    case RecArraySingleObject:
                        RegisterRecord(ReadArraySingleObject());
                        break;
                    case RecArraySingleString:
                        RegisterRecord(ReadArraySingleString());
                        break;
                    case RecMemberPrimitiveTyped:
                    {
                        object val = ReadMemberPrimitiveTyped();
                        if (_rootId != 0 && !_records.ContainsKey(_rootId))
                            _records[_rootId] = new ParsedPrimitiveRecord { ObjectId = _rootId, Value = val };
                        break;
                    }
                    case RecObjectNull:
                        break;
                    default:
                        throw new SerializationException($"Unsupported NRBF record type: {recType}");
                }
            }

            void RegisterRecord(ParsedRecord rec)
            {
                if (rec != null && rec.ObjectId != 0)
                    _records[rec.ObjectId] = rec;
            }

            ParsedStringRecord ReadBinaryObjectString()
            {
                int objId = _br.ReadInt32();
                string val = _br.ReadString();
                return new ParsedStringRecord { ObjectId = objId, Value = val };
            }

            object ReadMemberPrimitiveTyped()
            {
                byte primType = _br.ReadByte();
                return ReadPrimitive(primType);
            }

            ParsedClassRecord ReadClassWithId()
            {
                int objId = _br.ReadInt32();
                int metaId = _br.ReadInt32();
                if (!_schemas.TryGetValue(metaId, out var schema))
                    throw new SerializationException($"NRBF ClassWithId references unknown metadata id {metaId}");
                var rec = new ParsedClassRecord
                {
                    ObjectId = objId,
                    Schema = schema,
                    Values = ReadClassMemberValues(schema),
                };
                return rec;
            }

            ParsedClassRecord ReadClassWithMembers(bool isSystem, bool hasTypes)
            {
                int objId = _br.ReadInt32();
                string name = _br.ReadString();
                int memberCount = _br.ReadInt32();
                if (memberCount < 0)
                    throw new SerializationException($"Invalid negative NRBF member count: {memberCount}");
                var memberNames = new string[memberCount];
                for (int i = 0; i < memberCount; i++)
                    memberNames[i] = _br.ReadString();

                byte[] binaryTypes = null;
                object[] additionalInfo = null;
                if (hasTypes)
                {
                    binaryTypes = ReadExactBytes(memberCount);
                    additionalInfo = new object[memberCount];
                    for (int i = 0; i < memberCount; i++)
                        additionalInfo[i] = ReadAdditionalTypeInfo(binaryTypes[i]);
                }

                int libraryId = isSystem ? 0 : _br.ReadInt32();
                var schema = new ClassSchema
                {
                    Name = name,
                    LibraryId = libraryId,
                    MemberNames = memberNames,
                    BinaryTypes = binaryTypes,
                    AdditionalInfo = additionalInfo,
                };
                _schemas[objId] = schema;

                return new ParsedClassRecord
                {
                    ObjectId = objId,
                    Schema = schema,
                    Values = ReadClassMemberValues(schema),
                };
            }

            object ReadAdditionalTypeInfo(byte binaryType)
            {
                switch (binaryType)
                {
                    case BinTypePrimitive:
                    case BinTypePrimitiveArray:
                        return _br.ReadByte();
                    case BinTypeSystemClass:
                        return _br.ReadString();
                    case BinTypeClass:
                        return new ClassTypeInfo
                        {
                            TypeName = _br.ReadString(),
                            LibraryId = _br.ReadInt32(),
                        };
                    default:
                        return null;
                }
            }

            object[] ReadClassMemberValues(ClassSchema schema)
            {
                int count = schema.MemberNames.Length;
                var values = new object[count];
                for (int i = 0; i < count; i++)
                {
                    if (schema.BinaryTypes != null && schema.BinaryTypes[i] == BinTypePrimitive)
                        values[i] = ReadPrimitive((byte)schema.AdditionalInfo[i]);
                    else
                        values[i] = ReadMemberRecord();
                }
                return values;
            }

            object ReadMemberRecord()
            {
                if (++_readDepth > MaxDepth)
                    throw new SerializationException($"NRBF record nesting exceeded maximum depth ({MaxDepth})");
                try
                {
                    while (true)
                    {
                        byte recType = _br.ReadByte();
                        switch (recType)
                        {
                            case RecBinaryLibrary:
                                ReadBinaryLibrary();
                                continue;
                            case RecObjectNull:
                                return null;
                            case RecMemberReference:
                                return new MemberRef(_br.ReadInt32());
                            case RecBinaryObjectString:
                            {
                                var strRec = ReadBinaryObjectString();
                                RegisterRecord(strRec);
                                return strRec.Value;
                            }
                            case RecMemberPrimitiveTyped:
                                return ReadMemberPrimitiveTyped();
                            case RecClassWithId:
                            {
                                var rec = ReadClassWithId();
                                RegisterRecord(rec);
                                return rec;
                            }
                            case RecSystemClassWithMembers:
                            {
                                var rec = ReadClassWithMembers(isSystem: true, hasTypes: false);
                                RegisterRecord(rec);
                                return rec;
                            }
                            case RecClassWithMembers:
                            {
                                var rec = ReadClassWithMembers(isSystem: false, hasTypes: false);
                                RegisterRecord(rec);
                                return rec;
                            }
                            case RecSystemClassWithMembersAndTypes:
                            {
                                var rec = ReadClassWithMembers(isSystem: true, hasTypes: true);
                                RegisterRecord(rec);
                                return rec;
                            }
                            case RecClassWithMembersAndTypes:
                            {
                                var rec = ReadClassWithMembers(isSystem: false, hasTypes: true);
                                RegisterRecord(rec);
                                return rec;
                            }
                            case RecBinaryArray:
                            {
                                var rec = ReadBinaryArray();
                                RegisterRecord(rec);
                                return rec;
                            }
                            case RecArraySinglePrimitive:
                            {
                                var rec = ReadArraySinglePrimitive();
                                RegisterRecord(rec);
                                return rec;
                            }
                            case RecArraySingleObject:
                            {
                                var rec = ReadArraySingleObject();
                                RegisterRecord(rec);
                                return rec;
                            }
                            case RecArraySingleString:
                            {
                                var rec = ReadArraySingleString();
                                RegisterRecord(rec);
                                return rec;
                            }
                            default:
                                throw new SerializationException($"Unexpected NRBF member record type: {recType}");
                        }
                    }
                }
                finally
                {
                    _readDepth--;
                }
            }

            ParsedArrayRecord ReadArraySinglePrimitive()
            {
                int objId = _br.ReadInt32();
                int len = _br.ReadInt32();
                if (len < 0)
                    throw new SerializationException($"Invalid negative NRBF array length: {len}");
                byte primType = _br.ReadByte();
                Array arr = ReadPrimitiveArrayData(primType, len);
                return new ParsedArrayRecord
                {
                    ObjectId = objId,
                    ArrayType = ArrSingle,
                    Rank = 1,
                    Lengths = new[] { len },
                    ElementBinaryType = BinTypePrimitive,
                    ElementAdditionalInfo = primType,
                    PrimitiveArray = arr,
                };
            }

            ParsedArrayRecord ReadArraySingleObject()
            {
                int objId = _br.ReadInt32();
                int len = _br.ReadInt32();
                if (len < 0)
                    throw new SerializationException($"Invalid negative NRBF array length: {len}");
                return new ParsedArrayRecord
                {
                    ObjectId = objId,
                    ArrayType = ArrSingle,
                    Rank = 1,
                    Lengths = new[] { len },
                    ElementBinaryType = BinTypeObject,
                    Elements = ReadObjectArrayElements(len),
                };
            }

            ParsedArrayRecord ReadArraySingleString()
            {
                int objId = _br.ReadInt32();
                int len = _br.ReadInt32();
                if (len < 0)
                    throw new SerializationException($"Invalid negative NRBF array length: {len}");
                return new ParsedArrayRecord
                {
                    ObjectId = objId,
                    ArrayType = ArrSingle,
                    Rank = 1,
                    Lengths = new[] { len },
                    ElementBinaryType = BinTypeString,
                    Elements = ReadObjectArrayElements(len),
                };
            }

            ParsedArrayRecord ReadBinaryArray()
            {
                int objId = _br.ReadInt32();
                byte arrType = _br.ReadByte();
                int rank = _br.ReadInt32();
                if (rank <= 0 || rank > 32)
                    throw new SerializationException($"Invalid NRBF array rank: {rank}");
                var lengths = new int[rank];
                long totalLen = 1;
                for (int i = 0; i < rank; i++)
                {
                    int dimLen = _br.ReadInt32();
                    if (dimLen < 0)
                        throw new SerializationException($"Invalid negative NRBF array dimension length: {dimLen}");
                    lengths[i] = dimLen;
                    try
                    {
                        totalLen = checked(totalLen * dimLen);
                    }
                    catch (OverflowException ex)
                    {
                        throw new SerializationException("NRBF array total length overflow", ex);
                    }
                    if (totalLen > int.MaxValue)
                        throw new SerializationException($"NRBF array total length exceeds maximum: {totalLen}");
                }
                int totalCount = (int)totalLen;
                int[] lowerBounds = null;
                if (arrType == ArrSingleOffset || arrType == ArrJaggedOffset || arrType == ArrRectangularOffset)
                {
                    lowerBounds = new int[rank];
                    for (int i = 0; i < rank; i++)
                        lowerBounds[i] = _br.ReadInt32();
                }

                byte elemBinType = _br.ReadByte();
                object elemAddInfo = ReadAdditionalTypeInfo(elemBinType);

                var rec = new ParsedArrayRecord
                {
                    ObjectId = objId,
                    ArrayType = arrType,
                    Rank = rank,
                    Lengths = lengths,
                    LowerBounds = lowerBounds,
                    ElementBinaryType = elemBinType,
                    ElementAdditionalInfo = elemAddInfo,
                };

                if (elemBinType == BinTypePrimitive)
                {
                    byte prim = (byte)elemAddInfo;
                    if (rank == 1 && lowerBounds == null)
                    {
                        rec.PrimitiveArray = ReadPrimitiveArrayData(prim, totalCount);
                    }
                    else
                    {
                        var elems = new object[totalCount];
                        for (int i = 0; i < totalCount; i++)
                            elems[i] = ReadPrimitive(prim);
                        rec.Elements = elems;
                    }
                }
                else
                {
                    rec.Elements = ReadObjectArrayElements(totalCount);
                }

                return rec;
            }

            object[] ReadObjectArrayElements(int count)
            {
                if (count < 0)
                    throw new SerializationException($"Invalid negative NRBF object array length: {count}");
                var elems = new object[count];
                int i = 0;
                while (i < count)
                {
                    byte recType = _br.ReadByte();
                    if (recType == RecBinaryLibrary)
                    {
                        ReadBinaryLibrary();
                        continue;
                    }
                    if (recType == RecObjectNull)
                    {
                        elems[i++] = null;
                        continue;
                    }
                    if (recType == RecObjectNullMultiple256)
                    {
                        int n = _br.ReadByte();
                        if (n <= 0 || n > count - i)
                            throw new SerializationException($"Invalid NRBF ObjectNullMultiple256 count {n} for remaining {count - i} elements");
                        i += n;
                        continue;
                    }
                    if (recType == RecObjectNullMultiple)
                    {
                        int n = _br.ReadInt32();
                        if (n <= 0 || n > count - i)
                            throw new SerializationException($"Invalid NRBF ObjectNullMultiple count {n} for remaining {count - i} elements");
                        i += n;
                        continue;
                    }

                    elems[i++] = ReadArrayElementByTag(recType);
                }
                return elems;
            }

            object ReadArrayElementByTag(byte recType)
            {
                switch (recType)
                {
                    case RecMemberReference:
                        return new MemberRef(_br.ReadInt32());
                    case RecBinaryObjectString:
                    {
                        var strRec = ReadBinaryObjectString();
                        RegisterRecord(strRec);
                        return strRec.Value;
                    }
                    case RecMemberPrimitiveTyped:
                        return ReadMemberPrimitiveTyped();
                    case RecClassWithId:
                    {
                        var rec = ReadClassWithId();
                        RegisterRecord(rec);
                        return rec;
                    }
                    case RecSystemClassWithMembers:
                    {
                        var rec = ReadClassWithMembers(isSystem: true, hasTypes: false);
                        RegisterRecord(rec);
                        return rec;
                    }
                    case RecClassWithMembers:
                    {
                        var rec = ReadClassWithMembers(isSystem: false, hasTypes: false);
                        RegisterRecord(rec);
                        return rec;
                    }
                    case RecSystemClassWithMembersAndTypes:
                    {
                        var rec = ReadClassWithMembers(isSystem: true, hasTypes: true);
                        RegisterRecord(rec);
                        return rec;
                    }
                    case RecClassWithMembersAndTypes:
                    {
                        var rec = ReadClassWithMembers(isSystem: false, hasTypes: true);
                        RegisterRecord(rec);
                        return rec;
                    }
                    case RecBinaryArray:
                    {
                        var rec = ReadBinaryArray();
                        RegisterRecord(rec);
                        return rec;
                    }
                    case RecArraySinglePrimitive:
                    {
                        var rec = ReadArraySinglePrimitive();
                        RegisterRecord(rec);
                        return rec;
                    }
                    case RecArraySingleObject:
                    {
                        var rec = ReadArraySingleObject();
                        RegisterRecord(rec);
                        return rec;
                    }
                    case RecArraySingleString:
                    {
                        var rec = ReadArraySingleString();
                        RegisterRecord(rec);
                        return rec;
                    }
                    default:
                        throw new SerializationException($"Unexpected NRBF array element record type: {recType}");
                }
            }

            object ReadPrimitive(byte primType)
            {
                switch (primType)
                {
                    case PrimBoolean: return _br.ReadBoolean();
                    case PrimByte: return _br.ReadByte();
                    case PrimChar: return _br.ReadChar();
                    case PrimDecimal: return decimal.Parse(_br.ReadString(), CultureInfo.InvariantCulture);
                    case PrimDouble: return _br.ReadDouble();
                    case PrimInt16: return _br.ReadInt16();
                    case PrimInt32: return _br.ReadInt32();
                    case PrimInt64: return _br.ReadInt64();
                    case PrimSByte: return _br.ReadSByte();
                    case PrimSingle: return _br.ReadSingle();
                    case PrimTimeSpan: return new TimeSpan(_br.ReadInt64());
                    case PrimDateTime: return DateTime.FromBinary(_br.ReadInt64());
                    case PrimUInt16: return _br.ReadUInt16();
                    case PrimUInt32: return _br.ReadUInt32();
                    case PrimUInt64: return _br.ReadUInt64();
                    case PrimNull: return null;
                    case PrimString: return _br.ReadString();
                    default:
                        throw new SerializationException($"Unsupported NRBF primitive type: {primType}");
                }
            }

            Array ReadPrimitiveArrayData(byte primType, int len)
            {
                switch (primType)
                {
                    case PrimBoolean:
                    {
                        var a = new bool[len];
                        for (int i = 0; i < len; i++) a[i] = _br.ReadBoolean();
                        return a;
                    }
                    case PrimByte:
                        return ReadExactBytes(len);
                    case PrimChar:
                    {
                        var a = new char[len];
                        for (int i = 0; i < len; i++) a[i] = _br.ReadChar();
                        return a;
                    }
                    case PrimDecimal:
                    {
                        var a = new decimal[len];
                        for (int i = 0; i < len; i++) a[i] = decimal.Parse(_br.ReadString(), CultureInfo.InvariantCulture);
                        return a;
                    }
                    case PrimDouble:
                    {
                        var a = new double[len];
                        for (int i = 0; i < len; i++) a[i] = _br.ReadDouble();
                        return a;
                    }
                    case PrimInt16:
                    {
                        var a = new short[len];
                        for (int i = 0; i < len; i++) a[i] = _br.ReadInt16();
                        return a;
                    }
                    case PrimInt32:
                    {
                        var a = new int[len];
                        for (int i = 0; i < len; i++) a[i] = _br.ReadInt32();
                        return a;
                    }
                    case PrimInt64:
                    {
                        var a = new long[len];
                        for (int i = 0; i < len; i++) a[i] = _br.ReadInt64();
                        return a;
                    }
                    case PrimSByte:
                    {
                        var a = new sbyte[len];
                        for (int i = 0; i < len; i++) a[i] = _br.ReadSByte();
                        return a;
                    }
                    case PrimSingle:
                    {
                        var a = new float[len];
                        for (int i = 0; i < len; i++) a[i] = _br.ReadSingle();
                        return a;
                    }
                    case PrimTimeSpan:
                    {
                        var a = new TimeSpan[len];
                        for (int i = 0; i < len; i++) a[i] = new TimeSpan(_br.ReadInt64());
                        return a;
                    }
                    case PrimDateTime:
                    {
                        var a = new DateTime[len];
                        for (int i = 0; i < len; i++) a[i] = DateTime.FromBinary(_br.ReadInt64());
                        return a;
                    }
                    case PrimUInt16:
                    {
                        var a = new ushort[len];
                        for (int i = 0; i < len; i++) a[i] = _br.ReadUInt16();
                        return a;
                    }
                    case PrimUInt32:
                    {
                        var a = new uint[len];
                        for (int i = 0; i < len; i++) a[i] = _br.ReadUInt32();
                        return a;
                    }
                    case PrimUInt64:
                    {
                        var a = new ulong[len];
                        for (int i = 0; i < len; i++) a[i] = _br.ReadUInt64();
                        return a;
                    }
                    default:
                        throw new SerializationException($"Unsupported NRBF primitive array type: {primType}");
                }
            }

            // -------- Phase 2: Materialization --------

            object ResolveObjectId(int objectId)
            {
                if (_resolved.TryGetValue(objectId, out var existing))
                    return existing;
                if (!_records.TryGetValue(objectId, out var rec))
                    throw new SerializationException($"NRBF MemberReference points to missing object id {objectId}");
                return MaterializeRecord(rec);
            }

            object ResolveRawValue(object raw, Type expectedType = null)
            {
                if (raw == null)
                    return null;
                if (raw is MemberRef mref)
                    return ConvertValue(ResolveObjectId(mref.Id), expectedType);
                if (raw is ParsedRecord rec)
                    return ConvertValue(MaterializeRecord(rec), expectedType);
                return ConvertValue(raw, expectedType);
            }

            ParsedArrayRecord ResolveAsArrayRecord(object raw)
            {
                if (raw == null) return null;
                if (raw is ParsedArrayRecord arr) return arr;
                if (raw is MemberRef mref && _records.TryGetValue(mref.Id, out var rec) && rec is ParsedArrayRecord arrRec)
                    return arrRec;
                return null;
            }

            ParsedClassRecord ResolveAsClassRecord(object raw)
            {
                if (raw == null) return null;
                if (raw is ParsedClassRecord cls) return cls;
                if (raw is MemberRef mref && _records.TryGetValue(mref.Id, out var rec) && rec is ParsedClassRecord clsRec)
                    return clsRec;
                return null;
            }

            object MaterializeRecord(ParsedRecord rec)
            {
                if (rec.ObjectId != 0 && _resolved.TryGetValue(rec.ObjectId, out var existing))
                    return existing;
                if (++_resolveDepth > MaxDepth)
                    throw new SerializationException($"NRBF materialization exceeded maximum depth ({MaxDepth})");
                bool trackCycle = rec.ObjectId != 0;
                if (trackCycle && !_resolving.Add(rec.ObjectId))
                {
                    _resolveDepth--;
                    throw new SerializationException($"Cyclic NRBF reference detected for object id {rec.ObjectId}");
                }

                try
                {
                    switch (rec)
                    {
                        case ParsedStringRecord str:
                            if (rec.ObjectId != 0) _resolved[rec.ObjectId] = str.Value;
                            return str.Value;
                        case ParsedPrimitiveRecord prim:
                            if (rec.ObjectId != 0) _resolved[rec.ObjectId] = prim.Value;
                            return prim.Value;
                        case ParsedArrayRecord arr:
                            return MaterializeArray(arr);
                        case ParsedClassRecord cls:
                            return MaterializeClass(cls);
                        default:
                            throw new SerializationException($"Unknown parsed NRBF record type: {rec.GetType()}");
                    }
                }
                finally
                {
                    if (trackCycle)
                        _resolving.Remove(rec.ObjectId);
                    _resolveDepth--;
                }
            }

            void CacheResolved(int objectId, object value)
            {
                if (objectId != 0)
                    _resolved[objectId] = value;
            }

            object MaterializeArray(ParsedArrayRecord arr)
            {
                if (arr.PrimitiveArray != null)
                {
                    CacheResolved(arr.ObjectId, arr.PrimitiveArray);
                    return arr.PrimitiveArray;
                }

                Type elemType = ResolveArrayElementType(arr.ElementBinaryType, arr.ElementAdditionalInfo);
                Array result = arr.LowerBounds != null
                    ? Array.CreateInstance(elemType, arr.Lengths, arr.LowerBounds)
                    : Array.CreateInstance(elemType, arr.Lengths);
                CacheResolved(arr.ObjectId, result);

                var elems = arr.Elements;
                if (elems == null || elems.Length == 0)
                    return result;

                if (arr.Rank == 1 && arr.LowerBounds == null)
                {
                    for (int i = 0; i < elems.Length; i++)
                    {
                        object val = ResolveRawValue(elems[i], elemType);
                        if (val != null)
                            result.SetValue(val, i);
                    }
                }
                else
                {
                    var indices = new int[arr.Rank];
                    for (int flat = 0; flat < elems.Length; flat++)
                    {
                        int rem = flat;
                        for (int d = arr.Rank - 1; d >= 0; d--)
                        {
                            int len = arr.Lengths[d];
                            int lb = arr.LowerBounds != null ? arr.LowerBounds[d] : 0;
                            indices[d] = (rem % len) + lb;
                            rem /= len;
                        }
                        object val = ResolveRawValue(elems[flat], elemType);
                        if (val != null)
                            result.SetValue(val, indices);
                    }
                }

                return result;
            }

            Type ResolveArrayElementType(byte binType, object addInfo)
            {
                switch (binType)
                {
                    case BinTypePrimitive:
                        return PrimitiveByteToType((byte)addInfo);
                    case BinTypeString:
                        return typeof(string);
                    case BinTypeObject:
                        return typeof(object);
                    case BinTypeSystemClass:
                        return ResolveType(null, (string)addInfo) ?? typeof(object);
                    case BinTypeClass:
                    {
                        var info = (ClassTypeInfo)addInfo;
                        _libraries.TryGetValue(info.LibraryId, out string lib);
                        return ResolveType(lib, info.TypeName) ?? typeof(object);
                    }
                    case BinTypeObjectArray:
                        return typeof(object[]);
                    case BinTypeStringArray:
                        return typeof(string[]);
                    case BinTypePrimitiveArray:
                        return PrimitiveByteToArrayType((byte)addInfo);
                    default:
                        return typeof(object);
                }
            }

            object MaterializeClass(ParsedClassRecord cls)
            {
                string libName = null;
                if (cls.Schema.LibraryId != 0)
                    _libraries.TryGetValue(cls.Schema.LibraryId, out libName);

                string typeName = cls.Schema.Name;

                // Handle BCL special types without requiring private-field metadata or ISerializable.
                if (typeName == "System.Guid")
                {
                    object guid = MaterializeGuid(cls);
                    CacheResolved(cls.ObjectId, guid);
                    return guid;
                }
                if (typeName == "System.DateTime")
                {
                    object dt = MaterializeDateTime(cls);
                    CacheResolved(cls.ObjectId, dt);
                    return dt;
                }
                if (typeName == "System.TimeSpan")
                {
                    object ts = MaterializeTimeSpan(cls);
                    CacheResolved(cls.ObjectId, ts);
                    return ts;
                }
                if (typeName == "System.Decimal")
                {
                    object dec = MaterializeDecimal(cls);
                    CacheResolved(cls.ObjectId, dec);
                    return dec;
                }
                if (typeName == "System.Version")
                {
                    object ver = MaterializeVersion(cls);
                    CacheResolved(cls.ObjectId, ver);
                    return ver;
                }

                Type type = ResolveType(libName, typeName);
                if (type == null)
                    throw new SerializationException($"NRBF cannot resolve type '{typeName}' from library '{libName ?? "mscorlib"}'");

                if (type.IsEnum)
                {
                    object rawVal = GetMemberValue(cls, "value__") ?? (cls.Values.Length > 0 ? cls.Values[0] : 0);
                    object resolvedVal = ResolveRawValue(rawVal);
                    object enumVal = Enum.ToObject(type, resolvedVal);
                    CacheResolved(cls.ObjectId, enumVal);
                    return enumVal;
                }

                // Dictionary<TKey, TValue> -> construct via parameterless .ctor and populate via IDictionary.Add
                // (avoids rooting Dictionary.GetObjectData / OnDeserialization / KeyValuePair[] metadata).
                if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Dictionary<,>))
                {
                    return MaterializeDictionary(cls, type);
                }

                // List<T> -> construct via parameterless .ctor and populate via IList.Add
                // (avoids rooting List<T> private fields or ArraySortHelper/ReadOnlyCollection metadata).
                if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
                {
                    return MaterializeList(cls, type);
                }

                // HashSet<T>
                if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(HashSet<>))
                {
                    return MaterializeHashSet(cls, type);
                }

                // Nullable<T>
                Type nullableUnderlying = Nullable.GetUnderlyingType(type);
                if (nullableUnderlying != null)
                {
                    object hasValObj = ResolveRawValue(GetMemberValue(cls, "hasValue"));
                    bool hasVal = hasValObj is bool b && b;
                    object val = hasVal ? ResolveRawValue(GetMemberValue(cls, "value"), nullableUnderlying) : null;
                    CacheResolved(cls.ObjectId, val);
                    return val;
                }

                object instance = RuntimeHelpers.GetUninitializedObject(type);
                bool isValueType = type.IsValueType;
                if (!isValueType)
                    CacheResolved(cls.ObjectId, instance);

                var fields = CollectInstanceFields(type);
                for (int i = 0; i < cls.Schema.MemberNames.Length; i++)
                {
                    string memberName = cls.Schema.MemberNames[i];
                    FieldInfo field = FindMatchingField(fields, memberName);
                    if (field == null)
                        continue;

                    object val = ResolveRawValue(cls.Values[i], field.FieldType);
                    if (val != null || !field.FieldType.IsValueType)
                        field.SetValue(instance, val);
                }

                if (isValueType)
                    CacheResolved(cls.ObjectId, instance);

                return instance;
            }

            object MaterializeDictionary(ParsedClassRecord cls, Type dictType)
            {
                var dict = (IDictionary)Activator.CreateInstance(dictType);
                CacheResolved(cls.ObjectId, dict);

                Type[] genArgs = dictType.GetGenericArguments();
                Type keyType = genArgs[0];
                Type valType = genArgs[1];

                object kvpRaw = GetMemberValue(cls, "KeyValuePairs");
                var kvpArray = ResolveAsArrayRecord(kvpRaw);
                if (kvpArray?.Elements == null)
                    return dict;

                for (int i = 0; i < kvpArray.Elements.Length; i++)
                {
                    var kvpCls = ResolveAsClassRecord(kvpArray.Elements[i]);
                    if (kvpCls == null)
                        continue;
                    object rawKey = GetMemberValue(kvpCls, "key") ?? GetMemberValue(kvpCls, "Key");
                    object rawVal = GetMemberValue(kvpCls, "value") ?? GetMemberValue(kvpCls, "Value");
                    object k = ResolveRawValue(rawKey, keyType);
                    object v = ResolveRawValue(rawVal, valType);
                    dict.Add(k, v);
                }
                return dict;
            }

            object MaterializeList(ParsedClassRecord cls, Type listType)
            {
                var list = (IList)Activator.CreateInstance(listType);
                CacheResolved(cls.ObjectId, list);

                Type elemType = listType.GetGenericArguments()[0];
                object sizeObj = ResolveRawValue(GetMemberValue(cls, "_size"));
                int size = sizeObj != null ? Convert.ToInt32(sizeObj, CultureInfo.InvariantCulture) : 0;
                if (size <= 0)
                    return list;

                var itemsArr = ResolveAsArrayRecord(GetMemberValue(cls, "_items"));
                if (itemsArr == null)
                    return list;

                if (itemsArr.PrimitiveArray != null)
                {
                    int limit = Math.Min(size, itemsArr.PrimitiveArray.Length);
                    for (int i = 0; i < limit; i++)
                        list.Add(ConvertValue(itemsArr.PrimitiveArray.GetValue(i), elemType));
                }
                else if (itemsArr.Elements != null)
                {
                    int limit = Math.Min(size, itemsArr.Elements.Length);
                    for (int i = 0; i < limit; i++)
                        list.Add(ResolveRawValue(itemsArr.Elements[i], elemType));
                }
                return list;
            }

            object MaterializeHashSet(ParsedClassRecord cls, Type setType)
            {
                object set = Activator.CreateInstance(setType);
                CacheResolved(cls.ObjectId, set);

                Type elemType = setType.GetGenericArguments()[0];
                var addMethod = setType.GetMethod("Add", new[] { elemType });
                var elemsArr = ResolveAsArrayRecord(GetMemberValue(cls, "Elements"));
                if (addMethod == null || elemsArr == null)
                    return set;

                if (elemsArr.PrimitiveArray != null)
                {
                    for (int i = 0; i < elemsArr.PrimitiveArray.Length; i++)
                        addMethod.Invoke(set, new[] { ConvertValue(elemsArr.PrimitiveArray.GetValue(i), elemType) });
                }
                else if (elemsArr.Elements != null)
                {
                    for (int i = 0; i < elemsArr.Elements.Length; i++)
                        addMethod.Invoke(set, new[] { ResolveRawValue(elemsArr.Elements[i], elemType) });
                }
                return set;
            }

            object MaterializeGuid(ParsedClassRecord cls)
            {
                int a = Convert.ToInt32(ResolveRawValue(GetMemberValue(cls, "_a")) ?? 0, CultureInfo.InvariantCulture);
                short b = Convert.ToInt16(ResolveRawValue(GetMemberValue(cls, "_b")) ?? 0, CultureInfo.InvariantCulture);
                short c = Convert.ToInt16(ResolveRawValue(GetMemberValue(cls, "_c")) ?? 0, CultureInfo.InvariantCulture);
                byte d = Convert.ToByte(ResolveRawValue(GetMemberValue(cls, "_d")) ?? 0, CultureInfo.InvariantCulture);
                byte e = Convert.ToByte(ResolveRawValue(GetMemberValue(cls, "_e")) ?? 0, CultureInfo.InvariantCulture);
                byte f = Convert.ToByte(ResolveRawValue(GetMemberValue(cls, "_f")) ?? 0, CultureInfo.InvariantCulture);
                byte g = Convert.ToByte(ResolveRawValue(GetMemberValue(cls, "_g")) ?? 0, CultureInfo.InvariantCulture);
                byte h = Convert.ToByte(ResolveRawValue(GetMemberValue(cls, "_h")) ?? 0, CultureInfo.InvariantCulture);
                byte i = Convert.ToByte(ResolveRawValue(GetMemberValue(cls, "_i")) ?? 0, CultureInfo.InvariantCulture);
                byte j = Convert.ToByte(ResolveRawValue(GetMemberValue(cls, "_j")) ?? 0, CultureInfo.InvariantCulture);
                byte k = Convert.ToByte(ResolveRawValue(GetMemberValue(cls, "_k")) ?? 0, CultureInfo.InvariantCulture);
                return new Guid(a, b, c, d, e, f, g, h, i, j, k);
            }

            object MaterializeDateTime(ParsedClassRecord cls)
            {
                object dateData = ResolveRawValue(GetMemberValue(cls, "dateData"));
                if (dateData != null)
                    return DateTime.FromBinary(unchecked((long)Convert.ToUInt64(dateData, CultureInfo.InvariantCulture)));
                object ticks = ResolveRawValue(GetMemberValue(cls, "ticks"));
                if (ticks != null)
                    return new DateTime(Convert.ToInt64(ticks, CultureInfo.InvariantCulture));
                return default(DateTime);
            }

            object MaterializeTimeSpan(ParsedClassRecord cls)
            {
                object ticks = ResolveRawValue(GetMemberValue(cls, "_ticks"));
                return ticks != null ? new TimeSpan(Convert.ToInt64(ticks, CultureInfo.InvariantCulture)) : TimeSpan.Zero;
            }

            object MaterializeDecimal(ParsedClassRecord cls)
            {
                int lo = Convert.ToInt32(ResolveRawValue(GetMemberValue(cls, "lo")) ?? 0, CultureInfo.InvariantCulture);
                int mid = Convert.ToInt32(ResolveRawValue(GetMemberValue(cls, "mid")) ?? 0, CultureInfo.InvariantCulture);
                int hi = Convert.ToInt32(ResolveRawValue(GetMemberValue(cls, "hi")) ?? 0, CultureInfo.InvariantCulture);
                int flags = Convert.ToInt32(ResolveRawValue(GetMemberValue(cls, "flags")) ?? 0, CultureInfo.InvariantCulture);
                return new decimal(new[] { lo, mid, hi, flags });
            }

            object MaterializeVersion(ParsedClassRecord cls)
            {
                int major = Convert.ToInt32(ResolveRawValue(GetMemberValue(cls, "_Major")) ?? 0, CultureInfo.InvariantCulture);
                int minor = Convert.ToInt32(ResolveRawValue(GetMemberValue(cls, "_Minor")) ?? 0, CultureInfo.InvariantCulture);
                int build = Convert.ToInt32(ResolveRawValue(GetMemberValue(cls, "_Build")) ?? -1, CultureInfo.InvariantCulture);
                int rev = Convert.ToInt32(ResolveRawValue(GetMemberValue(cls, "_Revision")) ?? -1, CultureInfo.InvariantCulture);
                if (build < 0) return new Version(major, minor);
                if (rev < 0) return new Version(major, minor, build);
                return new Version(major, minor, build, rev);
            }

            static object GetMemberValue(ParsedClassRecord cls, string name)
            {
                var names = cls.Schema.MemberNames;
                for (int i = 0; i < names.Length; i++)
                {
                    if (string.Equals(names[i], name, StringComparison.Ordinal))
                        return cls.Values[i];
                }
                return null;
            }

            static List<FieldInfo> CollectInstanceFields(Type type)
            {
                var list = new List<FieldInfo>();
                for (Type cur = type; cur != null && cur != typeof(object); cur = cur.BaseType)
                {
                    var declared = cur.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                    for (int i = 0; i < declared.Length; i++)
                        list.Add(declared[i]);
                }
                return list;
            }

            static FieldInfo FindMatchingField(List<FieldInfo> fields, string memberName)
            {
                int plus = memberName.IndexOf('+');
                if (plus > 0)
                {
                    string ownerPrefix = memberName.Substring(0, plus);
                    string shortField = memberName.Substring(plus + 1);
                    for (int i = 0; i < fields.Count; i++)
                    {
                        var f = fields[i];
                        if (!string.Equals(f.Name, shortField, StringComparison.Ordinal))
                            continue;
                        var decl = f.DeclaringType;
                        if (decl != null
                            && (string.Equals(decl.Name, ownerPrefix, StringComparison.Ordinal)
                                || string.Equals(decl.FullName, ownerPrefix, StringComparison.Ordinal)))
                        {
                            return f;
                        }
                    }
                    // Fallback: match unqualified short field name from base class.
                    for (int i = fields.Count - 1; i >= 0; i--)
                    {
                        if (string.Equals(fields[i].Name, shortField, StringComparison.Ordinal))
                            return fields[i];
                    }
                    return null;
                }

                for (int i = 0; i < fields.Count; i++)
                {
                    if (string.Equals(fields[i].Name, memberName, StringComparison.Ordinal))
                        return fields[i];
                }
                return null;
            }

            static object ConvertValue(object val, Type targetType)
            {
                if (val == null || targetType == null || targetType == typeof(object))
                    return val;
                if (targetType.IsInstanceOfType(val))
                    return val;

                Type nonNullTarget = Nullable.GetUnderlyingType(targetType) ?? targetType;
                if (nonNullTarget.IsInstanceOfType(val))
                    return val;
                if (nonNullTarget.IsEnum)
                    return Enum.ToObject(nonNullTarget, val);

                try
                {
                    return Convert.ChangeType(val, nonNullTarget, CultureInfo.InvariantCulture);
                }
                catch
                {
                    return val;
                }
            }

            Type ResolveType(string libraryName, string typeName)
            {
                if (string.IsNullOrEmpty(typeName))
                    return null;

                string cacheKey = (libraryName ?? "") + "|" + typeName;
                if (_typeCache.TryGetValue(cacheKey, out var cached))
                    return cached;

                Type resolved = null;
                if (_binder != null)
                {
                    try
                    {
                        resolved = _binder.BindToType(libraryName ?? "mscorlib, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089", typeName);
                    }
                    catch
                    {
                        resolved = null;
                    }
                }

                if (resolved == null)
                {
                    string normalizedType = NormalizeCoreLibAssemblyQualifiers(typeName);
                    string simpleLib = ExtractSimpleAssemblyName(libraryName);
                    if (string.IsNullOrEmpty(simpleLib) || IsCoreLibAlias(simpleLib))
                    {
                        resolved = Type.GetType(normalizedType + ", System.Private.CoreLib", throwOnError: false)
                            ?? Type.GetType(normalizedType, throwOnError: false);
                    }
                    else
                    {
                        resolved = Type.GetType(normalizedType + ", " + simpleLib, throwOnError: false)
                            ?? MonoBinaryFormatter.ResolveType(simpleLib, normalizedType, callerAlc: null, isSimpleAssembly: true);
                    }

                    if (resolved == null)
                        resolved = ResolveAcrossLoadedAssemblies(simpleLib, normalizedType);
                }

                _typeCache[cacheKey] = resolved;
                return resolved;
            }

            static Type ResolveAcrossLoadedAssemblies(string simpleLib, string normalizedType)
            {
                var assemblies = AppDomain.CurrentDomain.GetAssemblies();
                if (!string.IsNullOrEmpty(simpleLib))
                {
                    for (int i = 0; i < assemblies.Length; i++)
                    {
                        var asm = assemblies[i];
                        if (string.Equals(asm.GetName().Name, simpleLib, StringComparison.OrdinalIgnoreCase))
                        {
                            var t = asm.GetType(normalizedType, throwOnError: false);
                            if (t != null) return t;
                        }
                    }
                }

                for (int i = 0; i < assemblies.Length; i++)
                {
                    var t = assemblies[i].GetType(normalizedType, throwOnError: false);
                    if (t != null) return t;
                }
                return null;
            }

            static bool IsCoreLibAlias(string simpleName)
            {
                return string.Equals(simpleName, "mscorlib", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(simpleName, "System.Private.CoreLib", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(simpleName, "netstandard", StringComparison.OrdinalIgnoreCase);
            }

            static string ExtractSimpleAssemblyName(string assemblyName)
            {
                if (string.IsNullOrWhiteSpace(assemblyName))
                    return null;
                int comma = assemblyName.IndexOf(',');
                string name = (comma >= 0 ? assemblyName.Substring(0, comma) : assemblyName).Trim();
                if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    name = name.Substring(0, name.Length - 4);
                return name;
            }

            /// <summary>
            /// Rewrites Mono/Framework assembly-qualified generic arguments (e.g.
            /// <c>[[System.String, mscorlib, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089]]</c>
            /// and <c>[[Foo, Bar, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null]]</c>) into
            /// simple CoreLib/assembly names that <c>Type.GetType</c> resolves directly under .NET 10 NativeAOT.
            /// </summary>
            internal static string NormalizeCoreLibAssemblyQualifiers(string typeName)
            {
                if (string.IsNullOrEmpty(typeName) || typeName.IndexOf('[') < 0)
                    return typeName;

                var sb = new StringBuilder(typeName.Length);
                int i = 0;
                int len = typeName.Length;
                while (i < len)
                {
                    if (typeName[i] == '[' && i + 1 < len && typeName[i + 1] == '[')
                    {
                        sb.Append("[[");
                        i += 2;
                        i = NormalizeGenericArgList(typeName, i, sb);
                    }
                    else
                    {
                        sb.Append(typeName[i++]);
                    }
                }
                return sb.ToString();
            }

            static int NormalizeGenericArgList(string s, int i, StringBuilder sb)
            {
                int len = s.Length;
                while (i < len)
                {
                    // Parse one assembly-qualified generic argument until matching ']'
                    int argStart = i;
                    int bracketDepth = 0;
                    int commaIdx = -1;
                    while (i < len)
                    {
                        char c = s[i];
                        if (c == '[')
                        {
                            bracketDepth++;
                        }
                        else if (c == ']')
                        {
                            if (bracketDepth == 0)
                                break;
                            bracketDepth--;
                        }
                        else if (c == ',' && bracketDepth == 0 && commaIdx < 0)
                        {
                            commaIdx = i;
                        }
                        i++;
                    }

                    if (commaIdx > argStart)
                    {
                        string innerType = NormalizeCoreLibAssemblyQualifiers(s.Substring(argStart, commaIdx - argStart).Trim());
                        string asmQual = s.Substring(commaIdx + 1, i - commaIdx - 1).Trim();
                        string simpleAsm = ExtractSimpleAssemblyName(asmQual);
                        if (string.IsNullOrEmpty(simpleAsm) || IsCoreLibAlias(simpleAsm))
                            simpleAsm = "System.Private.CoreLib";
                        sb.Append(innerType);
                        sb.Append(", ");
                        sb.Append(simpleAsm);
                    }
                    else
                    {
                        sb.Append(NormalizeCoreLibAssemblyQualifiers(s.Substring(argStart, i - argStart).Trim()));
                    }

                    if (i < len && s[i] == ']')
                    {
                        sb.Append(']');
                        i++;
                    }

                    if (i < len && s[i] == ',')
                    {
                        sb.Append(',');
                        i++;
                        while (i < len && s[i] == ' ') i++;
                        if (i < len && s[i] == '[')
                        {
                            sb.Append('[');
                            i++;
                            continue;
                        }
                    }

                    if (i < len && s[i] == ']')
                    {
                        sb.Append(']');
                        i++;
                        break;
                    }
                }
                return i;
            }

            static Type PrimitiveByteToType(byte prim)
            {
                switch (prim)
                {
                    case PrimBoolean: return typeof(bool);
                    case PrimByte: return typeof(byte);
                    case PrimChar: return typeof(char);
                    case PrimDecimal: return typeof(decimal);
                    case PrimDouble: return typeof(double);
                    case PrimInt16: return typeof(short);
                    case PrimInt32: return typeof(int);
                    case PrimInt64: return typeof(long);
                    case PrimSByte: return typeof(sbyte);
                    case PrimSingle: return typeof(float);
                    case PrimTimeSpan: return typeof(TimeSpan);
                    case PrimDateTime: return typeof(DateTime);
                    case PrimUInt16: return typeof(ushort);
                    case PrimUInt32: return typeof(uint);
                    case PrimUInt64: return typeof(ulong);
                    case PrimString: return typeof(string);
                    default: return typeof(object);
                }
            }

            static Type PrimitiveByteToArrayType(byte prim)
            {
                switch (prim)
                {
                    case PrimBoolean: return typeof(bool[]);
                    case PrimByte: return typeof(byte[]);
                    case PrimChar: return typeof(char[]);
                    case PrimDecimal: return typeof(decimal[]);
                    case PrimDouble: return typeof(double[]);
                    case PrimInt16: return typeof(short[]);
                    case PrimInt32: return typeof(int[]);
                    case PrimInt64: return typeof(long[]);
                    case PrimSByte: return typeof(sbyte[]);
                    case PrimSingle: return typeof(float[]);
                    case PrimTimeSpan: return typeof(TimeSpan[]);
                    case PrimDateTime: return typeof(DateTime[]);
                    case PrimUInt16: return typeof(ushort[]);
                    case PrimUInt32: return typeof(uint[]);
                    case PrimUInt64: return typeof(ulong[]);
                    case PrimString: return typeof(string[]);
                    default: return typeof(object[]);
                }
            }
        }

        // ------------------------------------------------------------------
        // Serializer (writes standard MS-NRBF records)
        // ------------------------------------------------------------------

        sealed class RefEqualityComparer : IEqualityComparer<object>
        {
            public static readonly RefEqualityComparer Instance = new RefEqualityComparer();
            public new bool Equals(object x, object y) => ReferenceEquals(x, y);
            public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
        }

        sealed class NrbfWriter
        {
            readonly BinaryWriter _bw;
            readonly SerializationBinder _binder;
            readonly Dictionary<object, int> _objectIds = new Dictionary<object, int>(RefEqualityComparer.Instance);
            readonly Dictionary<string, int> _libraryIds = new Dictionary<string, int>(StringComparer.Ordinal);
            readonly Queue<(int Id, object Obj)> _queue = new Queue<(int, object)>();
            int _nextId = 1;

            public NrbfWriter(Stream stream, SerializationBinder binder)
            {
                _bw = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
                _binder = binder;
            }

            public void WriteAll(object root)
            {
                // SerializedStreamHeader
                _bw.Write(RecSerializedStreamHeader);
                int rootId = EnqueueObject(root);
                _bw.Write(rootId);
                _bw.Write(-1); // headerId
                _bw.Write(1);  // majorVersion
                _bw.Write(0);  // minorVersion

                while (_queue.Count > 0)
                {
                    var (id, obj) = _queue.Dequeue();
                    WriteQueuedObject(id, obj);
                }

                _bw.Write(RecMessageEnd);
                _bw.Flush();
            }

            int EnqueueObject(object obj)
            {
                if (obj is string || !obj.GetType().IsValueType)
                {
                    if (_objectIds.TryGetValue(obj, out int existing))
                        return existing;
                    int id = _nextId++;
                    _objectIds[obj] = id;
                    _queue.Enqueue((id, obj));
                    return id;
                }
                else
                {
                    int id = _nextId++;
                    _queue.Enqueue((id, obj));
                    return id;
                }
            }

            const string SystemCoreAssemblyName =
                "System.Core, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089";

            int EnsureLibrary(Assembly asm) => EnsureLibraryByName(asm.GetName().FullName);

            int EnsureLibraryByName(string fullName)
            {
                if (_libraryIds.TryGetValue(fullName, out int id))
                    return id;
                id = _nextId++;
                _libraryIds[fullName] = id;
                _bw.Write(RecBinaryLibrary);
                _bw.Write(id);
                _bw.Write(fullName);
                return id;
            }

            static bool IsCoreLib(Assembly asm)
            {
                string name = asm.GetName().Name;
                return string.Equals(name, "System.Private.CoreLib", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "mscorlib", StringComparison.OrdinalIgnoreCase);
            }

            void WriteQueuedObject(int id, object obj)
            {
                if (obj is string s)
                {
                    _bw.Write(RecBinaryObjectString);
                    _bw.Write(id);
                    _bw.Write(s);
                    return;
                }

                Type type = obj.GetType();
                if (TryGetPrimitiveCode(type, out byte primCode))
                {
                    _bw.Write(RecMemberPrimitiveTyped);
                    _bw.Write(primCode);
                    WritePrimitive(primCode, obj);
                    return;
                }

                if (obj is Array arr)
                {
                    WriteArray(id, arr);
                    return;
                }

                if (type.IsEnum)
                {
                    WriteEnumRecord(id, type, obj);
                    return;
                }

                if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
                {
                    WriteListRecord(id, type, (IList)obj);
                    return;
                }

                if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Dictionary<,>))
                {
                    WriteDictionaryRecord(id, type, (IDictionary)obj);
                    return;
                }

                if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(HashSet<>))
                {
                    WriteHashSetRecord(id, type, (IEnumerable)obj);
                    return;
                }

                if (type == typeof(Guid))
                {
                    WriteGuidRecord(id, (Guid)obj);
                    return;
                }

                if (type == typeof(Version))
                {
                    WriteVersionRecord(id, (Version)obj);
                    return;
                }

                WriteClassRecord(id, type, obj);
            }

            void WriteVersionRecord(int id, Version version)
            {
                _bw.Write(RecSystemClassWithMembersAndTypes);
                _bw.Write(id);
                _bw.Write("System.Version");
                _bw.Write(4);
                _bw.Write("_Major");
                _bw.Write("_Minor");
                _bw.Write("_Build");
                _bw.Write("_Revision");
                for (int i = 0; i < 4; i++) _bw.Write(BinTypePrimitive);
                for (int i = 0; i < 4; i++) _bw.Write(PrimInt32);
                _bw.Write(version.Major);
                _bw.Write(version.Minor);
                _bw.Write(version.Build);
                _bw.Write(version.Revision);
            }

            void WriteGuidRecord(int id, Guid guid)
            {
                byte[] b = guid.ToByteArray();
                int a = BitConverter.ToInt32(b, 0);
                short s1 = BitConverter.ToInt16(b, 4);
                short s2 = BitConverter.ToInt16(b, 6);
                _bw.Write(RecSystemClassWithMembersAndTypes);
                _bw.Write(id);
                _bw.Write("System.Guid");
                _bw.Write(11);
                _bw.Write("_a"); _bw.Write("_b"); _bw.Write("_c");
                _bw.Write("_d"); _bw.Write("_e"); _bw.Write("_f"); _bw.Write("_g");
                _bw.Write("_h"); _bw.Write("_i"); _bw.Write("_j"); _bw.Write("_k");
                for (int i = 0; i < 11; i++) _bw.Write(BinTypePrimitive);
                _bw.Write(PrimInt32); _bw.Write(PrimInt16); _bw.Write(PrimInt16);
                for (int i = 0; i < 8; i++) _bw.Write(PrimByte);
                _bw.Write(a); _bw.Write(s1); _bw.Write(s2);
                for (int i = 8; i < 16; i++) _bw.Write(b[i]);
            }

            void WriteEnumRecord(int id, Type enumType, object val)
            {
                Type underlying = Enum.GetUnderlyingType(enumType);
                TryGetPrimitiveCode(underlying, out byte primCode);
                bool isSys = IsCoreLib(enumType.Assembly);
                int libId = isSys ? 0 : EnsureLibrary(enumType.Assembly);

                _bw.Write(isSys ? RecSystemClassWithMembersAndTypes : RecClassWithMembersAndTypes);
                _bw.Write(id);
                _bw.Write(FormatTypeName(enumType));
                _bw.Write(1);
                _bw.Write("value__");
                _bw.Write(BinTypePrimitive);
                _bw.Write(primCode);
                if (!isSys)
                    _bw.Write(libId);
                WritePrimitive(primCode, Convert.ChangeType(val, underlying, CultureInfo.InvariantCulture));
            }

            void ComputeArrayMemberTypeSpec(Type elemType, out byte itemsBinType, out object itemsAddInfo)
            {
                if (TryGetPrimitiveCode(elemType, out byte elemPrim))
                {
                    itemsBinType = BinTypePrimitiveArray;
                    itemsAddInfo = elemPrim;
                }
                else if (elemType == typeof(string))
                {
                    itemsBinType = BinTypeStringArray;
                    itemsAddInfo = null;
                }
                else if (elemType == typeof(object))
                {
                    itemsBinType = BinTypeObjectArray;
                    itemsAddInfo = null;
                }
                else if (IsCoreLib(elemType.Assembly))
                {
                    itemsBinType = BinTypeSystemClass;
                    itemsAddInfo = FormatTypeName(elemType) + "[]";
                }
                else
                {
                    itemsBinType = BinTypeClass;
                    itemsAddInfo = new ClassTypeInfo
                    {
                        TypeName = FormatTypeName(elemType) + "[]",
                        LibraryId = EnsureLibrary(elemType.Assembly),
                    };
                }
            }

            void WriteListRecord(int id, Type listType, IList list)
            {
                Type elemType = listType.GetGenericArguments()[0];
                int count = list.Count;

                ComputeArrayMemberTypeSpec(elemType, out byte itemsBinType, out object itemsAddInfo);

                int itemsId = _nextId++;
                _queue.Enqueue((itemsId, new ListItemsArrayPayload(elemType, list)));

                _bw.Write(RecSystemClassWithMembersAndTypes);
                _bw.Write(id);
                _bw.Write(FormatTypeName(listType));
                _bw.Write(3);
                _bw.Write("_items");
                _bw.Write("_size");
                _bw.Write("_version");

                _bw.Write(itemsBinType);
                _bw.Write(BinTypePrimitive);
                _bw.Write(BinTypePrimitive);
                WriteAdditionalTypeInfo(itemsBinType, itemsAddInfo);
                _bw.Write(PrimInt32);
                _bw.Write(PrimInt32);

                _bw.Write(RecMemberReference);
                _bw.Write(itemsId);
                _bw.Write(count);
                _bw.Write(0);
            }

            void WriteHashSetRecord(int id, Type setType, IEnumerable set)
            {
                Type elemType = setType.GetGenericArguments()[0];
                var items = new List<object>();
                foreach (object elem in set)
                    items.Add(elem);
                int count = items.Count;

                // HashSet<T> carries [TypeForwardedFrom("System.Core, ...")] so CoreCLR's
                // BinaryFormatter expects a ClassWithMembersAndTypes record in System.Core
                // rather than a SystemClass (mscorlib) record.
                int libId = EnsureLibraryByName(SystemCoreAssemblyName);
                ComputeArrayMemberTypeSpec(elemType, out byte elemsBinType, out object elemsAddInfo);

                bool isEquatable = ImplementsIEquatable(elemType);
                string comparerTypeName = (isEquatable
                    ? "System.Collections.Generic.GenericEqualityComparer`1[["
                    : "System.Collections.Generic.ObjectEqualityComparer`1[[")
                    + FormatAssemblyQualifiedArg(elemType) + "]]";
                int comparerId = _nextId++;
                int elemsArrId = count > 0 ? _nextId++ : 0;

                _bw.Write(RecClassWithMembersAndTypes);
                _bw.Write(id);
                _bw.Write(FormatTypeName(setType));
                _bw.Write(4);
                _bw.Write("Version");
                _bw.Write("Comparer");
                _bw.Write("Capacity");
                _bw.Write("Elements");

                _bw.Write(BinTypePrimitive);
                _bw.Write(BinTypeSystemClass);
                _bw.Write(BinTypePrimitive);
                _bw.Write(elemsBinType);

                _bw.Write(PrimInt32);
                _bw.Write($"System.Collections.Generic.IEqualityComparer`1[[{FormatAssemblyQualifiedArg(elemType)}]]");
                _bw.Write(PrimInt32);
                WriteAdditionalTypeInfo(elemsBinType, elemsAddInfo);
                _bw.Write(libId);

                _bw.Write(0); // Version
                _bw.Write(RecSystemClassWithMembersAndTypes);
                _bw.Write(comparerId);
                _bw.Write(comparerTypeName);
                _bw.Write(0); // 0 members
                _bw.Write(count); // Capacity
                if (count == 0)
                {
                    _bw.Write(RecObjectNull);
                }
                else
                {
                    _bw.Write(RecMemberReference);
                    _bw.Write(elemsArrId);
                    _queue.Enqueue((elemsArrId, new ListItemsArrayPayload(elemType, items)));
                }
            }

            sealed class ListItemsArrayPayload
            {
                public readonly Type ElemType;
                public readonly IList List;
                public ListItemsArrayPayload(Type elemType, IList list)
                {
                    ElemType = elemType;
                    List = list;
                }
            }

            void WriteListItemsArray(int arrId, ListItemsArrayPayload payload)
            {
                int count = payload.List.Count;
                Type elemType = payload.ElemType;
                if (TryGetPrimitiveCode(elemType, out byte primCode))
                {
                    _bw.Write(RecArraySinglePrimitive);
                    _bw.Write(arrId);
                    _bw.Write(count);
                    _bw.Write(primCode);
                    for (int i = 0; i < count; i++)
                        WritePrimitive(primCode, payload.List[i]);
                }
                else if (elemType == typeof(string))
                {
                    _bw.Write(RecArraySingleString);
                    _bw.Write(arrId);
                    _bw.Write(count);
                    for (int i = 0; i < count; i++)
                        WriteMemberValue(BinTypeString, null, payload.List[i]);
                }
                else if (elemType == typeof(object))
                {
                    _bw.Write(RecArraySingleObject);
                    _bw.Write(arrId);
                    _bw.Write(count);
                    for (int i = 0; i < count; i++)
                        WriteMemberValue(BinTypeObject, null, payload.List[i]);
                }
                else
                {
                    WriteMemberTypeSpec(elemType, out byte elemBinType, out object elemAddInfo);
                    _bw.Write(RecBinaryArray);
                    _bw.Write(arrId);
                    _bw.Write(ArrSingle);
                    _bw.Write(1);
                    _bw.Write(count);
                    _bw.Write(elemBinType);
                    WriteAdditionalTypeInfo(elemBinType, elemAddInfo);
                    for (int i = 0; i < count; i++)
                        WriteMemberValue(elemBinType, elemAddInfo, payload.List[i]);
                }
            }

            void WriteDictionaryRecord(int id, Type dictType, IDictionary dict)
            {
                Type[] genArgs = dictType.GetGenericArguments();
                Type keyType = genArgs[0];
                Type valType = genArgs[1];

                int count = dict.Count;
                var entries = new List<(object Key, object Val)>(count);
                foreach (DictionaryEntry de in dict)
                    entries.Add((de.Key, de.Value));

                string kvpTypeName = $"System.Collections.Generic.KeyValuePair`2[[{FormatAssemblyQualifiedArg(keyType)}],[{FormatAssemblyQualifiedArg(valType)}]]";
                bool isEquatable = ImplementsIEquatable(keyType);
                string comparerTypeName = (isEquatable
                    ? "System.Collections.Generic.GenericEqualityComparer`1[["
                    : "System.Collections.Generic.ObjectEqualityComparer`1[[")
                    + FormatAssemblyQualifiedArg(keyType) + "]]";
                int comparerId = _nextId++;
                int kvpArrId = count > 0 ? _nextId++ : 0;

                _bw.Write(RecSystemClassWithMembersAndTypes);
                _bw.Write(id);
                _bw.Write(FormatTypeName(dictType));
                _bw.Write(4);
                _bw.Write("Version");
                _bw.Write("Comparer");
                _bw.Write("HashSize");
                _bw.Write("KeyValuePairs");

                _bw.Write(BinTypePrimitive);
                _bw.Write(BinTypeSystemClass);
                _bw.Write(BinTypePrimitive);
                _bw.Write(BinTypeSystemClass);

                _bw.Write(PrimInt32);
                _bw.Write($"System.Collections.Generic.IEqualityComparer`1[[{FormatAssemblyQualifiedArg(keyType)}]]");
                _bw.Write(PrimInt32);
                _bw.Write(kvpTypeName + "[]");

                _bw.Write(0); // Version
                _bw.Write(RecSystemClassWithMembersAndTypes);
                _bw.Write(comparerId);
                _bw.Write(comparerTypeName);
                _bw.Write(0); // 0 members
                _bw.Write(count); // HashSize
                if (count == 0)
                {
                    _bw.Write(RecObjectNull);
                }
                else
                {
                    _bw.Write(RecMemberReference);
                    _bw.Write(kvpArrId);

                    // Emit the KeyValuePairs array inline-queued via a synthetic wrapper.
                    _queue.Enqueue((kvpArrId, new DictionaryKvpArrayPayload(keyType, valType, entries)));
                }
            }

            sealed class DictionaryKvpArrayPayload
            {
                public readonly Type KeyType;
                public readonly Type ValType;
                public readonly List<(object Key, object Val)> Entries;
                public DictionaryKvpArrayPayload(Type keyType, Type valType, List<(object, object)> entries)
                {
                    KeyType = keyType;
                    ValType = valType;
                    Entries = entries;
                }
            }

            void WriteDictionaryKvpArray(int arrId, DictionaryKvpArrayPayload payload)
            {
                string kvpTypeName = $"System.Collections.Generic.KeyValuePair`2[[{FormatAssemblyQualifiedArg(payload.KeyType)}],[{FormatAssemblyQualifiedArg(payload.ValType)}]]";
                WriteMemberTypeSpec(payload.KeyType, out byte keyBinType, out object keyAddInfo);
                WriteMemberTypeSpec(payload.ValType, out byte valBinType, out object valAddInfo);

                _bw.Write(RecBinaryArray);
                _bw.Write(arrId);
                _bw.Write(ArrSingle);
                _bw.Write(1);
                _bw.Write(payload.Entries.Count);
                _bw.Write(BinTypeSystemClass);
                _bw.Write(kvpTypeName);

                int schemaId = 0;
                for (int i = 0; i < payload.Entries.Count; i++)
                {
                    int entryObjId = -(_nextId++);
                    if (i == 0)
                    {
                        schemaId = entryObjId;
                        _bw.Write(RecSystemClassWithMembersAndTypes);
                        _bw.Write(entryObjId);
                        _bw.Write(kvpTypeName);
                        _bw.Write(2);
                        _bw.Write("key");
                        _bw.Write("value");
                        _bw.Write(keyBinType);
                        _bw.Write(valBinType);
                        WriteAdditionalTypeInfo(keyBinType, keyAddInfo);
                        WriteAdditionalTypeInfo(valBinType, valAddInfo);
                    }
                    else
                    {
                        _bw.Write(RecClassWithId);
                        _bw.Write(entryObjId);
                        _bw.Write(schemaId);
                    }

                    WriteMemberValue(keyBinType, keyAddInfo, payload.Entries[i].Key);
                    WriteMemberValue(valBinType, valAddInfo, payload.Entries[i].Val);
                }
            }

            void WriteClassRecord(int id, Type type, object obj)
            {
                if (obj is ListItemsArrayPayload listPayload)
                {
                    WriteListItemsArray(id, listPayload);
                    return;
                }
                if (obj is DictionaryKvpArrayPayload kvpPayload)
                {
                    WriteDictionaryKvpArray(id, kvpPayload);
                    return;
                }

                var fields = CollectSerializableFields(type);
                bool isSys = IsCoreLib(type.Assembly);
                int libId = isSys ? 0 : EnsureLibrary(type.Assembly);

                var fieldBinTypes = new byte[fields.Count];
                var fieldAddInfos = new object[fields.Count];
                for (int i = 0; i < fields.Count; i++)
                    WriteMemberTypeSpec(fields[i].Field.FieldType, out fieldBinTypes[i], out fieldAddInfos[i]);

                _bw.Write(isSys ? RecSystemClassWithMembersAndTypes : RecClassWithMembersAndTypes);
                _bw.Write(id);
                _bw.Write(FormatTypeName(type));
                _bw.Write(fields.Count);
                for (int i = 0; i < fields.Count; i++)
                    _bw.Write(fields[i].Name);
                for (int i = 0; i < fields.Count; i++)
                    _bw.Write(fieldBinTypes[i]);
                for (int i = 0; i < fields.Count; i++)
                    WriteAdditionalTypeInfo(fieldBinTypes[i], fieldAddInfos[i]);
                if (!isSys)
                    _bw.Write(libId);

                for (int i = 0; i < fields.Count; i++)
                {
                    object val = fields[i].Field.GetValue(obj);
                    WriteMemberValue(fieldBinTypes[i], fieldAddInfos[i], val);
                }
            }

            void WriteArray(int id, Array arr)
            {
                Type elemType = arr.GetType().GetElementType() ?? typeof(object);
                int rank = arr.Rank;

                if (rank == 1 && arr.GetLowerBound(0) == 0)
                {
                    if (TryGetPrimitiveCode(elemType, out byte primCode))
                    {
                        _bw.Write(RecArraySinglePrimitive);
                        _bw.Write(id);
                        _bw.Write(arr.Length);
                        _bw.Write(primCode);
                        for (int i = 0; i < arr.Length; i++)
                            WritePrimitive(primCode, arr.GetValue(i));
                        return;
                    }
                    if (elemType == typeof(string))
                    {
                        _bw.Write(RecArraySingleString);
                        _bw.Write(id);
                        _bw.Write(arr.Length);
                        for (int i = 0; i < arr.Length; i++)
                            WriteMemberValue(BinTypeString, null, arr.GetValue(i));
                        return;
                    }
                    if (elemType == typeof(object))
                    {
                        _bw.Write(RecArraySingleObject);
                        _bw.Write(id);
                        _bw.Write(arr.Length);
                        for (int i = 0; i < arr.Length; i++)
                            WriteMemberValue(BinTypeObject, null, arr.GetValue(i));
                        return;
                    }
                }

                WriteMemberTypeSpec(elemType, out byte elemBinType, out object elemAddInfo);
                bool hasLowerBounds = false;
                for (int d = 0; d < rank; d++)
                    if (arr.GetLowerBound(d) != 0) hasLowerBounds = true;

                byte arrType = rank == 1
                    ? (elemType.IsArray
                        ? (hasLowerBounds ? ArrJaggedOffset : ArrJagged)
                        : (hasLowerBounds ? ArrSingleOffset : ArrSingle))
                    : (hasLowerBounds ? ArrRectangularOffset : ArrRectangular);

                _bw.Write(RecBinaryArray);
                _bw.Write(id);
                _bw.Write(arrType);
                _bw.Write(rank);
                for (int d = 0; d < rank; d++)
                    _bw.Write(arr.GetLength(d));
                if (hasLowerBounds)
                {
                    for (int d = 0; d < rank; d++)
                        _bw.Write(arr.GetLowerBound(d));
                }
                _bw.Write(elemBinType);
                WriteAdditionalTypeInfo(elemBinType, elemAddInfo);

                if (rank == 1 && !hasLowerBounds)
                {
                    for (int i = 0; i < arr.Length; i++)
                        WriteMemberValue(elemBinType, elemAddInfo, arr.GetValue(i));
                }
                else
                {
                    var indices = new int[rank];
                    int total = arr.Length;
                    for (int flat = 0; flat < total; flat++)
                    {
                        int rem = flat;
                        for (int d = rank - 1; d >= 0; d--)
                        {
                            int len = arr.GetLength(d);
                            indices[d] = (rem % len) + arr.GetLowerBound(d);
                            rem /= len;
                        }
                        WriteMemberValue(elemBinType, elemAddInfo, arr.GetValue(indices));
                    }
                }
            }

            void WriteMemberTypeSpec(Type t, out byte binType, out object addInfo)
            {
                if (TryGetPrimitiveCode(t, out byte prim))
                {
                    binType = BinTypePrimitive;
                    addInfo = prim;
                    return;
                }
                if (t == typeof(string))
                {
                    binType = BinTypeString;
                    addInfo = null;
                    return;
                }
                if (t == typeof(object))
                {
                    binType = BinTypeObject;
                    addInfo = null;
                    return;
                }
                if (t.IsArray && t.GetArrayRank() == 1)
                {
                    Type elem = t.GetElementType();
                    if (elem == typeof(object))
                    {
                        binType = BinTypeObjectArray;
                        addInfo = null;
                        return;
                    }
                    if (elem == typeof(string))
                    {
                        binType = BinTypeStringArray;
                        addInfo = null;
                        return;
                    }
                    if (elem != null && TryGetPrimitiveCode(elem, out byte arrPrim))
                    {
                        binType = BinTypePrimitiveArray;
                        addInfo = arrPrim;
                        return;
                    }
                }

                if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(HashSet<>))
                {
                    binType = BinTypeClass;
                    addInfo = new ClassTypeInfo
                    {
                        TypeName = FormatTypeName(t),
                        LibraryId = EnsureLibraryByName(SystemCoreAssemblyName),
                    };
                }
                else if (IsCoreLib(t.Assembly))
                {
                    binType = BinTypeSystemClass;
                    addInfo = FormatTypeName(t);
                }
                else
                {
                    binType = BinTypeClass;
                    addInfo = new ClassTypeInfo
                    {
                        TypeName = FormatTypeName(t),
                        LibraryId = EnsureLibrary(t.Assembly),
                    };
                }
            }

            void WriteAdditionalTypeInfo(byte binType, object addInfo)
            {
                switch (binType)
                {
                    case BinTypePrimitive:
                    case BinTypePrimitiveArray:
                        _bw.Write((byte)addInfo);
                        break;
                    case BinTypeSystemClass:
                        _bw.Write((string)addInfo);
                        break;
                    case BinTypeClass:
                    {
                        var info = (ClassTypeInfo)addInfo;
                        _bw.Write(info.TypeName);
                        _bw.Write(info.LibraryId);
                        break;
                    }
                }
            }

            void WriteMemberValue(byte binType, object addInfo, object val)
            {
                if (binType == BinTypePrimitive)
                {
                    WritePrimitive((byte)addInfo, val);
                    return;
                }
                if (val == null)
                {
                    _bw.Write(RecObjectNull);
                    return;
                }
                Type valType = val.GetType();
                if (TryGetPrimitiveCode(valType, out byte boxedPrim))
                {
                    _bw.Write(RecMemberPrimitiveTyped);
                    _bw.Write(boxedPrim);
                    WritePrimitive(boxedPrim, val);
                    return;
                }
                if (val is string s)
                {
                    int strId = EnqueueOrGetStringId(s, out bool isNew);
                    if (isNew)
                    {
                        _bw.Write(RecBinaryObjectString);
                        _bw.Write(strId);
                        _bw.Write(s);
                    }
                    else
                    {
                        _bw.Write(RecMemberReference);
                        _bw.Write(strId);
                    }
                    return;
                }
                if (valType.IsValueType)
                {
                    int inlineId = -(_nextId++);
                    if (valType == typeof(Guid))
                        WriteGuidRecord(inlineId, (Guid)val);
                    else if (valType.IsEnum)
                        WriteEnumRecord(inlineId, valType, val);
                    else
                        WriteClassRecord(inlineId, valType, val);
                    return;
                }

                int refId = EnqueueObject(val);
                _bw.Write(RecMemberReference);
                _bw.Write(refId);
            }

            int EnqueueOrGetStringId(string s, out bool isNew)
            {
                if (_objectIds.TryGetValue(s, out int existing))
                {
                    isNew = false;
                    return existing;
                }
                int id = _nextId++;
                _objectIds[s] = id;
                isNew = true;
                return id;
            }

            static bool ImplementsIEquatable(Type keyType)
            {
                if (keyType == typeof(string) || keyType.IsPrimitive
                    || keyType == typeof(Guid) || keyType == typeof(DateTime)
                    || keyType == typeof(TimeSpan) || keyType == typeof(decimal))
                    return true;
                var ifaces = keyType.GetInterfaces();
                for (int i = 0; i < ifaces.Length; i++)
                {
                    var iface = ifaces[i];
                    if (iface.IsGenericType
                        && iface.GetGenericTypeDefinition() == typeof(IEquatable<>)
                        && iface.GetGenericArguments()[0] == keyType)
                        return true;
                }
                return false;
            }

            static List<(string Name, FieldInfo Field)> CollectSerializableFields(Type type)
            {
                var result = new List<(string, FieldInfo)>();
                var seenNames = new HashSet<string>(StringComparer.Ordinal);
                for (Type cur = type; cur != null && cur != typeof(object); cur = cur.BaseType)
                {
                    var declared = cur.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                    for (int i = 0; i < declared.Length; i++)
                    {
                        var f = declared[i];
                        if ((f.Attributes & FieldAttributes.NotSerialized) != 0)
                            continue;
                        bool prefix = cur != type && (f.IsPrivate || seenNames.Contains(f.Name));
                        seenNames.Add(f.Name);
                        string name = prefix ? cur.Name + "+" + f.Name : f.Name;
                        result.Add((name, f));
                    }
                }
                return result;
            }

            string FormatTypeName(Type t)
            {
                if (_binder != null)
                {
                    _binder.BindToName(t, out _, out string boundType);
                    if (!string.IsNullOrEmpty(boundType))
                        return boundType;
                }
                return t.FullName ?? t.Name;
            }

            static string FormatAssemblyQualifiedArg(Type t)
            {
                return (t.FullName ?? t.Name) + ", " + t.Assembly.GetName().FullName;
            }

            static bool TryGetPrimitiveCode(Type t, out byte code)
            {
                if (t == typeof(bool)) { code = PrimBoolean; return true; }
                if (t == typeof(byte)) { code = PrimByte; return true; }
                if (t == typeof(char)) { code = PrimChar; return true; }
                if (t == typeof(decimal)) { code = PrimDecimal; return true; }
                if (t == typeof(double)) { code = PrimDouble; return true; }
                if (t == typeof(short)) { code = PrimInt16; return true; }
                if (t == typeof(int)) { code = PrimInt32; return true; }
                if (t == typeof(long)) { code = PrimInt64; return true; }
                if (t == typeof(sbyte)) { code = PrimSByte; return true; }
                if (t == typeof(float)) { code = PrimSingle; return true; }
                if (t == typeof(TimeSpan)) { code = PrimTimeSpan; return true; }
                if (t == typeof(DateTime)) { code = PrimDateTime; return true; }
                if (t == typeof(ushort)) { code = PrimUInt16; return true; }
                if (t == typeof(uint)) { code = PrimUInt32; return true; }
                if (t == typeof(ulong)) { code = PrimUInt64; return true; }
                code = 0;
                return false;
            }

            void WritePrimitive(byte primCode, object val)
            {
                switch (primCode)
                {
                    case PrimBoolean: _bw.Write((bool)val); break;
                    case PrimByte: _bw.Write((byte)val); break;
                    case PrimChar: _bw.Write((char)val); break;
                    case PrimDecimal: _bw.Write(((decimal)val).ToString(CultureInfo.InvariantCulture)); break;
                    case PrimDouble: _bw.Write((double)val); break;
                    case PrimInt16: _bw.Write((short)val); break;
                    case PrimInt32: _bw.Write((int)val); break;
                    case PrimInt64: _bw.Write((long)val); break;
                    case PrimSByte: _bw.Write((sbyte)val); break;
                    case PrimSingle: _bw.Write((float)val); break;
                    case PrimTimeSpan: _bw.Write(((TimeSpan)val).Ticks); break;
                    case PrimDateTime: _bw.Write(((DateTime)val).ToBinary()); break;
                    case PrimUInt16: _bw.Write((ushort)val); break;
                    case PrimUInt32: _bw.Write((uint)val); break;
                    case PrimUInt64: _bw.Write((ulong)val); break;
                    default:
                        throw new SerializationException($"Unsupported NRBF primitive write type: {primCode}");
                }
            }
        }
    }
}

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Hst.Core;

namespace Hst.Imager.Core.FileSystems.Ntfs;

public static class NtfsAttributeType
{
    public const uint StandardInformation = 0x10;
    public const uint AttributeList = 0x20;
    public const uint FileName = 0x30;
    public const uint VolumeName = 0x60;
    public const uint VolumeInformation = 0x70;
    public const uint Data = 0x80;
    public const uint IndexRoot = 0x90;
    public const uint IndexAllocation = 0xa0;
    public const uint Bitmap = 0xb0;
    public const uint End = 0xffffffff;
}

public static class NtfsSystemFile
{
    public const long Mft = 0;
    public const long MftMirror = 1;
    public const long LogFile = 2;
    public const long Volume = 3;
    public const long Root = 5;
    public const long Bitmap = 6;
    public const long Boot = 7;
    public const long BadClusters = 8;
}

/// <summary>
/// Attribute in a MFT record. Offset is position of attribute in record.
/// </summary>
public class NtfsAttribute
{
    public const ushort FlagCompressed = 0x0001;
    public const ushort FlagEncrypted = 0x4000;
    public const ushort FlagSparse = 0x8000;

    public int Offset { get; init; }
    public uint Type { get; init; }
    public int Length { get; init; }
    public bool IsNonResident { get; init; }
    public string Name { get; init; }
    public ushort Flags { get; init; }
    public ushort Id { get; init; }

    // resident
    public int ValueOffset { get; init; }
    public int ValueLength { get; init; }

    // non-resident
    public long StartVcn { get; init; }
    public long LastVcn { get; init; }
    public int RunsOffset { get; init; }
    public int CompressionUnit { get; init; }
    public long AllocatedSize { get; init; }
    public long DataSize { get; init; }
    public long InitializedSize { get; init; }
    public IReadOnlyList<NtfsRun> Runs { get; init; } = [];

    public bool IsCompressed => (Flags & FlagCompressed) != 0 || CompressionUnit != 0;
}

/// <summary>
/// MFT record (file record segment) with update sequence array applied.
/// </summary>
public class NtfsFileRecord
{
    public const ushort FlagInUse = 0x0001;
    public const ushort FlagDirectory = 0x0002;

    public long Number { get; }
    public byte[] Bytes { get; }
    public IReadOnlyList<NtfsAttribute> Attributes { get; private set; }

    private NtfsFileRecord(long number, byte[] bytes)
    {
        Number = number;
        Bytes = bytes;
    }

    public ushort Flags => BinaryPrimitives.ReadUInt16LittleEndian(Bytes.AsSpan(0x16));
    public bool IsInUse => (Flags & FlagInUse) != 0;
    public int AttributesOffset => BinaryPrimitives.ReadUInt16LittleEndian(Bytes.AsSpan(0x14));
    public int BytesInUse => BinaryPrimitives.ReadInt32LittleEndian(Bytes.AsSpan(0x18));
    public int BytesAllocated => BinaryPrimitives.ReadInt32LittleEndian(Bytes.AsSpan(0x1c));

    /// <summary>
    /// Base record number or 0, if record is a base record.
    /// </summary>
    public long BaseRecord => (long)(BinaryPrimitives.ReadUInt64LittleEndian(Bytes.AsSpan(0x20)) & 0xffffffffffff);

    /// <summary>
    /// Record contains "FILE" signature.
    /// </summary>
    public static bool HasFileSignature(byte[] bytes) =>
        bytes.Length >= 4 && bytes[0] == 'F' && bytes[1] == 'I' && bytes[2] == 'L' && bytes[3] == 'E';

    /// <summary>
    /// Parse record read from disk. Update sequence array is applied to bytes.
    /// </summary>
    public static Result<NtfsFileRecord> Parse(long number, byte[] bytes)
    {
        if (!HasFileSignature(bytes))
        {
            return new Result<NtfsFileRecord>(new Error($"MFT record {number} doesn't have FILE signature"));
        }

        var fixupResult = NtfsFixup.Apply(bytes);
        if (fixupResult.IsFaulted)
        {
            return new Result<NtfsFileRecord>(new Error($"MFT record {number}: {fixupResult.Error.Message}"));
        }

        var record = new NtfsFileRecord(number, bytes);
        var attributesResult = record.ParseAttributes();
        if (attributesResult.IsFaulted)
        {
            return new Result<NtfsFileRecord>(attributesResult.Error);
        }

        return new Result<NtfsFileRecord>(record);
    }

    private Result ParseAttributes()
    {
        var attributes = new List<NtfsAttribute>();
        var bytesInUse = BytesInUse;
        if (bytesInUse > Bytes.Length || BytesAllocated > Bytes.Length || AttributesOffset >= bytesInUse)
        {
            return new Result(new Error($"MFT record {Number} has invalid size"));
        }

        var offset = AttributesOffset;
        while (true)
        {
            if (offset + 4 > bytesInUse)
            {
                return new Result(new Error($"MFT record {Number} doesn't have end of attributes"));
            }

            var type = BinaryPrimitives.ReadUInt32LittleEndian(Bytes.AsSpan(offset));
            if (type == NtfsAttributeType.End)
            {
                break;
            }

            var attributeResult = ParseAttribute(offset, bytesInUse);
            if (attributeResult.IsFaulted)
            {
                return new Result(attributeResult.Error);
            }

            attributes.Add(attributeResult.Value);
            offset += attributeResult.Value.Length;
        }

        Attributes = attributes;
        return new Result();
    }

    private Result<NtfsAttribute> ParseAttribute(int offset, int bytesInUse)
    {
        var span = Bytes.AsSpan(offset);
        var length = BinaryPrimitives.ReadInt32LittleEndian(span[0x04..]);
        if (length < 0x18 || (length & 7) != 0 || offset + length > bytesInUse)
        {
            return new Result<NtfsAttribute>(new Error($"MFT record {Number} has invalid attribute length"));
        }

        var nameLength = span[0x09];
        var nameOffset = BinaryPrimitives.ReadUInt16LittleEndian(span[0x0a..]);
        if (nameOffset + nameLength * 2 > length)
        {
            return new Result<NtfsAttribute>(new Error($"MFT record {Number} has invalid attribute name"));
        }

        var name = nameLength == 0
            ? string.Empty
            : Encoding.Unicode.GetString(Bytes, offset + nameOffset, nameLength * 2);
        var isNonResident = span[0x08] != 0;
        var type = BinaryPrimitives.ReadUInt32LittleEndian(span);
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(span[0x0c..]);
        var id = BinaryPrimitives.ReadUInt16LittleEndian(span[0x0e..]);

        if (!isNonResident)
        {
            var valueLength = BinaryPrimitives.ReadInt32LittleEndian(span[0x10..]);
            var valueOffset = BinaryPrimitives.ReadUInt16LittleEndian(span[0x14..]);
            if (valueLength < 0 || valueOffset + valueLength > length)
            {
                return new Result<NtfsAttribute>(new Error($"MFT record {Number} has invalid resident attribute"));
            }

            return new Result<NtfsAttribute>(new NtfsAttribute
            {
                Offset = offset, Type = type, Length = length, Name = name, Flags = flags, Id = id,
                ValueOffset = valueOffset, ValueLength = valueLength
            });
        }

        if (length < 0x40)
        {
            return new Result<NtfsAttribute>(new Error($"MFT record {Number} has invalid non-resident attribute"));
        }

        var startVcn = BinaryPrimitives.ReadInt64LittleEndian(span[0x10..]);
        var runsOffset = BinaryPrimitives.ReadUInt16LittleEndian(span[0x20..]);
        if (runsOffset >= length)
        {
            return new Result<NtfsAttribute>(new Error($"MFT record {Number} has invalid run list offset"));
        }

        var runsResult = NtfsRunList.Decode(span[runsOffset..length], startVcn);
        if (runsResult.IsFaulted)
        {
            return new Result<NtfsAttribute>(new Error($"MFT record {Number}: {runsResult.Error.Message}"));
        }

        return new Result<NtfsAttribute>(new NtfsAttribute
        {
            Offset = offset, Type = type, Length = length, IsNonResident = true, Name = name, Flags = flags, Id = id,
            StartVcn = startVcn,
            LastVcn = BinaryPrimitives.ReadInt64LittleEndian(span[0x18..]),
            RunsOffset = runsOffset,
            CompressionUnit = BinaryPrimitives.ReadUInt16LittleEndian(span[0x22..]),
            AllocatedSize = BinaryPrimitives.ReadInt64LittleEndian(span[0x28..]),
            DataSize = BinaryPrimitives.ReadInt64LittleEndian(span[0x30..]),
            InitializedSize = BinaryPrimitives.ReadInt64LittleEndian(span[0x38..]),
            Runs = runsResult.Value
        });
    }

    public NtfsAttribute GetAttribute(uint type, string name = "") =>
        Attributes.FirstOrDefault(x => x.Type == type && x.Name == name);

    public NtfsAttribute GetAttributeById(ushort id) => Attributes.FirstOrDefault(x => x.Id == id);

    public ReadOnlySpan<byte> GetResidentValue(NtfsAttribute attribute) =>
        Bytes.AsSpan(attribute.Offset + attribute.ValueOffset, attribute.ValueLength);

    /// <summary>
    /// Replace runs of non-resident attribute. Attributes after it are moved, if size of run list changes. Last vcn
    /// is updated from runs.
    /// </summary>
    public Result ReplaceRuns(ushort attributeId, IEnumerable<NtfsRun> runs)
    {
        var attribute = GetAttributeById(attributeId);
        if (attribute is not { IsNonResident: true })
        {
            return new Result(new Error($"MFT record {Number} doesn't have non-resident attribute id {attributeId}"));
        }

        var runList = NtfsRunList.Merge(runs);
        var encoded = NtfsRunList.Encode(runList);
        var newLength = (attribute.RunsOffset + encoded.Length + 7) & ~7;
        var delta = newLength - attribute.Length;
        var bytesInUse = BytesInUse;
        if (bytesInUse + delta > BytesAllocated)
        {
            return new Result(new Error(
                $"MFT record {Number} doesn't have room for run list of attribute type 0x{attribute.Type:x}"));
        }

        var end = attribute.Offset + attribute.Length;
        Array.Copy(Bytes, end, Bytes, end + delta, bytesInUse - end);
        if (delta < 0)
        {
            Array.Clear(Bytes, bytesInUse + delta, -delta);
        }

        var runsStart = attribute.Offset + attribute.RunsOffset;
        Array.Clear(Bytes, runsStart, newLength - attribute.RunsOffset);
        encoded.CopyTo(Bytes, runsStart);

        BinaryPrimitives.WriteInt32LittleEndian(Bytes.AsSpan(attribute.Offset + 0x04), newLength);
        BinaryPrimitives.WriteInt32LittleEndian(Bytes.AsSpan(0x18), bytesInUse + delta);
        if (runList.Count > 0)
        {
            BinaryPrimitives.WriteInt64LittleEndian(Bytes.AsSpan(attribute.Offset + 0x18), runList[^1].NextVcn - 1);
        }

        return ParseAttributes();
    }

    /// <summary>
    /// Set value of unnamed resident attribute. Attribute is added before attributes with a higher type, if record
    /// doesn't have it. Attributes after it are moved, if size of attribute changes.
    /// </summary>
    public Result SetResidentValue(uint type, ReadOnlySpan<byte> value)
    {
        const int headerLength = 0x18;
        var attribute = GetAttribute(type);
        if (attribute is { IsNonResident: true } || GetAttribute(NtfsAttributeType.AttributeList) != null)
        {
            return new Result(new Error($"MFT record {Number} has unsupported attribute type 0x{type:x}"));
        }

        var bytesInUse = BytesInUse;
        var offset = attribute?.Offset ?? Attributes.FirstOrDefault(x => x.Type > type)?.Offset ??
            (Attributes.Count == 0 ? AttributesOffset : Attributes[^1].Offset + Attributes[^1].Length);
        var valueOffset = attribute?.ValueOffset ?? headerLength;
        var oldLength = attribute?.Length ?? 0;
        var newLength = (valueOffset + value.Length + 7) & ~7;
        var delta = newLength - oldLength;
        if (bytesInUse + delta > BytesAllocated)
        {
            return new Result(new Error($"MFT record {Number} doesn't have room for attribute type 0x{type:x}"));
        }

        var end = offset + oldLength;
        Array.Copy(Bytes, end, Bytes, end + delta, bytesInUse - end);
        if (delta < 0)
        {
            Array.Clear(Bytes, bytesInUse + delta, -delta);
        }

        var span = Bytes.AsSpan(offset, newLength);
        if (attribute == null)
        {
            span.Clear();
            var id = BinaryPrimitives.ReadUInt16LittleEndian(Bytes.AsSpan(0x28));
            BinaryPrimitives.WriteUInt16LittleEndian(Bytes.AsSpan(0x28), (ushort)(id + 1));
            BinaryPrimitives.WriteUInt32LittleEndian(span, type);
            BinaryPrimitives.WriteUInt16LittleEndian(span[0x0a..], headerLength);
            BinaryPrimitives.WriteUInt16LittleEndian(span[0x0e..], id);
            BinaryPrimitives.WriteUInt16LittleEndian(span[0x14..], headerLength);
        }

        BinaryPrimitives.WriteInt32LittleEndian(span[0x04..], newLength);
        BinaryPrimitives.WriteInt32LittleEndian(span[0x10..], value.Length);
        span[valueOffset..].Clear();
        value.CopyTo(span[valueOffset..]);
        BinaryPrimitives.WriteInt32LittleEndian(Bytes.AsSpan(0x18), bytesInUse + delta);
        return ParseAttributes();
    }

    /// <summary>
    /// Set allocated, data and initialized size of non-resident attribute.
    /// </summary>
    public Result SetSizes(ushort attributeId, long allocatedSize, long dataSize, long initializedSize)
    {
        var attribute = GetAttributeById(attributeId);
        if (attribute is not { IsNonResident: true })
        {
            return new Result(new Error($"MFT record {Number} doesn't have non-resident attribute id {attributeId}"));
        }

        BinaryPrimitives.WriteInt64LittleEndian(Bytes.AsSpan(attribute.Offset + 0x28), allocatedSize);
        BinaryPrimitives.WriteInt64LittleEndian(Bytes.AsSpan(attribute.Offset + 0x30), dataSize);
        BinaryPrimitives.WriteInt64LittleEndian(Bytes.AsSpan(attribute.Offset + 0x38), initializedSize);
        return ParseAttributes();
    }
}

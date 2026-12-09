using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Hst.Imager.Core.FileSystems.Ntfs.Doctor;

/// <summary>
/// Reference to a MFT record with record number in lower 48 bits and sequence number in upper 16 bits.
/// </summary>
public readonly record struct NtfsFileReference(long Record, ushort Sequence)
{
    public static NtfsFileReference Parse(ReadOnlySpan<byte> bytes)
    {
        var value = BinaryPrimitives.ReadUInt64LittleEndian(bytes);
        return new NtfsFileReference((long)(value & 0xffffffffffff), (ushort)(value >> 48));
    }
}

public enum NtfsFileNameNamespace : byte
{
    Posix = 0,
    Win32 = 1,
    Dos = 2,
    Win32AndDos = 3
}

/// <summary>
/// $FILE_NAME attribute value, which is also used as key in directory indexes.
/// </summary>
public class NtfsFileName
{
    public const int MinLength = 0x42;
    public const uint FlagDirectory = 0x10000000;

    public NtfsFileReference Parent { get; private init; }
    public DateTime ModificationTime { get; private init; }
    public long DataSize { get; private init; }
    public uint Flags { get; private init; }
    public NtfsFileNameNamespace Namespace { get; private init; }
    public string Name { get; private init; }

    public bool IsDirectory => (Flags & FlagDirectory) != 0;

    /// <summary>
    /// Parse $FILE_NAME value. Returns null, if value is invalid.
    /// </summary>
    public static NtfsFileName Parse(ReadOnlySpan<byte> value)
    {
        if (value.Length < MinLength)
        {
            return null;
        }

        var nameLength = value[0x40];
        if (nameLength == 0 || MinLength + nameLength * 2 > value.Length)
        {
            return null;
        }

        return new NtfsFileName
        {
            Parent = NtfsFileReference.Parse(value),
            ModificationTime = NtfsTime.ToDateTime(BinaryPrimitives.ReadInt64LittleEndian(value[0x10..])),
            DataSize = BinaryPrimitives.ReadInt64LittleEndian(value[0x30..]),
            Flags = BinaryPrimitives.ReadUInt32LittleEndian(value[0x38..]),
            Namespace = (NtfsFileNameNamespace)value[0x41],
            Name = Encoding.Unicode.GetString(value.Slice(MinLength, nameLength * 2))
        };
    }

    /// <summary>
    /// Read all valid $FILE_NAME attributes of record.
    /// </summary>
    public static List<NtfsFileName> Read(NtfsFileRecord record) =>
        record.Attributes
            .Where(x => x.Type == NtfsAttributeType.FileName && !x.IsNonResident)
            .Select(x => Parse(record.GetResidentValue(x)))
            .Where(x => x != null)
            .ToList();

    /// <summary>
    /// Get best name for salvaging: Win32 name is preferred over posix name, which is preferred over dos name.
    /// Returns null, if there are no names.
    /// </summary>
    public static NtfsFileName GetBest(IEnumerable<NtfsFileName> fileNames) =>
        fileNames
            .OrderBy(x => x.Namespace switch
            {
                NtfsFileNameNamespace.Win32 or NtfsFileNameNamespace.Win32AndDos => 0,
                NtfsFileNameNamespace.Posix => 1,
                _ => 2
            })
            .FirstOrDefault();
}

/// <summary>
/// $STANDARD_INFORMATION attribute value with times and file attributes.
/// </summary>
public class NtfsStandardInformation
{
    public const uint AttributeReparsePoint = 0x400;
    public const uint AttributeEncrypted = 0x4000;

    public DateTime CreationTime { get; private init; }
    public DateTime ModificationTime { get; private init; }
    public uint FileAttributes { get; private init; }

    /// <summary>
    /// Read $STANDARD_INFORMATION of record. Returns null, if record doesn't have a valid one.
    /// </summary>
    public static NtfsStandardInformation Read(NtfsFileRecord record)
    {
        var attribute = record.GetAttribute(NtfsAttributeType.StandardInformation);
        if (attribute is not { IsNonResident: false } || attribute.ValueLength < 0x24)
        {
            return null;
        }

        var value = record.GetResidentValue(attribute);
        return new NtfsStandardInformation
        {
            CreationTime = NtfsTime.ToDateTime(BinaryPrimitives.ReadInt64LittleEndian(value)),
            ModificationTime = NtfsTime.ToDateTime(BinaryPrimitives.ReadInt64LittleEndian(value[0x08..])),
            FileAttributes = BinaryPrimitives.ReadUInt32LittleEndian(value[0x20..])
        };
    }
}

public static class NtfsTime
{
    /// <summary>
    /// Convert NTFS time in 100 nanosecond intervals since 1601-01-01 UTC to local time. Returns default, if time is
    /// invalid.
    /// </summary>
    public static DateTime ToDateTime(long value)
    {
        if (value <= 0 || value > DateTime.MaxValue.ToFileTimeUtc())
        {
            return default;
        }

        return DateTime.FromFileTimeUtc(value).ToLocalTime();
    }
}

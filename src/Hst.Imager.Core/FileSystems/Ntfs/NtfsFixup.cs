using System;
using System.Buffers.Binary;
using Hst.Core;

namespace Hst.Imager.Core.FileSystems.Ntfs;

/// <summary>
/// Update sequence array used by NTFS multi sector records like MFT records and index records. Last 2 bytes of each
/// 512 byte block are replaced with update sequence number on disk and the original bytes are stored in update
/// sequence array.
/// </summary>
public static class NtfsFixup
{
    public const int BlockSize = 512;

    /// <summary>
    /// Restore original bytes in record read from disk.
    /// </summary>
    public static Result Apply(byte[] record)
    {
        var usaOffset = BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(0x04));
        var usaCount = BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(0x06));
        if (usaCount < 2 || (usaCount - 1) * BlockSize > record.Length || usaOffset + usaCount * 2 > record.Length)
        {
            return new Result(new Error("Invalid update sequence array"));
        }

        var usn = BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(usaOffset));
        for (var i = 1; i < usaCount; i++)
        {
            var position = i * BlockSize - 2;
            if (BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(position)) != usn)
            {
                return new Result(new Error("Update sequence number mismatch, record is damaged"));
            }

            record[position] = record[usaOffset + i * 2];
            record[position + 1] = record[usaOffset + i * 2 + 1];
        }

        return new Result();
    }

    /// <summary>
    /// Create copy of record for writing to disk with incremented update sequence number. Update sequence number is
    /// also updated in record.
    /// </summary>
    public static byte[] Prepare(byte[] record)
    {
        var usaOffset = BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(0x04));
        var usaCount = BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(0x06));

        var usn = (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(usaOffset)) + 1);
        if (usn == 0 || usn == 0xffff)
        {
            usn = 1;
        }

        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(usaOffset), usn);
        for (var i = 1; i < usaCount; i++)
        {
            var position = i * BlockSize - 2;
            record[usaOffset + i * 2] = record[position];
            record[usaOffset + i * 2 + 1] = record[position + 1];
        }

        var bytes = (byte[])record.Clone();
        for (var i = 1; i < usaCount; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * BlockSize - 2), usn);
        }

        return bytes;
    }
}

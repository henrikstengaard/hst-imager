using System;
using System.Buffers.Binary;
using System.Numerics;

namespace Hst.Imager.Core.FileSystems.Ext;

/// <summary>
/// Crc32c and crc16 used for ext file system checksums. Crc32c is calculated without inverting initial value and
/// result like crc32c_le in linux kernel and e2fsprogs, which are called with ~0 as initial value.
/// </summary>
public static class ExtCrc
{
    private static readonly ushort[] Crc16Table = CreateCrc16Table();

    /// <summary>
    /// Update crc32c with data.
    /// </summary>
    public static uint Crc32C(uint crc, ReadOnlySpan<byte> data)
    {
        var offset = 0;
        for (; offset + 8 <= data.Length; offset += 8)
        {
            crc = BitOperations.Crc32C(crc, BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset)));
        }

        for (; offset < data.Length; offset++)
        {
            crc = BitOperations.Crc32C(crc, data[offset]);
        }

        return crc;
    }

    /// <summary>
    /// Update crc32c with little endian 32-bit value.
    /// </summary>
    public static uint Crc32C(uint crc, uint value) => BitOperations.Crc32C(crc, value);

    /// <summary>
    /// Update crc32c with little endian 64-bit value.
    /// </summary>
    public static uint Crc32C(uint crc, ulong value) => BitOperations.Crc32C(crc, value);

    /// <summary>
    /// Update crc16 (polynomial 0x8005 reflected) with data.
    /// </summary>
    public static ushort Crc16(ushort crc, ReadOnlySpan<byte> data)
    {
        foreach (var value in data)
        {
            crc = (ushort)((crc >> 8) ^ Crc16Table[(crc ^ value) & 0xff]);
        }

        return crc;
    }

    private static ushort[] CreateCrc16Table()
    {
        var table = new ushort[256];
        for (var i = 0; i < table.Length; i++)
        {
            var crc = (ushort)i;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (ushort)((crc >> 1) ^ 0xa001) : (ushort)(crc >> 1);
            }

            table[i] = crc;
        }

        return table;
    }
}

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Hst.Imager.Core.FileSystems.Ntfs.Doctor;
using Xunit;

namespace Hst.Imager.Core.Tests.FileSystemTests.Ntfs;

public class GivenNtfsLznt1
{
    [Fact]
    public void When_DecompressingChunkWithBackReference_Then_DataIsDecompressed()
    {
        // arrange - compressed chunk with literals 'abc' and back reference with offset 3 and length 9. chunk header
        // has compressed flag, signature and size of chunk including header minus 3
        byte[] compressed = [0x05, 0xb0, 0x08, (byte)'a', (byte)'b', (byte)'c', 0x06, 0x20];
        var output = new byte[12];

        // act - decompress
        var result = NtfsLznt1.Decompress(compressed, output);

        // assert - data is decompressed
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(12, result.Value);
        Assert.Equal("abcabcabcabc", Encoding.ASCII.GetString(output));
    }

    [Fact]
    public void When_DecompressingCompressedData_Then_DataIsEqualToOriginalData()
    {
        // arrange - compressible text larger than one chunk compressed with test compressor
        var data = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Range(1, 3000).Select(i => $"line {i % 100} ")));
        var compressed = Lznt1TestCompressor.Compress(data);
        var output = new byte[data.Length];

        // act - decompress
        var result = NtfsLznt1.Decompress(compressed, output);

        // assert - data is compressed and decompressed to original data
        Assert.True(compressed.Length < data.Length / 4);
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(data, output);
    }

    [Fact]
    public void When_DecompressingShortChunk_Then_ChunkIsPaddedWithZeros()
    {
        // arrange - two uncompressed chunks with first chunk shorter than chunk size
        var first = Enumerable.Repeat((byte)1, 100).ToArray();
        var second = Enumerable.Repeat((byte)2, 100).ToArray();
        var compressed = new List<byte>();
        compressed.AddRange(BitConverter.GetBytes((ushort)(0x3000 | (first.Length - 1))));
        compressed.AddRange(first);
        compressed.AddRange(BitConverter.GetBytes((ushort)(0x3000 | (second.Length - 1))));
        compressed.AddRange(second);
        var output = new byte[NtfsLznt1.ChunkSize + 100];
        Array.Fill(output, (byte)0xff);

        // act - decompress
        var result = NtfsLznt1.Decompress(compressed.ToArray(), output);

        // assert - first chunk is padded with zeros to chunk size and second chunk follows
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(first, output.Take(100));
        Assert.All(output.Skip(100).Take(NtfsLznt1.ChunkSize - 100), x => Assert.Equal(0, x));
        Assert.Equal(second, output.Skip(NtfsLznt1.ChunkSize));
    }

    [Fact]
    public void When_DecompressingBackReferenceBeforeStartOfChunk_Then_ErrorIsReturned()
    {
        // arrange - compressed chunk with literal 'a' and back reference with offset 2
        byte[] compressed = [0x03, 0xb0, 0x02, (byte)'a', 0x00, 0x10];
        var output = new byte[16];

        // act - decompress
        var result = NtfsLznt1.Decompress(compressed, output);

        // assert - error is returned
        Assert.True(result.IsFaulted);
    }
}

/// <summary>
/// Simple LZNT1 compressor for tests using greedy longest match search. Chunks, which don't get smaller, are stored
/// uncompressed.
/// </summary>
public static class Lznt1TestCompressor
{
    public static byte[] Compress(byte[] data)
    {
        var output = new List<byte>();
        for (var chunkStart = 0; chunkStart < data.Length; chunkStart += NtfsLznt1.ChunkSize)
        {
            var chunk = data.AsSpan(chunkStart, Math.Min(NtfsLznt1.ChunkSize, data.Length - chunkStart));
            var compressed = CompressChunk(chunk);
            var header = new byte[2];
            if (compressed.Count >= chunk.Length)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(header, (ushort)(0x3000 | (chunk.Length - 1)));
                output.AddRange(header);
                output.AddRange(chunk.ToArray());
                continue;
            }

            BinaryPrimitives.WriteUInt16LittleEndian(header, (ushort)(0xb000 | (compressed.Count - 1)));
            output.AddRange(header);
            output.AddRange(compressed);
        }

        return output.ToArray();
    }

    private static List<byte> CompressChunk(ReadOnlySpan<byte> chunk)
    {
        var output = new List<byte>();
        var position = 0;
        while (position < chunk.Length)
        {
            var flagIndex = output.Count;
            output.Add(0);
            for (var bit = 0; bit < 8 && position < chunk.Length; bit++)
            {
                var lengthBits = 12;
                for (var i = position - 1; i >= 0x10; i >>= 1)
                {
                    lengthBits--;
                }

                var maxOffset = Math.Min(position, 1 << (16 - lengthBits));
                var maxLength = (1 << lengthBits) + 2;
                int bestLength = 0, bestOffset = 0;
                for (var offset = 1; offset <= maxOffset; offset++)
                {
                    var length = 0;
                    while (length < maxLength && position + length < chunk.Length &&
                           chunk[position + length] == chunk[position + length - offset])
                    {
                        length++;
                    }

                    if (length > bestLength)
                    {
                        bestLength = length;
                        bestOffset = offset;
                    }
                }

                if (bestLength < 3)
                {
                    output.Add(chunk[position++]);
                    continue;
                }

                var token = (ushort)(((bestOffset - 1) << lengthBits) | (bestLength - 3));
                output.Add((byte)token);
                output.Add((byte)(token >> 8));
                output[flagIndex] |= (byte)(1 << bit);
                position += bestLength;
            }
        }

        return output;
    }
}

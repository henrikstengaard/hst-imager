using System;
using System.Buffers.Binary;
using Hst.Core;

namespace Hst.Imager.Core.FileSystems.Ntfs.Doctor;

/// <summary>
/// LZNT1 decompression used by NTFS compressed attributes. Compressed data is a sequence of chunks each
/// decompressing to max 4096 bytes. Chunks decompressing to less than 4096 bytes are padded with zeros.
/// </summary>
public static class NtfsLznt1
{
    public const int ChunkSize = 4096;

    private const ushort ChunkCompressed = 0x8000;
    private const ushort ChunkSizeMask = 0x0fff;

    /// <summary>
    /// Decompress compressed data to output. Output not filled by compressed data is zero. Returns number of bytes
    /// decompressed including zero padding of chunks.
    /// </summary>
    public static Result<int> Decompress(ReadOnlySpan<byte> input, Span<byte> output)
    {
        var inputPosition = 0;
        var outputPosition = 0;
        while (inputPosition + 2 <= input.Length && outputPosition < output.Length)
        {
            var header = BinaryPrimitives.ReadUInt16LittleEndian(input[inputPosition..]);
            if (header == 0)
            {
                break;
            }

            var chunkEnd = inputPosition + (header & ChunkSizeMask) + 3;
            if (chunkEnd > input.Length)
            {
                return new Result<int>(new Error($"Compressed chunk at offset {inputPosition} is truncated"));
            }

            inputPosition += 2;
            var chunkStart = outputPosition;
            var chunkOutputEnd = Math.Min(output.Length, chunkStart + ChunkSize);

            if ((header & ChunkCompressed) == 0)
            {
                // uncompressed chunk is copied as is
                var length = Math.Min(chunkEnd - inputPosition, chunkOutputEnd - outputPosition);
                input.Slice(inputPosition, length).CopyTo(output[outputPosition..]);
                outputPosition += length;
            }
            else
            {
                var chunkResult = DecompressChunk(input[inputPosition..chunkEnd], output[chunkStart..chunkOutputEnd]);
                if (chunkResult.IsFaulted)
                {
                    return new Result<int>(new Error(
                        $"Compressed chunk at offset {inputPosition - 2}: {chunkResult.Error.Message}"));
                }

                outputPosition += chunkResult.Value;
            }

            // chunk decompressing to less than chunk size is padded with zeros
            output[outputPosition..chunkOutputEnd].Clear();
            outputPosition = chunkOutputEnd;
            inputPosition = chunkEnd;
        }

        return new Result<int>(outputPosition);
    }

    /// <summary>
    /// Decompress compressed chunk data without header. Each flag byte is followed by 8 tokens, which are literal
    /// bytes, if flag bit is 0, or 16-bit back references, if flag bit is 1. Number of bits used for offset and
    /// length in back references depends on position in chunk.
    /// </summary>
    private static Result<int> DecompressChunk(ReadOnlySpan<byte> input, Span<byte> output)
    {
        var inputPosition = 0;
        var outputPosition = 0;
        while (inputPosition < input.Length && outputPosition < output.Length)
        {
            var flags = input[inputPosition++];
            for (var bit = 0; bit < 8 && inputPosition < input.Length && outputPosition < output.Length; bit++)
            {
                if ((flags & (1 << bit)) == 0)
                {
                    output[outputPosition++] = input[inputPosition++];
                    continue;
                }

                if (inputPosition + 2 > input.Length)
                {
                    return new Result<int>(new Error("Back reference is truncated"));
                }

                var token = BinaryPrimitives.ReadUInt16LittleEndian(input[inputPosition..]);
                inputPosition += 2;

                var lengthBits = 12;
                for (var i = outputPosition - 1; i >= 0x10; i >>= 1)
                {
                    lengthBits--;
                }

                var offset = (token >> lengthBits) + 1;
                var length = (token & ((1 << lengthBits) - 1)) + 3;
                if (offset > outputPosition)
                {
                    return new Result<int>(new Error($"Back reference offset {offset} is before start of chunk"));
                }

                // back references can overlap output being written, so bytes are copied one at a time
                length = Math.Min(length, output.Length - outputPosition);
                for (var i = 0; i < length; i++)
                {
                    output[outputPosition] = output[outputPosition - offset];
                    outputPosition++;
                }
            }
        }

        return new Result<int>(outputPosition);
    }
}

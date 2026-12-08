using System;
using System.Collections.Generic;
using Hst.Core;

namespace Hst.Imager.Core.FileSystems.Ntfs;

/// <summary>
/// Run of clusters in a non-resident attribute. Lcn is null for sparse runs, which don't have clusters allocated.
/// </summary>
public readonly record struct NtfsRun(long Vcn, long Length, long? Lcn)
{
    public bool IsSparse => Lcn == null;
    public long NextVcn => Vcn + Length;
}

/// <summary>
/// Encoding and decoding of NTFS run lists (mapping pairs).
/// </summary>
public static class NtfsRunList
{
    /// <summary>
    /// Decode run list starting at start vcn.
    /// </summary>
    public static Result<List<NtfsRun>> Decode(ReadOnlySpan<byte> bytes, long startVcn)
    {
        var runs = new List<NtfsRun>();
        var vcn = startVcn;
        long lcn = 0;
        var position = 0;
        while (position < bytes.Length && bytes[position] != 0)
        {
            var header = bytes[position++];
            var lengthSize = header & 0xf;
            var offsetSize = header >> 4;
            if (lengthSize == 0 || lengthSize > 8 || offsetSize > 8 ||
                position + lengthSize + offsetSize > bytes.Length)
            {
                return new Result<List<NtfsRun>>(new Error("Invalid run list"));
            }

            var length = ReadSigned(bytes.Slice(position, lengthSize));
            position += lengthSize;
            if (length <= 0)
            {
                return new Result<List<NtfsRun>>(new Error("Invalid run length in run list"));
            }

            if (offsetSize == 0)
            {
                runs.Add(new NtfsRun(vcn, length, null));
            }
            else
            {
                lcn += ReadSigned(bytes.Slice(position, offsetSize));
                position += offsetSize;
                if (lcn < 0)
                {
                    return new Result<List<NtfsRun>>(new Error("Invalid run offset in run list"));
                }

                runs.Add(new NtfsRun(vcn, length, lcn));
            }

            vcn += length;
        }

        return new Result<List<NtfsRun>>(runs);
    }

    /// <summary>
    /// Encode runs with smallest number of bytes including terminating zero byte. Adjacent runs are merged.
    /// </summary>
    public static byte[] Encode(IEnumerable<NtfsRun> runs)
    {
        var bytes = new List<byte>();
        long previousLcn = 0;
        foreach (var run in Merge(runs))
        {
            var lengthSize = GetSignedSize(run.Length);
            if (run.IsSparse)
            {
                bytes.Add((byte)lengthSize);
                WriteSigned(bytes, run.Length, lengthSize);
                continue;
            }

            var delta = run.Lcn.Value - previousLcn;

            // offset size 0 marks a sparse run, so allocated runs always use at least 1 byte for offset
            var offsetSize = Math.Max(1, GetSignedSize(delta));
            bytes.Add((byte)(offsetSize << 4 | lengthSize));
            WriteSigned(bytes, run.Length, lengthSize);
            WriteSigned(bytes, delta, offsetSize);
            previousLcn = run.Lcn.Value;
        }

        bytes.Add(0);
        return bytes.ToArray();
    }

    /// <summary>
    /// Merge adjacent runs, which are contiguous on disk or both sparse.
    /// </summary>
    public static List<NtfsRun> Merge(IEnumerable<NtfsRun> runs)
    {
        var merged = new List<NtfsRun>();
        foreach (var run in runs)
        {
            if (run.Length <= 0)
            {
                continue;
            }

            if (merged.Count > 0)
            {
                var last = merged[^1];
                if (last.NextVcn == run.Vcn &&
                    ((last.IsSparse && run.IsSparse) ||
                     (!last.IsSparse && !run.IsSparse && last.Lcn.Value + last.Length == run.Lcn.Value)))
                {
                    merged[^1] = last with { Length = last.Length + run.Length };
                    continue;
                }
            }

            merged.Add(run);
        }

        return merged;
    }

    /// <summary>
    /// Get runs for vcn range from start vcn and count clusters. Runs are split at range boundaries.
    /// </summary>
    public static List<NtfsRun> Slice(IEnumerable<NtfsRun> runs, long startVcn, long count)
    {
        var endVcn = startVcn + count;
        var slice = new List<NtfsRun>();
        foreach (var run in runs)
        {
            var start = Math.Max(run.Vcn, startVcn);
            var end = Math.Min(run.NextVcn, endVcn);
            if (start >= end)
            {
                continue;
            }

            slice.Add(new NtfsRun(start, end - start, run.Lcn + (start - run.Vcn)));
        }

        return slice;
    }

    private static long ReadSigned(ReadOnlySpan<byte> bytes)
    {
        long value = 0;
        for (var i = bytes.Length - 1; i >= 0; i--)
        {
            value = value << 8 | bytes[i];
        }

        // sign extend
        var shift = 64 - bytes.Length * 8;
        return shift > 0 ? value << shift >> shift : value;
    }

    private static int GetSignedSize(long value)
    {
        var size = 0;
        while (size < 8)
        {
            var shift = 64 - (size * 8);
            if (size > 0 && value << shift >> shift == value)
            {
                break;
            }

            if (size == 0 && value == 0)
            {
                return 0;
            }

            size++;
        }

        return size;
    }

    private static void WriteSigned(List<byte> bytes, long value, int size)
    {
        for (var i = 0; i < size; i++)
        {
            bytes.Add((byte)(value >> (i * 8)));
        }
    }
}

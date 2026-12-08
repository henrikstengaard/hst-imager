using System;
using System.Collections.Generic;

namespace Hst.Imager.Core.FileSystems.Ntfs;

/// <summary>
/// Bitmap of clusters, which are in use. Bit is set for each cluster in use.
/// </summary>
public class NtfsClusterBitmap
{
    public byte[] Bytes { get; private set; }

    public NtfsClusterBitmap(byte[] bytes)
    {
        Bytes = bytes;
    }

    public NtfsClusterBitmap(long clusters)
    {
        Bytes = new byte[(clusters + 7) / 8];
    }

    public long Length => Bytes.LongLength * 8;

    public bool IsUsed(long cluster) =>
        cluster >= Length || (Bytes[cluster >> 3] & (1 << (int)(cluster & 7))) != 0;

    public void Set(long cluster, bool used)
    {
        if (used)
        {
            Bytes[cluster >> 3] |= (byte)(1 << (int)(cluster & 7));
        }
        else
        {
            Bytes[cluster >> 3] &= (byte)~(1 << (int)(cluster & 7));
        }
    }

    public void Set(long start, long count, bool used)
    {
        for (var cluster = start; cluster < start + count; cluster++)
        {
            Set(cluster, used);
        }
    }

    /// <summary>
    /// Count clusters in use before end cluster.
    /// </summary>
    public long CountUsed(long end)
    {
        long count = 0;
        var fullBytes = end >> 3;
        for (long i = 0; i < fullBytes; i++)
        {
            count += System.Numerics.BitOperations.PopCount(Bytes[i]);
        }

        for (var cluster = fullBytes << 3; cluster < end; cluster++)
        {
            if (IsUsed(cluster))
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// Enumerate extents of free clusters before end cluster. Bytes with all clusters used or free are skipped.
    /// </summary>
    public IEnumerable<(long Start, long Length)> EnumerateFreeExtents(long end)
    {
        long freeStart = -1;
        long cluster = 0;
        while (cluster < end)
        {
            if ((cluster & 7) == 0 && cluster + 8 <= end && (cluster >> 3) < Bytes.LongLength)
            {
                var value = Bytes[cluster >> 3];
                if (value == 0xff)
                {
                    if (freeStart >= 0)
                    {
                        yield return (freeStart, cluster - freeStart);
                        freeStart = -1;
                    }

                    cluster += 8;
                    continue;
                }

                if (value == 0)
                {
                    if (freeStart < 0)
                    {
                        freeStart = cluster;
                    }

                    cluster += 8;
                    continue;
                }
            }

            if (IsUsed(cluster))
            {
                if (freeStart >= 0)
                {
                    yield return (freeStart, cluster - freeStart);
                    freeStart = -1;
                }
            }
            else if (freeStart < 0)
            {
                freeStart = cluster;
            }

            cluster++;
        }

        if (freeStart >= 0)
        {
            yield return (freeStart, end - freeStart);
        }
    }

    /// <summary>
    /// Find last cluster in use before end cluster or -1, if no clusters are used.
    /// </summary>
    public long FindLastUsed(long end)
    {
        for (var cluster = end - 1; cluster >= 0; cluster--)
        {
            if ((cluster & 7) == 7 && Bytes[cluster >> 3] == 0)
            {
                cluster -= 7;
                continue;
            }

            if (IsUsed(cluster))
            {
                return cluster;
            }
        }

        return -1;
    }

    /// <summary>
    /// Resize bitmap to number of bytes. New bytes are zero.
    /// </summary>
    public void Resize(long bytes)
    {
        var resized = new byte[bytes];
        Array.Copy(Bytes, resized, Math.Min(bytes, Bytes.LongLength));
        Bytes = resized;
    }
}

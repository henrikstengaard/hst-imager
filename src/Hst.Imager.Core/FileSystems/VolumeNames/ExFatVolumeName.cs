using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;
using Hst.Imager.Core.FileSystems.ExFat;

namespace Hst.Imager.Core.FileSystems.VolumeNames;

/// <summary>
/// Changes volume name of exFAT file systems, which is stored in volume label directory entry in root directory.
/// </summary>
internal static class ExFatVolumeName
{
    // directories have max size of 256MB, root directories larger than this aren't expected
    private const long MaxDirectorySize = 64 * 1024 * 1024;

    // volume label entry not in use
    private const byte UnusedVolumeLabelEntryType =
        ExFatDirectoryEntries.VolumeLabelEntryType & ~ExFatDirectoryEntries.InUseBit;

    /// <summary>
    /// Read volume name from root directory. Empty, if file system doesn't have a volume name.
    /// </summary>
    public static async Task<Result<string>> Read(Stream stream, long offset, CancellationToken token)
    {
        var directoryResult = await ReadRootDirectory(stream, offset, token);
        if (directoryResult.IsFaulted)
        {
            return new Result<string>(directoryResult.Error);
        }

        var directory = directoryResult.Value;
        var (labelIndex, _, _) = FindEntries(directory);
        if (labelIndex == -1)
        {
            return new Result<string>(string.Empty);
        }

        var entry = directory.GetEntry(labelIndex);
        var length = System.Math.Min((int)entry[1], ExFatDirectoryEntries.MaxVolumeLabelLength);
        return new Result<string>(Encoding.Unicode.GetString(entry.Slice(2, length * 2)));
    }

    private static async Task<Result<DirectoryData>> ReadRootDirectory(Stream stream, long offset,
        CancellationToken token)
    {
        var bootSectorResult = await ExFatBootSector.Read(stream, offset, token);
        if (bootSectorResult.IsFaulted)
        {
            return new Result<DirectoryData>(bootSectorResult.Error);
        }

        var layout = bootSectorResult.Value.Layout;
        var clustersResult = await ReadRootClusters(stream, offset, bootSectorResult.Value, token);
        return clustersResult.IsFaulted
            ? new Result<DirectoryData>(clustersResult.Error)
            : new Result<DirectoryData>(await DirectoryData.Read(stream, clustersResult.Value,
                layout.BytesPerCluster, layout.BytesPerSector, token));
    }

    public static async Task<Result> Change(Stream stream, long offset, string name, CancellationToken token)
    {
        var directoryResult = await ReadRootDirectory(stream, offset, token);
        if (directoryResult.IsFaulted)
        {
            return new Result(directoryResult.Error);
        }

        var directory = directoryResult.Value;
        var (labelIndex, freeIndex, endIndex) = FindEntries(directory);

        if (name.Length == 0 && labelIndex == -1)
        {
            return new Result();
        }

        var index = labelIndex != -1 ? labelIndex : freeIndex != -1 ? freeIndex : endIndex;
        if (index == -1)
        {
            return new Result(new Error("Root directory doesn't have room for a volume name"));
        }

        if (index == endIndex)
        {
            await directory.MoveEnd(endIndex);
        }

        WriteEntry(directory, index, name);
        await directory.WriteEntry(index);
        await stream.FlushAsync(CancellationToken.None);
        return new Result();
    }

    private static void WriteEntry(DirectoryData directory, int index, string name)
    {
        var entry = directory.GetEntry(index);
        entry.Clear();
        entry[0] = name.Length == 0 ? UnusedVolumeLabelEntryType : ExFatDirectoryEntries.VolumeLabelEntryType;
        entry[1] = (byte)name.Length;
        Encoding.Unicode.GetBytes(name, entry[2..]);
    }

    /// <summary>
    /// Find volume label entry in use, first entry not in use preferring unused volume label entry and end of
    /// directory. Indexes are -1, if not found.
    /// </summary>
    private static (int LabelIndex, int FreeIndex, int EndIndex) FindEntries(DirectoryData directory)
    {
        var freeIndex = -1;
        for (var i = 0; i < directory.Count; i++)
        {
            var entryType = directory.GetEntry(i)[0];
            if (entryType == 0)
            {
                return (-1, freeIndex, i);
            }

            if (entryType == ExFatDirectoryEntries.VolumeLabelEntryType)
            {
                return (i, freeIndex, -1);
            }

            if ((entryType & ExFatDirectoryEntries.InUseBit) == 0 &&
                (freeIndex == -1 || (entryType == UnusedVolumeLabelEntryType &&
                                     directory.GetEntry(freeIndex)[0] != UnusedVolumeLabelEntryType)))
            {
                freeIndex = i;
            }
        }

        return (-1, freeIndex, -1);
    }

    private static async Task<Result<List<long>>> ReadRootClusters(Stream stream, long offset,
        ExFatBootSector bootSector, CancellationToken token)
    {
        var layout = bootSector.Layout;
        var activeFat = bootSector.NumberOfFats == 2 ? bootSector.VolumeFlags & ExFatBootSector.VolumeFlagActiveFat : 0;
        var fatOffset = offset + (layout.FatOffset + (long)activeFat * layout.FatLength) * layout.BytesPerSector;
        var maxClusters = System.Math.Max(1, MaxDirectorySize / layout.BytesPerCluster);
        var offsets = new List<long>();
        var cluster = bootSector.RootCluster;
        var sector = new byte[layout.BytesPerSector];
        while (true)
        {
            if (cluster < 2 || cluster > layout.ClusterCount + 1UL || offsets.Count >= maxClusters)
            {
                return new Result<List<long>>(new Error("exFAT root directory has an invalid cluster chain"));
            }

            offsets.Add(layout.GetClusterOffset(offset, cluster));

            var position = cluster * 4L;
            stream.Seek(fatOffset + position / sector.Length * sector.Length, SeekOrigin.Begin);
            await stream.ReadExactlyAsync(sector, token);
            cluster = BinaryPrimitives.ReadUInt32LittleEndian(
                System.MemoryExtensions.AsSpan(sector, (int)(position % sector.Length)));
            if (cluster == 0xffffffff)
            {
                return new Result<List<long>>(offsets);
            }
        }
    }
}

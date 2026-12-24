using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;

namespace Hst.Imager.Core.FileSystems.Fat32;

/// <summary>
/// Reading file system state: file allocation table and directory references.
/// </summary>
public static partial class Fat32Resizer
{
    private static async Task<Result<FileSystemState>> ReadState(Stream stream, long offset,
        IProgress<FileSystemResizeProgress> progress, CancellationToken token)
    {
        var layoutResult = await Fat32Layout.Read(stream, offset, token);
        if (layoutResult.IsFaulted)
        {
            return new Result<FileSystemState>(layoutResult.Error);
        }

        var layout = layoutResult.Value;
        progress?.Report(new FileSystemResizeProgress("Checking file system", 0, 0));

        var fat = await ReadFat(stream, offset, layout, token);
        var fatError = ValidateFat(layout, fat);
        if (fatError != null)
        {
            return new Result<FileSystemState>(fatError);
        }

        var referencesResult = await ReadDirectories(stream, offset, layout, fat, token);
        return referencesResult.IsFaulted
            ? new Result<FileSystemState>(referencesResult.Error)
            : new Result<FileSystemState>(new FileSystemState(layout, fat, referencesResult.Value));
    }

    private static async Task<uint[]> ReadFat(Stream stream, long offset, Fat32Layout layout,
        CancellationToken token)
    {
        var entries = new uint[layout.MaxCluster + 1];
        var fatNumber = layout.IsMirroringDisabled ? layout.ActiveFat : 0;
        var buffer = new byte[ChunkSize];

        // read whole sectors, as physical drives only support reading sectors
        var size = ((long)entries.Length * 4 + layout.BytesPerSector - 1) / layout.BytesPerSector *
                   layout.BytesPerSector;

        stream.Seek(offset + layout.GetFatOffset(fatNumber), SeekOrigin.Begin);
        for (long position = 0; position < size; position += buffer.Length)
        {
            var length = (int)Math.Min(buffer.Length, size - position);
            await stream.ReadExactlyAsync(buffer.AsMemory(0, length), token);
            var first = position / 4;
            var count = (int)Math.Min(length / 4, entries.Length - first);
            for (var i = 0; i < count; i++)
            {
                entries[first + i] = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(i * 4));
            }
        }

        return entries;
    }

    private static Error ValidateFat(Fat32Layout layout, uint[] fat)
    {
        for (var cluster = 2U; cluster <= layout.MaxCluster; cluster++)
        {
            var value = fat[cluster] & EntryMask;
            if (value == 0 || value == BadCluster || value >= EndOfChain || IsPointer(layout, value))
            {
                continue;
            }

            return CreateFileSystemError($"Cluster {cluster} points to invalid cluster {value}");
        }

        return null;
    }

    /// <summary>
    /// Read all directories and their references to first cluster of files and directories. Directories are checked
    /// for invalid clusters and loops.
    /// </summary>
    private static async Task<Result<List<DirectoryReference>>> ReadDirectories(Stream stream, long offset,
        Fat32Layout layout, uint[] fat, CancellationToken token)
    {
        var references = new List<DirectoryReference>();
        var visited = new BitArray((int)Math.Min(int.MaxValue, (long)layout.MaxCluster + 1));
        var directories = new Queue<uint>();
        directories.Enqueue(layout.RootCluster);
        var buffer = new byte[layout.ClusterSize];

        while (directories.Count > 0)
        {
            token.ThrowIfCancellationRequested();

            var cluster = directories.Dequeue();
            var isEnd = false;
            while (true)
            {
                if (!IsPointer(layout, cluster) || !IsUsed(fat[cluster]))
                {
                    return new Result<List<DirectoryReference>>(
                        CreateFileSystemError($"Directory uses invalid cluster {cluster}"));
                }

                if (visited[(int)cluster])
                {
                    return new Result<List<DirectoryReference>>(
                        CreateFileSystemError($"Directory cluster {cluster} is used more than once"));
                }

                visited[(int)cluster] = true;

                if (!isEnd)
                {
                    stream.Seek(offset + layout.GetClusterOffset(cluster), SeekOrigin.Begin);
                    await stream.ReadExactlyAsync(buffer, token);
                    var error = ReadEntries(layout, fat, cluster, buffer, references, directories, ref isEnd);
                    if (error != null)
                    {
                        return new Result<List<DirectoryReference>>(error);
                    }
                }

                var next = fat[cluster] & EntryMask;
                if (next >= EndOfChain)
                {
                    break;
                }

                cluster = next;
            }
        }

        return new Result<List<DirectoryReference>>(references);
    }

    private static Error ReadEntries(Fat32Layout layout, uint[] fat, uint directoryCluster, byte[] data,
        List<DirectoryReference> references, Queue<uint> directories, ref bool isEnd)
    {
        for (var entryOffset = 0; entryOffset < data.Length; entryOffset += 32)
        {
            var entry = data.AsSpan(entryOffset, 32);
            if (entry[0] == 0)
            {
                isEnd = true;
                return null;
            }

            var attributes = entry[11];
            if (entry[0] == 0xe5 || (attributes & 0x3f) == 0x0f || (attributes & 0x08) != 0)
            {
                continue;
            }

            var cluster = GetEntryCluster(entry);
            if (cluster == 0)
            {
                continue;
            }

            if (!IsPointer(layout, cluster) || !IsUsed(fat[cluster]))
            {
                return CreateFileSystemError(
                    $"Directory entry '{FormatName(entry)}' uses invalid cluster {cluster}");
            }

            references.Add(new DirectoryReference(directoryCluster, entryOffset, cluster));

            var isDotEntry = entry[0] == '.';
            if ((attributes & 0x10) != 0 && !isDotEntry)
            {
                directories.Enqueue(cluster);
            }
        }

        return null;
    }
}

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Hst.Amiga.Extensions;
using Hst.Amiga.FileSystems;
using Hst.Amiga.FileSystems.FastFileSystem;
using Hst.Amiga.FileSystems.Pfs3;
using Hst.Amiga.FileSystems.SmartFileSystem;
using Hst.Amiga.RigidDiskBlocks;
using Hst.Imager.Core.Helpers;
using FileMode = Hst.Amiga.FileSystems.FileMode;

namespace Hst.Imager.Core.Tests.CommandTests.RdbCommandTests;

/// <summary>
/// Base for tests moving and resizing partitions with different file systems.
/// </summary>
public abstract class RdbPartitionTestBase : FsCommandTestBase
{
    protected static byte[] ParseDosType(string dosType) =>
        [(byte)dosType[0], (byte)dosType[1], (byte)dosType[2], (byte)(dosType[3] - '0')];

    /// <summary>
    /// Create disk with partitions of given sizes, partitions are named DH0, DH1 etc.
    /// </summary>
    protected static async Task CreateRdbDisk(TestCommandHelper testCommandHelper, string path, long diskSize,
        string dosType, bool format, params long[] partitionSizes)
    {
        testCommandHelper.AddTestMedia(path, diskSize);

        using var media = (await testCommandHelper.GetWritableFileMedia(path)).Value;
        var stream = MediaHelper.GetStreamFromMedia(media);

        var dosTypeBytes = ParseDosType(dosType);
        var rigidDiskBlock = RigidDiskBlock.Create(diskSize)
            .AddFileSystem(dosTypeBytes, DummyFastFileSystemBytes);
        for (var i = 0; i < partitionSizes.Length; i++)
        {
            rigidDiskBlock.AddPartition(dosTypeBytes, $"DH{i}", partitionSizes[i]);
        }

        await RigidDiskBlockWriter.WriteBlock(rigidDiskBlock, stream);

        if (!format)
        {
            return;
        }

        foreach (var partitionBlock in rigidDiskBlock.PartitionBlocks)
        {
            await FormatPartition(stream, partitionBlock);
        }
    }

    protected static Task FormatPartition(Stream stream, PartitionBlock partitionBlock) =>
        partitionBlock.DosType[0] switch
        {
            (byte)'D' => FastFileSystemFormatter.FormatPartition(stream, partitionBlock, "Work"),
            (byte)'S' => SmartFileSystemFormatter.FormatPartition(stream, partitionBlock, "Work"),
            _ => Pfs3Formatter.FormatPartition(stream, partitionBlock, "Work")
        };

    protected static async Task<PartitionBlock> ReadPartitionBlock(TestCommandHelper testCommandHelper, string path,
        int partitionNumber = 1)
    {
        using var media = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var rigidDiskBlock = await MediaHelper.ReadRigidDiskBlockFromMedia(media);
        return rigidDiskBlock.PartitionBlocks.ElementAt(partitionNumber - 1);
    }

    protected static byte[] CreateFileData(int size)
    {
        var data = new byte[size];
        new Random(size).NextBytes(data);
        return data;
    }

    protected static async Task WriteFile(TestCommandHelper testCommandHelper, string path, string name, byte[] data,
        int partitionNumber = 1)
    {
        using var media = (await testCommandHelper.GetWritableFileMedia(path)).Value;
        var stream = MediaHelper.GetStreamFromMedia(media);
        await using var volume = await Mount(stream, partitionNumber);
        await using var fileStream = await volume.OpenFile(name, FileMode.Write, true, true);
        await fileStream.WriteAsync(data);
    }

    protected static async Task DeleteFile(TestCommandHelper testCommandHelper, string path, string name)
    {
        using var media = (await testCommandHelper.GetWritableFileMedia(path)).Value;
        await using var volume = await Mount(MediaHelper.GetStreamFromMedia(media), 1);
        await volume.Delete(name, true);
    }

    protected static async Task<byte[]> ReadFile(TestCommandHelper testCommandHelper, string path, string name,
        int partitionNumber = 1)
    {
        using var media = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        await using var volume = await Mount(MediaHelper.GetStreamFromMedia(media), partitionNumber);
        await using var fileStream = await volume.OpenFile(name, FileMode.Read, false, true);
        using var memoryStream = new MemoryStream();
        await fileStream.CopyToAsync(memoryStream);
        return memoryStream.ToArray();
    }

    protected static async Task<long> ReadVolumeSize(TestCommandHelper testCommandHelper, string path)
    {
        using var media = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        await using var volume = await Mount(MediaHelper.GetStreamFromMedia(media), 1);
        return volume.Size;
    }

    private static async Task<IFileSystemVolume> Mount(Stream stream, int partitionNumber)
    {
        stream.Position = 0;
        var rigidDiskBlock = await RigidDiskBlockReader.Read(stream);
        var partitionBlock = rigidDiskBlock.PartitionBlocks.ElementAt(partitionNumber - 1);
        return partitionBlock.DosType[0] switch
        {
            (byte)'D' => await FastFileSystemVolume.MountPartition(stream, partitionBlock),
            (byte)'S' => await SmartFileSystemVolume.Mount(stream, partitionBlock),
            _ => await Pfs3Volume.Mount(stream, partitionBlock)
        };
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Ext;
using DiscUtils.Partitions;
using DiscUtils.Streams;
using Hst.Core;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.Commands.PartitionCommands;
using Hst.Imager.Core.FileSystems.Ext;
using Hst.Imager.Core.Helpers;
using Hst.Imager.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.PartitionCommandTests;

/// <summary>
/// Base for tests moving and resizing master boot record and guid partition table partitions with ext file system.
/// Test images are created with create-resize-test-images.sh in TestData\ext and have files at end of file system,
/// so shrinking relocates blocks and inodes.
/// </summary>
public abstract class ExtPartitionTestBase
{
    protected const int SectorSize = 512;
    protected const long StartSector = 2048;

    private static readonly Guid LinuxFileSystemPartitionType = new("0fc63daf-8483-4772-8e79-3d69d8477de4");

    /// <summary>
    /// Test images with ext2 with 1 KB blocks, ext3 with 4 KB blocks, ext4 with 4 KB blocks, metadata_csum,
    /// 64bit and orphan_file, and ext4 with 2 KB blocks and uninit_bg without metadata_csum and 64bit.
    /// </summary>
    public static TheoryData<string> Images =>
        ["resize-ext2.img", "resize-ext3.img", "resize-ext4.img", "resize-ext4-nocsum.img"];

    protected static byte[] ReadImage(string name)
    {
        using var zipArchive = ZipFile.OpenRead(Path.Combine("TestData", "ext", "ext-resize-test-images.zip"));
        using var stream = zipArchive.GetEntry(name)!.Open();
        using var memoryStream = new MemoryStream();
        stream.CopyTo(memoryStream);
        return memoryStream.ToArray();
    }

    /// <summary>
    /// Create disk with a partition at start sector with ext image. Partition size defaults to size of image.
    /// </summary>
    protected static async Task CreateDisk(TestCommandHelper testCommandHelper, string path, long diskSize,
        PartitionTableType tableType, byte[] image, long startSector = StartSector, long partitionSize = 0)
    {
        testCommandHelper.AddTestMedia(path, diskSize);

        using var media = (await testCommandHelper.GetWritableFileMedia(path)).Value;
        var disk = await MediaHelper.ResolveVirtualDisk(media);
        var sectors = (partitionSize == 0 ? image.Length : partitionSize) / SectorSize;
        if (tableType == PartitionTableType.MasterBootRecord)
        {
            BiosPartitionTable.Initialize(disk).CreatePrimaryBySector(startSector, startSector + sectors - 1,
                BiosPartitionTypes.LinuxNative, false);
        }
        else
        {
            GuidPartitionTable.Initialize(disk).Create(startSector, startSector + sectors - 1,
                LinuxFileSystemPartitionType, 0, "Linux");
        }

        disk.Content.Position = startSector * SectorSize;
        await disk.Content.WriteAsync(image);
    }

    protected static async Task<(long StartSector, long EndSector)> ReadPartition(
        TestCommandHelper testCommandHelper, string path, PartitionTableType tableType)
    {
        using var media = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var disk = await MediaHelper.ResolveVirtualDisk(media);
        DiscUtils.Partitions.PartitionTable partitionTable = tableType == PartitionTableType.MasterBootRecord
            ? new BiosPartitionTable(disk)
            : new GuidPartitionTable(disk);
        var partition = partitionTable.Partitions[0];
        return (partition.FirstSector, partition.LastSector);
    }

    protected static async Task<ExtSuperBlock> ReadSuperBlock(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType)
    {
        var (startSector, _) = await ReadPartition(testCommandHelper, path, tableType);
        using var media = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var stream = MediaHelper.GetStreamFromMedia(media);
        return (await ExtVolume.ReadSuperBlock(stream, startSector * SectorSize, CancellationToken.None)).Value;
    }

    /// <summary>
    /// Update superblock of ext file system in partition and its checksum.
    /// </summary>
    protected static async Task UpdateSuperBlock(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, Action<byte[]> update)
    {
        var (startSector, _) = await ReadPartition(testCommandHelper, path, tableType);
        var superBlock = await ReadSuperBlock(testCommandHelper, path, tableType);
        update(superBlock.Data);
        superBlock.UpdateChecksum();
        using var media = (await testCommandHelper.GetWritableFileMedia(path)).Value;
        var stream = MediaHelper.GetStreamFromMedia(media);
        stream.Seek(startSector * SectorSize + ExtSuperBlock.Offset, SeekOrigin.Begin);
        await stream.WriteAsync(superBlock.Data);
    }

    protected static async Task<byte[]> ReadDisk(TestCommandHelper testCommandHelper, string path)
    {
        using var media = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var stream = MediaHelper.GetStreamFromMedia(media);
        var data = new byte[stream.Length];
        stream.Seek(0, SeekOrigin.Begin);
        await stream.ReadExactlyAsync(data);
        return data;
    }

    protected static async Task<long> GetMinSize(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType)
    {
        var (startSector, _) = await ReadPartition(testCommandHelper, path, tableType);
        using var media = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var stream = MediaHelper.GetStreamFromMedia(media);
        var result = await ExtResizer.GetMinSize(stream, startSector * SectorSize, CancellationToken.None);
        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Value;
    }

    protected static Task<Result> Resize(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, long size, long? startSector = null, bool dryRun = false) =>
        new PartResizeCommand(new NullLogger<PartResizeCommand>(), testCommandHelper, [], tableType, path, 1,
            new Size(size, Unit.Bytes), startSector, dryRun).Execute(CancellationToken.None);

    protected static Task<Result> Move(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, long startSector) =>
        new PartMoveCommand(new NullLogger<PartMoveCommand>(), testCommandHelper, [], tableType, path, 1,
            startSector, false).Execute(CancellationToken.None);

    /// <summary>
    /// Read directories, files and symlinks in file system with DiscUtils as paths with SHA256 hash of their
    /// contents.
    /// </summary>
    protected static async Task<Dictionary<string, string>> ReadFiles(TestCommandHelper testCommandHelper,
        string path, PartitionTableType tableType)
    {
        var (startSector, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        using var media = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var stream = MediaHelper.GetStreamFromMedia(media);
        using var partitionStream = new SubStream(stream, startSector * SectorSize,
            (endSector - startSector + 1) * SectorSize);
        using var fileSystem = new ExtFileSystem(partitionStream);

        var files = new Dictionary<string, string>();
        foreach (var directory in fileSystem.GetDirectories("", "*", SearchOption.AllDirectories))
        {
            files[directory.Replace(Path.DirectorySeparatorChar, '\\')] = "directory";
        }

        foreach (var name in fileSystem.GetFiles("", "*", SearchOption.AllDirectories))
        {
            using var fileStream = fileSystem.OpenFile(name, FileMode.Open, FileAccess.Read);
            files[name.Replace(Path.DirectorySeparatorChar, '\\')] =
                Convert.ToHexString(await SHA256.HashDataAsync(fileStream));
        }

        return files;
    }

    /// <summary>
    /// Check file system in partition is consistent and fits in partition. File system is also checked with
    /// e2fsck, if it's installed.
    /// </summary>
    protected static async Task CheckFileSystem(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType)
    {
        var (startSector, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        using var media = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var stream = MediaHelper.GetStreamFromMedia(media);
        var offset = startSector * SectorSize;
        var verifyResult = await ExtResizer.Verify(stream, offset, CancellationToken.None);
        Assert.True(verifyResult.IsSuccess, verifyResult.Error?.Message);

        var superBlock = (await ExtVolume.ReadSuperBlock(stream, offset, CancellationToken.None)).Value;
        var size = superBlock.BlocksCount * superBlock.BlockSize;
        Assert.True(size <= (endSector - startSector + 1) * SectorSize);

        await RunE2fsck(stream, offset, size);
    }

    private static readonly string[] E2fsckPaths =
        ["/sbin/e2fsck", "/usr/sbin/e2fsck", "/usr/local/sbin/e2fsck", "/opt/homebrew/opt/e2fsprogs/sbin/e2fsck"];

    /// <summary>
    /// Check file system with e2fsck in read-only mode forcing a full check, if e2fsck is installed.
    /// </summary>
    private static async Task RunE2fsck(Stream stream, long offset, long size)
    {
        var e2fsck = E2fsckPaths.FirstOrDefault(File.Exists);
        if (e2fsck == null)
        {
            return;
        }

        var imagePath = Path.GetFullPath($"{Guid.NewGuid()}.img");
        try
        {
            await using (var imageStream = File.Create(imagePath))
            {
                stream.Seek(offset, SeekOrigin.Begin);
                await new SubStream(stream, offset, size).CopyToAsync(imageStream);
            }

            using var process = Process.Start(new ProcessStartInfo(e2fsck, ["-fn", imagePath])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true
            })!;
            var output = await process.StandardOutput.ReadToEndAsync() +
                         await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.True(process.ExitCode == 0, $"e2fsck exit code {process.ExitCode}: {output}");
        }
        finally
        {
            File.Delete(imagePath);
        }
    }
}

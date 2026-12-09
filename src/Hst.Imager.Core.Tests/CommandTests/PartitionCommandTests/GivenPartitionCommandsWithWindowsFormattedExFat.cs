using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using Hst.Core;
using Hst.Core.Extensions;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.Commands.PartitionCommands;
using Hst.Imager.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.PartitionCommandTests;

/// <summary>
/// Tests moving and resizing exFAT partition formatted by Windows, which has a different layout than exFAT formatted
/// by Hst Imager: 32 KB clusters, aligned file allocation table and cluster heap and System Volume Information
/// directory.
/// Test data is a 1 GB vhd with mbr partition table and a 971 MB exFAT partition at sector 2048 formatted with
/// Windows Explorer, which has 100 files in a directory.
/// </summary>
public class GivenPartitionCommandsWithWindowsFormattedExFat : ExFatPartitionTestBase
{
    private const PartitionTableType TableType = PartitionTableType.MasterBootRecord;
    private const long StartSector = 2048;
    private const int FileCount = 102;

    private static string ExtractVhd()
    {
        var path = $"{Guid.NewGuid()}.vhd";
        using var zipArchive = ZipFile.OpenRead(Path.Combine("TestData", "mbr",
            "1gb-mbr-exfat-windows-formatted-with-data.zip"));
        zipArchive.Entries.Single().ExtractToFile(path);
        return path;
    }

    private static void DeleteVhd(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static Task<Result> Resize(TestCommandHelper testCommandHelper, string path, long size,
        long? startSector = null) =>
        new PartResizeCommand(new NullLogger<PartResizeCommand>(), testCommandHelper, [], TableType, path, 1,
            new Size(size, Unit.Bytes), startSector, false).Execute(default);

    private static Task<Result> Move(TestCommandHelper testCommandHelper, string path, long startSector) =>
        new PartMoveCommand(new NullLogger<PartMoveCommand>(), testCommandHelper, [], TableType, path, 1,
            startSector, false).Execute(default);

    [Fact]
    public async Task When_ReadingFileSystem_Then_LayoutIsWindowsFormattedExFat()
    {
        // arrange - windows formatted exfat vhd
        var path = ExtractVhd();
        try
        {
            using var testCommandHelper = new TestCommandHelper();

            // act - read files and boot sector
            var files = await ReadFiles(testCommandHelper, path, TableType);
            var bootSector = await ReadBootSector(testCommandHelper, path, TableType);

            // assert - files exist and layout is aligned with 32 KB clusters
            Assert.Equal(FileCount, files.Count);
            Assert.Equal((ulong)StartSector, bootSector.PartitionOffset);
            Assert.Equal(32768, bootSector.Layout.BytesPerSector * bootSector.Layout.SectorsPerCluster);
            Assert.Equal(128U, bootSector.Layout.FatOffset);
            Assert.Equal(384U, bootSector.Layout.ClusterHeapOffset);
            await CheckFileSystem(testCommandHelper, path, TableType);
        }
        finally
        {
            DeleteVhd(path);
        }
    }

    [Fact]
    public async Task When_ShrinkingPartition_Then_FileSystemIsShrunkAndFilesAreKept()
    {
        // arrange - windows formatted exfat vhd and files in it
        var path = ExtractVhd();
        try
        {
            using var testCommandHelper = new TestCommandHelper();
            var files = await ReadFiles(testCommandHelper, path, TableType);

            // act - shrink partition to 64 MB
            var result = await Resize(testCommandHelper, path, 64.MB());

            // assert - partition and file system are shrunk and files are kept
            Assert.True(result.IsSuccess, result.Error?.Message);
            var (startSector, endSector) = await ReadPartition(testCommandHelper, path, TableType);
            Assert.Equal(StartSector, startSector);
            Assert.Equal(StartSector + 64.MB() / SectorSize - 1, endSector);
            await AssertFiles(testCommandHelper, path, TableType, files);
            Assert.Equal(files.Keys.Order(), (await ReadFiles(testCommandHelper, path, TableType)).Keys.Order());

            // assert - new file can be written
            var newFiles = new Dictionary<string, byte[]> { ["new.bin"] = CreateFileData(20 * 1024 * 1024, 1) };
            await WriteFile(testCommandHelper, path, TableType, "new.bin", newFiles["new.bin"]);
            await AssertFiles(testCommandHelper, path, TableType, files.Concat(newFiles).ToDictionary());
        }
        finally
        {
            DeleteVhd(path);
        }
    }

    [Fact]
    public async Task When_ShrinkingPartitionWithFilesAtEnd_Then_FilesAreRelocatedAndKept()
    {
        // arrange - windows formatted exfat vhd with files written after a filler file, which is deleted
        var path = ExtractVhd();
        try
        {
            using var testCommandHelper = new TestCommandHelper();
            var files = (await WriteFilesAtEnd(testCommandHelper, path, TableType, 300 * 1024 * 1024))
                .ToDictionary(x => x.Name, x => x.Data);
            foreach (var (name, data) in await ReadFiles(testCommandHelper, path, TableType))
            {
                files[name] = data;
            }

            // act - shrink partition to 64 MB
            var result = await Resize(testCommandHelper, path, 64.MB());

            // assert - partition and file system are shrunk and files are relocated and kept
            Assert.True(result.IsSuccess, result.Error?.Message);
            var (startSector, endSector) = await ReadPartition(testCommandHelper, path, TableType);
            Assert.Equal(StartSector + 64.MB() / SectorSize - 1, endSector);
            Assert.Equal(StartSector, startSector);
            await AssertFiles(testCommandHelper, path, TableType, files);
        }
        finally
        {
            DeleteVhd(path);
        }
    }

    [Fact]
    public async Task When_ShrinkingPartitionToMinSize_Then_FileSystemIsShrunkAndFilesAreKept()
    {
        // arrange - windows formatted exfat vhd, files in it and min size
        var path = ExtractVhd();
        try
        {
            using var testCommandHelper = new TestCommandHelper();
            var files = await ReadFiles(testCommandHelper, path, TableType);
            var minSizeCommand = new PartMinSizeCommand(new NullLogger<PartMinSizeCommand>(), testCommandHelper,
                [], TableType, path, 1);
            var minSizeResult = await minSizeCommand.Execute(default);
            Assert.True(minSizeResult.IsSuccess, minSizeResult.Error?.Message);
            var minSize = minSizeCommand.MinSize;
            Assert.True(minSize < 64.MB());

            // act - shrink partition to min size
            var result = await Resize(testCommandHelper, path, minSize);

            // assert - file system is shrunk to min size and files are kept
            Assert.True(result.IsSuccess, result.Error?.Message);
            var (startSector, endSector) = await ReadPartition(testCommandHelper, path, TableType);
            Assert.Equal(minSize, (endSector - startSector + 1) * SectorSize);
            await AssertFiles(testCommandHelper, path, TableType, files);
        }
        finally
        {
            DeleteVhd(path);
        }
    }

    [Fact]
    public async Task When_ShrinkingAndExpandingPartition_Then_FileSystemIsExpandedAndFilesAreKept()
    {
        // arrange - windows formatted exfat vhd shrunk to 128 MB
        var path = ExtractVhd();
        try
        {
            using var testCommandHelper = new TestCommandHelper();
            var files = await ReadFiles(testCommandHelper, path, TableType);
            var shrinkResult = await Resize(testCommandHelper, path, 128.MB());
            Assert.True(shrinkResult.IsSuccess, shrinkResult.Error?.Message);

            // act - expand partition to all available space
            var result = await Resize(testCommandHelper, path, 0);

            // assert - partition and file system are expanded and files are kept
            Assert.True(result.IsSuccess, result.Error?.Message);
            var (_, endSector) = await ReadPartition(testCommandHelper, path, TableType);
            Assert.True((endSector - StartSector + 1) * SectorSize > 900.MB());
            await AssertFiles(testCommandHelper, path, TableType, files);

            // assert - large file can be written using new space
            var newFiles = new Dictionary<string, byte[]> { ["new.bin"] = CreateFileData(300 * 1024 * 1024, 1) };
            await WriteFile(testCommandHelper, path, TableType, "new.bin", newFiles["new.bin"]);
            await AssertFiles(testCommandHelper, path, TableType, files.Concat(newFiles).ToDictionary());
        }
        finally
        {
            DeleteVhd(path);
        }
    }

    [Fact]
    public async Task When_ShrinkingAndMovingPartition_Then_FileSystemIsMovedAndFilesAreKept()
    {
        // arrange - windows formatted exfat vhd shrunk to 200 MB
        var path = ExtractVhd();
        try
        {
            using var testCommandHelper = new TestCommandHelper();
            var files = await ReadFiles(testCommandHelper, path, TableType);
            var shrinkResult = await Resize(testCommandHelper, path, 200.MB());
            Assert.True(shrinkResult.IsSuccess, shrinkResult.Error?.Message);
            var newStartSector = 300.MB() / SectorSize;

            // act - move partition to 300 MB
            var result = await Move(testCommandHelper, path, newStartSector);

            // assert - partition is moved with partition offset updated and files are kept
            Assert.True(result.IsSuccess, result.Error?.Message);
            var (startSector, endSector) = await ReadPartition(testCommandHelper, path, TableType);
            Assert.Equal(newStartSector, startSector);
            Assert.Equal(newStartSector + 200.MB() / SectorSize - 1, endSector);
            await AssertFiles(testCommandHelper, path, TableType, files);
        }
        finally
        {
            DeleteVhd(path);
        }
    }

    [Fact]
    public async Task When_MovingAndShrinkingPartition_Then_FileSystemIsMovedAndShrunkAndFilesAreKept()
    {
        // arrange - windows formatted exfat vhd and files in it
        var path = ExtractVhd();
        try
        {
            using var testCommandHelper = new TestCommandHelper();
            var files = await ReadFiles(testCommandHelper, path, TableType);
            var newStartSector = 128.MB() / SectorSize;

            // act - shrink partition to 128 MB and move it to 128 MB
            var result = await Resize(testCommandHelper, path, 128.MB(), newStartSector);

            // assert - partition is moved and shrunk and files are kept
            Assert.True(result.IsSuccess, result.Error?.Message);
            var (startSector, endSector) = await ReadPartition(testCommandHelper, path, TableType);
            Assert.Equal(newStartSector, startSector);
            Assert.Equal(newStartSector + 128.MB() / SectorSize - 1, endSector);
            await AssertFiles(testCommandHelper, path, TableType, files);
        }
        finally
        {
            DeleteVhd(path);
        }
    }
}

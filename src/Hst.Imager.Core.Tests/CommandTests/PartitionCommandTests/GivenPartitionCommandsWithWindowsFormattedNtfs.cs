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
using Hst.Imager.Core.FileSystems.Ntfs;
using Hst.Imager.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.PartitionCommandTests;

/// <summary>
/// Tests moving and resizing ntfs partition formatted by Windows, which has a different layout than ntfs formatted
/// by DiscUtils: $MFT placed in middle of volume, non-resident sparse $BadClus:$Bad, $UsnJrnl and more.
/// Test data is a 1 GB vhd with mbr partition table and a 1 GB ntfs partition at sector 2048 formatted with
/// Windows Explorer, which has 100 files in directories.
/// </summary>
public class GivenPartitionCommandsWithWindowsFormattedNtfs : NtfsPartitionTestBase
{
    private const PartitionTableType TableType = PartitionTableType.MasterBootRecord;
    private const long StartSector = 2048;
    private const int FileCount = 100;

    private static string ExtractVhd()
    {
        var path = $"{Guid.NewGuid()}.vhd";
        using var zipArchive = ZipFile.OpenRead(Path.Combine("TestData", "mbr",
            "1gb-mbr-ntfs-windows-formatted-with-data.zip"));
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
    public async Task When_ReadingFileSystem_Then_LayoutIsWindowsFormattedNtfs()
    {
        // arrange - windows formatted ntfs vhd
        var path = ExtractVhd();
        try
        {
            using var testCommandHelper = new TestCommandHelper();

            // act - read files, $MFT position and $BadClus record
            var files = await ReadFiles(testCommandHelper, path, TableType);
            var mftLastCluster = await GetMftLastCluster(testCommandHelper, path, TableType);
            var badClusters = await ReadRecord(testCommandHelper, path, TableType, NtfsSystemFile.BadClusters);

            // assert - files exist, $MFT is placed in middle of volume and $BadClus:$Bad is non-resident
            Assert.Equal(FileCount, files.Count);
            Assert.True(mftLastCluster * 4096 > 256.MB());
            var bad = badClusters.GetAttribute(NtfsAttributeType.Data, "$Bad");
            Assert.NotNull(bad);
            Assert.True(bad.IsNonResident);
            await CheckFileSystem(testCommandHelper, path, TableType);
        }
        finally
        {
            DeleteVhd(path);
        }
    }

    [Fact]
    public async Task When_ShrinkingPartitionBeforeMft_Then_MftIsRelocatedAndFilesAreKept()
    {
        // arrange - windows formatted ntfs vhd and files in it
        var path = ExtractVhd();
        try
        {
            using var testCommandHelper = new TestCommandHelper();
            var files = await ReadFiles(testCommandHelper, path, TableType);
            Assert.True(await GetClustersRelocated(testCommandHelper, path, TableType, 64.MB()) > 0);

            // act - shrink partition to 64 MB, which is before $MFT
            var result = await Resize(testCommandHelper, path, 64.MB());

            // assert - partition and file system are shrunk, $MFT is relocated and files are kept
            Assert.True(result.IsSuccess, result.Error?.Message);
            var (startSector, endSector) = await ReadPartition(testCommandHelper, path, TableType);
            Assert.Equal(StartSector, startSector);
            Assert.Equal(StartSector + 64.MB() / SectorSize - 1, endSector);
            Assert.True(await GetMftLastCluster(testCommandHelper, path, TableType) * 4096 < 64.MB());
            await AssertFileSystem(testCommandHelper, path, TableType, files);
            Assert.Equal(files.Keys.Order(), (await ReadFiles(testCommandHelper, path, TableType)).Keys.Order());

            // assert - new file can be written
            var newFiles = new Dictionary<string, byte[]> { ["new.bin"] = CreateFileData(20 * 1024 * 1024, 1) };
            await WriteFiles(testCommandHelper, path, TableType, newFiles);
            await AssertFileSystem(testCommandHelper, path, TableType, files.Concat(newFiles).ToDictionary());
        }
        finally
        {
            DeleteVhd(path);
        }
    }

    [Fact]
    public async Task When_ShrinkingPartitionToMinSize_Then_FileSystemIsShrunkAndFilesAreKept()
    {
        // arrange - windows formatted ntfs vhd, files in it and min size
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
            await AssertFileSystem(testCommandHelper, path, TableType, files);
        }
        finally
        {
            DeleteVhd(path);
        }
    }

    [Fact]
    public async Task When_ShrinkingAndExpandingPartition_Then_FileSystemIsExpandedAndFilesAreKept()
    {
        // arrange - windows formatted ntfs vhd shrunk to 128 MB
        var path = ExtractVhd();
        try
        {
            using var testCommandHelper = new TestCommandHelper();
            var files = await ReadFiles(testCommandHelper, path, TableType);
            var shrinkResult = await Resize(testCommandHelper, path, 128.MB());
            Assert.True(shrinkResult.IsSuccess, shrinkResult.Error?.Message);

            // act - expand partition to all available space
            var result = await Resize(testCommandHelper, path, 0);

            // assert - partition and file system are expanded, $BadClus:$Bad covers all clusters and files are kept
            Assert.True(result.IsSuccess, result.Error?.Message);
            var (_, endSector) = await ReadPartition(testCommandHelper, path, TableType);
            Assert.True((endSector - StartSector + 1) * SectorSize > 900.MB());
            await AssertFileSystem(testCommandHelper, path, TableType, files);
            var bootSector = NtfsBootSector.Parse((await ReadBootSectors(testCommandHelper, path, TableType))
                .BootSector).Value;
            var clusters = bootSector.TotalSectors / bootSector.SectorsPerCluster;
            var bad = (await ReadRecord(testCommandHelper, path, TableType, NtfsSystemFile.BadClusters))
                .GetAttribute(NtfsAttributeType.Data, "$Bad");
            Assert.Equal(clusters, bad.LastVcn + 1);
            Assert.Equal(clusters * bootSector.BytesPerSector * bootSector.SectorsPerCluster, bad.DataSize);

            // assert - large file can be written using new space
            var newFiles = new Dictionary<string, byte[]> { ["new.bin"] = CreateFileData(300 * 1024 * 1024, 1) };
            await WriteFiles(testCommandHelper, path, TableType, newFiles);
            await AssertFileSystem(testCommandHelper, path, TableType, files.Concat(newFiles).ToDictionary());
        }
        finally
        {
            DeleteVhd(path);
        }
    }

    [Fact]
    public async Task When_ShrinkingAndMovingPartition_Then_FileSystemIsMovedAndFilesAreKept()
    {
        // arrange - windows formatted ntfs vhd shrunk to 200 MB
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

            // assert - partition is moved with hidden sectors updated and files are kept
            Assert.True(result.IsSuccess, result.Error?.Message);
            var (startSector, endSector) = await ReadPartition(testCommandHelper, path, TableType);
            Assert.Equal(newStartSector, startSector);
            Assert.Equal(newStartSector + 200.MB() / SectorSize - 1, endSector);
            await AssertFileSystem(testCommandHelper, path, TableType, files);
        }
        finally
        {
            DeleteVhd(path);
        }
    }

    [Fact]
    public async Task When_MovingAndShrinkingPartition_Then_FileSystemIsMovedAndShrunkAndFilesAreKept()
    {
        // arrange - windows formatted ntfs vhd and files in it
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
            await AssertFileSystem(testCommandHelper, path, TableType, files);
        }
        finally
        {
            DeleteVhd(path);
        }
    }
}

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Hst.Amiga.Extensions;
using Hst.Amiga.RigidDiskBlocks;
using Hst.Core.Extensions;
using Hst.Imager.Core.Caching;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.Commands.GptCommands;
using Hst.Imager.Core.Commands.RdbCommands;
using Hst.Imager.Core.Models;
using Hst.Imager.Core.Models.FileSystems;
using Hst.Imager.Core.UaeMetadatas;
using Hst.Imager.Core.Volumes;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.FsCommandTests;

/// <summary>
/// Base for tests of fs commands updating information of existing entries.
/// </summary>
public abstract class FsEntryCommandTestBase
{
    protected const string Adf = "ADF";

    /// <summary>
    /// Create Amiga formatted media with given directories and files. Directories end with "/".
    /// </summary>
    /// <returns>Path to root directory of file system.</returns>
    protected static async Task<string> CreateAmigaMedia(TestCommandHelper testCommandHelper, string dosType,
        params string[] paths)
    {
        string rootPath;
        if (dosType == Adf)
        {
            var adfPath = $"{Guid.NewGuid()}.adf";
            testCommandHelper.AddTestMedia(adfPath, Amiga.FloppyDiskConstants.DoubleDensity.Size);
            await AdfTestHelper.CreateFormattedAdfDisk(testCommandHelper, adfPath);
            rootPath = adfPath;
        }
        else
        {
            var diskPath = $"{Guid.NewGuid()}.vhd";
            testCommandHelper.AddTestMedia(diskPath, 0);
            await CreateRdbFormattedDisk(testCommandHelper, diskPath, dosType);
            rootPath = Path.Combine(diskPath, "rdb", "1");
        }

        await CreateEntries(testCommandHelper, rootPath, paths);
        return rootPath;
    }

    private static async Task CreateRdbFormattedDisk(TestCommandHelper testCommandHelper, string diskPath,
        string dosType)
    {
        var dosTypeBytes = Encoding.ASCII.GetBytes(dosType[..3]).Concat([(byte)(dosType[3] - '0')]).ToArray();
        var fileSystemBytes = dosType[..3] switch
        {
            "PFS" => await File.ReadAllBytesAsync(TestHelper.Pfs3AioPath),
            "SFS" => new byte[] { 0x0, 0x0, 0x03, 0xf3 }
                .Concat(Encoding.ASCII.GetBytes("$VER: SmartFilesystem 1.279 (23.12.2007)")).ToArray(),
            _ => dosType == "DOS7" ? TestHelper.FastFileSystemDos7Bytes : TestHelper.FastFileSystemDos3Bytes
        };

        var diskSize = 20.MB();
        var mediaResult = await testCommandHelper.GetWritableFileMedia(diskPath, size: diskSize, create: true);
        using (var media = mediaResult.Value)
        {
            var rigidDiskBlock = RigidDiskBlock.Create(diskSize.ToUniversalSize());
            rigidDiskBlock.AddFileSystem(dosTypeBytes, fileSystemBytes).AddPartition("DH0", bootable: true);
            await RigidDiskBlockWriter.WriteBlock(rigidDiskBlock, media.Stream);
        }

        var result = await new RdbPartFormatCommand(new NullLogger<RdbPartFormatCommand>(), testCommandHelper, [],
            diskPath, 1, "Workbench", false, string.Empty, string.Empty).Execute(CancellationToken.None);
        Assert.True(result.IsSuccess, result.Error?.Message);
    }

    /// <summary>
    /// Create Guid Partition Table disk with a formatted partition.
    /// </summary>
    /// <returns>Path to root directory of file system.</returns>
    protected static async Task<string> CreateGptMedia(TestCommandHelper testCommandHelper, string fileSystem)
    {
        var diskPath = $"{Guid.NewGuid()}.vhd";
        testCommandHelper.AddTestMedia(diskPath, 0);
        await TestHelper.CreateGptDisk(testCommandHelper, diskPath, 100 * 1024 * 1024);
        var addResult = await new GptPartAddCommand(new NullLogger<GptPartAddCommand>(), testCommandHelper, [],
            diskPath, fileSystem, "TEST", new Models.Size(0, Unit.Bytes), null, null).Execute(CancellationToken.None);
        Assert.True(addResult.IsSuccess, addResult.Error?.Message);
        var formatResult = await new GptPartFormatCommand(new NullLogger<GptPartFormatCommand>(), testCommandHelper,
            [], diskPath, 1, Enum.Parse<GptPartType>(fileSystem, true), "TEST").Execute(CancellationToken.None);
        Assert.True(formatResult.IsSuccess, formatResult.Error?.Message);
        return Path.Combine(diskPath, "gpt", "1");
    }

    /// <summary>
    /// Create directories and files. Directories end with "/".
    /// </summary>
    protected static async Task CreateEntries(TestCommandHelper testCommandHelper, string rootPath, string[] paths)
    {
        using var appCache = new MemoryAppCache();
        using (var volumeFactory = new VolumeFactory(testCommandHelper, [], new UaeMetadataHelper(appCache)))
        {
            var volumePathResult = await volumeFactory.Open(rootPath, VolumeAccess.Write);
            Assert.True(volumePathResult.IsSuccess, volumePathResult.Error?.Message);
            var (volume, _) = volumePathResult.Value;

            foreach (var path in paths)
            {
                var pathComponents = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                var result = path.EndsWith('/')
                    ? await volume.CreateDirectory(pathComponents)
                    : await volume.WriteFile(pathComponents, new MemoryStream([1, 2, 3]), false);
                Assert.True(result.IsSuccess, result.Error?.Message);
            }

            await volume.Flush();
        }

        testCommandHelper.ClearActiveMedias();
    }

    /// <summary>
    /// Get entry from volume opened again.
    /// </summary>
    protected static async Task<Entry> GetEntry(TestCommandHelper testCommandHelper, string path,
        UaeMetadata uaeMetadata = UaeMetadata.None)
    {
        testCommandHelper.ClearActiveMedias();

        using var appCache = new MemoryAppCache();
        using var volumeFactory = new VolumeFactory(testCommandHelper, [], new UaeMetadataHelper(appCache),
            uaeMetadata);
        var volumePathResult = await volumeFactory.Open(path, VolumeAccess.Read);
        Assert.True(volumePathResult.IsSuccess, volumePathResult.Error?.Message);
        var (volume, pathComponents) = volumePathResult.Value;
        var entryResult = await volume.GetEntry(pathComponents);
        Assert.True(entryResult.IsSuccess, entryResult.Error?.Message);
        return entryResult.Value;
    }

    /// <summary>
    /// List names of entries in directory from volume opened again.
    /// </summary>
    protected static async Task<string[]> ListEntryNames(TestCommandHelper testCommandHelper, string path)
    {
        testCommandHelper.ClearActiveMedias();

        using var appCache = new MemoryAppCache();
        using var volumeFactory = new VolumeFactory(testCommandHelper, [], new UaeMetadataHelper(appCache));
        var volumePathResult = await volumeFactory.Open(path, VolumeAccess.Read);
        Assert.True(volumePathResult.IsSuccess, volumePathResult.Error?.Message);
        var (volume, pathComponents) = volumePathResult.Value;
        var entriesResult = await volume.ListEntries(pathComponents);
        Assert.True(entriesResult.IsSuccess, entriesResult.Error?.Message);
        return entriesResult.Value.Select(x => x.Name).ToArray();
    }

    protected static string GetComment(Entry entry) =>
        entry.Properties.TryGetValue(Core.Constants.EntryPropertyNames.Comment, out var comment)
            ? comment ?? string.Empty
            : string.Empty;

    protected static string GetProtectionBits(Entry entry) =>
        entry.Properties.TryGetValue(Core.Constants.EntryPropertyNames.ProtectionBits, out var protectionBits)
            ? protectionBits
            : null;

    /// <summary>
    /// Create a zip archive.
    /// </summary>
    protected static async Task CreateZip(string path)
    {
        await using var zip = await System.IO.Compression.ZipFile.OpenAsync(path,
            System.IO.Compression.ZipArchiveMode.Create);
        zip.CreateEntry("file1.txt");
    }
}

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;
using Hst.Imager.Core.Caching;
using Hst.Imager.Core.UaeMetadatas;
using Hst.Imager.Core.Volumes;

namespace Hst.Imager.Core.Commands.FsCommands;

/// <summary>
/// Create link in Amiga file system.
/// </summary>
/// <param name="linkPath">Path to link to create in physical drive or image file.</param>
/// <param name="targetPath">Path to existing entry in same file system relative to directory of link or absolute
/// starting with "/".</param>
public class FsMkLinkCommand(ICommandHelper commandHelper,
    IEnumerable<IPhysicalDrive> physicalDrives, string linkPath, string targetPath)
    : FsCommandBase(commandHelper, physicalDrives)
{
    public override async Task<Result> Execute(CancellationToken token)
    {
        OnInformationMessage($"Creating link '{linkPath}' to '{targetPath}'");

        using var appCache = new MemoryAppCache();
        using var volumeFactory = CreateVolumeFactory(new UaeMetadataHelper(appCache), UaeMetadata.None);

        var volumePathResult = await volumeFactory.Open(linkPath, VolumeAccess.Write);
        if (volumePathResult.IsFaulted)
        {
            return new Result(volumePathResult.Error);
        }

        var (volume, pathComponents) = volumePathResult.Value;

        var createLinkResult = await volume.CreateLink(pathComponents, targetPath);
        if (createLinkResult.IsFaulted)
        {
            return createLinkResult;
        }

        await volume.Flush();

        return new Result();
    }
}

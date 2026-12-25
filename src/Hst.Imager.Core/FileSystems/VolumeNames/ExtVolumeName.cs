using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;
using Hst.Imager.Core.FileSystems.Ext;

namespace Hst.Imager.Core.FileSystems.VolumeNames;

/// <summary>
/// Changes volume name of ext2, ext3 and ext4 file systems, which is stored in superblock. Only primary superblock is
/// changed like tune2fs, backup superblocks are updated by e2fsck when needed.
/// </summary>
internal static class ExtVolumeName
{
    public static async Task<Result> Change(Stream stream, long offset, string name, CancellationToken token)
    {
        var superBlockResult = await ExtVolume.ReadSuperBlock(stream, offset, token);
        if (superBlockResult.IsFaulted)
        {
            return new Result(superBlockResult.Error);
        }

        var superBlock = superBlockResult.Value;
        if (superBlock.HasIncompat(ExtFeatures.IncompatJournalDev))
        {
            return new Result(new Error("Volume name of an ext journal device can't be changed"));
        }

        // journal can have a copy of superblock, which overwrites volume name when it's recovered
        if (superBlock.HasIncompat(ExtFeatures.IncompatRecover))
        {
            return new Result(new Error(
                "Ext file system wasn't cleanly unmounted and its journal needs recovery. Mount and unmount it or run e2fsck on Linux and try again"));
        }

        if (superBlock.HasMetadataCsum && superBlock.Checksum != superBlock.CalculateChecksum())
        {
            return new Result(new Error("Ext superblock has an invalid checksum"));
        }

        superBlock.VolumeName = name;
        superBlock.UpdateChecksum();

        stream.Seek(offset + ExtSuperBlock.Offset, SeekOrigin.Begin);
        await stream.WriteAsync(superBlock.Data, CancellationToken.None);
        await stream.FlushAsync(CancellationToken.None);
        return new Result();
    }
}

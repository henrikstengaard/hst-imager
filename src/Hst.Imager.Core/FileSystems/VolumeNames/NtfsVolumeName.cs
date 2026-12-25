using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Ntfs;
using DiscUtils.Streams;
using Hst.Core;
using Hst.Imager.Core.FileSystems.Ntfs;

namespace Hst.Imager.Core.FileSystems.VolumeNames;

/// <summary>
/// Changes volume name of NTFS file systems, which is stored in volume name attribute of $Volume.
/// </summary>
internal static class NtfsVolumeName
{
    public const int MaxLength = 32;

    public static async Task<Result> Change(Stream stream, long offset, string name, CancellationToken token)
    {
        var volumeResult = await NtfsVolume.Open(stream, offset, token);
        if (volumeResult.IsFaulted)
        {
            return new Result(volumeResult.Error);
        }

        // changes are lost or damage file system, if log file is replayed or Windows is resumed from hibernation
        var volume = volumeResult.Value;
        var checkResult = await NtfsSafety.CheckVolume(volume, token);
        if (checkResult.IsFaulted)
        {
            return checkResult;
        }

        var hibernationResult = await CheckHibernation(volume, token);
        if (hibernationResult.IsFaulted)
        {
            return hibernationResult;
        }

        var recordResult = await volume.ReadRecord(NtfsSystemFile.Volume, token);
        if (recordResult.IsFaulted)
        {
            return new Result(recordResult.Error);
        }

        var record = recordResult.Value;
        var updateResult = record.SetResidentValue(NtfsAttributeType.VolumeName, Encoding.Unicode.GetBytes(name));
        if (updateResult.IsFaulted)
        {
            return updateResult;
        }

        await volume.WriteRecord(record);
        await stream.FlushAsync(CancellationToken.None);
        return new Result();
    }

    private static async Task<Result> CheckHibernation(NtfsVolume volume, CancellationToken token)
    {
        const string hibernationFile = "hiberfil.sys";
        long recordNumber;
        try
        {
            var size = Math.Min(volume.ClusterCount * volume.ClusterSize, volume.Stream.Length - volume.Offset);
            using var volumeStream = new SubStream(volume.Stream, volume.Offset, size);
            using var fileSystem = new NtfsFileSystem(volumeStream);
            if (!fileSystem.FileExists(hibernationFile))
            {
                return new Result();
            }

            // upper 16 bits of file id is sequence number
            recordNumber = fileSystem.GetFileId(hibernationFile) & 0xffffffffffff;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return new Result(new Error($"NTFS root directory can't be read: {e.Message}"));
        }

        var recordResult = await volume.ReadRecord(recordNumber, token);
        return recordResult.IsFaulted
            ? new Result(recordResult.Error)
            : await NtfsSafety.CheckHibernationFile(volume, recordResult.Value, token);
    }
}

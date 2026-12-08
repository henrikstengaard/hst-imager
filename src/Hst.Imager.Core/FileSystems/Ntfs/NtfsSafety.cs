using System;
using System.Buffers.Binary;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;

namespace Hst.Imager.Core.FileSystems.Ntfs;

/// <summary>
/// Checks NTFS volume can safely be resized: volume isn't dirty, Windows isn't hibernated and log file is clean.
/// </summary>
public static class NtfsSafety
{
    private const ushort VolumeFlagDirty = 0x0001;
    private const ushort RestartVolumeIsClean = 0x0002;
    private const ushort LogFileNoClient = 0xffff;

    public static async Task<Result> CheckVolume(NtfsVolume volume, CancellationToken token)
    {
        var volumeResult = await volume.ReadRecord(NtfsSystemFile.Volume, token);
        if (volumeResult.IsFaulted)
        {
            return new Result(volumeResult.Error);
        }

        var information = volumeResult.Value.GetAttribute(NtfsAttributeType.VolumeInformation);
        if (information is not { IsNonResident: false } || information.ValueLength < 12)
        {
            return new Result(new Error("$Volume doesn't have volume information"));
        }

        var value = volumeResult.Value.GetResidentValue(information);
        var majorVersion = value[8];
        var minorVersion = value[9];
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(value[0x0a..]);
        if (majorVersion != 3 || minorVersion > 1)
        {
            return new Result(new Error($"NTFS version {majorVersion}.{minorVersion} isn't supported"));
        }

        if ((flags & VolumeFlagDirty) != 0)
        {
            return new Result(new Error(
                "NTFS file system is marked dirty. Run chkdsk /f on Windows to repair file system and try again"));
        }

        return await CheckLogFile(volume, token);
    }

    /// <summary>
    /// Check restart area of log file, which must not have log clients in use unless volume is marked clean. Log file
    /// without restart page, e.g. filled with 0xff by formatters, is clean.
    /// </summary>
    private static async Task<Result> CheckLogFile(NtfsVolume volume, CancellationToken token)
    {
        var recordResult = await volume.ReadRecord(NtfsSystemFile.LogFile, token);
        if (recordResult.IsFaulted)
        {
            return new Result(recordResult.Error);
        }

        var data = recordResult.Value.GetAttribute(NtfsAttributeType.Data);
        if (data is not { IsNonResident: true } || data.DataSize < 512)
        {
            return new Result(new Error("$LogFile doesn't have non-resident data"));
        }

        var page = new byte[512];
        await volume.ReadData(data.Runs, 0, page, 0, page.Length, token);
        var magic = Encoding.ASCII.GetString(page, 0, 4);
        if (magic != "RSTR" && magic != "CHKD")
        {
            return page.All(x => x == 0xff) || page.All(x => x == 0)
                ? new Result()
                : new Result(new Error("$LogFile doesn't have a valid restart page"));
        }

        var restartAreaOffset = BinaryPrimitives.ReadUInt16LittleEndian(page.AsSpan(0x18));
        if (restartAreaOffset + 0x10 > page.Length - 2)
        {
            return new Result(new Error("$LogFile has invalid restart area"));
        }

        var clientInUseList = BinaryPrimitives.ReadUInt16LittleEndian(page.AsSpan(restartAreaOffset + 0x0c));
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(page.AsSpan(restartAreaOffset + 0x0e));
        if (clientInUseList != LogFileNoClient && (flags & RestartVolumeIsClean) == 0)
        {
            return new Result(new Error(
                "NTFS file system wasn't cleanly unmounted. Windows must be shut down completely with Fast Startup disabled, or run chkdsk /f, before NTFS file system can be resized"));
        }

        return new Result();
    }

    /// <summary>
    /// Check hibernation file isn't active. Windows hibernation and Fast Startup leave file system state in
    /// memory, which is written back on resume and damages file system changed while hibernated.
    /// </summary>
    public static async Task<Result> CheckHibernationFile(NtfsVolume volume, NtfsFileRecord record,
        CancellationToken token)
    {
        if (!IsHibernationFile(record))
        {
            return new Result();
        }

        var data = record.GetAttribute(NtfsAttributeType.Data);
        if (data is not { IsNonResident: true } || data.DataSize < 4 || data.InitializedSize < 4)
        {
            return new Result();
        }

        var header = new byte[4];
        await volume.ReadData(data.Runs, 0, header, 0, header.Length, token);
        var signature = Encoding.ASCII.GetString(header).ToLowerInvariant();
        return signature is "hibr" or "wake"
            ? new Result(new Error(
                "Windows is hibernated or Fast Startup is enabled. Windows must be shut down completely with Fast Startup disabled before NTFS file system can be resized"))
            : new Result();
    }

    private static bool IsHibernationFile(NtfsFileRecord record)
    {
        if (record.BaseRecord != 0)
        {
            return false;
        }

        foreach (var attribute in record.Attributes.Where(x =>
                     x.Type == NtfsAttributeType.FileName && !x.IsNonResident && x.ValueLength >= 0x42))
        {
            var value = record.GetResidentValue(attribute);
            var parent = (long)(BinaryPrimitives.ReadUInt64LittleEndian(value) & 0xffffffffffff);
            var nameLength = value[0x40];
            if (parent != NtfsSystemFile.Root || 0x42 + nameLength * 2 > value.Length)
            {
                continue;
            }

            var name = Encoding.Unicode.GetString(value.Slice(0x42, nameLength * 2));
            if (string.Equals(name, "hiberfil.sys", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}

using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Hst.Imager.Core.FileSystems.Ntfs.Doctor;

/// <summary>
/// Checking volume state and log file.
/// </summary>
public partial class NtfsDoctor
{
    /// <summary>
    /// Check volume information in $Volume and restart area in $LogFile.
    /// </summary>
    private async Task CheckVolumeState(CancellationToken token)
    {
        var volumeResult = await Volume.ReadRecord(NtfsSystemFile.Volume, token);
        var information = volumeResult.IsSuccess
            ? volumeResult.Value.GetAttribute(NtfsAttributeType.VolumeInformation)
            : null;
        if (information is not { IsNonResident: false } || information.ValueLength < 12)
        {
            _repairBlocked = "$Volume doesn't have volume information";
            AddIssue("VolumeInformation", NtfsSystemFile.Volume, null, "$Volume doesn't have volume information",
                canFix: false);
        }
        else
        {
            var value = volumeResult.Value.GetResidentValue(information);
            var majorVersion = value[8];
            var minorVersion = value[9];
            var flags = BinaryPrimitives.ReadUInt16LittleEndian(value[0x0a..]);
            if (majorVersion != 3 || minorVersion > 1)
            {
                _repairBlocked = $"NTFS version {majorVersion}.{minorVersion} isn't supported";
                AddIssue("Version", NtfsSystemFile.Volume, null,
                    $"NTFS version {majorVersion}.{minorVersion} isn't supported, file system can't be repaired",
                    warning: true, canFix: false);
            }

            if ((flags & VolumeFlagDirty) != 0)
            {
                AddIssue("VolumeDirty", NtfsSystemFile.Volume, null,
                    "Volume is marked dirty, Windows runs chkdsk at next mount", canFix: false, info: true);
            }
        }

        var logFileMessage = await CheckLogFile(token);
        if (logFileMessage != null)
        {
            AddIssue("LogFile", NtfsSystemFile.LogFile, null, logFileMessage, warning: true, canFix: false);
        }
    }

    /// <summary>
    /// Check restart area of log file. Returns message, if log file has pending transactions or is invalid.
    /// </summary>
    private async Task<string> CheckLogFile(CancellationToken token)
    {
        var recordResult = await Volume.ReadRecord(NtfsSystemFile.LogFile, token);
        var data = recordResult.IsSuccess ? recordResult.Value.GetAttribute(NtfsAttributeType.Data) : null;
        if (data is not { IsNonResident: true } || data.DataSize < 512)
        {
            return "$LogFile doesn't have non-resident data";
        }

        var page = new byte[512];
        try
        {
            await Volume.ReadData(data.Runs, 0, page, 0, page.Length, token);
        }
        catch (IOException e)
        {
            return $"$LogFile can't be read: {e.Message}";
        }

        var magic = Encoding.ASCII.GetString(page, 0, 4);
        if (magic != "RSTR" && magic != "CHKD")
        {
            return page.All(x => x == 0xff) || page.All(x => x == 0)
                ? null
                : "$LogFile doesn't have a valid restart page";
        }

        var restartAreaOffset = BinaryPrimitives.ReadUInt16LittleEndian(page.AsSpan(0x18));
        if (restartAreaOffset + 0x10 > page.Length - 2)
        {
            return "$LogFile has invalid restart area";
        }

        var clientInUseList = BinaryPrimitives.ReadUInt16LittleEndian(page.AsSpan(restartAreaOffset + 0x0c));
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(page.AsSpan(restartAreaOffset + 0x0e));
        return clientInUseList != LogFileNoClient && (flags & RestartVolumeIsClean) == 0
            ? "File system wasn't cleanly unmounted and $LogFile has pending transactions, which are discarded, if repair writes changes"
            : null;
    }
}

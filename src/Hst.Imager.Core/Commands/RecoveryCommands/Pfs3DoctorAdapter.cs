using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Hst.Amiga.FileSystems.Salvage;
using Hst.Amiga.RigidDiskBlocks;
using Pfs3Doctor = Hst.Amiga.FileSystems.Pfs3.Doctor;

namespace Hst.Imager.Core.Commands.RecoveryCommands;

internal class Pfs3DoctorAdapter(Stream stream, PartitionBlock partitionBlock,
    FileSystemDoctorCallbacks callbacks) : IFileSystemDoctorAdapter
{
    /// <summary>
    /// Maximum number of repair passes, as some errors are only fixed by another repair pass.
    /// </summary>
    private const int MaxRepairPasses = 3;

    public string Name => $"PFS3 ({partitionBlock.DosTypeFormatted})";

    public bool UsesUaeMetadata => true;

    private Pfs3Doctor.Volume OpenVolume(bool reportProgress)
    {
        var volume = Pfs3Doctor.Pfs3Doctor.OpenVolume(stream, partitionBlock);
        var maxByLevel = new Dictionary<int, long>();
        var partitionSize = (long)(partitionBlock.HighCyl - partitionBlock.LowCyl + 1) * partitionBlock.Surfaces *
                            partitionBlock.BlocksPerTrack * 512;
        volume.ShowMsg = callbacks.Log;
        volume.Status = (level, message, max) =>
        {
            maxByLevel[level] = max;
            if (!string.IsNullOrWhiteSpace(message))
            {
                callbacks.Log(message);
            }
        };
        volume.Progress = (level, progress) =>
        {
            // progress is reported relative to max for level, which is scaled to partition size
            if (reportProgress && maxByLevel.TryGetValue(level, out var max) && max > 0)
            {
                callbacks.Progress(Math.Min(progress, max) * partitionSize / max, partitionSize);
            }
        };

        // repair is confirmed before running doctor, so questions are answered ok
        volume.AskUser = (message, _, _) =>
        {
            callbacks.Log($"{message} (answered ok)");
            return true;
        };
        return volume;
    }

    public async Task Check(RecoveryReport report, bool repair, CancellationToken token)
    {
        // check boot and root blocks are displaced, e.g. written at wrong offset
        var rootBlockResult = await Pfs3Doctor.Pfs3Doctor.RestoreRootBlock(stream, partitionBlock, false,
            Pfs3Doctor.Pfs3Doctor.DefaultMaxDisplacementSectors, token);
        foreach (var message in rootBlockResult.Messages)
        {
            callbacks.Log(message);
        }

        if (!rootBlockResult.RootBlockValid)
        {
            if (!rootBlockResult.Found)
            {
                callbacks.AddIssue(RecoveryIssueLevel.Error,
                    "Root block is invalid and no displaced copy of boot and root blocks was found", null, null,
                    false);
            }
            else if (!repair)
            {
                callbacks.AddIssue(RecoveryIssueLevel.Error,
                    $"Root block is invalid, displaced copy found at sector {rootBlockResult.SourceSector} ({rootBlockResult.DisplacedSectors} sectors displaced)",
                    rootBlockResult.SourceSector, null, false);
            }
            else
            {
                var restoreResult = await Pfs3Doctor.Pfs3Doctor.RestoreRootBlock(stream, partitionBlock, true,
                    Pfs3Doctor.Pfs3Doctor.DefaultMaxDisplacementSectors, token);
                foreach (var message in restoreResult.Messages)
                {
                    callbacks.Log(message);
                }

                callbacks.AddIssue(RecoveryIssueLevel.Error,
                    $"Root block is invalid, displaced copy found at sector {restoreResult.SourceSector} ({restoreResult.DisplacedSectors} sectors displaced)",
                    restoreResult.SourceSector, null, restoreResult.Restored);
                report.Written |= restoreResult.Restored;
            }
        }

        if (!rootBlockResult.RootBlockValid && !(repair && rootBlockResult.Found))
        {
            // doctor can't check volume without a valid root block
            return;
        }

        var volume = OpenVolume(true);
        var doctor = await Pfs3Doctor.Pfs3Doctor.Run(volume,
            repair ? Pfs3Doctor.Mode.Repair : Pfs3Doctor.Mode.Check, false, token);

        var stats = doctor.Stats;
        report.DirectoriesFound = stats.NumDirs;
        report.FilesFound = stats.NumFiles;
        report.AddStat("Directories", stats.NumDirs);
        report.AddStat("Files", stats.NumFiles);
        report.AddStat("Hard links", stats.NumHardLink);
        report.AddStat("Soft links", stats.NumSoftLink);
        report.AddStat("Fragmented files", stats.FragmentedFiles);
        report.AddStat("Blocks checked", stats.BlocksChecked);
        report.AddStat("Doctor result", doctor.Result);

        var errorsFound = stats.NumErrors;
        var remainingErrors = errorsFound;
        var written = repair && stats.ErrorsFixed > 0;

        if (repair && errorsFound > 0 && doctor.Result == Pfs3Doctor.Error.None)
        {
            // errors fixed reported by doctor isn't reliable, so repaired volume is checked to find errors left.
            // more repair passes are done, while errors are left and repair is making progress
            for (var pass = 2;; pass++)
            {
                callbacks.Log("Verifying repaired file system");
                var verify = await Pfs3Doctor.Pfs3Doctor.Run(OpenVolume(false), Pfs3Doctor.Mode.Check, false,
                    token);
                var previousErrors = remainingErrors;
                remainingErrors = verify.Stats.NumErrors;
                callbacks.Log($"{remainingErrors} error(s) left after repair");

                if (remainingErrors == 0 || pass > MaxRepairPasses || remainingErrors >= previousErrors ||
                    verify.Result != Pfs3Doctor.Error.None)
                {
                    break;
                }

                callbacks.Log($"Starting repair pass {pass}");
                var repairPass = await Pfs3Doctor.Pfs3Doctor.Run(OpenVolume(true), Pfs3Doctor.Mode.Repair, false,
                    token);
                written |= repairPass.Stats.ErrorsFixed > 0;
            }
        }

        if (errorsFound > 0 || remainingErrors > 0)
        {
            var fixedErrors = repair ? Math.Max(0, errorsFound - remainingErrors) : 0;
            if (fixedErrors > 0)
            {
                callbacks.AddIssue(RecoveryIssueLevel.Error,
                    $"{fixedErrors} error(s) found and fixed, see log for details", null, null, true);
            }

            if (remainingErrors > 0)
            {
                callbacks.AddIssue(RecoveryIssueLevel.Error,
                    $"{remainingErrors} error(s) {(repair ? "left after repair" : "found")}, see log for details",
                    null, null, false);
            }
        }

        switch (doctor.Result)
        {
            case Pfs3Doctor.Error.None:
                break;
            case Pfs3Doctor.Error.Aborted:
                report.Aborted = true;
                break;
            default:
                callbacks.AddIssue(RecoveryIssueLevel.Error, $"Doctor stopped with error '{doctor.Result}'", null,
                    null, false);
                break;
        }

        report.Written |= written;
    }

    public Task<SalvageResult> Salvage(ISalvageTarget target, SalvageOptions options, CancellationToken token) =>
        Pfs3Doctor.Pfs3Doctor.Salvage(OpenVolume(false), target, options, token);
}

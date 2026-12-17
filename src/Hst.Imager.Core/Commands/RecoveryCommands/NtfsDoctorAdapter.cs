using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Amiga.FileSystems.Salvage;
using Hst.Imager.Core.FileSystems.Ntfs.Doctor;

namespace Hst.Imager.Core.Commands.RecoveryCommands;

internal class NtfsDoctorAdapter(Stream stream, long offset, long size, FileSystemDoctorCallbacks callbacks)
    : IFileSystemDoctorAdapter
{
    public string Name => "NTFS";

    public bool UsesUaeMetadata => false;

    public async Task Check(RecoveryReport report, bool repair, CancellationToken token)
    {
        callbacks.Progress(0, 0);

        var doctor = await NtfsDoctor.Run(stream, offset, size, repair ? NtfsDoctorMode.Repair : NtfsDoctorMode.Check,
            callbacks.Log, callbacks.Progress, token);

        if (doctor.Failed)
        {
            foreach (var issue in doctor.Issues)
            {
                callbacks.AddIssue(RecoveryIssueLevel.Error, issue.Message, null, issue.Path, false);
            }

            return;
        }

        // information issues like volume marked dirty don't affect result and are added as is
        foreach (var issue in doctor.Issues.Where(x => x.Info))
        {
            callbacks.AddIssue(RecoveryIssueLevel.Info, $"{issue.Type}: {issue.Message}", issue.Block, issue.Path,
                false);
        }

        await DoctorIssues.Add(callbacks, repair, ToDoctorIssues(doctor.Issues), async () =>
            ToDoctorIssues((await NtfsDoctor.Run(stream, offset, size, NtfsDoctorMode.Check, callbacks.Log, null,
                token)).Issues));

        var stats = doctor.Stats;
        report.DirectoriesFound = stats.Directories;
        report.FilesFound = stats.Files;
        report.AddStat("Directories", stats.Directories);
        report.AddStat("Files", stats.Files);
        report.AddStat("MFT records", stats.Records);
        report.AddStat("MFT records in use", stats.RecordsInUse);
        report.AddStat("Cluster size", stats.ClusterSize);
        report.AddStat("Clusters", stats.Clusters);
        report.AddStat("Used clusters", stats.UsedClusters);
        report.AddStat("Free clusters", stats.FreeClusters);
        report.AddStat("Bad clusters", stats.BadClusters);

        report.Written |= doctor.Written;
    }

    public Task<SalvageResult> Salvage(ISalvageTarget target, SalvageOptions options, CancellationToken token) =>
        NtfsSalvager.Salvage(stream, offset, size, target, options, token);

    private static IList<DoctorIssue> ToDoctorIssues(IEnumerable<NtfsIssue> issues) =>
        issues.Where(x => !x.Info)
            .Select(x => new DoctorIssue(x.Type, x.Block, x.Path, x.Message, x.Warning, x.Fixed)).ToList();
}

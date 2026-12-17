using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Amiga.FileSystems.Salvage;
using Hst.Imager.Core.FileSystems.Fat32.Doctor;

namespace Hst.Imager.Core.Commands.RecoveryCommands;

internal class Fat32DoctorAdapter(Stream stream, long offset, FileSystemDoctorCallbacks callbacks)
    : IFileSystemDoctorAdapter
{
    public string Name => "FAT32";

    public bool UsesUaeMetadata => false;

    public async Task Check(RecoveryReport report, bool repair, CancellationToken token)
    {
        callbacks.Progress(0, 0);

        var doctor = await Fat32Doctor.Run(stream, offset, repair ? Fat32DoctorMode.Repair : Fat32DoctorMode.Check,
            callbacks.Log, callbacks.Progress, token);

        if (doctor.Failed)
        {
            foreach (var issue in doctor.Issues)
            {
                callbacks.AddIssue(RecoveryIssueLevel.Error, issue.Message, null, issue.Path, false);
            }

            return;
        }

        await DoctorIssues.Add(callbacks, repair, ToDoctorIssues(doctor.Issues), async () =>
            ToDoctorIssues((await Fat32Doctor.Run(stream, offset, Fat32DoctorMode.Check, callbacks.Log, null,
                token)).Issues));

        var stats = doctor.Stats;
        report.DirectoriesFound = stats.Directories;
        report.FilesFound = stats.Files;
        report.AddStat("Directories", stats.Directories);
        report.AddStat("Files", stats.Files);
        report.AddStat("Cluster size", stats.ClusterSize);
        report.AddStat("Clusters", stats.Clusters);
        report.AddStat("Used clusters", stats.UsedClusters);
        report.AddStat("Free clusters", stats.FreeClusters);
        report.AddStat("Bad clusters", stats.BadClusters);
        report.AddStat("Lost cluster chains", stats.LostChains);

        report.Written |= doctor.Written;
    }

    public Task<SalvageResult> Salvage(ISalvageTarget target, SalvageOptions options, CancellationToken token) =>
        Fat32Salvager.Salvage(stream, offset, target, options, token);

    private static IList<DoctorIssue> ToDoctorIssues(IEnumerable<Fat32Issue> issues) =>
        issues.Select(x => new DoctorIssue(x.Type, x.Cluster, x.Path, x.Message, x.Warning, x.Fixed)).ToList();
}

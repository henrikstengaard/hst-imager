using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Amiga.FileSystems.Salvage;
using Hst.Imager.Core.FileSystems.Ext.Doctor;

namespace Hst.Imager.Core.Commands.RecoveryCommands;

internal class ExtDoctorAdapter(Stream stream, long offset, long size, string name,
    FileSystemDoctorCallbacks callbacks) : IFileSystemDoctorAdapter
{
    public string Name => name;

    public bool UsesUaeMetadata => false;

    public async Task Check(RecoveryReport report, bool repair, CancellationToken token)
    {
        callbacks.Progress(0, 0);

        var doctor = await ExtDoctor.Run(stream, offset, size, repair ? ExtDoctorMode.Repair : ExtDoctorMode.Check,
            callbacks.Log, callbacks.Progress, token);

        if (doctor.Failed)
        {
            foreach (var issue in doctor.Issues.Where(x => !x.Info))
            {
                callbacks.AddIssue(RecoveryIssueLevel.Error, issue.Message, null, issue.Path, false);
            }

            return;
        }

        // information issues like journal needs recovery don't affect result and are added as is
        foreach (var issue in doctor.Issues.Where(x => x.Info))
        {
            callbacks.AddIssue(RecoveryIssueLevel.Info, $"{issue.Type}: {issue.Message}", null, issue.Path, false);
        }

        await DoctorIssues.Add(callbacks, repair, ToDoctorIssues(doctor.Issues), async () =>
            ToDoctorIssues((await ExtDoctor.Run(stream, offset, size, ExtDoctorMode.Check, callbacks.Log, null,
                token)).Issues));

        var stats = doctor.Stats;
        report.DirectoriesFound = stats.Directories;
        report.FilesFound = stats.Files;
        report.AddStat("Directories", stats.Directories);
        report.AddStat("Files", stats.Files);
        report.AddStat("Symbolic links", stats.Symlinks);
        report.AddStat("Block size", stats.BlockSize);
        report.AddStat("Blocks", stats.Blocks);
        report.AddStat("Free blocks", stats.FreeBlocks);
        report.AddStat("Inodes", stats.Inodes);
        report.AddStat("Free inodes", stats.FreeInodes);

        report.Written |= doctor.Written;
    }

    public Task<SalvageResult> Salvage(ISalvageTarget target, SalvageOptions options, CancellationToken token) =>
        ExtSalvager.Salvage(stream, offset, size, target, options, token);

    private static IList<DoctorIssue> ToDoctorIssues(IEnumerable<ExtIssue> issues) =>
        issues.Where(x => !x.Info)
            .Select(x => new DoctorIssue(x.Type, (uint)x.Block, x.Path, x.Message, x.Warning, x.Fixed)).ToList();
}

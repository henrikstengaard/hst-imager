using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Amiga.FileSystems.Salvage;
using Hst.Amiga.RigidDiskBlocks;
using SfsDoctor = Hst.Amiga.FileSystems.SmartFileSystem.Doctor;

namespace Hst.Imager.Core.Commands.RecoveryCommands;

internal class SmartFileSystemDoctorAdapter(Stream stream, PartitionBlock partitionBlock,
    FileSystemDoctorCallbacks callbacks) : IFileSystemDoctorAdapter
{
    public string Name => "SFS";

    public bool UsesUaeMetadata => true;

    private SfsDoctor.DoctorVolume OpenVolume()
    {
        var volume = SfsDoctor.SmartFileSystemDoctor.OpenVolume(stream, partitionBlock);
        volume.ShowMsg = callbacks.Log;
        return volume;
    }

    public async Task Check(RecoveryReport report, bool repair, CancellationToken token)
    {
        var volume = OpenVolume();
        callbacks.Progress(0, 0);

        var doctor = await SfsDoctor.SmartFileSystemDoctor.Run(volume,
            repair ? SfsDoctor.Mode.Repair : SfsDoctor.Mode.Check, token);

        await DoctorIssues.Add(callbacks, repair, ToDoctorIssues(doctor.Issues), async () =>
            ToDoctorIssues((await SfsDoctor.SmartFileSystemDoctor.Run(OpenVolume(), SfsDoctor.Mode.Check, token))
                .Issues));

        var stats = doctor.Stats;
        report.DirectoriesFound = stats.Directories;
        report.FilesFound = stats.Files;
        report.AddStat("Directories", stats.Directories);
        report.AddStat("Files", stats.Files);
        report.AddStat("Soft links", stats.SoftLinks);
        report.AddStat("Used blocks", stats.UsedBlocks);
        report.AddStat("Free blocks", stats.FreeBlocks);

        report.Aborted |= doctor.Aborted;
        report.Written |= repair && stats.Fixed > 0;
    }

    public Task<SalvageResult> Salvage(ISalvageTarget target, SalvageOptions options, CancellationToken token) =>
        SfsDoctor.SmartFileSystemDoctor.Salvage(OpenVolume(), target, options, token);

    private static IList<DoctorIssue> ToDoctorIssues(IEnumerable<SfsDoctor.Issue> issues) =>
        issues.Select(x => new DoctorIssue(x.Type.ToString(), x.Block, x.Path, x.Message, x.Warning, x.Fixed))
            .ToList();
}

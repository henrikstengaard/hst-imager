using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Amiga.FileSystems.Salvage;
using Hst.Amiga.RigidDiskBlocks;
using FfsDoctor = Hst.Amiga.FileSystems.FastFileSystem.Doctor;

namespace Hst.Imager.Core.Commands.RecoveryCommands;

internal class FastFileSystemDoctorAdapter(Stream stream, PartitionBlock partitionBlock,
    FileSystemDoctorCallbacks callbacks) : IFileSystemDoctorAdapter
{
    public string Name => partitionBlock == null ? "FFS (ADF)" : $"FFS ({partitionBlock.DosTypeFormatted})";

    public bool UsesUaeMetadata => true;

    private FfsDoctor.DoctorVolume OpenVolume()
    {
        var volume = partitionBlock == null
            ? FfsDoctor.FastFileSystemDoctor.OpenAdf(stream)
            : FfsDoctor.FastFileSystemDoctor.OpenVolume(stream, partitionBlock);
        volume.ShowMsg = callbacks.Log;
        return volume;
    }

    public async Task Check(RecoveryReport report, bool repair, CancellationToken token)
    {
        var volume = OpenVolume();
        callbacks.Progress(0, 0);

        var doctor = await FfsDoctor.FastFileSystemDoctor.Run(volume,
            repair ? FfsDoctor.Mode.Repair : FfsDoctor.Mode.Check, token);

        await DoctorIssues.Add(callbacks, repair, ToDoctorIssues(doctor.Issues), async () =>
            ToDoctorIssues((await FfsDoctor.FastFileSystemDoctor.Run(OpenVolume(), FfsDoctor.Mode.Check, token))
                .Issues));

        var stats = doctor.Stats;
        report.DirectoriesFound = stats.Directories;
        report.FilesFound = stats.Files;
        report.AddStat("Directories", stats.Directories);
        report.AddStat("Files", stats.Files);
        report.AddStat("Hard links", stats.HardLinks);
        report.AddStat("Soft links", stats.SoftLinks);
        report.AddStat("Used blocks", stats.UsedBlocks);
        report.AddStat("Free blocks", stats.FreeBlocks);

        report.Aborted |= doctor.Aborted;
        report.Written |= repair && stats.Fixed > 0;
    }

    public Task<SalvageResult> Salvage(ISalvageTarget target, SalvageOptions options, CancellationToken token) =>
        FfsDoctor.FastFileSystemDoctor.Salvage(OpenVolume(), target, options, token);

    private static IList<DoctorIssue> ToDoctorIssues(IEnumerable<FfsDoctor.Issue> issues) =>
        issues.Select(x => new DoctorIssue(x.Type.ToString(), x.Block, x.Path, x.Message, x.Warning, x.Fixed))
            .ToList();
}

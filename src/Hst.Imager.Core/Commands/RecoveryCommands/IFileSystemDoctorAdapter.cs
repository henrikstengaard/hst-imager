using System.Threading;
using System.Threading.Tasks;
using Hst.Amiga.FileSystems.Salvage;

namespace Hst.Imager.Core.Commands.RecoveryCommands;

/// <summary>
/// Adapter for checking, repairing and salvaging a file system using Amiga file system doctors from Hst.Amiga, FAT32
/// doctor, NTFS doctor, exFAT doctor or ext doctor.
/// </summary>
internal interface IFileSystemDoctorAdapter
{
    /// <summary>
    /// Short name of file system, e.g. "FFS", "PFS3", "SFS", "FAT32", "NTFS", "exFAT" or "ext4".
    /// </summary>
    string Name { get; }

    /// <summary>
    /// File system has Amiga names, protection bits and comments, which are salvaged with UAE metadata.
    /// </summary>
    bool UsesUaeMetadata { get; }

    /// <summary>
    /// Check file system and repair errors, if repair is true.
    /// </summary>
    Task Check(RecoveryReport report, bool repair, CancellationToken token);

    /// <summary>
    /// Salvage directories and files to target. File system is never written to.
    /// </summary>
    Task<SalvageResult> Salvage(ISalvageTarget target, SalvageOptions options, CancellationToken token);
}

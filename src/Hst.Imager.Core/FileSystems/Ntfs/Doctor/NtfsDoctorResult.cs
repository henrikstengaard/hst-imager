using System.Collections.Generic;

namespace Hst.Imager.Core.FileSystems.Ntfs.Doctor;

public class NtfsDoctorResult
{
    public List<NtfsIssue> Issues { get; } = [];
    public NtfsDoctorStats Stats { get; } = new();

    /// <summary>
    /// File system couldn't be checked, e.g. no valid boot sector or MFT was found.
    /// </summary>
    public bool Failed { get; set; }

    /// <summary>
    /// Changes were written to file system by repair.
    /// </summary>
    public bool Written { get; set; }
}

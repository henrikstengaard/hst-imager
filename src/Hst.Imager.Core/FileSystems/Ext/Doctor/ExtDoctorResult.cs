using System.Collections.Generic;

namespace Hst.Imager.Core.FileSystems.Ext.Doctor;

public class ExtDoctorResult
{
    public List<ExtIssue> Issues { get; } = [];
    public ExtDoctorStats Stats { get; } = new();

    /// <summary>
    /// File system couldn't be checked, e.g. no valid superblock was found.
    /// </summary>
    public bool Failed { get; set; }

    /// <summary>
    /// Changes were written to file system by repair.
    /// </summary>
    public bool Written { get; set; }
}

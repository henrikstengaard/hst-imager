using System.Collections.Generic;

namespace Hst.Imager.Core.FileSystems.ExFat.Doctor;

public class ExFatDoctorResult
{
    public List<ExFatIssue> Issues { get; } = [];
    public ExFatDoctorStats Stats { get; } = new();

    /// <summary>
    /// File system couldn't be checked, e.g. no valid boot region was found.
    /// </summary>
    public bool Failed { get; set; }

    /// <summary>
    /// Changes were written to file system by repair.
    /// </summary>
    public bool Written { get; set; }
}

using System.Collections.Generic;

namespace Hst.Imager.Core.FileSystems.Fat32.Doctor;

public class Fat32DoctorResult
{
    public List<Fat32Issue> Issues { get; } = [];
    public Fat32DoctorStats Stats { get; } = new();

    /// <summary>
    /// File system couldn't be checked, e.g. no valid boot sector was found.
    /// </summary>
    public bool Failed { get; set; }

    /// <summary>
    /// Changes were written to file system by repair.
    /// </summary>
    public bool Written { get; set; }
}

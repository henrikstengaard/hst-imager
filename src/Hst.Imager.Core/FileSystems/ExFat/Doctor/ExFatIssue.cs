namespace Hst.Imager.Core.FileSystems.ExFat.Doctor;

/// <summary>
/// Issue found by exFAT doctor.
/// </summary>
/// <param name="Type">Type of issue, e.g. "LostClusters".</param>
/// <param name="Cluster">Cluster or sector issue was found in, 0 if not related to a cluster.</param>
/// <param name="Path">Path to directory or file, if issue is related to a directory or file.</param>
/// <param name="Message">Message.</param>
/// <param name="Warning">Issue is a warning, not an error.</param>
/// <param name="Fixed">Issue was fixed by repair.</param>
/// <param name="Info">Issue is information, e.g. volume is marked dirty, which doesn't affect result.</param>
public record ExFatIssue(string Type, uint Cluster, string Path, string Message, bool Warning, bool Fixed,
    bool Info = false);

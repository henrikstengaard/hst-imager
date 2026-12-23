namespace Hst.Imager.Core.FileSystems.Fat32.Doctor;

/// <summary>
/// Issue found by FAT32 doctor.
/// </summary>
/// <param name="Type">Type of issue, e.g. "LostChain".</param>
/// <param name="Cluster">Cluster or sector issue was found in, 0 if not related to a cluster.</param>
/// <param name="Path">Path to directory or file, if issue is related to a directory or file.</param>
/// <param name="Message">Message.</param>
/// <param name="Warning">Issue is a warning, not an error.</param>
/// <param name="Fixed">Issue was fixed by repair.</param>
public record Fat32Issue(string Type, uint Cluster, string Path, string Message, bool Warning, bool Fixed);

namespace Hst.Imager.Core.FileSystems.Ntfs.Doctor;

/// <summary>
/// Issue found by NTFS doctor.
/// </summary>
/// <param name="Type">Type of issue, e.g. "ClusterBitmap".</param>
/// <param name="Block">MFT record, cluster or sector issue was found in, 0 if not related to one.</param>
/// <param name="Path">Path to directory or file, if issue is related to a directory or file.</param>
/// <param name="Message">Message.</param>
/// <param name="Warning">Issue is a warning, not an error.</param>
/// <param name="Fixed">Issue was fixed by repair.</param>
/// <param name="Info">Issue is information only, e.g. volume is marked dirty.</param>
public record NtfsIssue(string Type, uint Block, string Path, string Message, bool Warning, bool Fixed,
    bool Info = false);

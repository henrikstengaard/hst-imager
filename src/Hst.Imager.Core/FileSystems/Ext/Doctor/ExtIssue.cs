namespace Hst.Imager.Core.FileSystems.Ext.Doctor;

/// <summary>
/// Issue found by ext doctor.
/// </summary>
/// <param name="Type">Type of issue, e.g. "LinkCount".</param>
/// <param name="Block">Inode or block issue was found in, 0 if not related to an inode or block.</param>
/// <param name="Path">Path to directory or file, if issue is related to a directory or file.</param>
/// <param name="Message">Message.</param>
/// <param name="Warning">Issue is a warning, not an error.</param>
/// <param name="Fixed">Issue was fixed by repair.</param>
/// <param name="Info">Issue is information, e.g. file system wasn't cleanly unmounted, which doesn't affect result.</param>
public record ExtIssue(string Type, long Block, string Path, string Message, bool Warning, bool Fixed,
    bool Info = false);

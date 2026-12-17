using System;

namespace Hst.Imager.Core.Commands.RecoveryCommands;

/// <summary>
/// Callbacks used by file system doctor adapters to report messages, progress and issues.
/// </summary>
internal class FileSystemDoctorCallbacks
{
    public Action<string> Log { get; init; }
    public Action<long, long> Progress { get; init; }
    public Action<RecoveryIssueLevel, string, long?, string, bool> AddIssue { get; init; }
}

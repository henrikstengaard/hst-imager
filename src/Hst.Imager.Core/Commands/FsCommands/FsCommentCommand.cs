using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Hst.Core;
using Hst.Imager.Core.Models.FileSystems;
using Hst.Imager.Core.UaeMetadatas;
using Hst.Imager.Core.Volumes;

namespace Hst.Imager.Core.Commands.FsCommands;

/// <summary>
/// Set comment of files and directories in Amiga file systems or in UAE metadata for local directories.
/// An empty comment removes the comment.
/// </summary>
public class FsCommentCommand(
    ICommandHelper commandHelper,
    IEnumerable<IPhysicalDrive> physicalDrives,
    string path,
    string comment,
    bool recursive,
    UaeMetadata uaeMetadata = UaeMetadata.Auto)
    : FsEntryCommandBase(commandHelper, physicalDrives, path, recursive, uaeMetadata)
{
    /// <summary>
    /// Max length of comment in Amiga file systems.
    /// </summary>
    public const int MaxCommentLength = 79;

    private readonly string _comment = comment ?? string.Empty;

    protected override string InfoName => "comment";

    protected override Result Validate()
    {
        if (_comment.Length > MaxCommentLength)
        {
            return new Result(new Error(
                $"Comment is {_comment.Length} characters, max length of comment is {MaxCommentLength} characters"));
        }

        // amiga file systems use iso-8859-1 characters
        return _comment.Any(c => char.IsControl(c) || c > 0xff)
            ? new Result(new Error("Comment contains characters not supported by Amiga file systems"))
            : new Result();
    }

    protected override Result Prepare(IVolume volume)
    {
        OnInformationMessage(_comment.Length == 0
            ? $"Removing comment for path '{EntriesPath}'"
            : $"Setting comment '{_comment}' for path '{EntriesPath}'");

        return new Result();
    }

    protected override async Task<Result<string>> UpdateEntry(IVolume volume, Entry entry)
    {
        var setCommentResult = await volume.SetComment(entry.FullPathComponents, _comment);
        return setCommentResult.IsFaulted
            ? new Result<string>(setCommentResult.Error)
            : new Result<string>($"'{_comment}'");
    }
}

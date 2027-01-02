using System.Collections.Generic;
using System.Threading.Tasks;
using Hst.Core;
using Hst.Imager.Core.FileSystems;
using Hst.Imager.Core.Models;
using Hst.Imager.Core.Models.FileSystems;
using Hst.Imager.Core.UaeMetadatas;
using Hst.Imager.Core.Volumes;

namespace Hst.Imager.Core.Commands.FsCommands;

/// <summary>
/// Set attributes or protection bits of files and directories.
/// A path to a directory sets attributes of the directory, a path with wildcard sets attributes of matching
/// entries and recursive also sets attributes of entries in sub-directories.
/// Amiga protection bits are set for local directories and files, when UAE metadata is specified and attributes
/// mode is auto.
/// </summary>
public class FsAttribCommand(
    ICommandHelper commandHelper,
    IEnumerable<IPhysicalDrive> physicalDrives,
    string path,
    IEnumerable<string> attributes,
    bool recursive,
    AttributesMode attributesMode = AttributesMode.Auto,
    UaeMetadata uaeMetadata = UaeMetadata.None)
    : FsEntryCommandBase(commandHelper, physicalDrives, path, recursive, uaeMetadata)
{
    private AttributesChange _attributesChange;

    protected override string InfoName => "attributes";

    protected override Result Prepare(IVolume volume)
    {
        var mode = AttributesChange.ResolveMode(attributesMode, volume.AttributesMode);
        var attributesChangeResult = AttributesChange.Parse(mode, attributes);
        if (attributesChangeResult.IsFaulted)
        {
            return new Result(attributesChangeResult.Error);
        }

        _attributesChange = attributesChangeResult.Value;

        OnInformationMessage($"Setting {mode.ToString().ToLowerInvariant()} attributes for path '{EntriesPath}'");

        return new Result();
    }

    protected override async Task<Result<string>> UpdateEntry(IVolume volume, Entry entry)
    {
        var setAttributesResult = await volume.SetAttributes(entry.FullPathComponents, _attributesChange);
        return setAttributesResult.IsFaulted
            ? new Result<string>(setAttributesResult.Error)
            : new Result<string>(_attributesChange.Format(setAttributesResult.Value));
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Hst.Core;
using Hst.Imager.Core.Models.FileSystems;
using Hst.Imager.Core.UaeMetadatas;
using Hst.Imager.Core.Volumes;

namespace Hst.Imager.Core.Commands.FsCommands;

/// <summary>
/// Set date of files and directories.
/// </summary>
public class FsDateCommand(
    ICommandHelper commandHelper,
    IEnumerable<IPhysicalDrive> physicalDrives,
    string path,
    string date,
    bool recursive,
    UaeMetadata uaeMetadata = UaeMetadata.Auto)
    : FsEntryCommandBase(commandHelper, physicalDrives, path, recursive, uaeMetadata)
{
    private const string DateFormat = "yyyy-MM-dd HH:mm:ss";

    private static readonly string[] DateFormats =
    [
        "yyyy-MM-dd", "yyyy-MM-dd HH:mm", DateFormat, "yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ss"
    ];

    /// <summary>
    /// Amiga dates are stored as days, minutes and ticks since 1st January 1978.
    /// </summary>
    private static readonly DateTime AmigaMinDate = new(1978, 1, 1, 0, 0, 0, DateTimeKind.Local);

    private DateTime _date;

    protected override string InfoName => "date";

    /// <summary>
    /// Parse date in format yyyy-MM-dd with optional time HH:mm or HH:mm:ss or now.
    /// </summary>
    public static Result<DateTime> ParseDate(string date)
    {
        if ("now".Equals(date?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            // remove fraction of second
            var now = DateTime.Now;
            return new Result<DateTime>(now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond)));
        }

        return DateTime.TryParseExact(date?.Trim(), DateFormats, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeLocal, out var parsedDate)
            ? new Result<DateTime>(parsedDate)
            : new Result<DateTime>(new Error(
                $"Invalid date '{date}', valid formats are 'yyyy-MM-dd', 'yyyy-MM-dd HH:mm', 'yyyy-MM-dd HH:mm:ss' or 'now'"));
    }

    protected override Result Validate()
    {
        var dateResult = ParseDate(date);
        if (dateResult.IsFaulted)
        {
            return new Result(dateResult.Error);
        }

        _date = dateResult.Value;
        return new Result();
    }

    private string FormatDate() => _date.ToString(DateFormat, CultureInfo.InvariantCulture);

    protected override Result Prepare(IVolume volume)
    {
        if (volume is AmigaVolume && _date < AmigaMinDate)
        {
            return new Result(new Error(
                $"Date '{FormatDate()}' is not supported for Amiga volume, minimum date is 1978-01-01"));
        }

        OnInformationMessage($"Setting date '{FormatDate()}' for path '{EntriesPath}'");

        return new Result();
    }

    protected override async Task<Result<string>> UpdateEntry(IVolume volume, Entry entry)
    {
        var setDateResult = await volume.SetDate(entry.FullPathComponents, _date);
        return setDateResult.IsFaulted
            ? new Result<string>(setDateResult.Error)
            : new Result<string>(FormatDate());
    }
}

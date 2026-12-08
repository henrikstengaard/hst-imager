using System;
using System.Diagnostics;
using Hst.Imager.Core.FileSystems;
using Hst.Imager.Core.Helpers;

namespace Hst.Imager.Core.Commands.PartitionCommands;

/// <summary>
/// Reports progress of resizing a file system as data processed of command. Stage changed is called, when a
/// stage starts.
/// </summary>
internal class FileSystemResizeProgressReporter(CommandBase command, Action<string> stageChanged)
    : IProgress<FileSystemResizeProgress>
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(500);

    private readonly Stopwatch _stopwatch = new();
    private string _stage;
    private TimeSpan _lastReported;

    public void Report(FileSystemResizeProgress value)
    {
        try
        {
            if (_stage != value.Stage)
            {
                _stage = value.Stage;
                stageChanged(value.Stage);
            }

            if (value.BytesTotal > 0)
            {
                ReportData(value);
            }
        }
        catch (Exception)
        {
            // failing to show progress must not stop resizing, which leaves file system damaged
        }
    }

    private void ReportData(FileSystemResizeProgress value)
    {
        if (value.BytesProcessed == 0)
        {
            _stopwatch.Restart();
            _lastReported = TimeSpan.Zero;
        }

        var isComplete = value.BytesProcessed >= value.BytesTotal;
        var timeElapsed = _stopwatch.Elapsed;
        if (value.BytesProcessed > 0 && !isComplete && timeElapsed - _lastReported < Interval)
        {
            return;
        }

        _lastReported = timeElapsed;

        var percentComplete = isComplete
            ? 100
            : Math.Min(99.9, Math.Round(100d * value.BytesProcessed / value.BytesTotal, 1));
        var timeRemaining = TimeHelper.CalculateTimeRemaining(percentComplete, timeElapsed);
        var bytesPerSecond = timeElapsed > TimeSpan.Zero
            ? Convert.ToInt64(value.BytesProcessed / timeElapsed.TotalSeconds)
            : 0;
        command.OnDataProcessed(false, percentComplete, value.BytesProcessed,
            value.BytesTotal - value.BytesProcessed, value.BytesTotal, timeElapsed, timeRemaining,
            timeElapsed + timeRemaining, bytesPerSecond);
    }
}

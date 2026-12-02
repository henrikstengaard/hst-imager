using System;
using System.Diagnostics;
using Hst.Amiga.RigidDiskBlocks.Partitioning;
using Hst.Imager.Core.Helpers;

namespace Hst.Imager.Core.Commands.RdbCommands;

/// <summary>
/// Reports progress of moving and resizing a partition as data processed of command. Stage changed is called, when a
/// phase starts.
/// </summary>
internal class RdbPartitionProgress(CommandBase command, Action<string> stageChanged)
    : IProgress<PartitionOperationProgress>
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(500);

    private readonly Stopwatch stopwatch = new();
    private PartitionOperationPhase? phase;
    private TimeSpan lastReported;

    public void Report(PartitionOperationProgress value)
    {
        try
        {
            if (phase != value.Phase)
            {
                phase = value.Phase;
                stageChanged(FormatPhase(value.Phase));
            }

            if (value.BytesTotal > 0)
            {
                ReportData(value);
            }
        }
        catch (Exception)
        {
            // failing to show progress must not stop changing the partition, which leaves file system damaged
        }
    }

    private void ReportData(PartitionOperationProgress value)
    {
        if (value.BytesProcessed == 0)
        {
            stopwatch.Restart();
            lastReported = TimeSpan.Zero;
        }

        var isComplete = value.BytesProcessed >= value.BytesTotal;
        var timeElapsed = stopwatch.Elapsed;
        if (value.BytesProcessed > 0 && !isComplete && timeElapsed - lastReported < Interval)
        {
            return;
        }

        lastReported = timeElapsed;

        // percent is only 100, when all data is processed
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

    private static string FormatPhase(PartitionOperationPhase phase) => phase switch
    {
        PartitionOperationPhase.CheckBefore => "Checking file system",
        PartitionOperationPhase.MoveData => "Moving data",
        PartitionOperationPhase.ResizeFileSystem => "Resizing file system",
        PartitionOperationPhase.WriteRigidDiskBlock => "Writing Rigid Disk Block",
        PartitionOperationPhase.CheckAfter => "Checking changed file system",
        _ => phase.ToString()
    };
}

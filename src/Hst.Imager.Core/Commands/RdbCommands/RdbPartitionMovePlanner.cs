using System;
using System.Collections.Generic;
using System.Linq;
using Hst.Core;

namespace Hst.Imager.Core.Commands.RdbCommands;

/// <summary>
/// Partition in rigid disk block with its current and new position in bytes. Partitions not moved have same start and
/// new start.
/// </summary>
/// <param name="Number">Partition number.</param>
/// <param name="Start">Current start offset.</param>
/// <param name="NewStart">Start offset partition is moved to.</param>
/// <param name="Size">Size of partition while moving.</param>
public record RdbPartitionPosition(int Number, long Start, long NewStart, long Size);

/// <summary>
/// Move of a partition to start offset.
/// </summary>
public record RdbPartitionMove(int Number, long StartOffset);

/// <summary>
/// Plans order partitions are moved in, as a partition can only be moved to space not used by other partitions.
/// Partitions blocking each other, e.g. two partitions switching places, are moved using free space temporarily.
/// </summary>
public static class RdbPartitionMovePlanner
{
    private sealed class State(RdbPartitionPosition position)
    {
        public int Number => position.Number;
        public long NewStart => position.NewStart;
        public long NewEnd => position.NewStart + position.Size;
        public long Size => position.Size;
        public long Start { get; set; } = position.Start;
        public long End => Start + Size;
        public bool IsPending => Start != NewStart;
        public bool IsMovedTemporarily { get; set; }
    }

    /// <summary>
    /// Plan moves in order they can be executed.
    /// </summary>
    /// <param name="positions">All partitions in rigid disk block, including partitions not moved.</param>
    /// <param name="usableStart">Start of usable area for partitions.</param>
    /// <param name="usableEnd">End of usable area for partitions.</param>
    /// <param name="cylinderSize">Cylinder size partitions are aligned to.</param>
    public static Result<IReadOnlyList<RdbPartitionMove>> Plan(IEnumerable<RdbPartitionPosition> positions,
        long usableStart, long usableEnd, long cylinderSize)
    {
        var partitions = positions.Select(x => new State(x)).ToList();
        var moves = new List<RdbPartitionMove>();

        void Move(State partition, long start)
        {
            partition.Start = start;
            moves.Add(new RdbPartitionMove(partition.Number, start));
        }

        while (partitions.Any(x => x.IsPending))
        {
            var ready = partitions.FirstOrDefault(x => x.IsPending && IsFree(partitions, x, x.NewStart));
            if (ready != null)
            {
                Move(ready, ready.NewStart);
                continue;
            }

            // each partition is only moved temporarily once, so planning always ends
            if (FindTemporaryMove(partitions, usableStart, usableEnd, cylinderSize) is not { } temporary)
            {
                return new Result<IReadOnlyList<RdbPartitionMove>>(new Error(
                    $"Partitions {string.Join(", ", partitions.Where(x => x.IsPending).Select(x => $"#{x.Number}"))} can't be moved, as they block each other and there isn't enough free space to move one of them temporarily. Free more space or move one partition at a time"));
            }

            temporary.Partition.IsMovedTemporarily = true;
            Move(temporary.Partition, temporary.Start);
        }

        return new Result<IReadOnlyList<RdbPartitionMove>>(moves);
    }

    /// <summary>
    /// Find smallest partition, which can be moved to unblock another partition. Otherwise smallest partition, which
    /// can be moved out of the way of all other partitions, as a partition can be blocked by more than one partition.
    /// </summary>
    private static (State Partition, long Start)? FindTemporaryMove(List<State> partitions, long usableStart,
        long usableEnd, long cylinderSize)
    {
        var candidates = partitions
            .Where(x => x is { IsPending: true, IsMovedTemporarily: false })
            .OrderBy(x => x.Size)
            .SelectMany(x => GetStarts(partitions, x, usableStart, usableEnd, cylinderSize)
                .Select(start => (Partition: x, Start: start)))
            .ToList();

        foreach (var candidate in candidates)
        {
            if (IsUnblocking(partitions, candidate.Partition, candidate.Start))
            {
                return candidate;
            }
        }

        foreach (var (partition, start) in candidates)
        {
            var others = partitions.Where(x => x.IsPending && x != partition).ToList();
            if (others.Any(x => IsOverlapping(x.NewStart, x.NewEnd, partition.Start, partition.End)) &&
                !others.Any(x => IsOverlapping(x.NewStart, x.NewEnd, start, start + partition.Size)))
            {
                return (partition, start);
            }
        }

        return null;
    }

    private static bool IsUnblocking(List<State> partitions, State partition, long start)
    {
        var currentStart = partition.Start;
        partition.Start = start;
        var isUnblocking = partitions.Any(x => x.IsPending && x != partition && IsFree(partitions, x, x.NewStart));
        partition.Start = currentStart;
        return isUnblocking;
    }

    /// <summary>
    /// Get start and end of space not used by other partitions, which has room for partition.
    /// </summary>
    private static IEnumerable<long> GetStarts(List<State> partitions, State partition, long usableStart,
        long usableEnd, long cylinderSize)
    {
        var starts = new List<long>();

        void AddStarts(long gapStart, long gapEnd)
        {
            var first = (gapStart + cylinderSize - 1) / cylinderSize * cylinderSize;
            var last = (gapEnd - partition.Size) / cylinderSize * cylinderSize;
            if (gapEnd - partition.Size >= first)
            {
                starts.Add(first);
                starts.Add(last);
            }
        }

        var position = usableStart;
        foreach (var other in partitions.Where(x => x != partition).OrderBy(x => x.Start))
        {
            AddStarts(position, Math.Min(other.Start, usableEnd));
            position = Math.Max(position, other.End);
        }

        AddStarts(position, usableEnd);
        return starts.Distinct().Where(x => x != partition.Start);
    }

    private static bool IsFree(List<State> partitions, State partition, long start) =>
        !partitions.Any(x => x != partition && IsOverlapping(x.Start, x.End, start, start + partition.Size));

    private static bool IsOverlapping(long start1, long end1, long start2, long end2) =>
        start1 < end2 && start2 < end1;
}

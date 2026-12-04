using System;
using System.Collections.Generic;
using System.Linq;
using Hst.Imager.Core.Commands.RdbCommands;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.RdbCommandTests;

public class GivenRdbPartitionMovePlanner
{
    private const long UsableStart = 2;

    /// <summary>
    /// Execute moves and verify partitions are never moved to space used by another partition or outside usable area.
    /// </summary>
    private static void AssertMoves(RdbPartitionPosition[] positions, IEnumerable<RdbPartitionMove> moves,
        long usableEnd)
    {
        var starts = positions.ToDictionary(x => x.Number, x => x.Start);
        foreach (var move in moves)
        {
            var end = move.StartOffset + positions.First(x => x.Number == move.Number).Size;
            Assert.InRange(move.StartOffset, UsableStart, usableEnd);
            Assert.InRange(end, UsableStart, usableEnd);
            Assert.DoesNotContain(positions, x => x.Number != move.Number && starts[x.Number] < end &&
                                                  move.StartOffset < starts[x.Number] + x.Size);
            starts[move.Number] = move.StartOffset;
        }

        Assert.All(positions, x => Assert.Equal(x.NewStart, starts[x.Number]));
    }

    [Fact]
    public void When_NoPartitionsAreMoved_Then_NoMovesArePlanned()
    {
        // act
        var result = RdbPartitionMovePlanner.Plan([new(1, 2, 2, 10), new(2, 12, 12, 10)], UsableStart, 30, 1);

        // assert
        Assert.True(result.IsSuccess);
        Assert.Empty(result.Value);
    }

    [Fact]
    public void When_PartitionIsMovedOverOtherPartitions_Then_OnlyPartitionIsMoved()
    {
        // act
        var result = RdbPartitionMovePlanner.Plan([new(1, 2, 32, 10), new(2, 12, 12, 10), new(3, 22, 22, 10)],
            UsableStart, 50, 1);

        // assert
        Assert.True(result.IsSuccess);
        Assert.Equal([new RdbPartitionMove(1, 32)], result.Value);
    }

    [Fact]
    public void When_PartitionOverlapsItsOwnPosition_Then_PartitionIsMovedOnce()
    {
        // act
        var result = RdbPartitionMovePlanner.Plan([new(1, 2, 5, 10)], UsableStart, 20, 1);

        // assert
        Assert.True(result.IsSuccess);
        Assert.Equal([new RdbPartitionMove(1, 5)], result.Value);
    }

    [Fact]
    public void When_PartitionIsMovedToPositionOfAnotherMovedPartition_Then_MovesAreOrdered()
    {
        // act - partition 1 is moved to position of partition 2, which is moved to free space
        var result = RdbPartitionMovePlanner.Plan([new(1, 2, 12, 10), new(2, 12, 22, 10)], UsableStart, 32, 1);

        // assert - partition 2 is moved first
        Assert.True(result.IsSuccess);
        Assert.Equal([new RdbPartitionMove(2, 22), new RdbPartitionMove(1, 12)], result.Value);
    }

    [Fact]
    public void When_PartitionsSwitchPlaces_Then_SmallestPartitionIsMovedTemporarily()
    {
        // arrange
        RdbPartitionPosition[] positions = [new(1, 2, 7, 10), new(2, 12, 2, 5)];

        // act
        var result = RdbPartitionMovePlanner.Plan(positions, UsableStart, 22, 1);

        // assert
        Assert.True(result.IsSuccess);
        Assert.Equal(3, result.Value.Count);
        Assert.Equal(2, result.Value[0].Number);
        AssertMoves(positions, result.Value, 22);
    }

    [Fact]
    public void When_OnlyRoomForTemporaryMoveNextToPartition_Then_PartitionIsMovedWithinItsOwnSpace()
    {
        // arrange - free space of 4 before and after partition 2 of size 5
        RdbPartitionPosition[] positions = [new(1, 2, 10, 10), new(2, 16, 2, 5)];

        // act
        var result = RdbPartitionMovePlanner.Plan(positions, UsableStart, 25, 1);

        // assert
        Assert.True(result.IsSuccess, result.Error?.Message);
        AssertMoves(positions, result.Value, 25);
    }

    [Fact]
    public void When_PartitionsSwitchPlacesWithoutFreeSpace_Then_ErrorIsReturned()
    {
        // act
        var result = RdbPartitionMovePlanner.Plan([new(1, 2, 12, 10), new(2, 12, 2, 10)], UsableStart, 22, 1);

        // assert
        Assert.True(result.IsFaulted);
        Assert.Contains("#1, #2", result.Error.Message);
    }

    [Fact]
    public void When_PartitionsAreReordered_Then_PlannedMovesNeverOverwritePartitions()
    {
        // arrange - partitions of different sizes in random order with room for largest partition
        var random = new Random(1);
        for (var i = 0; i < 500; i++)
        {
            var sizes = Enumerable.Range(1, 5).Select(x => (Number: x, Size: random.Next(1, 10) * 4L)).ToArray();
            var usableEnd = UsableStart + 2 + sizes.Sum(x => x.Size) + sizes.Max(x => x.Size) + 4;

            Dictionary<int, long> Place()
            {
                var position = 4L;
                var starts = new Dictionary<int, long>();
                foreach (var (number, size) in sizes.OrderBy(_ => random.Next()).ToList())
                {
                    starts[number] = position;
                    position += size;
                }

                return starts;
            }

            var (oldStarts, newStarts) = (Place(), Place());
            var positions = sizes.Select(x =>
                new RdbPartitionPosition(x.Number, oldStarts[x.Number], newStarts[x.Number], x.Size)).ToArray();

            // act
            var result = RdbPartitionMovePlanner.Plan(positions, UsableStart, usableEnd, 4);

            // assert - moves are valid, when they can be planned
            if (result.IsSuccess)
            {
                AssertMoves(positions, result.Value, usableEnd);
                Assert.All(result.Value, x => Assert.Equal(0, x.StartOffset % 4));
            }
        }
    }
}

using System.Collections.Generic;
using Hst.Imager.Core.FileSystems.Ntfs;
using Xunit;

namespace Hst.Imager.Core.Tests.FileSystemTests.Ntfs;

public class GivenNtfsRunList
{
    [Fact]
    public void When_EncodingAndDecodingRuns_Then_RunsAreEqual()
    {
        // arrange - runs with negative offset, sparse run, offsets and lengths needing sign padding
        var runs = new List<NtfsRun>
        {
            new(0, 0x80, 0x1000),
            new(0x80, 16, null),
            new(0x90, 1, 0x10),
            new(0x91, 0x7fff, 0x12345678),
            new(0x8090, 3, 0x80)
        };

        // act - encode and decode runs
        var encoded = NtfsRunList.Encode(runs);
        var decoded = NtfsRunList.Decode(encoded, 0);

        // assert - decoded runs are equal to runs
        Assert.True(decoded.IsSuccess);
        Assert.Equal(runs, decoded.Value);
        Assert.Equal(0, encoded[^1]);
    }

    [Fact]
    public void When_EncodingRunWithLengthAndOffsetWithHighBitSet_Then_ExtraByteIsUsed()
    {
        // arrange - run with length 0x80 and lcn 0x80, which need 2 bytes as signed values
        var runs = new List<NtfsRun> { new(0, 0x80, 0x80) };

        // act - encode runs
        var encoded = NtfsRunList.Encode(runs);

        // assert - header has 2 byte length and offset
        Assert.Equal(new byte[] { 0x22, 0x80, 0x00, 0x80, 0x00, 0x00 }, encoded);
    }

    [Fact]
    public void When_EncodingRunWithSameLcnAsPrevious_Then_OffsetIsNotEncodedAsSparse()
    {
        // arrange - runs, which aren't contiguous, where second run has same lcn delta 0 is impossible, so a run
        // starting at lcn 0 is used, which has offset 0 from start
        var runs = new List<NtfsRun> { new(0, 2, 0) };

        // act - encode and decode runs
        var decoded = NtfsRunList.Decode(NtfsRunList.Encode(runs), 0);

        // assert - run isn't sparse
        Assert.Equal(runs, decoded.Value);
    }

    [Fact]
    public void When_EncodingAdjacentRuns_Then_RunsAreMerged()
    {
        // arrange - contiguous runs
        var runs = new List<NtfsRun> { new(0, 4, 100), new(4, 6, 104), new(10, 2, null), new(12, 2, null) };

        // act - encode and decode runs
        var decoded = NtfsRunList.Decode(NtfsRunList.Encode(runs), 0);

        // assert - runs are merged
        Assert.Equal(new List<NtfsRun> { new(0, 10, 100), new(10, 4, null) }, decoded.Value);
    }

    [Fact]
    public void When_SlicingRuns_Then_RunsAreSplitAtBoundaries()
    {
        // arrange - runs
        var runs = new List<NtfsRun> { new(0, 10, 100), new(10, 10, null), new(20, 10, 50) };

        // act - slice vcn 5 to 25
        var slice = NtfsRunList.Slice(runs, 5, 20);

        // assert - runs are split
        Assert.Equal(new List<NtfsRun> { new(5, 5, 105), new(10, 10, null), new(20, 5, 50) }, slice);
    }
}

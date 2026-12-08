using System;
using System.Buffers.Binary;
using Hst.Imager.Core.FileSystems.Ntfs;
using Xunit;

namespace Hst.Imager.Core.Tests.FileSystemTests.Ntfs;

public class GivenNtfsFixup
{
    private static byte[] CreateRecord()
    {
        // 1024 byte record with update sequence array at offset 0x30 with 3 entries
        var record = new byte[1024];
        new Random(1).NextBytes(record);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(0x04), 0x30);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(0x06), 3);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(0x30), 5);
        return record;
    }

    [Fact]
    public void When_PreparingAndApplyingFixup_Then_RecordIsRestored()
    {
        // arrange - record
        var record = CreateRecord();

        // act - prepare record for writing and apply fixup to prepared bytes
        var bytes = NtfsFixup.Prepare(record);
        var applyResult = NtfsFixup.Apply(bytes);

        // assert - update sequence number is incremented and stored at end of each block
        Assert.True(applyResult.IsSuccess);
        Assert.Equal(6, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(0x30)));
        Assert.Equal(record, bytes);
    }

    [Fact]
    public void When_ApplyingFixupToDamagedRecord_Then_ErrorIsReturned()
    {
        // arrange - prepared record with end of second block changed
        var bytes = NtfsFixup.Prepare(CreateRecord());
        bytes[1022] ^= 0xff;

        // act - apply fixup
        var result = NtfsFixup.Apply(bytes);

        // assert - fixup fails
        Assert.True(result.IsFaulted);
    }
}

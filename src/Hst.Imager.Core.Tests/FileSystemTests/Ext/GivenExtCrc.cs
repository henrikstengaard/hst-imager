using System.Text;
using Hst.Imager.Core.FileSystems.Ext;
using Xunit;

namespace Hst.Imager.Core.Tests.FileSystemTests.Ext;

public class GivenExtCrc
{
    private static readonly byte[] CheckData = Encoding.ASCII.GetBytes("123456789");

    [Fact]
    public void When_CalculatingCrc32C_Then_CrcMatchesCheckValue()
    {
        // act - calculate crc32c with initial value ~0, which isn't inverted by ext crc32c
        var crc = ExtCrc.Crc32C(~0U, CheckData);

        // assert - inverted crc is check value of crc-32c
        Assert.Equal(0xe3069283U, ~crc);
    }

    [Fact]
    public void When_CalculatingCrc32CWithValues_Then_CrcMatchesCrcOfLittleEndianBytes()
    {
        // act - calculate crc32c of 32-bit and 64-bit values and their little endian bytes
        var crc32 = ExtCrc.Crc32C(~0U, 0x04030201U);
        var crc64 = ExtCrc.Crc32C(~0U, 0x0807060504030201UL);

        // assert - crcs are equal
        Assert.Equal(ExtCrc.Crc32C(~0U, [1, 2, 3, 4]), crc32);
        Assert.Equal(ExtCrc.Crc32C(~0U, [1, 2, 3, 4, 5, 6, 7, 8]), crc64);
    }

    [Fact]
    public void When_CalculatingCrc16_Then_CrcMatchesCheckValue()
    {
        // act - calculate crc16 with initial value ~0 used for ext group descriptor checksums
        var crc = ExtCrc.Crc16(0xffff, CheckData);

        // assert - crc is check value of crc-16/modbus
        Assert.Equal(0x4b37, crc);
    }
}

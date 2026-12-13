using Mika.Core;
using System.Text;

namespace Mika.Tests;

public class NtfsTests
{
    [Fact]
    public void DecodeV2WithUnicodeAndDeleteFlag()
    {
        var bytes = new byte[72];
        BitConverter.GetBytes(64).CopyTo(bytes, 8);
        bytes[12] = 2;
        bytes[16] = 9;
        bytes[24] = 5;
        bytes[49] = 2;
        bytes[60] = 16;
        bytes[64] = 4;
        bytes[66] = 60;
        Encoding.Unicode.GetBytes("文档").CopyTo(bytes, 68);
        Assert.Equal(new Node(9, 5, "文档", true, true), Assert.Single(NtfsVolume.Decode(bytes, bytes.Length)));
        bytes[64] = 6;
        Assert.Throws<InvalidDataException>(() => NtfsVolume.Decode(bytes, bytes.Length).ToArray());
    }
}

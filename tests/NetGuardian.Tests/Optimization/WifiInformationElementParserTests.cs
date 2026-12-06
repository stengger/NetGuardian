using NetGuardian.Core.Models;
using NetGuardian.Core.Optimization;
using NetGuardian.Core.Wifi;
using Xunit;

namespace NetGuardian.Tests.Optimization;

public sealed class WifiInformationElementParserTests
{
    [Theory]
    [InlineData(2412, "2.4 GHz", 1)]
    [InlineData(2484, "2.4 GHz", 14)]
    [InlineData(5240, "5 GHz", 48)]
    [InlineData(5745, "5 GHz", 149)]
    [InlineData(5935, "6 GHz", 2)]
    [InlineData(5955, "6 GHz", 1)]
    [InlineData(7115, "6 GHz", 233)]
    [InlineData(2413, "未知", 0)]
    public void 中心频率换算信道(int mhz, string band, int channel)
    {
        Assert.Equal((band, channel), WifiInformationElementParser.GetChannel(mhz));
    }

    [Theory]
    [InlineData(1, 8, 6, 10)]
    [InlineData(3, 4, 2, 6)]
    public void HT解析副信道方向(int offset, int center, int start, int end)
    {
        var operation = new byte[22];
        operation[0] = 6;
        operation[1] = (byte)(4 | offset);
        var parsed = WifiInformationElementParser.Parse("2.4 GHz", 6, Element(61, operation));
        Assert.Equal((40, center, start, end), (parsed.Width, parsed.Center, parsed.Start, parsed.End));
    }

    [Theory]
    [InlineData(1, 42, 0, 80, 42)]
    [InlineData(2, 50, 0, 160, 50)]
    [InlineData(1, 42, 50, 160, 50)]
    [InlineData(3, 42, 155, 80, 42)]
    public void VHT解析带宽及中心段(int width, int seg0, int seg1, int mhz, int center)
    {
        var parsed = WifiInformationElementParser.Parse("5 GHz", 36, [192, 5, (byte)width, (byte)seg0, (byte)seg1, 0, 0]);
        Assert.Equal((mhz, center), (parsed.Width, parsed.Center));
        Assert.Equal(width == 3 ? 155 : (int?)null, parsed.SecondaryCenter);
    }

    [Theory]
    [InlineData(0, 1, 0, 20)]
    [InlineData(1, 3, 0, 40)]
    [InlineData(2, 7, 0, 80)]
    [InlineData(3, 7, 15, 160)]
    public void HE解析六吉赫带宽(int control, int seg0, int seg1, int width)
    {
        var parsed = WifiInformationElementParser.Parse("6 GHz", 1, [255, 12, 36, 0, 0, 2, 0, 0, 0, 1, (byte)control, (byte)seg0, (byte)seg1, 0]);
        Assert.Equal(width, parsed.Width);
    }

    [Fact]
    public void 截断及超长元素不会越界()
    {
        Assert.Equal(20, WifiInformationElementParser.Parse("6 GHz", 1, [255, 7, 36, 0, 0, 2, 0, 0, 0, 192, 99, 1]).Width);
        Assert.Equal(20, WifiInformationElementParser.Parse("5 GHz", 36, [192, 1, 1, 61, 0, 255]).Width);
    }

    [Fact]
    public void HE跳过可选的VHT及同址BSS字段()
    {
        var layout = WifiInformationElementParser.Parse("6 GHz", 1,
            [255, 16, 36, 0, 0xC0, 2, 0, 0, 0, 0, 0, 0, 0, 1, 3, 7, 39, 0]);
        Assert.Equal((80, 7, (int?)39), (layout.Width, layout.Center, layout.SecondaryCenter));
    }

    [Fact]
    public void EHT解析六吉赫320兆赫并优先使用合法的宽带数据()
    {
        var layout = WifiInformationElementParser.Parse("6 GHz", 29,
            [255, 12, 36, 0, 0, 2, 0, 0, 0, 29, 3, 23, 15, 0,
             255, 9, 106, 1, 0, 0, 0, 0, 4, 15, 31]);
        Assert.Equal((320, 31, 1, 61), (layout.Width, layout.Center, layout.Start, layout.End));
        Assert.Equal(20, WifiInformationElementParser.Parse("5 GHz", 36, [255, 9, 106, 1, 0, 0, 0, 0, 4, 42, 50]).Width);
    }

    [Fact]
    public void 畸形的重复操作元素不应覆盖先前的有效内容()
    {
        var layout = WifiInformationElementParser.Parse("5 GHz", 36, [192, 5, 1, 42, 0, 0, 0, 192, 5, 1, 155, 0, 0, 0]);
        Assert.Equal((80, 42), (layout.Width, layout.Center));
    }

    private static byte[] Element(byte id, byte[] data) => [id, (byte)data.Length, .. data];
}

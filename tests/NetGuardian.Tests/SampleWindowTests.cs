using NetGuardian.Core.PeerDiagnostics;
using Xunit;

namespace NetGuardian.Tests;

public sealed class SampleWindowTests
{
    [Theory]
    [InlineData(0, 1000, 1000, 1750, false)]
    [InlineData(1000, 2000, 1000, 1750, true)]
    [InlineData(1000, 1000, 1000, 1750, false)]
    [InlineData(1200, 1100, 1000, 1750, false)]
    public void 计数与探测必须有实际重叠(long a, long b, long c, long d, bool expected)
        => Assert.Equal(expected, new SampleWindow(a, b).Overlaps(new(c, d)));

    [Fact]
    public void 缺计数或会话及出口不同或同毫秒应答都无法判断()
    {
        var id = Guid.NewGuid();
        SampleWindow window = new(1000, 2000);
        Assert.True(SampleWindow.Matches(id, 1, window, id, 1, new(1000, 1700)));
        Assert.False(SampleWindow.Matches(id, 1, window, id, 1, new(2000, 2500)));
        Assert.Null(SampleWindow.Matches(id, 1, null, id, 1, window));
        Assert.Null(SampleWindow.Matches(id, 1, window, Guid.NewGuid(), 1, window));
        Assert.Null(SampleWindow.Matches(id, 1, window, id, 2, window));
        Assert.Null(SampleWindow.Matches(id, 1, window, id, 1, new(1000, 1000)));
        Assert.Null(SampleWindow.Matches(id, 0, window, id, 0, window));
    }
}

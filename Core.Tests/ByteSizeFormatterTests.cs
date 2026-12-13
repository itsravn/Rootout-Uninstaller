using Rootout.Core.Cleanup;
using Xunit;

namespace Rootout.Core.Tests;

public sealed class ByteSizeFormatterTests
{
    [Fact]
    public void Format_ReturnsTemizForZeroOrNegative()
    {
        Assert.Equal("Temiz", ByteSizeFormatter.Format(0));
        Assert.Equal("Temiz", ByteSizeFormatter.Format(-10));
    }

    [Fact]
    public void Format_Uses1024BaseAndTurkishComma()
    {
        Assert.Equal("12 KB", ByteSizeFormatter.Format(12L * 1024));
        Assert.Equal("340 MB", ByteSizeFormatter.Format(340L * 1024 * 1024));
        Assert.Equal("1,2 GB", ByteSizeFormatter.Format((long)(1.2 * 1024 * 1024 * 1024)));
        Assert.Equal("512 B", ByteSizeFormatter.Format(512));
    }
}

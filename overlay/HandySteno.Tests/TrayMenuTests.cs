using System.Drawing;
using HandySteno.Overlay;
using Xunit;

namespace HandySteno.Tests;

public sealed class TrayMenuTests
{
    private static readonly Rectangle Work = new(0, 0, 1920, 1032);
    private static readonly Size Menu = new(300, 400);

    [Fact]
    public void StandsOverTheIconWhenTheTaskbarIsBelow()
    {
        var place = TrayMenuPlacement.Beside(new Rectangle(1700, 1040, 24, 24), Work, Menu, 12);
        Assert.Equal(new Rectangle(1424, 620, 300, 400), place);
    }

    [Fact]
    public void FollowsTheTaskbarOnOtherSides()
    {
        Assert.Equal(12, TrayMenuPlacement.Beside(new Rectangle(1700, -30, 24, 24), new Rectangle(0, 0, 1920, 1080), Menu, 12).Top);
        Assert.Equal(1920 - 12 - 300, TrayMenuPlacement.Beside(new Rectangle(1930, 900, 24, 24), Work, Menu, 12).Left);
        Assert.Equal(12, TrayMenuPlacement.Beside(new Rectangle(-30, 900, 24, 24), new Rectangle(0, 0, 1920, 1080), Menu, 12).Left);
    }

    [Fact]
    public void NeverLeavesTheWorkArea()
    {
        var place = TrayMenuPlacement.Beside(new Rectangle(100, 1040, 24, 24), Work, Menu, 12);
        Assert.Equal(0, place.Left);
        var small = TrayMenuPlacement.Beside(new Rectangle(1700, 1040, 24, 24), new Rectangle(0, 0, 250, 300), Menu, 12);
        Assert.True(small.Width <= 250 && small.Height <= 300 && small.Left >= 0 && small.Top >= 0);
    }

    [Theory]
    [InlineData(1700, 1080, 0, 16)] // Taskbar below: rises from it.
    [InlineData(1700, -30, 0, -16)] // Above.
    [InlineData(1920, 900, 16, 0)] // Right.
    [InlineData(-30, 900, -16, 0)] // Left.
    [InlineData(1700, 1000, 0, 16)] // Overflow flyout.
    public void SlidesInFromTheTaskbarSide(int x, int y, double dx, double dy) =>
        Assert.Equal((dx, dy), TrayMenuPlacement.Slide(new Rectangle(x, y, 24, 24), Work));
}

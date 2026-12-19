using HandySteno.Overlay;
using Xunit;
using System.Drawing;

namespace HandySteno.Tests;

public sealed class FlightMotionTests
{
    [Fact]
    public void WindowGrowsFromRowAndSignLandsInHeader()
    {
        var row = new FlightBox(20, 200, 60, 60);
        var window = new FlightBox(400, 100, 800, 600);
        var header = new FlightBox(416, 110, 32, 32);
        var start = FlightMotion.At(row, window, header, 0);
        var middle = FlightMotion.At(row, window, header, .5);
        var end = FlightMotion.At(row, window, header, 1);
        Assert.Equal(row, start.Window);
        Assert.Equal(row, start.Sign);
        Assert.Equal(0, start.WindowOpacity);
        Assert.Equal(window, end.Window);
        Assert.Equal(header, end.Sign);
        Assert.Equal(1, end.WindowOpacity);
        Assert.InRange(middle.Window.Width, row.Width, window.Width);
        Assert.InRange(middle.Sign.Width, header.Width, row.Width);
        Assert.True(middle.Sign.Y < (row.Y + header.Y) / 2);
    }

    [Fact]
    public void MenuIconStartsAtItsOwnBoundsAndMorphsWhileWindowGrows()
    {
        var button = new FlightBox(20, 200, 180, 40);
        var icon = new FlightBox(28, 208, 24, 24);
        var window = new FlightBox(400, 100, 800, 600);
        var header = new FlightBox(416, 110, 24, 24);
        Assert.Equal(icon, FlightMotion.At(button, window, header, 0, icon).Sign);
        Assert.Equal(button, FlightMotion.At(button, window, header, 0, icon).Window);
        Assert.Equal(header, FlightMotion.At(button, window, header, 1, icon).Sign);
        Assert.Equal(0, FlightMotion.MenuMorph(0));
        Assert.Equal(.5, FlightMotion.MenuMorph(.25));
        Assert.Equal(1, FlightMotion.MenuMorph(1));
    }

    [Fact]
    public void NativeMenuRowUsesASquareSign()
    {
        Assert.Equal(new FlightBox(20, 200, 40, 40), FlightMotion.IconIn(new(20, 200, 180, 40)));
    }

    [Fact]
    public void LayerIncludesAllEndpointsAndMarginOnOneMonitor()
    {
        Rectangle screen = new(0, 0, 1920, 1080), work = new(0, 0, 1920, 1040);
        var layer = FlightLayerBounds.Of([new(100, 200, 60, 60), new(400, 100, 800, 600),
            new(416, 110, 32, 32), new(80, 220, 24, 24)], [(screen, work, 1)], false);
        Assert.Equal(new Rectangle(56, 76, 1168, 648), layer);
    }

    [Fact]
    public void LayerClipsToTouchedWorkAreasAcrossNegativeCoordinates()
    {
        var layer = FlightLayerBounds.Of([new(-80, 1045, 24, 24), new(100, 800, 400, 260)],
            [(new(-1920, 0, 1920, 1080), new(-1920, 0, 1920, 1040), 1),
             (new(0, 0, 1920, 1080), new(0, 0, 1920, 1040), 2),
             (new(1920, 0, 1920, 1080), new(1920, 0, 1920, 1040), 1)], true);
        Assert.Equal(new Rectangle(-104, 712, 628, 328), layer);
    }

    [Fact]
    public void LayerOutsideAllMonitorsIsEmpty()
    {
        var layer = FlightLayerBounds.Of([new(3000, 200, 50, 50)],
            [(new(0, 0, 1920, 1080), new(0, 0, 1920, 1040), 1)], false);
        Assert.Equal(Rectangle.Empty, layer);
    }
}

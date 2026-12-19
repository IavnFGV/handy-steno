using HandySteno.Overlay;
using Xunit;

namespace HandySteno.Tests;

public class FlightPreparationTests
{
    [Theory]
    [InlineData(0, true)]
    [InlineData(4999, true)]
    [InlineData(5000, false)]
    [InlineData(5001, false)]
    public void PreparedFlightExpiresAfterFiveSeconds(long elapsed, bool expected)
    {
        Assert.Equal(expected, FlightPreparation.IsFresh(10000, 10000 + elapsed));
    }
}

using Arena.Server;

namespace Arena.Tests;

public class FixedTickerTests
{
    private const double Step = 1.0 / 30.0;

    [Fact]
    public void LessThanOneStep_RunsNothingYet()
    {
        var ticker = new FixedTicker(Step);
        Assert.Equal(0, ticker.Advance(Step * 0.5));
    }

    [Fact]
    public void LeftoverTime_CarriesOver()
    {
        var ticker = new FixedTicker(Step);
        Assert.Equal(0, ticker.Advance(Step * 0.6));
        Assert.Equal(1, ticker.Advance(Step * 0.6));
    }

    [Fact]
    public void OneSecond_RunsThirtySteps()
    {
        var ticker = new FixedTicker(Step, maxStepsPerUpdate: 100);
        int total = 0;
        for (int i = 0; i < 1000; i++)
            total += ticker.Advance(0.001);

        Assert.Equal(30, total);
    }

    [Fact]
    public void LongStall_IsCappedAndCounted()
    {
        var ticker = new FixedTicker(Step, maxStepsPerUpdate: 5);
        Assert.Equal(5, ticker.Advance(Step * 20.5));
        Assert.Equal(15, ticker.DroppedSteps);
    }

    [Fact]
    public void NegativeTime_IsIgnored()
    {
        var ticker = new FixedTicker(Step);
        Assert.Equal(0, ticker.Advance(-10));
        Assert.Equal(1, ticker.Advance(Step));
    }
}

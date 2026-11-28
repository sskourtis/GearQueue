using GearQueue.Options;
using GearQueue.Options.Validation;

namespace GearQueue.UnitTests.Options;

public class BatchOptionsValidatorTests
{
    private readonly BatchOptionsValidator _sut = new();

    [InlineData(1, 1)]
    [InlineData(100, 3600)]
    [Theory]
    public void Validate_Succeeds_WithValidOptions(int size, int timeLimitSeconds)
    {
        var result = _sut.Validate(new BatchOptions { Size = size, TimeLimit = TimeSpan.FromSeconds(timeLimitSeconds) });

        Assert.True(result.IsValid);
    }

    [InlineData(0)]
    [InlineData(-1)]
    [Theory]
    public void Validate_Fails_WhenSizeIsBelowOne(int size)
    {
        var result = _sut.Validate(new BatchOptions { Size = size, TimeLimit = TimeSpan.FromSeconds(1) });

        Assert.False(result.IsValid);
    }

    [InlineData(0)]
    [InlineData(-1)]
    [Theory]
    public void Validate_Fails_WhenTimeLimitIsNotPositive(int seconds)
    {
        var result = _sut.Validate(new BatchOptions { Size = 10, TimeLimit = TimeSpan.FromSeconds(seconds) });

        Assert.False(result.IsValid);
    }

    [Fact]
    public void Validate_Fails_WhenTimeLimitExceedsTheTimerLimit()
    {
        var result = _sut.Validate(new BatchOptions { Size = 10, TimeLimit = TimeSpan.FromDays(30) });

        Assert.False(result.IsValid);
    }
}

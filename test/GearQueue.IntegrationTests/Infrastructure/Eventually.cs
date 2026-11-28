namespace GearQueue.IntegrationTests.Infrastructure;

public static class Eventually
{
    /// <summary>
    /// Polls <paramref name="condition"/> until it holds or the timeout elapses.
    /// </summary>
    public static async Task<bool> TryUntil(Func<bool> condition, TimeSpan? timeout = null)
    {
        return await TryUntil(() => Task.FromResult(condition()), timeout);
    }

    public static async Task<bool> TryUntil(Func<Task<bool>> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));

        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return true;
            }

            await Task.Delay(50);
        }

        return await condition();
    }

    /// <summary>
    /// Like <see cref="TryUntil(System.Func{bool},System.Nullable{System.TimeSpan})"/> but fails the test on timeout.
    /// </summary>
    public static async Task Until(Func<bool> condition, string because, TimeSpan? timeout = null)
    {
        Assert.True(await TryUntil(condition, timeout), $"Timed out waiting until {because}");
    }

    public static async Task Until(Func<Task<bool>> condition, string because, TimeSpan? timeout = null)
    {
        Assert.True(await TryUntil(condition, timeout), $"Timed out waiting until {because}");
    }
}

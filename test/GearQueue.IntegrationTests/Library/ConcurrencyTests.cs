using GearQueue.IntegrationTests.Infrastructure;
using GearQueue.Options;
using GearQueue.Worker;

namespace GearQueue.IntegrationTests.Library;

public class ConcurrencyTests(GearmandFixture fixture) : IClassFixture<GearmandFixture>
{
    private GearmandContainer Gearmand => fixture.Gearmand;

    [Theory]
    [InlineData(ConcurrencyStrategy.AcrossServers, 1, 3)]
    [InlineData(ConcurrencyStrategy.AcrossServers, 2, 3)]
    [InlineData(ConcurrencyStrategy.PerServer, 1, 3)]
    public async Task MaxConcurrency_IsNeverExceeded(ConcurrencyStrategy strategy, int maxConcurrency, int connections)
    {
        const int jobCount = 9;
        var function = TestNames.Function();
        var running = 0;
        var maxObserved = 0;
        var handled = 0;
        using var producer = TestProducers.Create(Gearmand.ConnectionString);

        await using var worker = WorkerRunner.Start(
            TestWorkers.Options(Gearmand.ConnectionString, o =>
            {
                o.ConcurrencyStrategy = strategy;
                o.MaxConcurrency = maxConcurrency;
                o.Hosts[0].Connections = connections;
            }),
            Handlers.For(function),
            async _ =>
            {
                var now = Interlocked.Increment(ref running);
                InterlockedMax(ref maxObserved, now);
                await Task.Delay(100);
                Interlocked.Decrement(ref running);
                Interlocked.Increment(ref handled);
                return JobResult.Success;
            });

        for (var i = 0; i < jobCount; i++)
        {
            Assert.True(await producer.ProduceText(function, $"job-{i}"));
        }

        await Eventually.Until(() => Volatile.Read(ref handled) == jobCount, "all jobs are handled", TimeSpan.FromSeconds(20));

        Assert.Equal(maxConcurrency, maxObserved);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value &&
               Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }
}

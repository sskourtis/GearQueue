using GearQueue.IntegrationTests.Infrastructure;
using GearQueue.Options;
using GearQueue.Producer;

namespace GearQueue.IntegrationTests.Library;

public class BatchTests(GearmandFixture fixture) : IClassFixture<GearmandFixture>
{
    private GearmandContainer Gearmand => fixture.Gearmand;

    [Fact]
    public async Task FullBatch_IsHandledInASingleInvocation()
    {
        var function = TestNames.Function();
        var sink = new JobSink();
        using var producer = TestProducers.Create(Gearmand.ConnectionString);

        for (var i = 0; i < 5; i++)
        {
            Assert.True(await producer.ProduceText(function, $"job-{i}"));
        }

        await using var worker = WorkerRunner.Start(
            TestWorkers.Options(Gearmand.ConnectionString),
            Handlers.Batch(function, new BatchOptions { Size = 5, TimeLimit = TimeSpan.FromSeconds(30) }),
            sink.Handler());

        await Eventually.Until(() => sink.Batches.Count == 1, "the batch is handled");
        Assert.Equal(5, Assert.Single(sink.Batches).Length);
    }

    [Fact]
    public async Task IncompleteBatch_IsHandledWhenTheTimeLimitIsReached()
    {
        var function = TestNames.Function();
        var sink = new JobSink();
        using var producer = TestProducers.Create(Gearmand.ConnectionString);

        await using var worker = WorkerRunner.Start(
            TestWorkers.Options(Gearmand.ConnectionString),
            Handlers.Batch(function, new BatchOptions { Size = 100, TimeLimit = TimeSpan.FromSeconds(1) }),
            sink.Handler());

        for (var i = 0; i < 3; i++)
        {
            Assert.True(await producer.ProduceText(function, $"job-{i}"));
        }

        await Eventually.Until(() => sink.Jobs.Count == 3, "the incomplete batch is handled", TimeSpan.FromSeconds(10));
        Assert.All(sink.Batches, b => Assert.True(b.Length <= 3));
    }

    [Fact]
    public async Task BatchByKey_GroupsJobsByTheirBatchKey()
    {
        var function = TestNames.Function();
        var sink = new JobSink();
        using var producer = TestProducers.Create(Gearmand.ConnectionString);

        foreach (var key in new[] { "a", "b", "a", "b" })
        {
            Assert.True(await producer.ProduceText(function, key, new JobOptions { BatchKey = key }));
        }

        await using var worker = WorkerRunner.Start(
            TestWorkers.Options(Gearmand.ConnectionString),
            Handlers.Batch(function, new BatchOptions { Size = 2, TimeLimit = TimeSpan.FromSeconds(30), ByKey = true }),
            sink.Handler());

        await Eventually.Until(() => sink.Batches.Count == 2, "both keyed batches are handled");

        Assert.All(sink.Batches, batch =>
        {
            Assert.Equal(2, batch.Length);
            Assert.All(batch, job => Assert.Equal(batch[0].BatchKey, job.BatchKey));
            Assert.All(batch, job => Assert.Equal(job.BatchKey, job.Text));
        });
    }
}

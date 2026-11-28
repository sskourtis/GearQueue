using GearQueue.IntegrationTests.Infrastructure;
using GearQueue.Options;

namespace GearQueue.IntegrationTests.Library;

public class ProduceConsumeTests(GearmandFixture fixture) : IClassFixture<GearmandFixture>
{
    private GearmandContainer Gearmand => fixture.Gearmand;

    [Fact]
    public async Task ProducedJob_IsConsumedByWorker_WithSynchronousExecutor()
    {
        var function = TestNames.Function();
        var sink = new JobSink();
        using var producer = TestProducers.Create(Gearmand.ConnectionString);

        await using var worker = WorkerRunner.Start(
            TestWorkers.Options(Gearmand.ConnectionString),
            Handlers.For(function),
            sink.Handler());

        Assert.True(await producer.ProduceText(function, "hello"));

        await Eventually.Until(() => sink.Jobs.Count == 1, "the job is handled");
        var job = Assert.Single(sink.Jobs);
        Assert.Equal(function, job.FunctionName);
        Assert.Equal("hello", job.Text);
    }

    [Fact]
    public async Task ManyJobs_AreEachConsumedExactlyOnce_WithAsynchronousExecutor()
    {
        const int jobCount = 100;
        var function = TestNames.Function();
        var sink = new JobSink();
        using var producer = TestProducers.Create(Gearmand.ConnectionString);

        await using var worker = WorkerRunner.Start(
            TestWorkers.Options(Gearmand.ConnectionString, o =>
            {
                o.MaxConcurrency = 8;
                o.Hosts[0].Connections = 2;
            }),
            Handlers.For(function),
            async context =>
            {
                await Task.Delay(Random.Shared.Next(1, 10));
                sink.Record(context);
                return Worker.JobResult.Success;
            });

        var results = await Task.WhenAll(Enumerable.Range(0, jobCount)
            .Select(i => producer.ProduceText(function, $"job-{i}")));
        Assert.All(results, Assert.True);

        await Eventually.Until(() => sink.Jobs.Count >= jobCount, "all jobs are handled", TimeSpan.FromSeconds(30));

        Assert.Equal(
            Enumerable.Range(0, jobCount).Select(i => $"job-{i}").Order(),
            sink.Jobs.Select(j => j.Text).Order());

        await Eventually.Until(async () =>
            (await Infrastructure.Protocol.GearmanAdmin.StatusAsync(Gearmand.Host, Gearmand.Port, function))?.Total == 0,
            "the server reports no pending jobs");
    }

    [Fact]
    public async Task Worker_WithMultipleFunctions_RoutesJobsByFunctionName()
    {
        var first = TestNames.Function("first");
        var second = TestNames.Function("second");
        var sink = new JobSink();
        using var producer = TestProducers.Create(Gearmand.ConnectionString);

        await using var worker = WorkerRunner.Start(
            TestWorkers.Options(Gearmand.ConnectionString),
            Handlers.For(first, second),
            sink.Handler());

        Assert.True(await producer.ProduceText(first, "a"));
        Assert.True(await producer.ProduceText(second, "b"));

        await Eventually.Until(() => sink.Jobs.Count == 2, "both jobs are handled");
        Assert.Contains(sink.Jobs, j => j.FunctionName == first && j.Text == "a");
        Assert.Contains(sink.Jobs, j => j.FunctionName == second && j.Text == "b");
    }

    [Fact]
    public async Task Worker_WithPollingInsteadOfPreSleep_ConsumesJobs()
    {
        var function = TestNames.Function();
        var sink = new JobSink();
        using var producer = TestProducers.Create(Gearmand.ConnectionString);

        await using var worker = WorkerRunner.Start(
            TestWorkers.Options(Gearmand.ConnectionString, o =>
            {
                o.Hosts[0].UsePreSleep = false;
                o.Hosts[0].PollingDelay = TimeSpan.FromMilliseconds(100);
            }),
            Handlers.For(function),
            sink.Handler());

        Assert.True(await producer.ProduceText(function, "polled"));

        await Eventually.Until(() => sink.Jobs.Count == 1, "the job is handled");
    }

    [Theory]
    [InlineData(ConcurrencyStrategy.AcrossServers)]
    [InlineData(ConcurrencyStrategy.PerServer)]
    [InlineData(ConcurrencyStrategy.PerConnection)]
    public async Task EveryConcurrencyStrategy_ConsumesJobs(ConcurrencyStrategy strategy)
    {
        const int jobCount = 20;
        var function = TestNames.Function();
        var sink = new JobSink();
        using var producer = TestProducers.Create(Gearmand.ConnectionString);

        await using var worker = WorkerRunner.Start(
            TestWorkers.Options(Gearmand.ConnectionString, o =>
            {
                o.ConcurrencyStrategy = strategy;
                o.MaxConcurrency = 4;
                o.Hosts[0].Connections = 2;
            }),
            Handlers.For(function),
            sink.Handler());

        for (var i = 0; i < jobCount; i++)
        {
            Assert.True(await producer.ProduceText(function, $"job-{i}"));
        }

        await Eventually.Until(() => sink.Jobs.Count == jobCount, "all jobs are handled");
    }

    [Fact]
    public async Task FailedJob_IsNotRedelivered()
    {
        var function = TestNames.Function();
        var sink = new JobSink();
        using var producer = TestProducers.Create(Gearmand.ConnectionString);

        await using var worker = WorkerRunner.Start(
            TestWorkers.Options(Gearmand.ConnectionString),
            Handlers.For(function),
            sink.Handler(Worker.JobResult.Failure));

        Assert.True(await producer.ProduceText(function, "fails"));

        await Eventually.Until(() => sink.Jobs.Count == 1, "the job is handled");
        await Task.Delay(500);

        Assert.Single(sink.Jobs);
        Assert.Equal(0,
            (await Infrastructure.Protocol.GearmanAdmin.StatusAsync(Gearmand.Host, Gearmand.Port, function))?.Total);
    }
}

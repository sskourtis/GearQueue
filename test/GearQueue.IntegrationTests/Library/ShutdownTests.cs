using System.Collections.Concurrent;
using GearQueue.IntegrationTests.Infrastructure;
using GearQueue.IntegrationTests.Infrastructure.Protocol;
using GearQueue.Options;
using GearQueue.Worker;

namespace GearQueue.IntegrationTests.Library;

/// <summary>
/// Graceful shutdown: running jobs finish and report their result, jobs that were grabbed but never started
/// go back to the server, and handlers observe the shutdown.
/// </summary>
public class ShutdownTests(GearmandFixture fixture) : IClassFixture<GearmandFixture>
{
    private GearmandContainer Gearmand => fixture.Gearmand;

    private Task<GearmanAdmin.FunctionStatus?> Status(string function) =>
        GearmanAdmin.StatusAsync(Gearmand.Host, Gearmand.Port, function);

    [Fact]
    public async Task Shutdown_WaitsForRunningAsyncJobs_AndReportsTheirResult()
    {
        var function = TestNames.Function();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = false;
        using var producer = TestProducers.Create(Gearmand.ConnectionString);

        var worker = WorkerRunner.Start(
            TestWorkers.Options(Gearmand.ConnectionString, o => o.MaxConcurrency = 4),
            Handlers.For(function),
            async _ =>
            {
                started.TrySetResult();
                // Ignores cancellation on purpose: a job that needs a moment to finish cleanly
                await Task.Delay(TimeSpan.FromSeconds(1));
                finished = true;
                return JobResult.Success;
            });

        Assert.True(await producer.ProduceText(function, "job"));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Null(await worker.StopAsync(TimeSpan.FromSeconds(10)));

        Assert.True(finished, "the worker stopped before the running job finished");
        // Completed (not requeued after the connection closed)
        Assert.Equal(0, (await Status(function))?.Total);
    }

    [Fact]
    public async Task Shutdown_HandsJobsThatNeverStartedBackToTheServer()
    {
        var function = TestNames.Function();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handled = new ConcurrentQueue<string>();
        using var producer = TestProducers.Create(Gearmand.ConnectionString);

        // Two connections sharing a single execution slot: the second connection grabs a job and waits for the slot
        var worker = WorkerRunner.Start(
            TestWorkers.Options(Gearmand.ConnectionString, o =>
            {
                o.ConcurrencyStrategy = ConcurrencyStrategy.PerServer;
                o.MaxConcurrency = 1;
                o.Hosts[0].Connections = 2;
            }),
            Handlers.For(function),
            async context =>
            {
                handled.Enqueue(System.Text.Encoding.UTF8.GetString(context.Data));
                await release.Task;
                return JobResult.Success;
            });

        Assert.True(await producer.ProduceText(function, "running"));
        await Eventually.Until(() => handled.Count == 1, "the first job starts");

        Assert.True(await producer.ProduceText(function, "waiting-for-a-slot"));
        await Eventually.Until(async () => (await Status(function))?.Running == 2, "the second job is grabbed");

        var stop = worker.StopAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(200);
        release.SetResult();
        Assert.Null(await stop);

        Assert.Equal(["running"], handled);

        // The job that never started is queued again for another worker
        await Eventually.Until(async () => (await Status(function)) is { Total: 1, Running: 0 },
            "the unstarted job is requeued");
    }

    [Fact]
    public async Task Shutdown_HandsJobsWaitingInAnIncompleteBatchBackToTheServer()
    {
        var function = TestNames.Function();
        var sink = new JobSink();
        using var producer = TestProducers.Create(Gearmand.ConnectionString);

        var worker = WorkerRunner.Start(
            TestWorkers.Options(Gearmand.ConnectionString),
            Handlers.Batch(function, new BatchOptions { Size = 10, TimeLimit = TimeSpan.FromMinutes(5) }),
            sink.Handler());

        for (var i = 0; i < 3; i++)
        {
            Assert.True(await producer.ProduceText(function, $"job-{i}"));
        }

        await Eventually.Until(async () => (await Status(function))?.Running == 3, "the jobs are grabbed into a batch");

        Assert.Null(await worker.StopAsync(TimeSpan.FromSeconds(10)));

        Assert.Empty(sink.Jobs);
        await Eventually.Until(async () => (await Status(function)) is { Total: 3, Running: 0 },
            "the batched jobs are requeued");
    }

    [Fact]
    public async Task Shutdown_IsObservedByBatchHandlers()
    {
        var function = TestNames.Function();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedCancellation = false;
        using var producer = TestProducers.Create(Gearmand.ConnectionString);

        var worker = WorkerRunner.Start(
            TestWorkers.Options(Gearmand.ConnectionString),
            Handlers.Batch(function, new BatchOptions { Size = 2, TimeLimit = TimeSpan.FromMinutes(5) }),
            async context =>
            {
                started.TrySetResult();

                try
                {
                    await Task.Delay(Timeout.Infinite, context.CancellationToken);
                }
                catch (OperationCanceledException)
                {
                    observedCancellation = true;
                }

                return JobResult.Failure;
            });

        Assert.True(await producer.ProduceText(function, "a"));
        Assert.True(await producer.ProduceText(function, "b"));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Null(await worker.StopAsync(TimeSpan.FromSeconds(5)));
        Assert.True(observedCancellation);
    }
}

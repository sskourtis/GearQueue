using GearQueue.DependencyInjection;
using GearQueue.IntegrationTests.Infrastructure;
using GearQueue.Options;
using GearQueue.Worker;
using GearQueue.Worker.Pipeline;
using Microsoft.Extensions.DependencyInjection;

namespace GearQueue.IntegrationTests.Library;

public class BatchValidationTests
{
    public sealed class BatchHandler : IHandler
    {
        public Task<JobResult> Handle(JobContext context) => Task.FromResult(JobResult.Success);
    }

    public static TheoryData<int, TimeSpan> InvalidOptions => new()
    {
        { 0, TimeSpan.FromSeconds(1) },
        { 10, TimeSpan.Zero },
        { 10, TimeSpan.FromSeconds(-1) },
    };

    [Theory]
    [MemberData(nameof(InvalidOptions))]
    public void SetBatchHandler_RejectsInvalidOptions_AtRegistration(int size, TimeSpan timeLimit)
    {
        var services = new ServiceCollection();

        var exception = Assert.Throws<ArgumentException>(() => services.AddGearQueue(g =>
            g.AddWorker("Hosts=localhost")
                .SetBatchHandler<BatchHandler>("fn", new BatchOptions { Size = size, TimeLimit = timeLimit })));

        Assert.Contains("fn", exception.Message);
    }

    [Theory]
    [MemberData(nameof(InvalidOptions))]
    public async Task Worker_RejectsInvalidBatchOptions_OnStart(int size, TimeSpan timeLimit)
    {
        var worker = new Worker.Worker(
            TestWorkers.Options("Hosts=localhost"),
            new WorkerPipeline([new DelegateHandlerMiddleware(_ => Task.FromResult(JobResult.Success))]),
            Handlers.Batch("fn", new BatchOptions { Size = size, TimeLimit = timeLimit }),
            TestLogging.Factory);

        await Assert.ThrowsAsync<ArgumentException>(() => worker.Start(TestContext.Current.CancellationToken));
    }
}

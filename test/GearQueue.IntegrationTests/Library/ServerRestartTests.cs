using GearQueue.IntegrationTests.Infrastructure;

namespace GearQueue.IntegrationTests.Library;

/// <summary>
/// Tests that stop and start the gearmand process. Each test owns its container.
/// </summary>
public class ServerRestartTests : IAsyncLifetime
{
    private GearmandContainer _gearmand = null!;

    public async ValueTask InitializeAsync()
    {
        _gearmand = await GearmandContainer.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _gearmand.DisposeAsync();
    }

    [Fact]
    public async Task Worker_ReconnectsAndConsumes_AfterServerRestart()
    {
        var function = TestNames.Function();
        var sink = new JobSink();
        using var producer = TestProducers.Create(_gearmand.ConnectionString);

        await using var worker = WorkerRunner.Start(
            TestWorkers.Options(_gearmand.ConnectionString),
            Handlers.For(function),
            sink.Handler());

        Assert.True(await producer.ProduceText(function, "before"));
        await Eventually.Until(() => sink.Jobs.Count == 1, "the first job is handled");

        await _gearmand.StopServerAsync();
        await Task.Delay(TimeSpan.FromSeconds(1));
        await _gearmand.StartServerAsync();

        // A fresh producer avoids depending on how the pool treats connections to the old server process
        using var freshProducer = TestProducers.Create(_gearmand.ConnectionString);
        Assert.True(await freshProducer.ProduceText(function, "after"));

        await Eventually.Until(() => sink.Jobs.Count == 2, "the job submitted after the restart is handled",
            TimeSpan.FromSeconds(20));
        Assert.Contains(sink.Jobs, j => j.Text == "after");
    }

    [Fact]
    public async Task Producer_SubmitsOnTheFirstAttempt_AfterServerRestart()
    {
        var function = TestNames.Function();
        using var producer = TestProducers.Create(_gearmand.ConnectionString);

        // Leaves an idle connection in the pool
        Assert.True(await producer.ProduceText(function, "before"));

        await _gearmand.RestartServerAsync();

        // The pooled connection was closed by the old server process and must not be used
        Assert.True(await producer.ProduceText(function, "after"));
    }
}

using GearQueue.IntegrationTests.Infrastructure;
using GearQueue.IntegrationTests.Infrastructure.Protocol;
using GearQueue.Options;

namespace GearQueue.IntegrationTests.FakeServer;

/// <summary>
/// User-visible effects of connect timeouts: a server that drops packets (host down, IP moved, firewall)
/// must be treated like any other unreachable server.
/// </summary>
public class ConnectTimeoutTests
{
    private static async Task GearmanLikeScript(FakeConnection connection, CancellationToken ct,
        Func<string, Task>? onComplete = null)
    {
        var assigned = false;

        while (true)
        {
            var request = await connection.ReadAsync(ct);

            switch (request.Type)
            {
                case PacketTypes.SubmitJobBg:
                    await connection.SendAsync(PacketTypes.JobCreated, "H:fake:1");
                    break;
                case PacketTypes.GrabJob when !assigned:
                    assigned = true;
                    await connection.SendAsync(PacketTypes.JobAssign, "H:fake:1", "fn", "payload");
                    break;
                case PacketTypes.GrabJob:
                    await connection.SendAsync(PacketTypes.NoJob);
                    break;
                case PacketTypes.WorkComplete when onComplete is not null:
                    await onComplete(request.Args[0]);
                    break;
            }
        }
    }

    [Fact]
    public async Task Worker_KeepsRetrying_WhenConnectTimesOut_AndConsumesOnceServerResponds()
    {
        await using var server = new FakeGearmanServer((c, ct) => GearmanLikeScript(c, ct), unresponsive: true);
        var sink = new JobSink();

        await using var worker = WorkerRunner.Start(
            TestWorkers.Options(server.ConnectionString, o =>
            {
                o.Hosts[0].Host.ConnectionTimeout = TimeSpan.FromMilliseconds(300);
            }),
            Handlers.For("fn"),
            sink.Handler());

        // Let at least one connection attempt time out
        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.False(worker.Task.IsCompleted, $"The worker stopped: {worker.Task.Exception}");

        server.StartResponding();

        await Eventually.Until(() => sink.Jobs.Count == 1, "the job is consumed once the server responds",
            TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task Producer_FailsOver_WhenFirstServerTimesOutOnConnect()
    {
        await using var unresponsive = new FakeGearmanServer((c, ct) => GearmanLikeScript(c, ct), unresponsive: true);
        await using var healthy = new FakeGearmanServer((c, ct) => GearmanLikeScript(c, ct));

        using var producer = TestProducers.Create(
            $"Hosts={unresponsive.Host}:{unresponsive.Port},{healthy.Host}:{healthy.Port}",
            o =>
            {
                o.DistributionStrategy = DistributionStrategy.PrimaryWithFailover;

                foreach (var pool in o.ConnectionPools)
                {
                    pool.Host.ConnectionTimeout = TimeSpan.FromMilliseconds(300);
                }
            });

        Assert.True(await producer.ProduceText("fn", "data"));
    }

    [Fact]
    public async Task Producer_ReturnsFalse_WhenTheOnlyServerTimesOutOnConnect()
    {
        await using var unresponsive = new FakeGearmanServer((c, ct) => GearmanLikeScript(c, ct), unresponsive: true);

        using var producer = TestProducers.Create(unresponsive.ConnectionString, o =>
            o.ConnectionPools[0].Host.ConnectionTimeout = TimeSpan.FromMilliseconds(300));

        Assert.False(await producer.ProduceText("fn", "data"));
    }
}

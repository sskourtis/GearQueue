using GearQueue.IntegrationTests.Infrastructure;
using GearQueue.IntegrationTests.Infrastructure.Protocol;
using GearQueue.Options;

namespace GearQueue.IntegrationTests.FakeServer;

public class ProducerFaultTests
{
    [Fact]
    public async Task Producer_NeverReadsALateReply_AsTheReplyToTheNextJob()
    {
        var submissions = 0;

        await using var server = new FakeGearmanServer(async (c, ct) =>
        {
            while (true)
            {
                await c.ReadUntilAsync(PacketTypes.SubmitJobBg, ct);

                if (Interlocked.Increment(ref submissions) == 1)
                {
                    // First job: accepted, but the reply arrives after the client's receive timeout
                    await Task.Delay(TimeSpan.FromMilliseconds(800), ct);
                    await c.SendAsync(PacketTypes.JobCreated, "H:fake:late");
                }
                else
                {
                    // Every later job is rejected
                    await c.SendAsync(PacketTypes.Error, "QUEUE_ERROR", "rejected");
                }
            }
        });

        using var producer = TestProducers.Create(server.ConnectionString, o =>
            o.ConnectionPools[0].Host.ReceiveTimeout = TimeSpan.FromMilliseconds(300));

        Assert.False(await producer.ProduceText("fn", "first"));
        await Task.Delay(TimeSpan.FromSeconds(1)); // the late JOB_CREATED is now sitting on the first connection

        // Rejected by the server: must not be reported as submitted because of the stale JOB_CREATED
        Assert.False(await producer.ProduceText("fn", "second"));
        Assert.Equal(2, server.AcceptedConnections);
    }

    [Fact]
    public async Task Producer_ReturnsFalse_WhenThePoolIsExhausted()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new FakeGearmanServer(async (c, ct) =>
        {
            while (true)
            {
                await c.ReadUntilAsync(PacketTypes.SubmitJobBg, ct);
                await release.Task.WaitAsync(ct);
                await c.SendAsync(PacketTypes.JobCreated, "H:fake:1");
            }
        });

        using var producer = TestProducers.Create(server.ConnectionString, o =>
        {
            o.ConnectionPools[0].MaxConnections = 1;
            o.ConnectionPools[0].NewConnectionTimeout = TimeSpan.FromMilliseconds(200);
            o.ConnectionPools[0].Host.ReceiveTimeout = TimeSpan.FromSeconds(10);
        });

        var first = producer.ProduceText("fn", "holds-the-only-connection");
        await Eventually.Until(() => server.AcceptedConnections == 1, "the first submission is in flight");

        Assert.False(await producer.ProduceText("fn", "no-connection-available"));

        release.SetResult();
        Assert.True(await first);
    }

    [Fact]
    public async Task Producer_FailsOver_WhenFirstServerNeverReplies()
    {
        await using var silent = new FakeGearmanServer(async (c, ct) =>
        {
            await c.ReadUntilAsync(PacketTypes.SubmitJobBg, ct);
            await Task.Delay(Timeout.Infinite, ct);
        });

        await using var healthy = new FakeGearmanServer(async (c, ct) =>
        {
            while (true)
            {
                await c.ReadUntilAsync(PacketTypes.SubmitJobBg, ct);
                await c.SendAsync(PacketTypes.JobCreated, "H:fake:1");
            }
        });

        using var producer = TestProducers.Create($"Hosts={silent.Host}:{silent.Port},{healthy.Host}:{healthy.Port}", o =>
        {
            o.DistributionStrategy = DistributionStrategy.PrimaryWithFailover;
            o.ConnectionPools[0].Host.ReceiveTimeout = TimeSpan.FromMilliseconds(300);
        });

        Assert.True(await producer.ProduceText("fn", "data"));
    }
}

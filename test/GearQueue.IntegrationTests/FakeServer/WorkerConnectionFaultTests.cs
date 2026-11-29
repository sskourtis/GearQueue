using GearQueue.IntegrationTests.Infrastructure;
using GearQueue.IntegrationTests.Infrastructure.Protocol;

namespace GearQueue.IntegrationTests.FakeServer;

/// <summary>
/// The worker connection loop must survive misbehaving servers and keep request/reply pairing intact.
/// </summary>
public class WorkerConnectionFaultTests
{
    /// <summary>
    /// A well-behaved server that assigns <paramref name="payloads"/> one by one, then answers NO_JOB.
    /// </summary>
    private static async Task ServeJobs(FakeConnection connection, CancellationToken ct, Queue<string> payloads)
    {
        while (true)
        {
            var request = await connection.ReadAsync(ct);

            if (request.Type != PacketTypes.GrabJob)
            {
                continue;
            }

            if (payloads.TryDequeue(out var payload))
            {
                await connection.SendAsync(PacketTypes.JobAssign, $"H:fake:{payload}", "fn", payload);
            }
            else
            {
                await connection.SendAsync(PacketTypes.NoJob);
            }
        }
    }

    private static Infrastructure.WorkerRunner StartWorker(FakeGearmanServer server, JobSink sink,
        Action<GearQueue.Options.WorkerOptions>? configure = null) =>
        WorkerRunner.Start(
            TestWorkers.Options(server.ConnectionString, o =>
            {
                o.Hosts[0].Host.ReceiveTimeout = TimeSpan.FromMilliseconds(500);
                configure?.Invoke(o);
            }),
            Handlers.For("fn"),
            sink.Handler());

    [Fact]
    public async Task Worker_Reconnects_WhenGrabJobGetsNoReply()
    {
        var payloads = new Queue<string>(["job"]);

        await using var server = new FakeGearmanServer(async (c, ct) =>
        {
            if (c.Index == 0)
            {
                // A server that accepted the request but never answers (frozen process, half-open connection)
                await c.ReadUntilAsync(PacketTypes.GrabJob, ct);
                await Task.Delay(Timeout.Infinite, ct);
            }

            await ServeJobs(c, ct, payloads);
        });

        var sink = new JobSink();
        await using var worker = StartWorker(server, sink);

        await Eventually.Until(() => sink.Jobs.Count == 1, "the job is consumed on a new connection");
        Assert.True(server.AcceptedConnections >= 2);
    }

    [Fact]
    public async Task Worker_Reconnects_WhenGrabJobGetsAnUnexpectedPacket()
    {
        var payloads = new Queue<string>(["job"]);

        await using var server = new FakeGearmanServer(async (c, ct) =>
        {
            if (c.Index == 0)
            {
                // Out of sync stream: a packet that is never a reply to GRAB_JOB
                await c.ReadUntilAsync(PacketTypes.GrabJob, ct);
                await c.SendAsync(PacketTypes.JobCreated, "H:fake:1");
                await Task.Delay(Timeout.Infinite, ct);
            }

            await ServeJobs(c, ct, payloads);
        });

        var sink = new JobSink();
        await using var worker = StartWorker(server, sink);

        await Eventually.Until(() => sink.Jobs.Count == 1, "the job is consumed on a new connection");
        Assert.True(server.AcceptedConnections >= 2);
    }

    [Fact]
    public async Task Worker_SkipsUnsolicitedErrorAndNoop_AndReadsTheRealReplyToGrabJob()
    {
        await using var server = new FakeGearmanServer(async (c, ct) =>
        {
            var assigned = false;

            while (true)
            {
                var request = await c.ReadAsync(ct);

                if (request.Type != PacketTypes.GrabJob)
                {
                    continue;
                }

                if (assigned)
                {
                    await c.SendAsync(PacketTypes.NoJob);
                    continue;
                }

                assigned = true;

                // e.g. the error for a result sent for a job from a previous connection, and a late wake-up
                await c.SendAsync(PacketTypes.Error, "JOB_NOT_FOUND", "Job given in work result not found");
                await c.SendAsync(PacketTypes.Noop);
                await c.SendAsync(PacketTypes.JobAssign, "H:fake:1", "fn", "job");
            }
        });

        var sink = new JobSink();

        // Polling with a long delay: if the real reply were left unread, the job would only be seen
        // after the next poll
        await using var worker = StartWorker(server, sink, o =>
        {
            o.Hosts[0].UsePreSleep = false;
            o.Hosts[0].PollingDelay = TimeSpan.FromSeconds(30);
        });

        await Eventually.Until(() => sink.Jobs.Count == 1, "the job is consumed right away", TimeSpan.FromSeconds(3));
        Assert.Equal(1, server.AcceptedConnections);
    }

    [Fact]
    public async Task Worker_Reconnects_WhenServerResetsTheConnection()
    {
        var payloads = new Queue<string>(["job"]);

        await using var server = new FakeGearmanServer(async (c, ct) =>
        {
            if (c.Index == 0)
            {
                await c.ReadUntilAsync(PacketTypes.GrabJob, ct);
                c.Reset();
                return;
            }

            await ServeJobs(c, ct, payloads);
        });

        var sink = new JobSink();
        await using var worker = StartWorker(server, sink);

        await Eventually.Until(() => sink.Jobs.Count == 1, "the job is consumed on a new connection");
    }

    [Fact]
    public async Task Worker_ReregistersFunctions_AfterReconnecting()
    {
        var firstRequestOfSecondConnection = new TaskCompletionSource<(int Type, string[] Args)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new FakeGearmanServer(async (c, ct) =>
        {
            if (c.Index == 0)
            {
                await c.ReadUntilAsync(PacketTypes.GrabJob, ct);
                c.Reset();
                return;
            }

            var first = await c.ReadAsync(ct);
            firstRequestOfSecondConnection.TrySetResult(first);

            await ServeJobs(c, ct, new Queue<string>());
        });

        var sink = new JobSink();
        await using var worker = StartWorker(server, sink);

        var request = await firstRequestOfSecondConnection.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(PacketTypes.CanDo, request.Type);
        Assert.Equal("fn", request.Args[0]);
    }

    [Fact]
    public async Task Worker_StopsCleanly_WhenCancelledDuringPollingDelay()
    {
        await using var server = new FakeGearmanServer((c, ct) => ServeJobs(c, ct, new Queue<string>()));
        var sink = new JobSink();

        var worker = StartWorker(server, sink, o =>
        {
            o.Hosts[0].UsePreSleep = false;
            o.Hosts[0].PollingDelay = TimeSpan.FromSeconds(30);
        });

        await Task.Delay(300);

        Assert.Null(await worker.StopAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Worker_StopsCleanly_WhenCancelledWhileReconnecting()
    {
        await using var server = new FakeGearmanServer(
            (c, ct) => Task.Delay(Timeout.Infinite, ct), unresponsive: true);
        var sink = new JobSink();

        var worker = StartWorker(server, sink, o =>
        {
            o.Hosts[0].Host.ConnectionTimeout = TimeSpan.FromMilliseconds(200);
            o.Hosts[0].ReconnectTimeout = TimeSpan.FromSeconds(30);
        });

        await Task.Delay(500);

        Assert.Null(await worker.StopAsync(TimeSpan.FromSeconds(5)));
    }
}

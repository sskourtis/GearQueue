using GearQueue.IntegrationTests.Infrastructure;
using GearQueue.IntegrationTests.Infrastructure.Protocol;

namespace GearQueue.IntegrationTests.FakeServer;

/// <summary>
/// Verifies that the scripted fake server speaks enough of the protocol for the library to work against it.
/// Fault-injection tests build on the same mechanics.
/// </summary>
public class FakeServerSmokeTests
{
    [Fact]
    public async Task Producer_SubmitsJob_ToFakeServer()
    {
        await using var server = new FakeGearmanServer(async (connection, ct) =>
        {
            while (true)
            {
                await connection.ReadUntilAsync(PacketTypes.SubmitJobBg, ct);
                await connection.SendAsync(PacketTypes.JobCreated, "H:fake:1");
            }
        });

        using var producer = TestProducers.Create(server.ConnectionString);

        Assert.True(await producer.ProduceText("fn", "data"));
        Assert.Empty(server.ScriptErrors);
    }

    [Fact]
    public async Task Worker_HandlesJobAndReportsResult_ToFakeServer()
    {
        var completed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new FakeGearmanServer(async (connection, ct) =>
        {
            var assigned = false;

            while (true)
            {
                var request = await connection.ReadAsync(ct);

                switch (request.Type)
                {
                    case PacketTypes.GrabJob when !assigned:
                        assigned = true;
                        await connection.SendAsync(PacketTypes.JobAssign, "H:fake:1", "fn", "payload");
                        break;
                    case PacketTypes.GrabJob:
                        await connection.SendAsync(PacketTypes.NoJob);
                        break;
                    case PacketTypes.WorkComplete:
                        completed.TrySetResult(request.Args[0]);
                        break;
                }
            }
        });

        var sink = new JobSink();

        await using var worker = WorkerRunner.Start(
            TestWorkers.Options(server.ConnectionString),
            Handlers.For("fn"),
            sink.Handler());

        var handle = await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("H:fake:1", handle);
        Assert.Equal("payload", Assert.Single(sink.Jobs).Text);
        Assert.Empty(server.ScriptErrors);
    }
}

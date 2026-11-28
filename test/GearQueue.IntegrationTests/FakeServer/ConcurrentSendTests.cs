using System.Collections.Concurrent;
using GearQueue.IntegrationTests.Infrastructure;
using GearQueue.IntegrationTests.Infrastructure.Protocol;
using GearQueue.Network;
using GearQueue.Options;
using GearQueue.Protocol.Request;

namespace GearQueue.IntegrationTests.FakeServer;

public class ConcurrentSendTests
{
    [Fact]
    public async Task ConcurrentSends_NeverInterleavePackets()
    {
        const int senders = 32;
        const int packetSize = 256 * 1024;
        var bodies = new ConcurrentQueue<string>();

        await using var server = new FakeGearmanServer(async (c, ct) =>
        {
            while (true)
            {
                var request = await c.ReadAsync(ct);
                bodies.Enqueue(request.Args[0]);
            }
        });

        using var connection = new Connection(TestLogging.Factory, new HostOptions
        {
            Hostname = server.Host,
            Port = server.Port,
            SendTimeout = TimeSpan.FromSeconds(10),
        });
        await connection.Connect();

        await Task.WhenAll(Enumerable.Range(0, senders).Select(i => Task.Run(() =>
            connection.SendPacket(RequestFactory.Echo(Enumerable.Repeat((byte)('A' + i % 26), packetSize).ToArray())))));

        await Eventually.Until(() => bodies.Count == senders, "every packet is received");

        // Each packet arrives whole: a single repeated character of the expected size
        Assert.All(bodies, body =>
        {
            Assert.Equal(packetSize, body.Length);
            Assert.All(body, ch => Assert.Equal(body[0], ch));
        });
        Assert.Empty(server.ScriptErrors);
    }
}

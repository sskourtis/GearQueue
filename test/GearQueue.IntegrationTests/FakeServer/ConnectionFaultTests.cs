using System.Net.Sockets;
using GearQueue.IntegrationTests.Infrastructure;
using GearQueue.IntegrationTests.Infrastructure.Protocol;
using GearQueue.Network;
using GearQueue.Options;
using GearQueue.Protocol;
using GearQueue.Protocol.Request;

namespace GearQueue.IntegrationTests.FakeServer;

/// <summary>
/// Fault injection for <see cref="Connection"/>: every connection-level failure must surface as a
/// <see cref="SocketException"/>, and any failure that may leave the protocol stream out of sync
/// must mark the connection as broken.
/// </summary>
public class ConnectionFaultTests
{
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromMilliseconds(300);

    private static Connection CreateConnection(FakeGearmanServer server) =>
        new(TestLogging.Factory, new HostOptions
        {
            Hostname = server.Host,
            Port = server.Port,
            ConnectionTimeout = ShortTimeout,
            ReceiveTimeout = ShortTimeout,
            SendTimeout = ShortTimeout,
        });

    private static Task Idle(FakeConnection connection, CancellationToken ct) => Task.Delay(Timeout.Infinite, ct);

    [Fact]
    public async Task Connect_WhenServerDoesNotAnswer_ThrowsSocketTimedOut()
    {
        await using var server = new FakeGearmanServer(Idle, unresponsive: true);
        using var connection = CreateConnection(server);

        var exception = await Assert.ThrowsAsync<SocketException>(() => connection.Connect());

        Assert.Equal(SocketError.TimedOut, exception.SocketErrorCode);
    }

    [Fact]
    public async Task Connect_WhenCallerCancels_ThrowsOperationCanceled()
    {
        await using var server = new FakeGearmanServer(Idle, unresponsive: true);
        using var connection = new Connection(TestLogging.Factory, new HostOptions
        {
            Hostname = server.Host,
            Port = server.Port,
            ConnectionTimeout = TimeSpan.FromSeconds(30),
        });
        using var cts = new CancellationTokenSource(ShortTimeout);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connection.Connect(cts.Token));
    }

    [Fact]
    public async Task GetPacket_WhenNothingArrivesInTime_ReturnsNull_AndConnectionStaysUsable()
    {
        var sendNoop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new FakeGearmanServer(async (c, ct) =>
        {
            await sendNoop.Task.WaitAsync(ct);
            await c.SendAsync(PacketTypes.Noop);
            await Idle(c, ct);
        });
        using var connection = CreateConnection(server);
        await connection.Connect();

        Assert.Null(await connection.GetPacket());
        Assert.False(connection.IsBroken);

        sendNoop.SetResult();

        var packet = await connection.GetPacket();
        Assert.Equal(PacketType.Noop, packet?.Type);
    }

    [Fact]
    public async Task GetPacket_WhenCallerCancelsBeforeAnyByte_ReturnsNull_AndConnectionStaysUsable()
    {
        await using var server = new FakeGearmanServer(Idle);
        using var connection = new Connection(TestLogging.Factory, new HostOptions
        {
            Hostname = server.Host,
            Port = server.Port,
            ReceiveTimeout = TimeSpan.FromSeconds(30),
        });
        await connection.Connect();
        using var cts = new CancellationTokenSource(ShortTimeout);

        Assert.Null(await connection.GetPacket(cts.Token));
        Assert.False(connection.IsBroken);
    }

    [Fact]
    public async Task GetPacket_WhenTimeoutElapsesInTheMiddleOfTheHeader_ThrowsAndMarksBroken()
    {
        await using var server = new FakeGearmanServer(async (c, ct) =>
        {
            await c.SendRawAsync(GearmanPacket.Response(PacketTypes.Noop)[..6]);
            await Idle(c, ct);
        });
        using var connection = CreateConnection(server);
        await connection.Connect();

        var exception = await Assert.ThrowsAsync<SocketException>(() => connection.GetPacket());

        Assert.Equal(SocketError.TimedOut, exception.SocketErrorCode);
        Assert.True(connection.IsBroken);
    }

    [Fact]
    public async Task GetPacket_WhenTimeoutElapsesInTheMiddleOfTheBody_ThrowsAndMarksBroken()
    {
        await using var server = new FakeGearmanServer(async (c, ct) =>
        {
            var packet = GearmanPacket.Response(PacketTypes.JobCreated, "H:server:1");
            await c.SendRawAsync(packet[..(GearmanPacket.HeaderSize + 3)]);
            await Idle(c, ct);
        });
        using var connection = CreateConnection(server);
        await connection.Connect();

        var exception = await Assert.ThrowsAsync<SocketException>(() => connection.GetPacket());

        Assert.Equal(SocketError.TimedOut, exception.SocketErrorCode);
        Assert.True(connection.IsBroken);
    }

    [Fact]
    public async Task GetPacket_WhenCallerCancelsInTheMiddleOfAPacket_ThrowsOperationCanceledAndMarksBroken()
    {
        await using var server = new FakeGearmanServer(async (c, ct) =>
        {
            await c.SendRawAsync(GearmanPacket.Response(PacketTypes.Noop)[..6]);
            await Idle(c, ct);
        });
        using var connection = new Connection(TestLogging.Factory, new HostOptions
        {
            Hostname = server.Host,
            Port = server.Port,
            ReceiveTimeout = TimeSpan.FromSeconds(30),
        });
        await connection.Connect();
        using var cts = new CancellationTokenSource(ShortTimeout);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connection.GetPacket(cts.Token));
        Assert.True(connection.IsBroken);
    }

    [Fact]
    public async Task GetPacket_WhenMagicIsInvalid_ThrowsAndMarksBroken()
    {
        await using var server = new FakeGearmanServer(async (c, ct) =>
        {
            // A request packet ("\0REQ") where a response is expected
            await c.SendRawAsync(GearmanPacket.Request(PacketTypes.Noop));
            await Idle(c, ct);
        });
        using var connection = CreateConnection(server);
        await connection.Connect();

        var exception = await Assert.ThrowsAsync<SocketException>(() => connection.GetPacket());

        Assert.Equal(SocketError.ProtocolNotSupported, exception.SocketErrorCode);
        Assert.True(connection.IsBroken);
    }

    [Fact]
    public async Task GetPacket_WhenLengthIsNegative_ThrowsSocketExceptionInsteadOfOverflow()
    {
        await using var server = new FakeGearmanServer(async (c, ct) =>
        {
            var packet = GearmanPacket.Response(PacketTypes.JobCreated);
            packet[8] = 0xFF; // length = -1 (big endian)
            packet[9] = 0xFF;
            packet[10] = 0xFF;
            packet[11] = 0xFF;
            await c.SendRawAsync(packet);
            await Idle(c, ct);
        });
        using var connection = CreateConnection(server);
        await connection.Connect();

        var exception = await Assert.ThrowsAsync<SocketException>(() => connection.GetPacket());

        Assert.Equal(SocketError.ProtocolNotSupported, exception.SocketErrorCode);
        Assert.True(connection.IsBroken);
    }

    [Fact]
    public async Task GetPacket_WhenServerClosesTheConnection_ThrowsAndMarksBroken()
    {
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new FakeGearmanServer(async (c, ct) =>
        {
            // Reset only once the client finished connecting, otherwise Connect itself may observe the reset
            await connected.Task.WaitAsync(ct);
            c.Reset();
        });
        using var connection = CreateConnection(server);
        await connection.Connect();
        connected.SetResult();

        await Assert.ThrowsAsync<SocketException>(() => connection.GetPacket());
        Assert.True(connection.IsBroken);
    }

    [Fact]
    public async Task GetPacket_WithSkipBodyAndCancellationToken_SkipsTheBody()
    {
        await using var server = new FakeGearmanServer(async (c, ct) =>
        {
            await c.SendAsync(PacketTypes.JobCreated, "H:server:1");
            await Idle(c, ct);
        });
        using var connection = CreateConnection(server);
        await connection.Connect();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var packet = await connection.GetPacket(cts.Token, skipBody: true);

        Assert.Equal(PacketType.JobCreated, packet?.Type);
        Assert.Empty(packet!.Value.Data);
        Assert.False(connection.IsBroken);
    }

    [Fact]
    public async Task SendPacket_WhenServerStopsReading_ThrowsSocketTimedOutAndMarksBroken()
    {
        await using var server = new FakeGearmanServer(Idle);
        using var connection = CreateConnection(server);
        await connection.Connect();

        // Large enough to fill the socket buffers of both sides
        var packet = RequestFactory.Echo(new byte[64 * 1024 * 1024]);

        var exception = await Assert.ThrowsAsync<SocketException>(() => connection.SendPacket(packet));

        Assert.Equal(SocketError.TimedOut, exception.SocketErrorCode);
        Assert.True(connection.IsBroken);
    }

    [Fact]
    public async Task Reconnect_ClearsBrokenState()
    {
        await using var server = new FakeGearmanServer(async (c, ct) =>
        {
            if (c.Index == 0)
            {
                await c.SendRawAsync(GearmanPacket.Request(PacketTypes.Noop));
            }

            await Idle(c, ct);
        });
        using var connection = CreateConnection(server);
        await connection.Connect();
        await Assert.ThrowsAsync<SocketException>(() => connection.GetPacket());
        Assert.True(connection.IsBroken);

        await connection.Connect();

        Assert.False(connection.IsBroken);
    }
}

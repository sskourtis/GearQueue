using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using GearQueue.IntegrationTests.Infrastructure.Protocol;

namespace GearQueue.IntegrationTests.Infrastructure;

/// <summary>
/// An in-process, scripted gearman server used for deterministic fault injection:
/// delayed or missing responses, partial packets, unsolicited packets, malformed headers,
/// abrupt connection resets and so on. Each accepted connection runs the provided script.
/// </summary>
public sealed class FakeGearmanServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly Func<FakeConnection, CancellationToken, Task> _script;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentBag<Task> _connectionTasks = [];
    private readonly ConcurrentBag<FakeConnection> _connections = [];
    private readonly Task _acceptLoop;
    private readonly TaskCompletionSource _acceptGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<Socket> _queueFillers = [];
    private int _acceptedConnections;

    public string Host => "127.0.0.1";
    public int Port { get; }
    public string ConnectionString => $"Hosts={Host}:{Port}";

    /// <summary>
    /// Number of TCP connections accepted so far.
    /// </summary>
    public int AcceptedConnections => Volatile.Read(ref _acceptedConnections);

    /// <summary>
    /// Exceptions thrown by connection scripts (other than cancellation / disconnects).
    /// </summary>
    public ConcurrentQueue<Exception> ScriptErrors { get; } = new();

    /// <param name="script">Runs for every accepted connection.</param>
    /// <param name="unresponsive">When true, the server does not accept connections and fills its accept queue,
    /// so new connection attempts hang until they time out (like a host that drops packets).
    /// Call <see cref="StartResponding"/> to make it reachable again.</param>
    public FakeGearmanServer(Func<FakeConnection, CancellationToken, Task> script, bool unresponsive = false)
    {
        _script = script;
        _listener.Start(backlog: 1);
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;

        if (unresponsive)
        {
            FillAcceptQueue();
        }
        else
        {
            _acceptGate.SetResult();
        }

        _acceptLoop = AcceptLoop();
    }

    /// <summary>
    /// Starts accepting connections (see the unresponsive constructor argument).
    /// </summary>
    public void StartResponding() => _acceptGate.TrySetResult();

    private void FillAcceptQueue()
    {
        // Once the kernel accept queue is full, Linux drops further SYNs and connection attempts hang.
        for (var i = 0; i < 64; i++)
        {
            var filler = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            var connect = filler.ConnectAsync(IPAddress.Loopback, Port);

            if (!connect.Wait(TimeSpan.FromMilliseconds(200)))
            {
                filler.Dispose();
                return;
            }

            _queueFillers.Add(filler);
        }

        throw new InvalidOperationException("Could not fill the accept queue");
    }

    private async Task AcceptLoop()
    {
        try
        {
            await _acceptGate.Task.WaitAsync(_cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!_cts.IsCancellationRequested)
        {
            Socket socket;

            try
            {
                socket = await _listener.AcceptSocketAsync(_cts.Token);
            }
            catch (Exception)
            {
                return;
            }

            var index = Interlocked.Increment(ref _acceptedConnections) - 1;
            var connection = new FakeConnection(socket, index);
            _connections.Add(connection);
            _connectionTasks.Add(RunScript(connection));
        }
    }

    private async Task RunScript(FakeConnection connection)
    {
        try
        {
            await _script(connection, _cts.Token);
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException
                                      or FakeConnectionClosedException)
        {
            // Expected when either side goes away
        }
        catch (Exception e)
        {
            ScriptErrors.Enqueue(e);
        }
        finally
        {
            connection.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _listener.Stop();

        foreach (var connection in _connections)
        {
            connection.Dispose();
        }

        foreach (var filler in _queueFillers)
        {
            filler.Dispose();
        }

        await _acceptLoop;
        await Task.WhenAll(_connectionTasks);
        _cts.Dispose();
    }
}

public sealed class FakeConnectionClosedException() : Exception("The client closed the connection");

/// <summary>
/// One client connection on the fake server.
/// </summary>
public sealed class FakeConnection(Socket socket, int index) : IDisposable
{
    /// <summary>
    /// Zero-based order in which this connection was accepted by the server.
    /// </summary>
    public int Index { get; } = index;

    /// <summary>
    /// Every request received on this connection, in order.
    /// </summary>
    public ConcurrentQueue<(int Type, string[] Args)> Received { get; } = new();

    /// <summary>
    /// Reads the next request packet. Throws <see cref="FakeConnectionClosedException"/> when the client disconnects.
    /// </summary>
    public async Task<(int Type, string[] Args)> ReadAsync(CancellationToken cancellationToken)
    {
        var packet = await GearmanPacket.ReadAsync(socket, cancellationToken)
                     ?? throw new FakeConnectionClosedException();

        var request = (packet.Type, GearmanPacket.SplitArgs(packet.Body));
        Received.Enqueue(request);

        return request;
    }

    /// <summary>
    /// Reads requests until one of the given type arrives.
    /// </summary>
    public async Task<(int Type, string[] Args)> ReadUntilAsync(int type, CancellationToken cancellationToken)
    {
        while (true)
        {
            var request = await ReadAsync(cancellationToken);

            if (request.Type == type)
            {
                return request;
            }
        }
    }

    public Task SendAsync(int type, params string[] args) => SendRawAsync(GearmanPacket.Response(type, args));

    public async Task SendRawAsync(byte[] bytes)
    {
        await socket.SendAsync(bytes, SocketFlags.None);
    }

    /// <summary>
    /// Closes the connection with a TCP reset instead of a graceful FIN.
    /// </summary>
    public void Reset()
    {
        try
        {
            socket.LingerState = new LingerOption(true, 0);
            socket.Close();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        socket.Dispose();
    }
}

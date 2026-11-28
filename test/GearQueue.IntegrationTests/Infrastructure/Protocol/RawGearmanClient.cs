using System.Net.Sockets;
using System.Text;

namespace GearQueue.IntegrationTests.Infrastructure.Protocol;

/// <summary>
/// A raw protocol client used to observe gearmand behaviour directly, without the library in between.
/// </summary>
internal sealed class RawGearmanClient : IAsyncDisposable
{
    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
    {
        NoDelay = true
    };

    public static async Task<RawGearmanClient> ConnectAsync(string host, int port)
    {
        var client = new RawGearmanClient();
        await client._socket.ConnectAsync(host, port);
        return client;
    }

    public Task SendAsync(int type, params string[] args) => SendRawAsync(GearmanPacket.Request(type, args));

    public async Task SendRawAsync(byte[] bytes)
    {
        await _socket.SendAsync(bytes, SocketFlags.None);
    }

    /// <summary>
    /// Waits for the next packet. Returns null on timeout or when the server closed the connection.
    /// </summary>
    public async Task<(int Type, string[] Args)?> ReceiveAsync(TimeSpan? timeout = null, int maxArgs = int.MaxValue)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(5));

        try
        {
            var packet = await GearmanPacket.ReadAsync(_socket, cts.Token);

            return packet is null
                ? null
                : (packet.Value.Type, GearmanPacket.SplitArgs(packet.Value.Body, maxArgs));
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// Submits a background job and returns the job handle from JOB_CREATED.
    /// </summary>
    public async Task<string> SubmitBackgroundAsync(string function, string uniqueId, string data)
    {
        await SendAsync(PacketTypes.SubmitJobBg, function, uniqueId, data);

        var response = await ReceiveAsync() ?? throw new InvalidOperationException("No response to SUBMIT_JOB_BG");

        if (response.Type != PacketTypes.JobCreated)
        {
            throw new InvalidOperationException(
                $"Expected JOB_CREATED but got {response.Type}: {string.Join(" | ", response.Args)}");
        }

        return response.Args[0];
    }

    public void Abort()
    {
        _socket.LingerState = new LingerOption(true, 0);
        _socket.Close();
    }

    public ValueTask DisposeAsync()
    {
        _socket.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Client for gearmand's text administrative protocol, which shares the job server port.
/// </summary>
internal static class GearmanAdmin
{
    public sealed record FunctionStatus(string Function, int Total, int Running, int AvailableWorkers);

    public static async Task<IReadOnlyList<FunctionStatus>> StatusAsync(string host, int port)
    {
        var lines = await CommandAsync(host, port, "status");

        return lines
            .Select(l => l.Split('\t'))
            .Where(p => p.Length == 4)
            .Select(p => new FunctionStatus(p[0], int.Parse(p[1]), int.Parse(p[2]), int.Parse(p[3])))
            .ToList();
    }

    public static async Task<FunctionStatus?> StatusAsync(string host, int port, string function)
    {
        return (await StatusAsync(host, port)).FirstOrDefault(s => s.Function == function);
    }

    public static async Task<IReadOnlyList<string>> CommandAsync(string host, int port, string command)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await socket.ConnectAsync(host, port, cts.Token);
        await socket.SendAsync(Encoding.ASCII.GetBytes(command + "\n"), SocketFlags.None, cts.Token);

        var buffer = new byte[8192];
        var text = new StringBuilder();

        // Multi-line responses end with a line containing a single '.'; single-line responses
        // (e.g. "version") end with the first newline.
        while (true)
        {
            var received = await socket.ReceiveAsync(buffer, SocketFlags.None, cts.Token);

            if (received == 0)
            {
                break;
            }

            text.Append(Encoding.ASCII.GetString(buffer, 0, received));
            var current = text.ToString();

            if (current.EndsWith(".\n") || (command != "status" && command != "workers" && current.EndsWith('\n')))
            {
                break;
            }
        }

        return text.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(l => l != ".")
            .ToList();
    }
}

using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using GearQueue.Logging;
using GearQueue.Options;
using GearQueue.Protocol;
using GearQueue.Protocol.Request;
using GearQueue.Protocol.Response;
using Microsoft.Extensions.Logging;

namespace GearQueue.Network;

internal interface IConnection : IDisposable
{
    int Id { get; }

    /// <summary>
    /// True when the connection can no longer be trusted: the protocol stream may be out of sync
    /// (partial packet sent or received, malformed packet, missing response), the socket failed, or - while
    /// no request is in flight - the server closed the connection or sent unsolicited data.
    /// A broken connection must be discarded, never reused.
    /// </summary>
    bool IsBroken { get; }

    Task Connect(CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends a whole packet.
    /// </summary>
    /// <exception cref="SocketException">On socket errors and when the send timeout elapses. The connection is broken.</exception>
    /// <exception cref="OperationCanceledException">When <paramref name="cancellationToken"/> is cancelled. The connection is broken.</exception>
    Task SendPacket(RequestPacket packet, CancellationToken cancellationToken = default);

    /// <summary>
    /// Receives one packet.
    /// Returns null when the receive timeout elapses or <paramref name="cancellationToken"/> is cancelled
    /// <b>before any byte of a packet was read</b>; in that case the stream is still in sync.
    /// </summary>
    /// <exception cref="SocketException">On socket errors, malformed packets, a closed connection, or when the
    /// receive timeout elapses in the middle of a packet. The connection is broken.</exception>
    /// <exception cref="OperationCanceledException">When <paramref name="cancellationToken"/> is cancelled in the
    /// middle of a packet. The connection is broken.</exception>
    Task<ResponsePacket?> GetPacket(CancellationToken cancellationToken = default, bool skipBody = false);

    /// <summary>
    /// Marks the connection as broken, e.g. when an expected response never arrived and may still be in flight.
    /// </summary>
    void Invalidate();
}

internal class Connection : IConnection
{
    private const int HeaderSize = 12;

    // Keep-alive probe settings used when HostOptions.TcpKeepAliveTime is enabled
    private const int KeepAliveIntervalSeconds = 5;
    private const int KeepAliveRetryCount = 3;

    private static int _nextId = 0;

    private readonly ILogger<Connection> _logger;
    public int Id { get; }

    private Socket? _socket;
    private volatile bool _disposed;
    private volatile bool _broken;
    private readonly object _disposeLock = new();

    // Packets must be written one at a time: a worker connection sends job results from handler tasks while its
    // loop sends GRAB_JOB / PRE_SLEEP, and partial writes of two packets must never interleave on the stream.
    // Connect takes the same lock so a socket is never replaced underneath a send.
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private readonly HostOptions _options;

    internal HostOptions Options => _options;

    public bool IsBroken => _broken || _disposed || HasUnexpectedInput();

    /// <summary>
    /// Only meaningful while no request is in flight (e.g. for an idle pooled connection): a readable socket then
    /// means the server closed the connection (end of stream) or sent bytes nobody asked for.
    /// </summary>
    private bool HasUnexpectedInput()
    {
        var socket = _socket;

        if (socket is null)
        {
            return false;
        }

        try
        {
            return socket.Poll(0, SelectMode.SelectRead);
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            return true;
        }
    }

    public Connection(ILoggerFactory loggerFactory, HostOptions options)
    {
        _logger = loggerFactory.CreateLogger<Connection>();
        Id = Interlocked.Increment(ref _nextId);
        _options = options;
    }

    public void Invalidate() => _broken = true;

    public async Task Connect(CancellationToken cancellationToken = default)
    {
        using var timeoutCts = new CancellationTokenSource(_options.ConnectionTimeout);
        using var linkedCts = LinkWithCaller(cancellationToken, timeoutCts);

        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await ConnectWithTimeout((linkedCts ?? timeoutCts).Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The connection timeout elapsed: report it as a socket error so callers handle it like any other
            // unreachable server (retry / fail over) instead of as a caller cancellation.
            _broken = true;
            throw new SocketException((int)SocketError.TimedOut);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task ConnectWithTimeout(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_options.Hostname))
            throw new ArgumentNullException(nameof(_options.Hostname));

        if (_options.Port is <= 0 or > 65535)
            throw new ArgumentException("port must be between 1 and 65535");

        if (!IPAddress.TryParse(_options.Hostname, out var address))
        {
            var addresses = await Dns.GetHostAddressesAsync(_options.Hostname, cancellationToken).ConfigureAwait(false);

            if (addresses.Length == 0)
            {
                throw new SocketException((int)SocketError.HostNotFound);
            }

            // Pick a random entry to spread connections across all the addresses of the host
            address = addresses[Random.Shared.Next(addresses.Length)];
        }

        cancellationToken.ThrowIfCancellationRequested();

        var endPoint = new IPEndPoint(address, _options.Port);

        // dispose old object on reconnect
        _socket?.Dispose();

        var socket = new Socket(
            address.AddressFamily.Equals(AddressFamily.InterNetworkV6)
                ? AddressFamily.InterNetworkV6
                : AddressFamily.InterNetwork,
            SocketType.Stream,
            ProtocolType.Tcp);

        ConfigureSocket(socket, _options);

        _socket = socket;
        _broken = false;

        await socket.ConnectAsync(endPoint, cancellationToken).ConfigureAwait(false);

        _logger.LogConnectionEstablished(_options.Hostname, _options.Port, Id);
    }

    /// <summary>
    /// Links the operation timeout with the caller's token. Returns null (no extra allocation) when the caller's
    /// token can never be cancelled, which is the common case.
    /// </summary>
    private static CancellationTokenSource? LinkWithCaller(CancellationToken cancellationToken, CancellationTokenSource timeoutCts) =>
        cancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token)
            : null;

    internal static void ConfigureSocket(Socket socket, HostOptions options)
    {
        socket.NoDelay = true;

        if (options.TcpKeepAliveTime <= TimeSpan.Zero)
        {
            return;
        }

        // Detects peers that disappeared without closing the connection (crashed host, network partition)
        // while the connection is idle, e.g. a worker waiting for NOOP after PRE_SLEEP.
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime,
            Math.Max(1, (int)Math.Ceiling(options.TcpKeepAliveTime.TotalSeconds)));
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, KeepAliveIntervalSeconds);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, KeepAliveRetryCount);
    }

    public async Task SendPacket(RequestPacket packet, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await SendPacketLocked(packet, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task SendPacketLocked(RequestPacket packet, CancellationToken cancellationToken)
    {
        var socket = GetSocket();

        using var timeoutCts = new CancellationTokenSource(_options.SendTimeout);
        using var linkedCts = LinkWithCaller(cancellationToken, timeoutCts);

        try
        {
            await SendAll(socket, packet.FullData, (linkedCts ?? timeoutCts).Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Part of the packet may have been written: the stream can't be trusted anymore
            _broken = true;
            throw new SocketException((int)SocketError.TimedOut);
        }
        catch (OperationCanceledException)
        {
            _broken = true;
            throw;
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            _broken = true;
            throw AsSocketException(e);
        }
    }

    private static async Task SendAll(Socket socket, byte[] buffer, CancellationToken cancellationToken)
    {
        var totalBytesSent = 0;
        while (totalBytesSent < buffer.Length)
        {
            var bytesSent = await socket.SendAsync(
                buffer.AsMemory(totalBytesSent),
                SocketFlags.None,
                cancellationToken).ConfigureAwait(false);

            if (bytesSent == 0)
            {
                throw new SocketException((int)SocketError.ConnectionAborted);
            }

            totalBytesSent += bytesSent;
        }
    }

    public async Task<ResponsePacket?> GetPacket(CancellationToken cancellationToken = default, bool skipBody = false)
    {
        var socket = GetSocket();

        using var timeoutCts = new CancellationTokenSource(_options.ReceiveTimeout);
        using var linkedCts = LinkWithCaller(cancellationToken, timeoutCts);

        var progress = new ReceiveProgress();

        try
        {
            return await ReceivePacket(socket, progress, skipBody, (linkedCts ?? timeoutCts).Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!progress.Started)
        {
            // Nothing was read: the stream is still in sync, there was just no packet in time
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The receive timeout elapsed in the middle of a packet
            _broken = true;
            throw new SocketException((int)SocketError.TimedOut);
        }
        catch (OperationCanceledException)
        {
            _broken = true;
            throw;
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            _broken = true;
            throw AsSocketException(e);
        }
    }

    private async Task<ResponsePacket?> ReceivePacket(
        Socket socket,
        ReceiveProgress progress,
        bool skipBody,
        CancellationToken cancellationToken)
    {
        var headerBuffer = ArrayPool<byte>.Shared.Rent(HeaderSize);

        try
        {
            await ReceiveExactAsync(socket, headerBuffer, HeaderSize, progress, cancellationToken).ConfigureAwait(false);

            var header = headerBuffer.AsSpan(0, HeaderSize);

            // Every response starts with the "\0RES" magic. Anything else means the stream is out of sync.
            if (header[0] != 0 || header[1] != (byte)'R' || header[2] != (byte)'E' || header[3] != (byte)'S')
            {
                throw new SocketException((int)SocketError.ProtocolNotSupported);
            }

            var type = BinaryPrimitives.ReadInt32BigEndian(header.Slice(4, 4));
            var length = BinaryPrimitives.ReadInt32BigEndian(header.Slice(8, 4));

            if (length < 0)
            {
                throw new SocketException((int)SocketError.ProtocolNotSupported);
            }

            if (length == 0)
            {
                return new ResponsePacket
                {
                    Type = (PacketType)type,
                    Data = []
                };
            }

            if (skipBody)
            {
                // The body still has to be read from the socket, but into a pooled buffer since nobody needs it
                var bodyBuffer = ArrayPool<byte>.Shared.Rent(length);

                try
                {
                    await ReceiveExactAsync(socket, bodyBuffer, length, progress, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(bodyBuffer);
                }

                return new ResponsePacket
                {
                    Type = (PacketType)type,
                    Data = [],
                };
            }

            var data = new byte[length];

            await ReceiveExactAsync(socket, data, length, progress, cancellationToken).ConfigureAwait(false);

            return new ResponsePacket
            {
                Type = (PacketType)type,
                Data = data,
            };
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(headerBuffer);
        }
    }

    private static async Task ReceiveExactAsync(
        Socket socket,
        byte[] buffer,
        int length,
        ReceiveProgress progress,
        CancellationToken cancellationToken)
    {
        var totalRead = 0;

        while (totalRead < length)
        {
            var received = await socket.ReceiveAsync(
                buffer.AsMemory(totalRead, length - totalRead),
                SocketFlags.None,
                cancellationToken).ConfigureAwait(false);

            if (received == 0)
            {
                throw new SocketException((int)SocketError.ConnectionAborted);
            }

            progress.Started = true;
            totalRead += received;
        }
    }

    private Socket GetSocket()
    {
        ThrowIfDisposed();

        return _socket ?? throw new InvalidOperationException("Connection is not connected");
    }

    private static SocketException AsSocketException(Exception exception) => exception switch
    {
        SocketException socketException => socketException,
        // The socket was disposed underneath the operation (shutdown or reconnect)
        _ => new SocketException((int)SocketError.OperationAborted),
    };

    public void Dispose()
    {
        if (_disposed)
            return;

        lock (_disposeLock)
        {
            if (_disposed)
                return;

            try
            {
                _socket?.Shutdown(SocketShutdown.Both);
            }
            catch
            {
                // Ignore errors during shutdown
            }

            _socket?.Close();
            _socket?.Dispose();
            _socket = null;

            _logger.LogConnectionClosed(Id);

            _disposed = true;
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(Connection));
        }
    }

    private sealed class ReceiveProgress
    {
        public bool Started { get; set; }
    }
}

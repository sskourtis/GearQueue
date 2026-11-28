using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;

namespace GearQueue.IntegrationTests.Infrastructure.Protocol;

/// <summary>
/// Minimal, self-contained implementation of the gearman binary protocol framing.
/// It is deliberately independent from the library code so tests do not validate
/// the library against itself.
/// </summary>
internal static class GearmanPacket
{
    public const int HeaderSize = 12;

    private static readonly byte[] RequestMagic = "\0REQ"u8.ToArray();
    private static readonly byte[] ResponseMagic = "\0RES"u8.ToArray();

    public static byte[] Request(int type, params string[] args) =>
        Build(RequestMagic, type, Join(args.Select(Encoding.UTF8.GetBytes).ToArray()));

    public static byte[] Request(int type, byte[] body) => Build(RequestMagic, type, body);

    public static byte[] Response(int type, params string[] args) =>
        Build(ResponseMagic, type, Join(args.Select(Encoding.UTF8.GetBytes).ToArray()));

    public static byte[] Response(int type, byte[] body) => Build(ResponseMagic, type, body);

    /// <summary>
    /// Joins arguments with the NUL separator used by the protocol.
    /// </summary>
    public static byte[] Join(params byte[][] args)
    {
        using var stream = new MemoryStream();

        for (var i = 0; i < args.Length; i++)
        {
            if (i > 0)
            {
                stream.WriteByte(0);
            }

            stream.Write(args[i]);
        }

        return stream.ToArray();
    }

    public static string[] SplitArgs(byte[] body, int maxArgs = int.MaxValue)
    {
        var result = new List<string>();
        var start = 0;

        for (var i = 0; i < body.Length && result.Count < maxArgs - 1; i++)
        {
            if (body[i] != 0)
            {
                continue;
            }

            result.Add(Encoding.UTF8.GetString(body, start, i - start));
            start = i + 1;
        }

        result.Add(Encoding.UTF8.GetString(body, start, body.Length - start));

        return result.ToArray();
    }

    private static byte[] Build(byte[] magic, int type, byte[] body)
    {
        var packet = new byte[HeaderSize + body.Length];
        magic.CopyTo(packet, 0);
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(4), type);
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(8), body.Length);
        body.CopyTo(packet, HeaderSize);

        return packet;
    }

    /// <summary>
    /// Reads one packet. Returns null when the remote side closed the connection.
    /// </summary>
    public static async Task<(int Type, byte[] Body)?> ReadAsync(Socket socket, CancellationToken cancellationToken)
    {
        var header = new byte[HeaderSize];

        if (!await ReadExactAsync(socket, header, cancellationToken))
        {
            return null;
        }

        var type = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4));
        var length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(8));
        var body = new byte[length];

        if (length > 0 && !await ReadExactAsync(socket, body, cancellationToken))
        {
            return null;
        }

        return (type, body);
    }

    private static async Task<bool> ReadExactAsync(Socket socket, byte[] buffer, CancellationToken cancellationToken)
    {
        var read = 0;

        while (read < buffer.Length)
        {
            var received = await socket.ReceiveAsync(buffer.AsMemory(read), SocketFlags.None, cancellationToken);

            if (received == 0)
            {
                return false;
            }

            read += received;
        }

        return true;
    }
}

/// <summary>
/// Gearman packet type numbers (see http://gearman.org/protocol/).
/// </summary>
internal static class PacketTypes
{
    public const int CanDo = 1;
    public const int PreSleep = 4;
    public const int Noop = 6;
    public const int SubmitJob = 7;
    public const int JobCreated = 8;
    public const int GrabJob = 9;
    public const int NoJob = 10;
    public const int JobAssign = 11;
    public const int WorkComplete = 13;
    public const int WorkFail = 14;
    public const int SubmitJobBg = 18;
    public const int Error = 19;
    public const int GrabJobUniq = 30;
    public const int JobAssignUniq = 31;
}

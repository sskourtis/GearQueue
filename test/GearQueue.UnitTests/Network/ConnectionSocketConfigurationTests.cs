using System.Net.Sockets;
using GearQueue.Network;
using GearQueue.Options;

namespace GearQueue.UnitTests.Network;

public class ConnectionSocketConfigurationTests
{
    [Fact]
    public void ConfigureSocket_EnablesKeepAlive_WithConfiguredIdleTime()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

        Connection.ConfigureSocket(socket, new HostOptions
        {
            Hostname = "localhost",
            TcpKeepAliveTime = TimeSpan.FromSeconds(42),
        });

        Assert.True(socket.NoDelay);
        Assert.NotEqual(0, (int)socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive)!);
        Assert.Equal(42, (int)socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime)!);
    }

    [Fact]
    public void ConfigureSocket_LeavesKeepAliveDisabled_WhenIdleTimeIsZero()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

        Connection.ConfigureSocket(socket, new HostOptions
        {
            Hostname = "localhost",
            TcpKeepAliveTime = TimeSpan.Zero,
        });

        Assert.Equal(0, (int)socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive)!);
    }
}

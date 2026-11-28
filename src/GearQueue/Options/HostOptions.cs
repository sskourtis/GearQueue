namespace GearQueue.Options;

public sealed class HostOptions
{
    /// <summary>
    /// Gearman job server hostname or IP 
    /// </summary>
    public required string Hostname { get; set; }
    
    /// <summary>
    /// Gearman job server port, default 4730 
    /// </summary>
    public int Port { get; set; } = 4730;
    
    /// <summary>
    /// Socket connection timeout
    /// </summary>
    public TimeSpan ConnectionTimeout { get; set; } = TimeSpan.FromSeconds(5);
    
    /// <summary>
    /// Socket receive packet timeout
    /// </summary>
    public TimeSpan ReceiveTimeout { get; set; } = TimeSpan.FromSeconds(30);
    
    /// <summary>
    /// Socket send packet timeout
    /// </summary>
    public TimeSpan SendTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Idle time after which TCP keep-alive probes are sent on a connection (probes are then sent every
    /// 5 seconds and the connection is considered dead after 3 unanswered probes). This detects servers
    /// that disappeared without closing the connection, e.g. a crashed host or a network partition.
    /// Set to <see cref="TimeSpan.Zero"/> to disable keep-alive.
    /// (Default: 30 seconds)
    /// </summary>
    public TimeSpan TcpKeepAliveTime { get; set; } = TimeSpan.FromSeconds(30);
}
using System.Net.Sockets;
using GearQueue.Logging;
using GearQueue.Metrics;
using GearQueue.Network;
using GearQueue.Options;
using GearQueue.Protocol;
using GearQueue.Protocol.Request;
using GearQueue.Serialization;
using Microsoft.Extensions.Logging;
using TimeProvider = GearQueue.Utils.TimeProvider;

namespace GearQueue.Producer;

public interface INamedProducer : IProducer
{
    string Name { get; init; }
}

public interface IProducer
{
    /// <summary>
    /// Create a new gearman job for the given function with the given job data.
    /// </summary>
    /// <param name="functionName">Gearman function name</param>
    /// <param name="data">Job data</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>true if the job was successfully submitted to the gearman job server</returns>
    Task<bool> Produce(string functionName, byte[] data, CancellationToken cancellationToken = default);


    /// <summary>
    /// Create a new gearman job for the given function with the given job data.
    /// </summary>
    /// <param name="functionName">Gearman function name</param>
    /// <param name="data">Job data</param>
    /// <param name="options">Extra submission options</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>true if the job was successfully submitted to the gearman job server</returns>
    Task<bool> Produce(string functionName, byte[] data, JobOptions options, CancellationToken cancellationToken = default);
    
    /// <summary>
    /// Create a new gearman job for the given function with the given job data.
    /// </summary>
    /// <param name="functionName">Gearman function name</param>
    /// <param name="job">Job</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>true if the job was successfully submitted to the gearman job server</returns>
    Task<bool> Produce<T>(string functionName, T job, CancellationToken cancellationToken = default);
    
    /// <summary>
    /// Create a new gearman job for the given function with the given job data.
    /// </summary>
    /// <param name="functionName">Gearman function name</param>
    /// <param name="job">Job</param>
    /// <param name="options">Extra submission options</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>true if the job was successfully submitted to the gearman job server</returns>
    Task<bool> Produce<T>(string functionName, T job, JobOptions options, CancellationToken cancellationToken = default);
}

public class Producer : IDisposable, INamedProducer
{
    private static readonly JobOptions DefaultOptions = new();
    
    private bool _disposed;
    private readonly ILogger _logger;
    private readonly ProducerOptions _options;
    private readonly IConnectionPool[] _connectionPools;
    private readonly IGearQueueJobSerializer? _jobSerializer;
    private readonly IMetricsCollector? _metricsCollector;
    
    private int _distributionStrategyCounter;
    
    public required string Name { get; init; }

    public Producer(ProducerOptions options, ILoggerFactory loggerFactory, IMetricsCollector? metricsCollector = null)
    {
        _logger = loggerFactory.CreateLogger<Producer>();
        _options = options;
        _metricsCollector = metricsCollector;
        _connectionPools = options.ConnectionPools
            .Select(x => new ConnectionPool(x, loggerFactory, new ConnectionFactory(), new TimeProvider(), metricsCollector))
            .ToArray<IConnectionPool>();
    }
    
    public Producer(ProducerOptions options, IGearQueueJobSerializer? jobSerializer, ILoggerFactory loggerFactory, IMetricsCollector? metricsCollector = null)
    {
        _logger = loggerFactory.CreateLogger<Producer>();
        _options = options;
        _jobSerializer = jobSerializer;
        _metricsCollector = metricsCollector;
        _connectionPools = options.ConnectionPools
            .Select(x => new ConnectionPool(x, loggerFactory, new ConnectionFactory(), new TimeProvider(), metricsCollector))
            .ToArray<IConnectionPool>();
    }
    
    internal Producer(ProducerOptions options, IConnectionPoolFactory connectionPoolFactory, ILoggerFactory loggerFactory, IMetricsCollector? metricsCollector = null)
    {
        _logger = loggerFactory.CreateLogger<Producer>();
        _options = options;
        _metricsCollector = metricsCollector;
        _connectionPools = options.ConnectionPools
            .Select(connectionPoolFactory.Create)
            .ToArray();
    }

    internal Producer(ProducerOptions options, IGearQueueJobSerializer jobSerializer, IConnectionPoolFactory connectionPoolFactory, ILoggerFactory loggerFactory, IMetricsCollector? metricsCollector  = null)
    {
        _logger = loggerFactory.CreateLogger<Producer>();
        _options = options;
        _jobSerializer = jobSerializer;
        _metricsCollector = metricsCollector;
        _connectionPools = options.ConnectionPools
            .Select(connectionPoolFactory.Create)
            .ToArray();
    }
    
    public async Task<bool> Produce(string functionName, byte[] data, CancellationToken cancellationToken = default)
    {
        if (_connectionPools.Length == 1)
        {
            return await Produce(0, functionName, data, DefaultOptions, cancellationToken).ConfigureAwait(false);
        }
        
        return await MultiServerProduce(functionName, data, DefaultOptions, cancellationToken).ConfigureAwait(false);
    }
    
    public async Task<bool> Produce(string functionName, byte[] data, JobOptions options, CancellationToken cancellationToken = default)
    {
        if (_connectionPools.Length == 1)
        {
            return await Produce(0, functionName, data, options, cancellationToken).ConfigureAwait(false);
        }
        
        return await MultiServerProduce(functionName, data, options, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> Produce<T>(string functionName, T job, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(_jobSerializer);

        return await Produce(functionName, _jobSerializer.Serialize(job), cancellationToken);
    }
    
    public async Task<bool> Produce<T>(string functionName, T job, JobOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(_jobSerializer);

        return await Produce(functionName, _jobSerializer.Serialize(job), options, cancellationToken);
    }
    
    private async Task<bool> MultiServerProduce(string functionName, byte[] data, JobOptions options, CancellationToken cancellationToken = default)
    {
        var serverIndex = SelectServerIndex();

        /*
         * Try all servers until we find one that is healthy and that succeeds
         */
        for (var i = serverIndex; i < _connectionPools.Length + serverIndex; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return false;
            }
            
            var adjustedIndex = i >= _connectionPools.Length ? i - _connectionPools.Length : i;

            if (!_connectionPools[adjustedIndex].ShouldTryConnection())
            {
                continue;
            }

            if (await Produce(adjustedIndex, functionName, data, options, cancellationToken).ConfigureAwait(false))
            {
                if (_options.DistributionStrategy == DistributionStrategy.PrimaryWithFailover)
                {
                    Interlocked.Exchange(ref _distributionStrategyCounter, adjustedIndex);
                    
                    var serverInfo = _options.ConnectionPools[adjustedIndex].Host;
                    
                    _logger.LogNewPrimaryServer(serverInfo.Hostname, serverInfo.Port);
                }

                return true;
            }
        }

        return false;
    }
    
    private int SelectServerIndex()
    {
        switch (_options.DistributionStrategy)
        {
            case DistributionStrategy.RoundRobin:
                var next = Interlocked.Increment(ref _distributionStrategyCounter);
                
                return next % _connectionPools.Length;
            case DistributionStrategy.PrimaryWithFailover:
                return Volatile.Read(ref _distributionStrategyCounter);
            case DistributionStrategy.Random:
                return Random.Shared.Next(_connectionPools.Length);
            default:
                throw new ArgumentOutOfRangeException();
        }
    }
    
    private async Task<bool> Produce(int serverIndex, 
        string functionName, 
        byte[] data,
        JobOptions options,
        CancellationToken cancellationToken = default)
    {
        IConnection? connection = null;
        try
        {
            connection = await _connectionPools[serverIndex].Get(cancellationToken).ConfigureAwait(false);

            
            RequestPacket requestPacket;
            
            if (options.CorrelationId is not null || options.BatchKey is not null)
            {
                requestPacket = RequestFactory.SubmitJob(functionName,
                    UniqueId.Create(options.CorrelationId ?? Guid.NewGuid().ToString("N"), options.BatchKey), data, options.Priority);
            }
            else
            {
                requestPacket = RequestFactory.SubmitJob(functionName, Guid.NewGuid().ToString("N"), data, options.Priority);
            }
            
            await connection.SendPacket(requestPacket,
                cancellationToken)
                .ConfigureAwait(false);

            var response = await connection.GetPacket(cancellationToken, true).ConfigureAwait(false);
            
            _connectionPools[serverIndex].Return(connection);

            if (response is null || response.Value.Type != PacketType.JobCreated)
            {
                _metricsCollector?.JobSubmitErrored(functionName);
                _logger.LogUnexpectedResponseType(response?.Type, PacketType.JobCreated);
                return false;
            }
            
            _metricsCollector?.JobSubmitted(functionName);
            
            return response.Value.Type == PacketType.JobCreated;
        }
        catch (SocketException e)
        {
            var serverInfo = _options.ConnectionPools[serverIndex].Host;
            _logger.LogSocketError(serverInfo.Hostname, serverInfo.Port, e);

            if (connection is not null)
            {
                _connectionPools[serverIndex].Return(connection, true);
            }
            
            _metricsCollector?.JobSubmitErrored(functionName);
            
            return false;
        }
        catch
        {
            if (connection is not null)
            {
                _connectionPools[serverIndex].Return(connection);
            }
            
            _metricsCollector?.JobSubmitErrored(functionName);

            throw;
        }
    }

    public void Dispose()
    {
        lock (this)
        {
            if (_disposed)
            {
                return;
            }
            
            foreach (var connectionPool in _connectionPools)
            {
                connectionPool.Dispose();    
            }

            _disposed = true;
        }
    }
}
using System.Net.Sockets;
using System.Text;
using GearQueue.Logging;
using GearQueue.Metrics;
using GearQueue.Network;
using GearQueue.Options;
using GearQueue.Protocol;
using GearQueue.Protocol.Request;
using GearQueue.Protocol.Response;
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
    /// <exception cref="ArgumentException">The encoded unique ID (<see cref="JobOptions.UniqueId"/> and
    /// <see cref="JobOptions.BatchKey"/>) exceeds <see cref="JobOptions.MaxUniqueIdBytes"/> bytes.</exception>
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
    /// <exception cref="ArgumentException">The encoded unique ID (<see cref="JobOptions.UniqueId"/> and
    /// <see cref="JobOptions.BatchKey"/>) exceeds <see cref="JobOptions.MaxUniqueIdBytes"/> bytes.</exception>
    Task<bool> Produce<T>(string functionName, T job, JobOptions options, CancellationToken cancellationToken = default);
}

public class Producer : IDisposable, INamedProducer
{
    private static readonly JobOptions DefaultOptions = new();
    
    private bool _disposed;
    private readonly ILogger _logger;
    private readonly ProducerOptions _options;
    private readonly IConnectionPool[] _connectionPools;
    // Defaults to System.Text.Json when no serializer is given
    private readonly IGearQueueJobSerializer _jobSerializer = new GearQueueJsonJobSerializer();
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
        _jobSerializer = jobSerializer ?? _jobSerializer;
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
        _jobSerializer = jobSerializer ?? _jobSerializer;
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
        return await Produce(functionName, _jobSerializer.Serialize(job), cancellationToken);
    }
    
    public async Task<bool> Produce<T>(string functionName, T job, JobOptions options, CancellationToken cancellationToken = default)
    {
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
            cancellationToken.ThrowIfCancellationRequested();

            var adjustedIndex = i >= _connectionPools.Length ? i - _connectionPools.Length : i;

            if (!_connectionPools[adjustedIndex].ShouldTryConnection())
            {
                continue;
            }

            if (await Produce(adjustedIndex, functionName, data, options, cancellationToken).ConfigureAwait(false))
            {
                if (_options.DistributionStrategy == DistributionStrategy.PrimaryWithFailover &&
                    Interlocked.Exchange(ref _distributionStrategyCounter, adjustedIndex) != adjustedIndex)
                {
                    // Only when the primary actually changes, not on every successful submission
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
                // The counter wraps around to negative values after int.MaxValue submissions: compute the
                // index on the unsigned value so it always stays within bounds.
                var next = (uint)Interlocked.Increment(ref _distributionStrategyCounter);
                
                return (int)(next % (uint)_connectionPools.Length);
            case DistributionStrategy.PrimaryWithFailover:
                return Volatile.Read(ref _distributionStrategyCounter);
            case DistributionStrategy.Random:
                return Random.Shared.Next(_connectionPools.Length);
            default:
                throw new ArgumentOutOfRangeException();
        }
    }
    
    /// <summary>
    /// Submits the job to one server. Returns false for every server-side or connection failure (so the caller can
    /// fail over to another server); throws only for caller cancellation and programming errors.
    /// </summary>
    private async Task<bool> Produce(int serverIndex, 
        string functionName, 
        byte[] data,
        JobOptions options,
        CancellationToken cancellationToken = default)
    {
        var pool = _connectionPools[serverIndex];
        var host = _options.ConnectionPools[serverIndex].Host;

        // Built before touching the network: invalid arguments are the caller's error and must throw
        var requestPacket = CreateSubmitRequest(functionName, data, options);

        IConnection? connection = null;
        var hasError = false;

        try
        {
            connection = await pool.Get(cancellationToken).ConfigureAwait(false);

            await connection.SendPacket(requestPacket, cancellationToken).ConfigureAwait(false);

            var response = await connection.GetPacket(cancellationToken).ConfigureAwait(false);

            if (response is null)
            {
                // No reply in time. It may still arrive, and must not be read as the reply to the next request
                // sent over this connection.
                connection.Invalidate();
                hasError = true;
                _logger.LogSubmitTimeout(host.Hostname, host.Port, host.ReceiveTimeout);
                _metricsCollector?.JobSubmitErrored(functionName);
                return false;
            }

            switch (response.Value.Type)
            {
                case PacketType.JobCreated:
                    _metricsCollector?.JobSubmitted(functionName);
                    return true;
                case PacketType.Error:
                    // A complete reply: the connection is still in sync and the server is healthy
                    var error = Error.Create(response.Value.Data);
                    _logger.LogSubmitRejected(host.Hostname, host.Port, functionName, error.ErrorCode, error.ErrorText);
                    _metricsCollector?.JobSubmitErrored(functionName);
                    return false;
                default:
                    // Not a reply to a submission: the stream is out of sync
                    connection.Invalidate();
                    hasError = true;
                    _logger.LogUnexpectedResponseType(response.Value.Type, PacketType.JobCreated);
                    _metricsCollector?.JobSubmitErrored(functionName);
                    return false;
            }
        }
        catch (SocketException e)
        {
            hasError = true;
            _logger.LogSocketError(host.Hostname, host.Port, e);
            _metricsCollector?.JobSubmitErrored(functionName);
            return false;
        }
        catch (ConnectionPoolExhaustedException e)
        {
            _logger.LogPoolExhausted(host.Hostname, host.Port, e.Message);
            _metricsCollector?.JobSubmitErrored(functionName);
            return false;
        }
        catch
        {
            // Caller cancellation or an unexpected error. The connection may hold a partially sent request.
            hasError = true;
            _metricsCollector?.JobSubmitErrored(functionName);
            throw;
        }
        finally
        {
            if (connection is not null)
            {
                pool.Return(connection, hasError);
            }
        }
    }

    private static RequestPacket CreateSubmitRequest(string functionName, byte[] data, JobOptions options)
    {
        var uniqueId = UniqueId.Create(options.UniqueId ?? Guid.NewGuid().ToString("N"), options.BatchKey);

        if (Encoding.UTF8.GetByteCount(uniqueId) > JobOptions.MaxUniqueIdBytes)
        {
            throw new ArgumentException(
                $"The encoded unique ID ('{uniqueId}') is longer than {JobOptions.MaxUniqueIdBytes} bytes, the limit " +
                $"of the gearman job server. Shorten {nameof(JobOptions.UniqueId)} and/or {nameof(JobOptions.BatchKey)} " +
                $"(when {nameof(JobOptions.UniqueId)} is not set, a 32 character random ID is used).",
                nameof(options));
        }

        return RequestFactory.SubmitJob(functionName, uniqueId, data, options.Priority);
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
using GearQueue.Logging;
using GearQueue.Metrics;
using GearQueue.Options;
using GearQueue.Options.Validation;
using GearQueue.Worker.Executor;
using GearQueue.Worker.Pipeline;
using Microsoft.Extensions.Logging;

namespace GearQueue.Worker;

public interface IWorker
{
    /// <summary>
    /// Starts consuming gearman jobs. The returned task will not complete until cancellation is request 
    /// </summary>
    /// <param name="cancellationToken"></param>
    Task Start(CancellationToken cancellationToken);
}

public class Worker(
    WorkerOptions options,
    WorkerPipeline workerPipeline,
    Dictionary<string, HandlerOptions> handlers,
    ILoggerFactory loggerFactory,
    IMetricsCollector? metricsCollector = null) : IWorker
{
    /// <summary>
    /// Starts consuming gearman jobs. The returned task will not complete until cancellation is request 
    /// </summary>
    /// <param name="cancellationToken"></param>
    /// <exception cref="ArgumentException">Unsupported concurrency strategy</exception>
    public async Task Start(CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger<Worker>();
        var batchValidator = new BatchOptionsValidator();

        foreach (var (function, handlerOptions) in handlers)
        {
            if (!handlerOptions.Type.IsAssignableTo(typeof(IHandler)))
            {
                throw new ArgumentException($"Handler {handlerOptions.Type.FullName} for function {function} does not implement {nameof(IHandler)}", nameof(handlers));
            }

            if (handlerOptions.Batch is null)
            {
                continue;
            }

            var validation = batchValidator.Validate(handlerOptions.Batch);

            if (!validation.IsValid)
            {
                throw new ArgumentException(
                    $"Invalid batch options for function {function}: {string.Join(", ", validation.Errors)}",
                    nameof(handlers));
            }

            if (options.ConcurrencyStrategy != ConcurrencyStrategy.AcrossServers)
            {
                logger.LogBatchingWithoutSharedExecutor(function, options.ConcurrencyStrategy);
            }
        }
        
        var jobExecutors = new List<IJobExecutor>();
        JobManager? globalManager = null;

        // AcrossServers: one limit shared by every connection. A dedicated synchronous executor per connection is
        // only correct when there is a single connection in total (otherwise each connection would run a job at
        // the same time and MaxConcurrency would be exceeded).
        if (options.ConcurrencyStrategy == ConcurrencyStrategy.AcrossServers &&
            (options.Hosts.Sum(h => h.Connections) > 1 || options.MaxConcurrency > 1))
        {
            logger.LogInformation("Using shared job manager with asynchronous job executor");
            var executor = new AsynchronousJobExecutor(options, workerPipeline, loggerFactory, metricsCollector);
            jobExecutors.Add(executor);
            
            globalManager = new JobManager(executor, loggerFactory, handlers, metricsCollector);
        }

        var instances = options.Hosts
            .Select(serverOptions =>
            {
                logger.LogStartingWorker(serverOptions.Host.Hostname,
                    serverOptions.Host.Port,
                    serverOptions.Connections, 
                    string.Join(',', handlers.Keys));
                
                JobManager? sharedJobManager = null;

                switch (options.ConcurrencyStrategy)
                {
                    case ConcurrencyStrategy.AcrossServers when globalManager is not null:
                        // Use shared coordinator
                        sharedJobManager = globalManager;
                        break;
                    case ConcurrencyStrategy.PerServer when serverOptions.Connections > 1:
                        // PerServer, all the connections to this server share the same coordinator
                        var executor = new AsynchronousJobExecutor(options, workerPipeline, loggerFactory, metricsCollector);
                        jobExecutors.Add(executor);
                        
                        sharedJobManager = new JobManager(executor, loggerFactory, handlers, metricsCollector);
                        
                        logger.LogInformation("Using shared job manager for {Host}:{Port} with asynchronous job executor", 
                            serverOptions.Host.Hostname, 
                            serverOptions.Host.Port);
                        break;
                    default:
                        // leave it null and handle it per connection
                        break;
                }

                return Enumerable.Range(0, serverOptions.Connections)
                    .Select(index =>
                    {
                        var jobManager = sharedJobManager;

                        switch (jobManager)
                        {
                            case null when options.MaxConcurrency == 1:
                                logger.LogInformation("Using dedicated job manager for {ConnectionNumber} of {Host}:{Port} with synchronous job executor",
                                    index,
                                    serverOptions.Host.Hostname, 
                                    serverOptions.Host.Port);
                                jobManager =  new JobManager(
                                    new SynchronousJobExecutor(workerPipeline, loggerFactory, metricsCollector),
                                    loggerFactory, 
                                    handlers,
                                    metricsCollector);
                                break;
                            case null:
                                logger.LogInformation("Using dedicated job manager for {ConnectionNumber} of {Host}:{Port} with asynchronous job executor",
                                    index,
                                    serverOptions.Host.Hostname, 
                                    serverOptions.Host.Port);
                                var executor = new AsynchronousJobExecutor(options, workerPipeline, loggerFactory, metricsCollector);
                                jobExecutors.Add(executor);
                                jobManager =  new JobManager(executor, loggerFactory, handlers, metricsCollector);
                                break;
                        }
                        
                        var connection = new WorkerConnection(serverOptions, handlers.Keys, jobManager, loggerFactory);

                        connection.RegisterResultCallback();
                        
                        return connection;
                    });
            })
            .SelectMany(x => x)
            // Create every connection (and register its result callback) before any of them starts
            .ToList();

        try
        {
            await Task.WhenAll(instances.Select(i => i.Start(cancellationToken))).ConfigureAwait(false);
        }
        finally
        {
            // Let jobs that are still running finish and report their result on their (still open) connection
            if (jobExecutors.Count != 0)
            {
                await Task.WhenAll(jobExecutors.Select(c => c.WaitAllExecutions()))
                    .ConfigureAwait(false);
            }

            // Closing the connections hands every job that was grabbed but never started (all slots busy,
            // waiting in an incomplete batch) back to the server, which requeues it for another worker.
            foreach (var instance in instances)
            {
                instance.Dispose();
            }
        }
    }
}
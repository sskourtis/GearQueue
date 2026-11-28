using System.Collections.Concurrent;
using GearQueue.Options;
using GearQueue.Options.Parser;
using GearQueue.Producer;
using GearQueue.Serialization;
using GearQueue.Worker;
using GearQueue.Worker.Pipeline;
using Microsoft.Extensions.Logging;

namespace GearQueue.IntegrationTests.Infrastructure;

/// <summary>
/// Terminal middleware that dispatches jobs to a delegate instead of activating a handler type.
/// </summary>
public sealed class DelegateHandlerMiddleware(Func<JobContext, Task<JobResult>> handler) : IGearQueueMiddleware
{
    public async Task InvokeAsync(JobContext context, WorkerDelegate? next = null)
    {
        context.SetResult(await handler(context));
    }
}

/// <summary>
/// Placeholder handler type. The worker validates that handler types implement <see cref="IHandler"/>,
/// but <see cref="DelegateHandlerMiddleware"/> never instantiates it.
/// </summary>
public sealed class PlaceholderHandler : IHandler
{
    public Task<JobResult> Handle(JobContext context) => throw new NotSupportedException();
}

/// <summary>
/// A received job, copied out of the <see cref="JobContext"/> (whose data is a span over a pooled buffer).
/// </summary>
public sealed record ReceivedJob(string FunctionName, byte[] Data, string? BatchKey)
{
    public string Text => System.Text.Encoding.UTF8.GetString(Data);
}

/// <summary>
/// Runs a <see cref="Worker"/> in the background for the duration of a test.
/// </summary>
public sealed class WorkerRunner : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _task;

    public Task Task => _task;

    private WorkerRunner(IWorker worker)
    {
        _task = Task.Run(() => worker.Start(_cts.Token));
    }

    public static WorkerRunner Start(IWorker worker) => new(worker);

    /// <summary>
    /// Builds and starts a worker whose handlers are delegates.
    /// </summary>
    public static WorkerRunner Start(
        WorkerOptions options,
        IReadOnlyDictionary<string, HandlerOptions> handlers,
        Func<JobContext, Task<JobResult>> handler,
        ILoggerFactory? loggerFactory = null)
    {
        var worker = new Worker.Worker(
            options,
            new WorkerPipeline([new DelegateHandlerMiddleware(handler)]),
            handlers.ToDictionary(),
            loggerFactory ?? TestLogging.Factory);

        return Start(worker);
    }

    /// <summary>
    /// Requests shutdown and waits for the worker to stop. Exceptions thrown by the worker are returned, not thrown,
    /// so tests can assert on shutdown behaviour.
    /// </summary>
    public async Task<Exception?> StopAsync(TimeSpan? timeout = null)
    {
        await _cts.CancelAsync();

        try
        {
            await _task.WaitAsync(timeout ?? TimeSpan.FromSeconds(30));
            return null;
        }
        catch (Exception e)
        {
            return e;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _cts.Dispose();
    }
}

public static class Handlers
{
    public static Dictionary<string, HandlerOptions> For(params string[] functions) =>
        functions.ToDictionary(f => f, _ => new HandlerOptions
        {
            Type = typeof(PlaceholderHandler),
            Serializer = new GearQueueJsonJobSerializer(),
        });

    public static Dictionary<string, HandlerOptions> Batch(string function, BatchOptions batch) =>
        new()
        {
            [function] = new HandlerOptions
            {
                Type = typeof(PlaceholderHandler),
                Serializer = new GearQueueJsonJobSerializer(),
                Batch = batch,
            }
        };
}

/// <summary>
/// Collects jobs received by a delegate handler.
/// </summary>
public sealed class JobSink
{
    private readonly ConcurrentQueue<ReceivedJob> _jobs = new();
    private readonly ConcurrentQueue<ReceivedJob[]> _batches = new();

    public IReadOnlyCollection<ReceivedJob> Jobs => _jobs.ToArray();
    public IReadOnlyCollection<ReceivedJob[]> Batches => _batches.ToArray();

    public Func<JobContext, Task<JobResult>> Handler(JobResult result = JobResult.Success) => context =>
    {
        Record(context);
        return Task.FromResult(result);
    };

    public void Record(JobContext context)
    {
        if (context.IsBatch)
        {
            var batch = context.Batches
                .Select(b => new ReceivedJob(b.FunctionName, b.Data.ToArray(), context.BatchKey))
                .ToArray();

            _batches.Enqueue(batch);

            foreach (var job in batch)
            {
                _jobs.Enqueue(job);
            }

            return;
        }

        _jobs.Enqueue(new ReceivedJob(context.FunctionName, context.Data.ToArray(), context.BatchKey));
    }
}

public static class TestProducers
{
    public static Producer.Producer Create(string connectionString, Action<ProducerOptions>? configure = null)
    {
        var options = ConnectionStringParser.ParseToProducerOptions(connectionString);
        configure?.Invoke(options);

        return new Producer.Producer(options, new GearQueueJsonJobSerializer(), TestLogging.Factory)
        {
            Name = "test",
        };
    }

    public static Task<bool> ProduceText(this IProducer producer, string function, string text,
        JobOptions? options = null)
    {
        var data = System.Text.Encoding.UTF8.GetBytes(text);

        return options is null
            ? producer.Produce(function, data)
            : producer.Produce(function, data, options);
    }
}

public static class TestWorkers
{
    public static WorkerOptions Options(string connectionString, Action<WorkerOptions>? configure = null)
    {
        var options = ConnectionStringParser.ParseToWorkerOptions(connectionString);

        foreach (var host in options.Hosts)
        {
            host.ReconnectTimeout = TimeSpan.FromMilliseconds(250);
        }

        configure?.Invoke(options);

        return options;
    }
}

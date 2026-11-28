using System.Collections.Concurrent;
using System.Diagnostics;
using GearQueue.Logging;
using GearQueue.Metrics;
using GearQueue.Worker.Pipeline;
using Microsoft.Extensions.Logging;

namespace GearQueue.Worker.Executor;

internal abstract class AbstractJobExecutor(ILoggerFactory? loggerFactory) : IJobExecutor
{
    protected readonly ILogger<AbstractJobExecutor>? Logger = loggerFactory?.CreateLogger<AbstractJobExecutor>();
    
    internal abstract Task<JobResult?> Execute(JobContext context, CancellationToken cancellationToken);
    
    protected readonly Dictionary<int, Func<string, JobResult, Task>> JobResultCallback = new();
    protected readonly ConcurrentDictionary<Guid, TaskCompletionSource<bool>> ActiveJobs = new();

    // needed by unit tests
    public AbstractJobExecutor() : this(null)
    {
    }
    
    public void RegisterAsyncResultCallback(int connectionId, Func<string, JobResult, Task> callback)
    {
        JobResultCallback[connectionId] = callback;
    }

    public async Task WaitAllExecutions()
    {
        await Task.WhenAll(ActiveJobs.Values.Select(t => t.Task)).ConfigureAwait(false);
    }

    protected async Task CallPipeline(IWorkerPipeline pipeline, JobContext context, IMetricsCollector? metricsCollector)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            metricsCollector?.JobHandlingStarted(context.FunctionName, context.IsBatch ? context.Batches.Length : 1);
            await pipeline.InvokeAsync(context).ConfigureAwait(false);
            
            metricsCollector?.JobsHandled(context.FunctionName, context.Result ?? JobResult.PermanentFailure, stopwatch.Elapsed,
                context.IsBatch ? context.Batches.Length : 1);
        }
        catch (Exception e)
        {
            Logger?.LogWorkerException(e);
            
            metricsCollector?.JobsHandled(context.FunctionName, JobResult.PermanentFailure, stopwatch.Elapsed,
                context.IsBatch ? context.Batches.Length : 1);
            throw;
        }
    }

    /// <summary>
    /// Reports <paramref name="result"/> once for the job, or for every job of a batch. Never throws: a failure to
    /// report one job is logged and does not prevent reporting the others. A job whose result could not be
    /// reported stays assigned and is requeued by the server once the connection closes.
    /// </summary>
    protected async Task NotifyCallback(JobContext context, JobResult result)
    {
        if (context.IsBatch)
        {
            foreach (var batch in context.Batches)
            {
                await NotifySingle(batch, result).ConfigureAwait(false);
            }

            return;
        }

        await NotifySingle(context, result).ConfigureAwait(false);
    }

    private async Task NotifySingle(JobContext context, JobResult result)
    {
        if (!JobResultCallback.TryGetValue(context.ConnectionId!.Value, out var callback))
        {
            return;
        }

        try
        {
            await callback.Invoke(context.JobHandle, result).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Logger?.LogResultReportingFailure(context.JobHandle, e);
        }
    }
}
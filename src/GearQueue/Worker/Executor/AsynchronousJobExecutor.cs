using System.Diagnostics;
using GearQueue.Metrics;
using GearQueue.Options;
using GearQueue.Worker.Pipeline;
using Microsoft.Extensions.Logging;

namespace GearQueue.Worker.Executor;

internal class AsynchronousJobExecutor(
    WorkerOptions options,
    IWorkerPipeline workerPipeline,
    ILoggerFactory loggerFactory,
    IMetricsCollector? metricsCollector = null) 
    : AbstractJobExecutor(loggerFactory)
{
    private readonly SemaphoreSlim _handlerSemaphore = new(options.MaxConcurrency, options.MaxConcurrency);
    
    internal override async Task<JobResult?> Execute(JobContext context, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        await _handlerSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        metricsCollector?.HandlerWaitTime(stopwatch.Elapsed);
        
        var executionId = Guid.NewGuid();
        var taskCompletionSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ActiveJobs.TryAdd(executionId, taskCompletionSource);
        
        _ = ExecuteAsync(context, executionId, taskCompletionSource);
        
        return null;
    }

    private async Task ExecuteAsync(JobContext context,
        Guid executionId,
        TaskCompletionSource<bool> taskCompletionSource)
    {
        try
        {
            JobResult result;

            try
            {
                await CallPipeline(workerPipeline, context, metricsCollector).ConfigureAwait(false);
                result = context.Result ?? JobResult.PermanentFailure;
            }
            catch
            {
                // Already logged by CallPipeline
                result = JobResult.PermanentFailure;
            }

            // Reported exactly once, outside the try above: a failure while reporting must not turn into a
            // second, contradicting result
            await NotifyCallback(context, result).ConfigureAwait(false);
        }
        finally
        {
            taskCompletionSource.SetResult(true);
            ActiveJobs.Remove(executionId, out _);
            _handlerSemaphore.Release();
        }
    }
}
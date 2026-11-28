using GearQueue.Metrics;
using GearQueue.Worker.Pipeline;
using Microsoft.Extensions.Logging;

namespace GearQueue.Worker.Executor;

internal class SynchronousJobExecutor(IWorkerPipeline workerPipeline, ILoggerFactory loggerFactory, IMetricsCollector? metricsCollector = null) 
    : AbstractJobExecutor(loggerFactory)
{
    internal override async Task<JobResult?> Execute(JobContext context, CancellationToken cancellationToken)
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

        if (!context.IsBatch)
        {
            return result;
        }

        // Each job of the batch is reported exactly once
        await NotifyCallback(context, result).ConfigureAwait(false);

        return null;
    }
}
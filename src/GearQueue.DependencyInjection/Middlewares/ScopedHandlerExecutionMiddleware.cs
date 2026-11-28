using GearQueue.Worker;
using GearQueue.Worker.Pipeline;
using Microsoft.Extensions.DependencyInjection;

namespace GearQueue.DependencyInjection.Middlewares;

internal class ScopedHandlerExecutionMiddleware(IServiceScopeFactory serviceScopeFactory) : IGearQueueMiddleware
{
    public async Task InvokeAsync(JobContext context, WorkerDelegate? next = null)
    {
        // Disposed asynchronously: services that only implement IAsyncDisposable throw on synchronous disposal,
        // which would turn a successful job into a failure
        await using var scope = serviceScopeFactory.CreateAsyncScope();

        if (scope.ServiceProvider.GetRequiredService(context.HandlerType!) is not IHandler handler)
        {
            context.SetResult(JobResult.PermanentFailure);
            return;
        }

        var result = await handler.Handle(context);
        context.SetResult(result);
    }
}
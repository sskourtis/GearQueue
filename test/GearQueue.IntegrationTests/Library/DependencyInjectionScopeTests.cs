using System.Collections.Concurrent;
using GearQueue.DependencyInjection;
using GearQueue.IntegrationTests.Infrastructure;
using GearQueue.Metrics;
using GearQueue.Producer;
using GearQueue.Serialization;
using GearQueue.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace GearQueue.IntegrationTests.Library;

/// <summary>
/// Lifetimes of DI-resolved handlers and their dependencies.
/// </summary>
public class DependencyInjectionScopeTests(GearmandFixture fixture) : IClassFixture<GearmandFixture>
{
    private GearmandContainer Gearmand => fixture.Gearmand;

    public sealed class Tracker
    {
        public ConcurrentQueue<Guid> ScopedInstancesSeen { get; } = new();
        public ConcurrentQueue<Guid> Disposed { get; } = new();
        public ConcurrentQueue<JobResult> Results { get; } = new();

        /// <summary>
        /// Snapshot of <see cref="Disposed"/> taken while the host was still running (stopping the host disposes
        /// everything the root provider tracked, which would hide leaks).
        /// </summary>
        public Guid[] DisposedWhileRunning { get; set; } = [];
    }

    /// <summary>
    /// A scoped dependency, like a DbContext.
    /// </summary>
    public sealed class ScopedDependency(Tracker tracker) : IDisposable
    {
        public Guid Id { get; } = Guid.NewGuid();

        public void Dispose() => tracker.Disposed.Enqueue(Id);
    }

    /// <summary>
    /// A dependency that only supports asynchronous disposal.
    /// </summary>
    public sealed class AsyncOnlyDependency(Tracker tracker) : IAsyncDisposable
    {
        public Guid Id { get; } = Guid.NewGuid();

        public ValueTask DisposeAsync()
        {
            tracker.Disposed.Enqueue(Id);
            return ValueTask.CompletedTask;
        }
    }

    public sealed class ScopedDependencyHandler(ScopedDependency dependency, Tracker tracker) : IHandler
    {
        public Task<JobResult> Handle(JobContext context)
        {
            tracker.ScopedInstancesSeen.Enqueue(dependency.Id);
            return Task.FromResult(JobResult.Success);
        }
    }

    public sealed class AsyncOnlyDependencyHandler(AsyncOnlyDependency dependency, Tracker tracker) : IHandler
    {
        public Task<JobResult> Handle(JobContext context)
        {
            tracker.ScopedInstancesSeen.Enqueue(dependency.Id);
            return Task.FromResult(JobResult.Success);
        }
    }

    public sealed class DisposableHandler(Tracker tracker) : IHandler, IDisposable
    {
        private readonly Guid _id = Guid.NewGuid();

        public Task<JobResult> Handle(JobContext context)
        {
            tracker.ScopedInstancesSeen.Enqueue(_id);
            return Task.FromResult(JobResult.Success);
        }

        public void Dispose() => tracker.Disposed.Enqueue(_id);
    }

    /// <summary>
    /// Records the result reported for every job.
    /// </summary>
    private sealed class ResultCollector(Tracker tracker) : IMetricsCollector
    {
        public void JobsHandled(string functionName, JobResult result, TimeSpan duration, int amount) =>
            tracker.Results.Enqueue(result);

        public void PoolIsHealthy(string host, int port) { }
        public void PoolIsUnhealthy(string host, int port) { }
        public void PoolConnectionCreated(string host, int port, TimeSpan waitTime) { }
        public void PoolConnectionReused(string host, int port, TimeSpan waitTime) { }
        public void PoolConnectionDiscarded(string host, int port) { }
        public void PoolConnectionErrored(string host, int port) { }
        public void JobSubmitted(string functionName) { }
        public void JobSubmitErrored(string functionName) { }
        public void JobHandlingStarted(string functionName, int amount) { }
        public void BatchedJobPreparedWithSize(string functionName, string? key, int size) { }
        public void HandlerWaitTime(TimeSpan duration) { }
    }

    private async Task<Tracker> RunTwoJobs<THandler>(Action<GearQueue.Options.WorkerOptions>? configure = null)
        where THandler : class, IHandler
    {
        var function = TestNames.Function();
        var tracker = new Tracker();

        using var host = DependencyInjectionTests.BuildHost(services =>
        {
            services.AddSingleton(tracker);
            services.AddScoped<ScopedDependency>();
            services.AddScoped<AsyncOnlyDependency>();
            services.AddGearQueue(g =>
            {
                g.SetDefaultSerializer(new GearQueueJsonJobSerializer());
                g.SetMetricsCollector(new ResultCollector(tracker));
                g.AddWorker(Gearmand.ConnectionString, configure)
                    .SetHandler<THandler>(function);
            });
        });

        await host.StartAsync(TestContext.Current.CancellationToken);

        try
        {
            using var producer = TestProducers.Create(Gearmand.ConnectionString);
            Assert.True(await producer.ProduceText(function, "1"));
            Assert.True(await producer.ProduceText(function, "2"));

            await Eventually.Until(() => tracker.Results.Count == 2, "both jobs are handled");
            tracker.DisposedWhileRunning = tracker.Disposed.ToArray();
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }

        return tracker;
    }

    [Fact]
    public async Task ByDefault_EachJobGetsItsOwnScope_AndScopedDependenciesAreDisposed()
    {
        var tracker = await RunTwoJobs<ScopedDependencyHandler>();

        Assert.Equal(2, tracker.ScopedInstancesSeen.Distinct().Count());
        Assert.Equal(tracker.ScopedInstancesSeen.Order(), tracker.DisposedWhileRunning.Order());
    }

    [Fact]
    public async Task ByDefault_TransientDisposableHandlers_AreDisposedAfterEachJob()
    {
        var tracker = await RunTwoJobs<DisposableHandler>();

        Assert.Equal(2, tracker.ScopedInstancesSeen.Count);
        Assert.Equal(tracker.ScopedInstancesSeen.Order(), tracker.DisposedWhileRunning.Order());
    }

    [Fact]
    public async Task AsyncOnlyDisposableDependencies_DoNotTurnSuccessIntoFailure()
    {
        var tracker = await RunTwoJobs<AsyncOnlyDependencyHandler>(o => o.CreateScope = true);

        Assert.Equal([JobResult.Success, JobResult.Success], tracker.Results);
        Assert.Equal(tracker.ScopedInstancesSeen.Order(), tracker.DisposedWhileRunning.Order());
    }

    [Fact]
    public async Task WithoutScope_HandlersAreResolvedFromTheRootProvider()
    {
        var tracker = await RunTwoJobs<ScopedDependencyHandler>(o => o.CreateScope = false);

        // Documented trade-off of CreateScope = false: the scoped dependency behaves like a singleton
        Assert.Single(tracker.ScopedInstancesSeen.Distinct());
        Assert.Equal([JobResult.Success, JobResult.Success], tracker.Results);
    }
}

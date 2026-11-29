using System.Collections.Concurrent;
using GearQueue.DependencyInjection;
using GearQueue.IntegrationTests.Infrastructure;
using GearQueue.Producer;
using GearQueue.Serialization;
using GearQueue.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GearQueue.IntegrationTests.Library;

public class DependencyInjectionTests(GearmandFixture fixture) : IClassFixture<GearmandFixture>
{
    private GearmandContainer Gearmand => fixture.Gearmand;

    public sealed record TestJob(string Value);

    public sealed class Recorder
    {
        public ConcurrentQueue<string> Values { get; } = new();
    }

    public sealed class TestJobHandler(Recorder recorder) : AbstractHandler<TestJob>
    {
        public override Task<JobResult> Handle(TestJob job, JobContext context)
        {
            recorder.Values.Enqueue(job.Value);
            return Task.FromResult(JobResult.Success);
        }
    }

    public static IHost BuildHost(Action<IServiceCollection> configure)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(TestLogging.Factory);
        configure(builder.Services);
        return builder.Build();
    }

    [Fact]
    public async Task TypedProducerAndHandler_RoundTripThroughTheHost()
    {
        var function = TestNames.Function();

        using var host = BuildHost(services =>
        {
            services.AddSingleton<Recorder>();
            services.AddGearQueue(g =>
            {
                g.SetDefaultSerializer(new GearQueueJsonJobSerializer());
                g.AddProducer(Gearmand.ConnectionString);
                g.AddWorker(Gearmand.ConnectionString)
                    .SetHandler<TestJobHandler>(function);
                g.RegisterTypedProducer<TestJob>(function);
            });
        });

        await host.StartAsync(TestContext.Current.CancellationToken);

        try
        {
            var producer = host.Services.GetRequiredService<IProducer<TestJob>>();
            Assert.True(await producer.Produce(new TestJob("typed")));

            var recorder = host.Services.GetRequiredService<Recorder>();
            await Eventually.Until(() => recorder.Values.Contains("typed"), "the handler receives the job");
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }
}

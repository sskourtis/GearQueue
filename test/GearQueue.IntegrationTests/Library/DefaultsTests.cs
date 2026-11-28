using System.Collections.Concurrent;
using GearQueue.DependencyInjection;
using GearQueue.IntegrationTests.Infrastructure;
using GearQueue.Options.Parser;
using GearQueue.Producer;
using GearQueue.Worker;
using Microsoft.Extensions.DependencyInjection;

namespace GearQueue.IntegrationTests.Library;

/// <summary>
/// Out-of-the-box behaviour without optional configuration.
/// </summary>
public class DefaultsTests(GearmandFixture fixture) : IClassFixture<GearmandFixture>
{
    private GearmandContainer Gearmand => fixture.Gearmand;

    public sealed record Order(int Id, string Customer);

    public sealed class Received
    {
        public ConcurrentQueue<Order> Orders { get; } = new();
    }

    public sealed class OrderHandler(Received received) : AbstractHandler<Order>
    {
        public override Task<JobResult> Handle(Order job, JobContext context)
        {
            received.Orders.Enqueue(job);
            return Task.FromResult(JobResult.Success);
        }
    }

    [Fact]
    public async Task TypedProducerAndHandler_WorkWithoutConfiguringASerializer()
    {
        var function = TestNames.Function();

        using var host = DependencyInjectionTests.BuildHost(services =>
        {
            services.AddSingleton<Received>();
            services.AddGearQueue(g =>
            {
                // No SetDefaultSerializer: System.Text.Json is the default
                g.AddProducer(Gearmand.ConnectionString);
                g.AddWorker(Gearmand.ConnectionString).SetHandler<OrderHandler>(function);
                g.RegisterTypedProducer<Order>(function);
            });
        });

        await host.StartAsync(TestContext.Current.CancellationToken);

        try
        {
            Assert.True(await host.Services.GetRequiredService<IProducer<Order>>().Produce(new Order(7, "ada")));

            var received = host.Services.GetRequiredService<Received>();
            await Eventually.Until(() => received.Orders.Count == 1, "the order is handled");
            Assert.Equal(new Order(7, "ada"), Assert.Single(received.Orders));
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Producer_CreatedWithoutASerializer_SerializesTypedJobsAsJson()
    {
        var function = TestNames.Function();
        var sink = new JobSink();

        using var producer = new Producer.Producer(
            ConnectionStringParser.ParseToProducerOptions(Gearmand.ConnectionString), TestLogging.Factory)
        {
            Name = "no-serializer",
        };

        await using var worker = WorkerRunner.Start(
            TestWorkers.Options(Gearmand.ConnectionString),
            Handlers.For(function),
            sink.Handler());

        Assert.True(await producer.Produce(function, new Order(1, "grace")));

        await Eventually.Until(() => sink.Jobs.Count == 1, "the job is handled");
        Assert.Equal("""{"Id":1,"Customer":"grace"}""", Assert.Single(sink.Jobs).Text);
    }

    [Fact]
    public void ProducerFactory_ReturnsTheDefaultProducer()
    {
        using var host = DependencyInjectionTests.BuildHost(services =>
            services.AddGearQueue(g =>
            {
                g.AddProducer(Gearmand.ConnectionString);
                g.AddNamedProducer("secondary", Gearmand.ConnectionString);
            }));

        var factory = host.Services.GetRequiredService<IProducerFactory>();

        Assert.Same(host.Services.GetRequiredService<IProducer>(), factory.Get());
        Assert.Same(host.Services.GetRequiredService<IProducer>(), factory.GetRequired("default"));
        Assert.Equal("secondary", ((INamedProducer)factory.GetRequired("secondary")).Name);
    }

    [Fact]
    public void ProducerFactory_IsAvailable_WithOnlyTheDefaultProducer()
    {
        using var host = DependencyInjectionTests.BuildHost(services =>
            services.AddGearQueue(g => g.AddProducer(Gearmand.ConnectionString)));

        Assert.NotNull(host.Services.GetRequiredService<IProducerFactory>().Get());
    }
}

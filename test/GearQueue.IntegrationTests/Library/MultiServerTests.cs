using System.Net;
using System.Net.Sockets;
using GearQueue.IntegrationTests.Infrastructure;
using GearQueue.Options;

namespace GearQueue.IntegrationTests.Library;

public class MultiServerTests : IAsyncLifetime
{
    private GearmandContainer _primary = null!;
    private GearmandContainer _secondary = null!;

    public async ValueTask InitializeAsync()
    {
        var servers = await Task.WhenAll(GearmandContainer.StartAsync(), GearmandContainer.StartAsync());
        (_primary, _secondary) = (servers[0], servers[1]);
    }

    public async ValueTask DisposeAsync()
    {
        await _primary.DisposeAsync();
        await _secondary.DisposeAsync();
    }

    private string BothHosts => $"Hosts={_primary.Host}:{_primary.Port},{_secondary.Host}:{_secondary.Port}";

    [Theory]
    [InlineData(DistributionStrategy.RoundRobin)]
    [InlineData(DistributionStrategy.Random)]
    [InlineData(DistributionStrategy.PrimaryWithFailover)]
    public async Task Worker_ConnectedToBothServers_ConsumesJobsFromBoth(DistributionStrategy strategy)
    {
        const int jobCount = 20;
        var function = TestNames.Function();
        var sink = new JobSink();
        using var producer = TestProducers.Create(BothHosts, o => o.DistributionStrategy = strategy);

        await using var worker = WorkerRunner.Start(
            TestWorkers.Options(BothHosts, o => o.MaxConcurrency = 4),
            Handlers.For(function),
            sink.Handler());

        for (var i = 0; i < jobCount; i++)
        {
            Assert.True(await producer.ProduceText(function, $"job-{i}"));
        }

        await Eventually.Until(() => sink.Jobs.Count == jobCount, "all jobs are handled");
    }

    [Fact]
    public async Task Producer_FailsOverToTheNextServer_WhenOneRefusesConnections()
    {
        var refusedPort = GetUnusedPort();
        var hosts = $"Hosts=127.0.0.1:{refusedPort},{_secondary.Host}:{_secondary.Port}";
        var function = TestNames.Function();

        using var producer = TestProducers.Create(hosts, o => o.DistributionStrategy = DistributionStrategy.RoundRobin);

        for (var i = 0; i < 10; i++)
        {
            Assert.True(await producer.ProduceText(function, $"job-{i}"));
        }

        var status = await Infrastructure.Protocol.GearmanAdmin.StatusAsync(_secondary.Host, _secondary.Port, function);
        Assert.Equal(10, status?.Total);
    }

    private static int GetUnusedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}

using System.Collections.Concurrent;
using System.Reflection;
using GearQueue.Network;
using GearQueue.Options;
using GearQueue.Protocol;
using GearQueue.Protocol.Request;
using GearQueue.Protocol.Response;
using GearQueue.Serialization;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace GearQueue.UnitTests.Producer;

public class ProducerDistributionTests
{
    private readonly CapturingLoggerFactory _loggerFactory = new();
    private readonly List<IConnectionPool> _pools = [];

    private GearQueue.Producer.Producer CreateProducer(DistributionStrategy strategy, int poolCount = 2)
    {
        var factory = Substitute.For<IConnectionPoolFactory>();
        factory.Create(Arg.Any<ConnectionPoolOptions>()).Returns(_ =>
        {
            var pool = CreateHealthyPool();
            _pools.Add(pool);
            return pool;
        });

        return new GearQueue.Producer.Producer(
            new ProducerOptions
            {
                DistributionStrategy = strategy,
                ConnectionPools = Enumerable.Range(0, poolCount)
                    .Select(i => new ConnectionPoolOptions { Host = new HostOptions { Hostname = $"host-{i}" } })
                    .ToList(),
            },
            Substitute.For<IGearQueueJobSerializer>(),
            factory,
            _loggerFactory)
        {
            Name = "test"
        };
    }

    private static IConnectionPool CreateHealthyPool()
    {
        var pool = Substitute.For<IConnectionPool>();
        pool.ShouldTryConnection().Returns(true);

        var connection = Substitute.For<IConnection>();
        connection.SendPacket(Arg.Any<RequestPacket>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        connection.GetPacket(Arg.Any<CancellationToken>(), Arg.Any<bool>())
            .Returns(new ResponsePacket { Type = PacketType.JobCreated, Data = [] });

        pool.Get(Arg.Any<CancellationToken>()).Returns(connection);

        return pool;
    }

    private static void SetDistributionCounter(GearQueue.Producer.Producer producer, int value)
    {
        typeof(GearQueue.Producer.Producer)
            .GetField("_distributionStrategyCounter", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(producer, value);
    }

    [InlineData(2)]
    [InlineData(3)]
    [Theory]
    public async Task RoundRobin_KeepsWorking_WhenTheCounterWrapsAround(int poolCount)
    {
        // Arrange: the next increments overflow int.MaxValue
        using var producer = CreateProducer(DistributionStrategy.RoundRobin, poolCount);
        SetDistributionCounter(producer, int.MaxValue - 2);

        // Act & Assert
        for (var i = 0; i < 10; i++)
        {
            Assert.True(await producer.Produce("fn", [1], CancellationToken.None));
        }
    }

    [Fact]
    public async Task RoundRobin_AlternatesBetweenServers()
    {
        // Arrange
        using var producer = CreateProducer(DistributionStrategy.RoundRobin);

        // Act
        for (var i = 0; i < 4; i++)
        {
            await producer.Produce("fn", [1], CancellationToken.None);
        }

        // Assert
        await _pools[0].Received(2).Get(Arg.Any<CancellationToken>());
        await _pools[1].Received(2).Get(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PrimaryWithFailover_LogsNewPrimary_OnlyWhenThePrimaryChanges()
    {
        // Arrange
        using var producer = CreateProducer(DistributionStrategy.PrimaryWithFailover);

        // Act: many submissions to the same primary
        for (var i = 0; i < 10; i++)
        {
            await producer.Produce("fn", [1], CancellationToken.None);
        }

        // ...then the primary becomes unavailable
        _pools[0].ShouldTryConnection().Returns(false);

        for (var i = 0; i < 10; i++)
        {
            await producer.Produce("fn", [1], CancellationToken.None);
        }

        // Assert: a single message for the switch to host-1
        var messages = _loggerFactory.Messages.Where(m => m.Contains("new primary")).ToList();
        Assert.Equal(["Server host-1 and 4730 has become the new primary server"], messages);
    }

    private sealed class CapturingLoggerFactory : ILoggerFactory
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(Messages);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => messages.Enqueue(formatter(state, exception));
        }
    }
}

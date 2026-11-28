using System.Net.Sockets;
using GearQueue.Network;
using GearQueue.Options;
using GearQueue.Producer;
using GearQueue.Protocol;
using GearQueue.Protocol.Request;
using GearQueue.Protocol.Response;
using GearQueue.Serialization;
using GearQueue.UnitTests.Utils;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace GearQueue.UnitTests.Producer;

public class ProducerTests
{
    private readonly string _functionName = "test-" + RandomData.GetString(10);
    private readonly byte[] _data = RandomData.GetRandomBytes(10);
    private readonly string _cid = Guid.NewGuid().ToString("N");
    
    private readonly IGearQueueJobSerializer _serializer = Substitute.For<IGearQueueJobSerializer>();
    private readonly IConnectionPoolFactory _connectionPoolFactory = Substitute.For<IConnectionPoolFactory>();

    private GearQueue.Producer.Producer _sut = null!;

    private (IConnectionPool First, IConnectionPool Second) SetupSut(ProducerOptions options)
    {
        var firstPool = Substitute.For<IConnectionPool>();
        var secondPool = Substitute.For<IConnectionPool>();

        _connectionPoolFactory.Create(Arg.Any<ConnectionPoolOptions>())
            .Returns(firstPool, secondPool);

        _sut = new GearQueue.Producer.Producer(options, _serializer, _connectionPoolFactory,
            Substitute.For<ILoggerFactory>())
        {
            Name = "default"
        };

        return (firstPool, secondPool);
    }
    
    private IConnection SetupPool(IConnectionPool pool,
        PacketType? responsePacketType,
        bool isHealthy = true,
        bool isSendPacketSuccessful = true)
    {
        pool.ShouldTryConnection().Returns(isHealthy);
        
        var connection = Substitute.For<IConnection>();

        pool.Get(Arg.Any<CancellationToken>())
            .Returns(connection);

        if (isSendPacketSuccessful)
        {
            connection.SendPacket(Arg.Any<RequestPacket>(), Arg.Any<CancellationToken>())
                .Returns(Task.CompletedTask);    
        }
        else
        {
            connection.SendPacket(Arg.Any<RequestPacket>(), Arg.Any<CancellationToken>())
                .Throws(new SocketException());
        }

        if (responsePacketType.HasValue)
        {
            connection.GetPacket(Arg.Any<CancellationToken>(), Arg.Any<bool>())
                .Returns(new ResponsePacket
                {
                    Type = responsePacketType.Value,
                    Data = []
                });
        }
        else
        {
            connection.GetPacket(Arg.Any<CancellationToken>(), Arg.Any<bool>())
                .Throws(new SocketException());   
        }

        return connection;
    }

    [InlineData(null, null)]
    [InlineData(JobPriority.High, null)]
    [InlineData(JobPriority.Normal, null)]
    [InlineData(JobPriority.Low, null)]
    [InlineData(JobPriority.High, "123456")]
    [InlineData(null, "654321")]
    [Theory]
    public async Task Produce_ShouldSucceed_WithSingleHealthyPool(JobPriority? priority, string? batchKey)
    {
        // Arrange
        var (pool, _) = SetupSut(new ProducerOptions
        {
            DistributionStrategy = DistributionStrategy.RoundRobin,
            ConnectionPools = [new ConnectionPoolOptions { Host = new HostOptions { Hostname = "localhost", }, }]
        });

        var connection = SetupPool(pool, PacketType.JobCreated);

        var requestPacket = RequestFactory.SubmitJob(_functionName,
            UniqueId.Create(_cid, batchKey), _data, priority ?? JobPriority.Normal);

        var jobOptions = priority.HasValue
            ? new JobOptions
            {
                UniqueId = _cid,
                Priority = priority.Value,
                BatchKey = batchKey,
            }
            : new JobOptions
            {
                UniqueId = _cid,
                BatchKey = batchKey,
            };

        // Act
        var result = await _sut.Produce(_functionName, _data, jobOptions, CancellationToken.None);

        // Assert
        Assert.True(result);

        await connection
            .Received(1)
            .SendPacket(Arg.Is<RequestPacket>(r => r.FullData.IsEquivalent(requestPacket.FullData)),
                CancellationToken.None);

        pool.Received(1).Return(connection, false);
    }
    
    [InlineData(null, null)]
    [InlineData(JobPriority.High, null)]
    [InlineData(JobPriority.Normal, null)]
    [InlineData(JobPriority.Low, null)]
    [InlineData(JobPriority.High, "123456")]
    [InlineData(null, "654321")]
    [Theory]
    public async Task Produce_ShouldSucceed_WithSingleHealthyPoolWhenSendingTypedPayload(JobPriority? priority, string? batchKey)
    {
        // Arrange
        var (pool, _) = SetupSut(new ProducerOptions
        {
            DistributionStrategy = DistributionStrategy.RoundRobin,
            ConnectionPools = [new ConnectionPoolOptions { Host = new HostOptions { Hostname = "localhost", }, }]
        });

        var connection = SetupPool(pool, PacketType.JobCreated);

        var testObject = new
        {
            Test = "Test"
        };
        
        var serializedData = RandomData.GetRandomBytes(10);
        _serializer.Serialize(testObject).Returns(serializedData);
        
        var requestPacket = RequestFactory.SubmitJob(_functionName,
            UniqueId.Create(_cid, batchKey), serializedData, priority ?? JobPriority.Normal);

        var jobOptions = priority.HasValue
            ? new JobOptions
            {
                UniqueId = _cid,
                Priority = priority.Value,
                BatchKey = batchKey,
            }
            : new JobOptions
            {
                UniqueId = _cid,
                BatchKey = batchKey,
            };
        
        // Act
        var result = await _sut.Produce(_functionName, testObject, jobOptions, CancellationToken.None);

        // Assert
        Assert.True(result);

        await connection
            .Received(1)
            .SendPacket(Arg.Is<RequestPacket>(r => r.FullData.IsEquivalent(requestPacket.FullData)),
                CancellationToken.None);

        pool.Received(1).Return(connection, false);
    }
    
    [Fact]
    public async Task Produce_ShouldFail_WhenSendPacketThrows()
    {
        // Arrange
        var (pool, _) = SetupSut(new ProducerOptions
        {
            DistributionStrategy = DistributionStrategy.RoundRobin,
            ConnectionPools = [new ConnectionPoolOptions { Host = new HostOptions { Hostname = "localhost", }, }]
        });

        var connection = SetupPool(pool, PacketType.JobCreated, true, false);

        var requestPacket = RequestFactory.SubmitJob(_functionName,
            UniqueId.Create(_cid, null), 
            _data);

        var jobOptions = new JobOptions
        {
            UniqueId = _cid,
        };

        // Act
        var result = await _sut.Produce(_functionName, _data, jobOptions, CancellationToken.None);

        // Assert
        Assert.False(result);

        await connection
            .Received(1)
            .SendPacket(Arg.Is<RequestPacket>(r => r.FullData.IsEquivalent(requestPacket.FullData)),
                CancellationToken.None);

        pool.Received(1).Return(connection, true);
    }
    
    [Fact]
    public async Task Produce_ShouldFail_WhenGetPacketThrows()
    {
        // Arrange
        var (pool, _) = SetupSut(new ProducerOptions
        {
            DistributionStrategy = DistributionStrategy.RoundRobin,
            ConnectionPools = [new ConnectionPoolOptions { Host = new HostOptions { Hostname = "localhost", }, }]
        });

        var connection = SetupPool(pool, null, true, true);

        var requestPacket = RequestFactory.SubmitJob(_functionName,
            UniqueId.Create(_cid, null), 
            _data);

        var jobOptions = new JobOptions
        {
            UniqueId = _cid,
        };

        // Act
        var result = await _sut.Produce(_functionName, _data, jobOptions, CancellationToken.None);

        // Assert
        Assert.False(result);

        await connection
            .Received(1)
            .SendPacket(Arg.Is<RequestPacket>(r => r.FullData.IsEquivalent(requestPacket.FullData)),
                CancellationToken.None);

        pool.Received(1).Return(connection, true);
    }
    
    [Fact]
    public async Task Produce_ShouldFail_WhenGetPacketReturnsInvalidType()
    {
        // Arrange
        var (pool, _) = SetupSut(new ProducerOptions
        {
            DistributionStrategy = DistributionStrategy.RoundRobin,
            ConnectionPools = [new ConnectionPoolOptions { Host = new HostOptions { Hostname = "localhost", }, }]
        });

        var connection = SetupPool(pool, PacketType.Error);

        var requestPacket = RequestFactory.SubmitJob(_functionName,
            UniqueId.Create(_cid, null), 
            _data);

        var jobOptions = new JobOptions
        {
            UniqueId = _cid,
        };

        // Act
        var result = await _sut.Produce(_functionName, _data, jobOptions, CancellationToken.None);

        // Assert
        Assert.False(result);

        await connection
            .Received(1)
            .SendPacket(Arg.Is<RequestPacket>(r => r.FullData.IsEquivalent(requestPacket.FullData)),
                CancellationToken.None);

        pool.Received(1).Return(connection, false);
    }

    [Fact]
    public async Task Produce_ShouldSucceed_WithTwoHealthyPoolsRoundRobin()
    {
        // Arrange
        var (firstPool, secondPool) = SetupSut(new ProducerOptions
        {
            DistributionStrategy = DistributionStrategy.RoundRobin,
            ConnectionPools =
            [
                new ConnectionPoolOptions { Host = new HostOptions { Hostname = "localhost", }, },
                new ConnectionPoolOptions { Host = new HostOptions { Hostname = "localhost", }, }
            ]
        });

        var firstConnection = SetupPool(firstPool, PacketType.JobCreated);
        var secondConnection = SetupPool(secondPool, PacketType.JobCreated);

        var requestPacket = RequestFactory.SubmitJob(_functionName,
            UniqueId.Create(_cid, null), _data);

        var jobOptions = new JobOptions
        {
            UniqueId = _cid,
        };

        // Act
        var firstResult = await _sut.Produce(_functionName, _data, jobOptions, CancellationToken.None);
        var secondResult = await _sut.Produce(_functionName, _data, jobOptions, CancellationToken.None);

        // Assert
        Assert.True(firstResult);
        Assert.True(secondResult);

        await firstConnection
            .Received(1)
            .SendPacket(Arg.Is<RequestPacket>(r => r.FullData.IsEquivalent(requestPacket.FullData)),
                CancellationToken.None);

        await secondConnection
            .Received(1)
            .SendPacket(Arg.Is<RequestPacket>(r => r.FullData.IsEquivalent(requestPacket.FullData)),
                CancellationToken.None);

        firstPool.Received(1).Return(firstConnection, false);
        secondPool.Received(1).Return(secondConnection, false);
    }

    [Fact]
    public async Task Produce_ShouldSucceed_WithTwoHealthyPoolsPrimaryFailover()
    {
        // Arrange
        var (firstPool, secondPool) = SetupSut(new ProducerOptions
        {
            DistributionStrategy = DistributionStrategy.PrimaryWithFailover,
            ConnectionPools =
            [
                new ConnectionPoolOptions { Host = new HostOptions { Hostname = "localhost", }, },
                new ConnectionPoolOptions { Host = new HostOptions { Hostname = "localhost", }, }
            ]
        });
        
        var firstConnection = SetupPool(firstPool, PacketType.JobCreated);
        _ = SetupPool(secondPool, PacketType.JobCreated);
        
        var requestPacket = RequestFactory.SubmitJob(_functionName,
            UniqueId.Create(_cid, null), _data);

        var jobOptions = new JobOptions
        {
            UniqueId = _cid,
        };

        // Act
        var firstResult = await _sut.Produce(_functionName, _data, jobOptions, CancellationToken.None);
        var secondResult = await _sut.Produce(_functionName, _data, jobOptions, CancellationToken.None);

        // Assert
        Assert.True(firstResult);
        Assert.True(secondResult);

        await firstConnection
            .Received(2)
            .SendPacket(Arg.Is<RequestPacket>(r => r.FullData.IsEquivalent(requestPacket.FullData)),
                CancellationToken.None);

        firstPool.Received(2).Return(firstConnection, false);
        secondPool.Received(0).Return(Arg.Any<IConnection>(), false);
    }

    [Fact]
    public async Task Produce_ShouldSucceed_WithTwoHealthyPoolsFailoverToSecondary()
    {
        // Arrange
        var (firstPool, secondPool) = SetupSut(new ProducerOptions
        {
            DistributionStrategy = DistributionStrategy.PrimaryWithFailover,
            ConnectionPools =
            [
                new ConnectionPoolOptions { Host = new HostOptions { Hostname = "localhost", }, },
                new ConnectionPoolOptions { Host = new HostOptions { Hostname = "localhost", }, }
            ]
        });

        _ = SetupPool(firstPool, PacketType.JobCreated, false);
        var connection = SetupPool(secondPool, PacketType.JobCreated);

        var requestPacket = RequestFactory.SubmitJob(_functionName,
            UniqueId.Create(_cid, null), _data);

        var jobOptions = new JobOptions
        {
            UniqueId = _cid,
        };

        // Act
        var firstResult = await _sut.Produce(_functionName, _data, jobOptions, CancellationToken.None);
        var secondResult = await _sut.Produce(_functionName, _data, jobOptions, CancellationToken.None);

        // Assert
        Assert.True(firstResult);
        Assert.True(secondResult);

        await connection
            .Received(2)
            .SendPacket(Arg.Is<RequestPacket>(r => r.FullData.IsEquivalent(requestPacket.FullData)),
                CancellationToken.None);

        firstPool.Received(0).Return(Arg.Any<IConnection>(), false);
        secondPool.Received(2).Return(connection, false);
    }

    [Fact]
    public async Task Produce_ShouldSucceedUsingHealthyPool_WithOnePoolHealthyAndSecondUnhealthy()
    {
        // Arrange
        var (firstPool, secondPool) = SetupSut(new ProducerOptions
        {
            DistributionStrategy = DistributionStrategy.RoundRobin,
            ConnectionPools =
            [
                new ConnectionPoolOptions { Host = new HostOptions { Hostname = "localhost", }, },
                new ConnectionPoolOptions { Host = new HostOptions { Hostname = "localhost", }, }
            ]
        });

        var firstConnection = SetupPool(firstPool, PacketType.JobCreated, false);
        var secondConnection = SetupPool(secondPool, PacketType.JobCreated);

        var requestPacket = RequestFactory.SubmitJob(_functionName,
            UniqueId.Create(_cid, null), _data);

        var jobOptions = new JobOptions
        {
            UniqueId = _cid,
        };

        // Act
        var firstResult = await _sut.Produce(_functionName, _data, jobOptions, CancellationToken.None);
        var secondResult = await _sut.Produce(_functionName, _data, jobOptions, CancellationToken.None);

        // Assert
        Assert.True(firstResult);
        Assert.True(secondResult);

        await firstConnection
            .Received(0)
            .SendPacket(Arg.Any<RequestPacket>(), CancellationToken.None);

        await secondConnection
            .Received(2)
            .SendPacket(Arg.Is<RequestPacket>(r => r.FullData.IsEquivalent(requestPacket.FullData)),
                CancellationToken.None);

        firstPool.Received(0).Return(Arg.Any<IConnection>(), false);
        secondPool.Received(2).Return(secondConnection, false);
    }

    [Fact]
    public async Task Produce_ShouldTryNextPool_WhenFirstPoolReturnsError()
    {
        // Arrange
        var (secondPool, firstPool) = SetupSut(new ProducerOptions
        {
            DistributionStrategy = DistributionStrategy.RoundRobin,
            ConnectionPools =
            [
                new ConnectionPoolOptions { Host = new HostOptions { Hostname = "localhost", }, },
                new ConnectionPoolOptions { Host = new HostOptions { Hostname = "localhost", }, }
            ]
        });

        var firstConnection = SetupPool(firstPool, null);
        var secondConnection = SetupPool(secondPool, PacketType.JobCreated);

        var requestPacket = RequestFactory.SubmitJob(_functionName,
            UniqueId.Create(_cid, null), _data);

        var jobOptions = new JobOptions
        {
            UniqueId = _cid,
        };

        // Act
        var result = await _sut.Produce(_functionName, _data, jobOptions, CancellationToken.None);

        // Assert
        Assert.True(result);

        await firstConnection
            .Received(1)
            .SendPacket(Arg.Is<RequestPacket>(r => r.FullData.IsEquivalent(requestPacket.FullData)),
                CancellationToken.None);

        await secondConnection
            .Received(1)
            .SendPacket(Arg.Is<RequestPacket>(r => r.FullData.IsEquivalent(requestPacket.FullData)),
                CancellationToken.None);

        firstPool.Received(1).Return(firstConnection, true);
        secondPool.Received(1).Return(secondConnection, false);
    }

    private static ProducerOptions SinglePool() => new()
    {
        DistributionStrategy = DistributionStrategy.RoundRobin,
        ConnectionPools = [new ConnectionPoolOptions { Host = new HostOptions { Hostname = "localhost", }, }]
    };

    private static ProducerOptions TwoPools() => new()
    {
        DistributionStrategy = DistributionStrategy.PrimaryWithFailover,
        ConnectionPools =
        [
            new ConnectionPoolOptions { Host = new HostOptions { Hostname = "first", }, },
            new ConnectionPoolOptions { Host = new HostOptions { Hostname = "second", }, }
        ]
    };

    [Fact]
    public async Task Produce_ReturnsFalseAndDiscardsConnection_WhenNoReplyArrivesInTime()
    {
        // Arrange
        var (pool, _) = SetupSut(SinglePool());
        var connection = SetupPool(pool, PacketType.JobCreated);
        connection.GetPacket(Arg.Any<CancellationToken>(), Arg.Any<bool>()).Returns((ResponsePacket?)null);

        // Act
        var result = await _sut.Produce(_functionName, _data, CancellationToken.None);

        // Assert: the late reply must never be read by the next caller of this connection
        Assert.False(result);
        connection.Received(1).Invalidate();
        pool.Received(1).Return(connection, true);
    }

    [Fact]
    public async Task Produce_ReturnsFalseAndDiscardsConnection_WhenReplyIsNotASubmissionReply()
    {
        // Arrange
        var (pool, _) = SetupSut(SinglePool());
        var connection = SetupPool(pool, PacketType.NoJob);

        // Act
        var result = await _sut.Produce(_functionName, _data, CancellationToken.None);

        // Assert
        Assert.False(result);
        connection.Received(1).Invalidate();
        pool.Received(1).Return(connection, true);
    }

    [Fact]
    public async Task Produce_ReturnsFalseAndKeepsConnection_WhenServerRejectsTheJob()
    {
        // Arrange
        var (pool, _) = SetupSut(SinglePool());
        var connection = SetupPool(pool, PacketType.JobCreated);
        connection.GetPacket(Arg.Any<CancellationToken>(), Arg.Any<bool>()).Returns(new ResponsePacket
        {
            Type = PacketType.Error,
            Data = System.Text.Encoding.UTF8.GetBytes("ARGUMENT_TOO_LARGE\0Unique value too large"),
        });

        // Act
        var result = await _sut.Produce(_functionName, _data, CancellationToken.None);

        // Assert
        Assert.False(result);
        connection.DidNotReceive().Invalidate();
        pool.Received(1).Return(connection, false);
    }

    [Fact]
    public async Task Produce_ReturnsFalse_WhenPoolIsExhausted()
    {
        // Arrange
        var (pool, _) = SetupSut(SinglePool());
        pool.ShouldTryConnection().Returns(true);
        pool.Get(Arg.Any<CancellationToken>())
            .Throws(new ConnectionPoolExhaustedException(new HostOptions { Hostname = "localhost" }, 1, TimeSpan.Zero));

        // Act
        var result = await _sut.Produce(_functionName, _data, CancellationToken.None);

        // Assert
        Assert.False(result);
    }

    [Fact]
    public async Task Produce_FailsOver_WhenFirstPoolIsExhausted()
    {
        // Arrange
        var (firstPool, secondPool) = SetupSut(TwoPools());
        firstPool.ShouldTryConnection().Returns(true);
        firstPool.Get(Arg.Any<CancellationToken>())
            .Throws(new ConnectionPoolExhaustedException(new HostOptions { Hostname = "first" }, 1, TimeSpan.Zero));
        var secondConnection = SetupPool(secondPool, PacketType.JobCreated);

        // Act
        var result = await _sut.Produce(_functionName, _data, CancellationToken.None);

        // Assert
        Assert.True(result);
        secondPool.Received(1).Return(secondConnection, false);
    }

    [Fact]
    public async Task Produce_Throws_AndDiscardsConnection_WhenCallerCancelsDuringSubmission()
    {
        // Arrange
        var (pool, _) = SetupSut(SinglePool());
        var connection = SetupPool(pool, PacketType.JobCreated);
        connection.SendPacket(Arg.Any<RequestPacket>(), Arg.Any<CancellationToken>())
            .Throws(new OperationCanceledException());

        // Act & Assert
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            _sut.Produce(_functionName, _data, CancellationToken.None));
        pool.Received(1).Return(connection, true);
    }

    [Fact]
    public async Task Produce_Throws_WhenTokenIsAlreadyCancelled_WithMultiplePools()
    {
        // Arrange
        var (firstPool, secondPool) = SetupSut(TwoPools());
        SetupPool(firstPool, PacketType.JobCreated);
        SetupPool(secondPool, PacketType.JobCreated);

        // Act & Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _sut.Produce(_functionName, _data, new CancellationToken(true)));
    }

    [InlineData(65, null)]
    [InlineData(40, 30)]
    [InlineData(null, 32)] // 32 character random unique id + delimiter + 32 byte key
    [Theory]
    public async Task Produce_Throws_WhenTheEncodedUniqueIdExceeds64Bytes(int? uniqueIdLength, int? batchKeyLength)
    {
        // Arrange
        var (pool, _) = SetupSut(SinglePool());
        SetupPool(pool, PacketType.JobCreated);

        var options = new JobOptions
        {
            UniqueId = uniqueIdLength is null ? null : new string('u', uniqueIdLength.Value),
            BatchKey = batchKeyLength is null ? null : new string('k', batchKeyLength.Value),
        };

        // Act & Assert: rejected before touching the network
        await Assert.ThrowsAsync<ArgumentException>(() => _sut.Produce(_functionName, _data, options, CancellationToken.None));
        await pool.DidNotReceive().Get(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Produce_CountsBytesNotCharacters_WhenValidatingTheUniqueId()
    {
        // Arrange
        var (pool, _) = SetupSut(SinglePool());
        SetupPool(pool, PacketType.JobCreated);

        // 33 characters, 66 bytes in UTF-8
        var options = new JobOptions { UniqueId = new string('\u00e9', 33) };

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentException>(() => _sut.Produce(_functionName, _data, options, CancellationToken.None));
    }

    [InlineData(64, null)]
    [InlineData(null, 31)]
    [InlineData(30, 33)]
    [Theory]
    public async Task Produce_Succeeds_WhenTheEncodedUniqueIdIsAtMost64Bytes(int? uniqueIdLength, int? batchKeyLength)
    {
        // Arrange
        var (pool, _) = SetupSut(SinglePool());
        SetupPool(pool, PacketType.JobCreated);

        var options = new JobOptions
        {
            UniqueId = uniqueIdLength is null ? null : new string('u', uniqueIdLength.Value),
            BatchKey = batchKeyLength is null ? null : new string('k', batchKeyLength.Value),
        };

        // Act & Assert
        Assert.True(await _sut.Produce(_functionName, _data, options, CancellationToken.None));
    }
}

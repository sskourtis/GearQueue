using GearQueue.Options;
using GearQueue.Options.Parser;

namespace GearQueue.UnitTests.Options;

public class ConnectionStringParserTests
{
    [Fact]
    public void ParseToProducerOptions_ShouldSucceed_WithSingleHost()
    {
        // Arrange
        var connectionString =
            "Hosts=localhost:4740;DistributionStrategy=Random;ConnectionMaxAge=00:15:00;MaxConnections=100";
        
        // Act
        var options = ConnectionStringParser.ParseToProducerOptions(connectionString);
        
        // Assert
        Assert.NotNull(options);
        Assert.Single(options.ConnectionPools);
        Assert.Equal("localhost", options.ConnectionPools[0].Host.Hostname);
        Assert.Equal(4740, options.ConnectionPools[0].Host.Port);
        Assert.Equal(15, options.ConnectionPools[0].ConnectionMaxAge.TotalMinutes);
        Assert.Equal(100, options.ConnectionPools[0].MaxConnections);
        Assert.Equal(DistributionStrategy.Random, options.DistributionStrategy);
    }
    
    [Fact]
    public void ParseToProducerOptions_ShouldSucceed_WithDefaultPort()
    {
        // Arrange
        var connectionString =
            "Hosts=gearman-host;DistributionStrategy=2;ConnectionMaxAge=00:15:00;MaxConnections=100";
        
        // Act
        var options = ConnectionStringParser.ParseToProducerOptions(connectionString);
        
        // Assert
        Assert.NotNull(options);
        Assert.Single(options.ConnectionPools);
        Assert.Equal("gearman-host", options.ConnectionPools[0].Host.Hostname);
        Assert.Equal(4730, options.ConnectionPools[0].Host.Port);
        Assert.Equal(15, options.ConnectionPools[0].ConnectionMaxAge.TotalMinutes);
        Assert.Equal(100, options.ConnectionPools[0].MaxConnections);
        Assert.Equal(DistributionStrategy.Random, options.DistributionStrategy);
    }
    
    [Fact]
    public void ParseToProducerOptions_ShouldSucceed_WithMultipleHosts()
    {
        // Arrange
        var connectionString =
            "Hosts=gearman-host:4731,gearman-host2:4732;DistributionStrategy=PrimaryWithFailover;ConnectionMaxAge=00:15:00;MaxConnections=100";
        
        // Act
        var options = ConnectionStringParser.ParseToProducerOptions(connectionString);
        
        // Assert
        Assert.NotNull(options);
        Assert.Equal(2, options.ConnectionPools.Count);
        Assert.Equal(DistributionStrategy.PrimaryWithFailover, options.DistributionStrategy);
        
        Assert.Equal("gearman-host", options.ConnectionPools[0].Host.Hostname);
        Assert.Equal(4731, options.ConnectionPools[0].Host.Port);
        
        Assert.Equal("gearman-host2", options.ConnectionPools[1].Host.Hostname);
        Assert.Equal(4732, options.ConnectionPools[1].Host.Port);
        
        Assert.Equal(15, options.ConnectionPools[0].ConnectionMaxAge.TotalMinutes);
        Assert.Equal(100, options.ConnectionPools[0].MaxConnections);
        
        Assert.Equal(15, options.ConnectionPools[1].ConnectionMaxAge.TotalMinutes);
        Assert.Equal(100, options.ConnectionPools[1].MaxConnections);
    }
    
    [Fact]
    public void ParseToWorkerOptions_ShouldSucceed_WithMultipleHosts()
    {
        // Arrange
        var connectionString =
            "Hosts=gearman-host:4731,gearman-host2:4732;MaxConcurrency=10;ConcurrencyStrategy=PerConnection;Connections=10;ReconnectTimeout=00:00:02;ReceiveTimeout=00:20:00";
        
        // Act
        var options = ConnectionStringParser.ParseToWorkerOptions(connectionString);
        
        // Assert
        Assert.NotNull(options);
        Assert.Equal(2, options.Hosts.Count);
        Assert.Equal(10, options.MaxConcurrency);
        Assert.Equal(ConcurrencyStrategy.PerConnection, options.ConcurrencyStrategy);
        
        Assert.Equal("gearman-host", options.Hosts[0].Host.Hostname);
        Assert.Equal(4731, options.Hosts[0].Host.Port);
        
        Assert.Equal("gearman-host2", options.Hosts[1].Host.Hostname);
        Assert.Equal(4732, options.Hosts[1].Host.Port);
        
        Assert.Equal(10, options.Hosts[0].Connections);
        Assert.Equal(2, options.Hosts[0].ReconnectTimeout.TotalSeconds);
        Assert.Equal(20, options.Hosts[0].Host.ReceiveTimeout.TotalMinutes);
        
        Assert.Equal(10, options.Hosts[1].Connections);
        Assert.Equal(2, options.Hosts[1].ReconnectTimeout.TotalSeconds);
        Assert.Equal(20, options.Hosts[1].Host.ReceiveTimeout.TotalMinutes);
    }
    
    [Fact]
    public void ParseToWorkerOptions_ShouldSucceed_WithMultipleHostsAndExtraSpaces()
    {
        // Arrange
        var connectionString =
            "Hosts = gearman-host:4731  ,  gearman-host2:4732 ;  MaxConcurrency=10  ;  ConcurrencyStrategy = PerConnection ;  Connections  = 10 ;  ReconnectTimeout=  00:00:02 ";
        
        // Act
        var options = ConnectionStringParser.ParseToWorkerOptions(connectionString);
        
        // Assert
        Assert.NotNull(options);
        Assert.Equal(2, options.Hosts.Count);
        Assert.Equal(10, options.MaxConcurrency);
        Assert.Equal(ConcurrencyStrategy.PerConnection, options.ConcurrencyStrategy);
        
        Assert.Equal("gearman-host", options.Hosts[0].Host.Hostname);
        Assert.Equal(4731, options.Hosts[0].Host.Port);
        
        Assert.Equal("gearman-host2", options.Hosts[1].Host.Hostname);
        Assert.Equal(4732, options.Hosts[1].Host.Port);
        
        Assert.Equal(10, options.Hosts[0].Connections);
        Assert.Equal(2, options.Hosts[0].ReconnectTimeout.TotalSeconds);
        
        Assert.Equal(10, options.Hosts[1].Connections);
        Assert.Equal(2, options.Hosts[1].ReconnectTimeout.TotalSeconds);
    }

    [Fact]
    public void PortKey_DoesNotOverrideThePortsOfTheHosts()
    {
        var options = ConnectionStringParser.ParseToProducerOptions("Hosts=a:4731,b:4732; Port=9999");

        Assert.Equal([4731, 4732], options.ConnectionPools.Select(p => p.Host.Port));
    }

    [InlineData("Hosts=a; MaxConnections=abc")]
    [InlineData("Hosts=a; ReceiveTimeout=5s")]
    [InlineData("Hosts=a; DistributionStrategy=Fastest")]
    [InlineData("Hosts=a:port")]
    [InlineData("Hosts=a; NoEqualsSign")]
    [Theory]
    public void InvalidValues_Throw_InsteadOfSilentlyKeepingTheDefault(string connectionString)
    {
        Assert.Throws<FormatException>(() => ConnectionStringParser.ParseToProducerOptions(connectionString));
    }

    [Fact]
    public void Ipv6Hosts_AreSupportedInBrackets()
    {
        var options = ConnectionStringParser.ParseToWorkerOptions("Hosts=[::1]:4735,[fe80::1]");

        Assert.Equal("::1", options.Hosts[0].Host.Hostname);
        Assert.Equal(4735, options.Hosts[0].Host.Port);
        Assert.Equal("fe80::1", options.Hosts[1].Host.Hostname);
        Assert.Equal(4730, options.Hosts[1].Host.Port);
    }

    [Fact]
    public void Keys_AreCaseInsensitive()
    {
        var options = ConnectionStringParser.ParseToProducerOptions("hosts=a; maxconnections=5; distributionstrategy=random");

        Assert.Equal(5, options.ConnectionPools[0].MaxConnections);
        Assert.Equal(DistributionStrategy.Random, options.DistributionStrategy);
    }

    [Fact]
    public void TimeSpans_AreParsedWithTheInvariantCulture()
    {
        var culture = System.Globalization.CultureInfo.CurrentCulture;

        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("fr-FR");

            var options = ConnectionStringParser.ParseToProducerOptions("Hosts=a; ReceiveTimeout=00:00:01.500");

            Assert.Equal(TimeSpan.FromMilliseconds(1500), options.ConnectionPools[0].Host.ReceiveTimeout);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public void KeysOfTheOtherSide_AreIgnored_SoAConnectionStringCanBeShared()
    {
        const string shared = "Hosts=a; MaxConnections=10; MaxConcurrency=4; Connections=2";

        Assert.Equal(10, ConnectionStringParser.ParseToProducerOptions(shared).ConnectionPools[0].MaxConnections);
        Assert.Equal(4, ConnectionStringParser.ParseToWorkerOptions(shared).MaxConcurrency);
    }

    [Fact]
    public void EmptyHostEntries_AreIgnored()
    {
        var options = ConnectionStringParser.ParseToWorkerOptions("Hosts=a, b,;");

        Assert.Equal(["a", "b"], options.Hosts.Select(h => h.Host.Hostname));
    }
}

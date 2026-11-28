using System.Text;
using GearQueue.Protocol.Response;
using GearQueue.Worker;

namespace GearQueue.UnitTests.Worker;

public class JobContextDefaultSerializerTests
{
    public sealed record Payload(string Name, int Count);

    [Fact]
    public void ToJob_UsesJson_WhenNoSerializerIsConfigured()
    {
        // Arrange
        var packet = Encoding.UTF8.GetBytes("H:1\0fn\0{\"Name\":\"x\",\"Count\":3}");
        var context = new JobContext(JobAssign.Create(packet), null, 1, CancellationToken.None);

        // Act
        var payload = context.ToJob<Payload>();

        // Assert
        Assert.Equal(new Payload("x", 3), payload);
    }
}

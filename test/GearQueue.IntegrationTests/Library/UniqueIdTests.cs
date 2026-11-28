using GearQueue.IntegrationTests.Infrastructure;
using GearQueue.IntegrationTests.Infrastructure.Protocol;
using GearQueue.Options;
using GearQueue.Producer;

namespace GearQueue.IntegrationTests.Library;

public class UniqueIdTests(GearmandFixture fixture) : IClassFixture<GearmandFixture>
{
    private GearmandContainer Gearmand => fixture.Gearmand;

    [Fact]
    public async Task JobsWithTheSameUniqueId_AreCoalescedByTheServer()
    {
        var function = TestNames.Function();
        using var producer = TestProducers.Create(Gearmand.ConnectionString);
        var options = new JobOptions { UniqueId = "order-42" };

        Assert.True(await producer.ProduceText(function, "first", options));
        Assert.True(await producer.ProduceText(function, "second", options));

        Assert.Equal(1, (await GearmanAdmin.StatusAsync(Gearmand.Host, Gearmand.Port, function))?.Total);
    }

    [Fact]
    public async Task JobsWithoutUniqueId_AreNeverCoalesced()
    {
        var function = TestNames.Function();
        using var producer = TestProducers.Create(Gearmand.ConnectionString);

        Assert.True(await producer.ProduceText(function, "same payload"));
        Assert.True(await producer.ProduceText(function, "same payload"));

        Assert.Equal(2, (await GearmanAdmin.StatusAsync(Gearmand.Host, Gearmand.Port, function))?.Total);
    }

    [Fact]
    public async Task UniqueIdLongerThan64Bytes_IsRejectedBeforeSubmission()
    {
        using var producer = TestProducers.Create(Gearmand.ConnectionString);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            producer.ProduceText(TestNames.Function(), "data", new JobOptions { UniqueId = new string('u', 65) }));
    }

    [Fact]
    public async Task BatchKeysWithSpecialCharacters_ReachTheBatchHandlerUnchanged()
    {
        var function = TestNames.Function();
        var sink = new JobSink();
        using var producer = TestProducers.Create(Gearmand.ConnectionString);
        string[] keys = ["tenant|1", "50%", "%7C"];

        foreach (var key in keys)
        {
            Assert.True(await producer.ProduceText(function, key, new JobOptions { BatchKey = key }));
        }

        await using var worker = WorkerRunner.Start(
            TestWorkers.Options(Gearmand.ConnectionString),
            Handlers.Batch(function, new BatchOptions { Size = 1, TimeLimit = TimeSpan.FromSeconds(30), ByKey = true }),
            sink.Handler());

        await Eventually.Until(() => sink.Jobs.Count == keys.Length, "every job is handled");

        Assert.All(sink.Jobs, job => Assert.Equal(job.Text, job.BatchKey));
    }
}

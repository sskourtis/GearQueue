using GearQueue.IntegrationTests.Infrastructure;
using GearQueue.IntegrationTests.Infrastructure.Protocol;

namespace GearQueue.IntegrationTests.Gearmand;

/// <summary>
/// Pins down the gearmand behaviours the library relies on, using a raw protocol client.
/// If a gearmand upgrade changes any of these, the library's assumptions must be revisited.
/// </summary>
public class GearmandBehaviorTests(GearmandFixture fixture) : IClassFixture<GearmandFixture>
{
    private GearmandContainer Gearmand => fixture.Gearmand;

    [Fact]
    public async Task BackgroundJobs_WithSameUniqueId_AreCoalescedWhileQueued()
    {
        var function = TestNames.Function();
        await using var client = await RawGearmanClient.ConnectAsync(Gearmand.Host, Gearmand.Port);

        var first = await client.SubmitBackgroundAsync(function, "same-unique", "payload-1");
        var second = await client.SubmitBackgroundAsync(function, "same-unique", "payload-2");

        Assert.Equal(first, second);

        var status = await GearmanAdmin.StatusAsync(Gearmand.Host, Gearmand.Port, function);
        Assert.Equal(1, status?.Total);
    }

    [Fact]
    public async Task BackgroundJobs_WithSameUniqueId_AreCoalescedWhileRunning()
    {
        var function = TestNames.Function();
        await using var client = await RawGearmanClient.ConnectAsync(Gearmand.Host, Gearmand.Port);
        await using var worker = await RawGearmanClient.ConnectAsync(Gearmand.Host, Gearmand.Port);

        var original = await client.SubmitBackgroundAsync(function, "same-unique", "payload-1");

        await worker.SendAsync(PacketTypes.CanDo, function);
        await worker.SendAsync(PacketTypes.GrabJob);
        var assigned = await worker.ReceiveAsync();
        Assert.Equal(PacketTypes.JobAssign, assigned?.Type);

        // Submitting again while the first job is being worked on does not create a new job
        var resubmitted = await client.SubmitBackgroundAsync(function, "same-unique", "payload-2");

        Assert.Equal(original, resubmitted);
        var status = await GearmanAdmin.StatusAsync(Gearmand.Host, Gearmand.Port, function);
        Assert.Equal(1, status?.Total);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(64)]
    public async Task UniqueId_UpTo64Bytes_IsAccepted(int length)
    {
        await using var client = await RawGearmanClient.ConnectAsync(Gearmand.Host, Gearmand.Port);

        await client.SubmitBackgroundAsync(TestNames.Function(), new string('u', length), "data");
    }

    [Theory]
    [InlineData(65)]
    [InlineData(200)]
    public async Task UniqueId_LongerThan64Bytes_IsRejectedWithError(int length)
    {
        await using var client = await RawGearmanClient.ConnectAsync(Gearmand.Host, Gearmand.Port);

        await client.SendAsync(PacketTypes.SubmitJobBg, TestNames.Function(), new string('u', length), "data");
        var response = await client.ReceiveAsync();

        Assert.Equal(PacketTypes.Error, response?.Type);
        Assert.Equal("ARGUMENT_TOO_LARGE", response?.Args[0]);
    }

    [Theory]
    [InlineData(PacketTypes.WorkComplete)]
    [InlineData(PacketTypes.WorkFail)]
    public async Task WorkResult_ForUnknownJobHandle_ProducesUnsolicitedError(int resultType)
    {
        await using var worker = await RawGearmanClient.ConnectAsync(Gearmand.Host, Gearmand.Port);

        // WORK_COMPLETE carries a (possibly empty) result argument, WORK_FAIL only the handle
        if (resultType == PacketTypes.WorkComplete)
        {
            await worker.SendAsync(resultType, "H:unknown:1", "");
        }
        else
        {
            await worker.SendAsync(resultType, "H:unknown:1");
        }


        var response = await worker.ReceiveAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(PacketTypes.Error, response?.Type);
        Assert.Equal("JOB_NOT_FOUND", response?.Args[0]);
    }

    [Fact]
    public async Task WorkFail_OnBackgroundJob_DropsTheJob()
    {
        var function = TestNames.Function();
        await using var client = await RawGearmanClient.ConnectAsync(Gearmand.Host, Gearmand.Port);
        await using var worker = await RawGearmanClient.ConnectAsync(Gearmand.Host, Gearmand.Port);

        await client.SubmitBackgroundAsync(function, Guid.NewGuid().ToString("N"), "data");

        await worker.SendAsync(PacketTypes.CanDo, function);
        await worker.SendAsync(PacketTypes.GrabJob);
        var assigned = await worker.ReceiveAsync();
        Assert.Equal(PacketTypes.JobAssign, assigned?.Type);

        await worker.SendAsync(PacketTypes.WorkFail, assigned!.Value.Args[0]);

        // No retry: the job is gone
        await worker.SendAsync(PacketTypes.GrabJob);
        Assert.Equal(PacketTypes.NoJob, (await worker.ReceiveAsync())?.Type);

        var status = await GearmanAdmin.StatusAsync(Gearmand.Host, Gearmand.Port, function);
        Assert.Equal(0, status?.Total);
    }

    [Fact]
    public async Task WorkerDisconnect_WhileJobAssigned_RequeuesTheJob()
    {
        var function = TestNames.Function();
        await using var client = await RawGearmanClient.ConnectAsync(Gearmand.Host, Gearmand.Port);
        var worker = await RawGearmanClient.ConnectAsync(Gearmand.Host, Gearmand.Port);

        await client.SubmitBackgroundAsync(function, Guid.NewGuid().ToString("N"), "data");

        await worker.SendAsync(PacketTypes.CanDo, function);
        await worker.SendAsync(PacketTypes.GrabJob);
        Assert.Equal(PacketTypes.JobAssign, (await worker.ReceiveAsync())?.Type);

        worker.Abort();

        await Eventually.Until(async () =>
            {
                var status = await GearmanAdmin.StatusAsync(Gearmand.Host, Gearmand.Port, function);
                return status is { Total: 1, Running: 0 };
            },
            "the job is queued again");

        await using var secondWorker = await RawGearmanClient.ConnectAsync(Gearmand.Host, Gearmand.Port);
        await secondWorker.SendAsync(PacketTypes.CanDo, function);
        await secondWorker.SendAsync(PacketTypes.GrabJob);

        Assert.Equal(PacketTypes.JobAssign, (await secondWorker.ReceiveAsync())?.Type);
    }
}

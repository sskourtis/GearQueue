using System.Text;
using GearQueue.Options;
using GearQueue.Protocol;
using GearQueue.Protocol.Response;
using GearQueue.Worker;

namespace GearQueue.UnitTests.Worker.Batch;

public class PooledBatchKeyTests
{
    private static JobAssign Job(string function, string? batchKey)
    {
        var uniqueId = UniqueId.Create(Guid.NewGuid().ToString("N"), batchKey);
        return JobAssign.CreateUniq(Encoding.UTF8.GetBytes($"H:{Guid.NewGuid():N}\0{function}\0{uniqueId}\0data"));
    }

    private static HandlerOptions Options(bool byKey) => new()
    {
        Type = typeof(PooledBatchKeyTests),
        Batch = new BatchOptions { Size = 1, TimeLimit = TimeSpan.FromMinutes(1), ByKey = byKey },
    };

    [Fact]
    public void BatchNotGroupedByKey_NeverReportsAKeyLeftOverFromAPooledKeyedBatch()
    {
        var keyed = new BatchJobManager("keyed", Options(byKey: true));
        var unkeyed = new BatchJobManager("unkeyed", Options(byKey: false));

        for (var i = 0; i < 20; i++)
        {
            // A keyed batch completes and its pooled object is returned with Key = "leaked"
            keyed.TryGetJobs(1, Job("keyed", "leaked"));
            var keyedContexts = keyed.TryGetJobs(1, null).Item2!.ToList();
            Assert.Equal("leaked", Assert.Single(keyedContexts).BatchKey);

            // A batch of a handler that doesn't group by key reuses pooled objects
            unkeyed.TryGetJobs(1, Job("unkeyed", "ignored"));
            var unkeyedContexts = unkeyed.TryGetJobs(1, null).Item2!.ToList();

            Assert.Null(Assert.Single(unkeyedContexts).BatchKey);
        }
    }
}

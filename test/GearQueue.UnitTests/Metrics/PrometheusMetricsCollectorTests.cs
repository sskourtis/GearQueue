using System.Text;
using GearQueue.Options;
using GearQueue.PrometheusNet;
using GearQueue.Worker;
using Prometheus;

namespace GearQueue.UnitTests.Metrics;

public class PrometheusMetricsCollectorTests
{
    // Metrics live in the process-wide default registry: every test uses its own function name
    private readonly string _function = $"fn_{Guid.NewGuid():N}";

    private static async Task<string[]> ExportLines()
    {
        using var stream = new MemoryStream();
        await Prometheus.Metrics.DefaultRegistry.CollectAndExportAsTextAsync(stream, TestContext.Current.CancellationToken);
        return Encoding.UTF8.GetString(stream.ToArray()).Split('\n');
    }

    [Fact]
    public async Task JobsHandledDuration_UsesSecondScaleBuckets()
    {
        var collector = new PrometheusMetricsCollector(new MetricsOptions());

        collector.JobsHandled(_function, JobResult.Success, TimeSpan.FromMilliseconds(200), 1);

        var lines = (await ExportLines())
            .Where(l => l.StartsWith("gearqueue_jobs_handled_seconds_bucket") && l.Contains(_function))
            .ToList();

        // A 200ms job must be distinguishable from a 50ms one and from a 1s one
        Assert.Contains(lines, l => l.Contains("le=\"0.05\"") && l.EndsWith(" 0"));
        Assert.Contains(lines, l => l.Contains("le=\"0.25\"") && l.EndsWith(" 1"));
    }

    [Fact]
    public async Task BatchSize_DoesNotUseTheBatchKeyAsLabel_ByDefault()
    {
        var collector = new PrometheusMetricsCollector(new MetricsOptions());

        collector.BatchedJobPreparedWithSize(_function, "customer-123", 5);
        collector.BatchedJobPreparedWithSize(_function, "customer-456", 5);

        var lines = (await ExportLines())
            .Where(l => l.StartsWith("gearqueue_batch_size_count") && l.Contains(_function))
            .ToList();

        var line = Assert.Single(lines);
        Assert.Contains("key=\"-\"", line);
        Assert.EndsWith(" 2", line);
    }

    [Fact]
    public async Task BatchSize_UsesTheBatchKeyAsLabel_WhenEnabled()
    {
        var collector = new PrometheusMetricsCollector(new MetricsOptions { BatchKeyLabel = true });

        collector.BatchedJobPreparedWithSize(_function, "customer-123", 5);
        collector.BatchedJobPreparedWithSize(_function, "customer-456", 5);

        var lines = (await ExportLines())
            .Where(l => l.StartsWith("gearqueue_batch_size_count") && l.Contains(_function))
            .ToList();

        Assert.Equal(2, lines.Count);
        Assert.Contains(lines, l => l.Contains("key=\"customer-123\""));
    }

    [Fact]
    public async Task Metrics_HaveMeaningfulHelpTexts()
    {
        var helpLines = (await ExportLines()).Where(l => l.StartsWith("# HELP gearqueue_")).ToList();

        Assert.DoesNotContain(helpLines, l => l.Contains("Elapsed time of the query"));
    }
}

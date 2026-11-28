namespace GearQueue.Options;

public class MetricsOptions
{
    public bool PoolHealthTracking { get; set; } = true;
    public bool PoolConnectionsTracking { get; set; } = true;
    public bool JobSubmissionsTracking { get; set; } = true;
    public bool JobExecutionsTracking { get; set; } = true;
    public bool BatchSizeTracking { get; set; } = true;
    public bool HandlerWaitTimeTracking { get; set; } = true;

    /// <summary>
    /// Whether the batch size metric is labelled with the actual batch key. Off by default: batch keys are often
    /// high-cardinality values (tenant, customer or entity ids), and every distinct key creates a new metric series
    /// kept in memory forever, both in the application and in the metrics backend. When off, the key label is "-".
    /// </summary>
    public bool BatchKeyLabel { get; set; } = false;
}

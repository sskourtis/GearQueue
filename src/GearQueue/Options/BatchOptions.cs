namespace GearQueue.Options;

public class BatchOptions
{
    /// <summary>
    /// Maximum number of jobs handed to a single batch handler invocation. Must be at least 1.
    /// </summary>
    public int Size { get; set; }
    
    /// <summary>
    /// Maximum time to wait for a batch to reach <see cref="Size"/>, measured from the first job of the batch.
    /// When it elapses, the handler is called with the incomplete batch. Must be greater than zero.
    /// </summary>
    public TimeSpan TimeLimit { get; set; }
    
    /// <summary>
    /// When true, jobs are grouped into separate batches by the batch key they were submitted with
    /// (JobOptions.BatchKey). Jobs submitted without a key are grouped together.
    /// </summary>
    public bool ByKey { get; set; } = false;
}

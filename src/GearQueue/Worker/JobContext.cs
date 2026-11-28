using GearQueue.Protocol.Response;
using GearQueue.Serialization;

namespace GearQueue.Worker;

public class JobContext
{
    private readonly IGearQueueJobSerializer? _serializer;
    private readonly JobContext[]? _batchContexts;
    private readonly JobAssign? _jobAssign;
    
    internal int? ConnectionId { get; set; }
    
    public JobResult? Result { get; private set; }
    
    internal string JobHandle => _jobAssign!.JobHandle;

    public CancellationToken CancellationToken { get; init; }

    public ReadOnlySpan<byte> Data => _jobAssign == null 
        ? throw new InvalidOperationException("This is a batch context: use Batches to access the data of each job") 
        : _jobAssign.Data;

    public virtual JobContext[] Batches => _batchContexts ?? throw new InvalidOperationException("This is not a batch context");
    
    public string FunctionName => _jobAssign?.FunctionName ?? _batchContexts?.First().FunctionName ?? throw new InvalidOperationException("Job context has not been assigned");
    
    public Type? HandlerType { get; internal set; }
    
    public string? BatchKey { get; init; }
    
    public bool IsBatch => _batchContexts != null;
    
    /// <summary>
    /// Deserializes the job data with the handler's serializer (System.Text.Json when none was configured).
    /// </summary>
    public T ToJob<T>() 
    {
        return (_serializer ?? DefaultSerializer).Deserialize<T>(Data);
    }

    private static readonly IGearQueueJobSerializer DefaultSerializer = new GearQueueJsonJobSerializer();

    internal JobContext(JobAssign jobAssign, IGearQueueJobSerializer? serializer, int? connectionId, CancellationToken cancellationToken)
    {
        _serializer = serializer;
        ConnectionId = connectionId;
        CancellationToken = cancellationToken;
        _jobAssign = jobAssign;
    }
    
    internal JobContext(List<(int ConnectionId, JobAssign Job)> jobs, string? batchKey, IGearQueueJobSerializer? serializer, CancellationToken cancellationToken)
    {
        _serializer = serializer;
        CancellationToken = cancellationToken;
        _batchContexts = jobs.Select(x => new JobContext(x.Job, serializer, x.ConnectionId, cancellationToken)).ToArray();
        BatchKey = batchKey;
    }

    public void SetResult(JobResult result)
    {
        Result = result;
    }
}
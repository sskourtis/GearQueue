namespace GearQueue.Worker;

/// <summary>
/// Outcome of a job, reported to the gearman job server.
/// <para>
/// Gearman has no retries for background jobs: <see cref="Failure"/> and <see cref="PermanentFailure"/> are both
/// reported with WORK_FAIL and the job server <b>drops the job</b>. Both are final. To retry, do it inside the handler
/// (e.g. with a resilience library) while the job is still assigned, or submit a new job with
/// <c>IProducer</c> and return <see cref="Success"/>.
/// </para>
/// <para>
/// A job whose result never reaches the server (worker crash, lost connection, shutdown before it started) stays
/// assigned and is requeued by the server once the connection closes, so a job can run more than once: handlers
/// should be idempotent.
/// </para>
/// </summary>
public enum JobResult
{
    /// <summary>
    /// The job completed (WORK_COMPLETE). The server removes it.
    /// </summary>
    Success,

    /// <summary>
    /// The job failed (WORK_FAIL). The server removes it; there is no automatic retry.
    /// Semantically a failure that could succeed later, e.g. for metrics or a retrying middleware.
    /// </summary>
    Failure,

    /// <summary>
    /// The job failed and must not be retried (WORK_FAIL). The server removes it.
    /// Also reported when a handler throws or doesn't set a result.
    /// </summary>
    PermanentFailure
}

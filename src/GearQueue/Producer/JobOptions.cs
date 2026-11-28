using GearQueue.Protocol;

namespace GearQueue.Producer;

public record JobOptions
{
    /// <summary>
    /// Gearman unique ID of the job, used by the job server for <b>de-duplication</b>: while a job with the same
    /// function name and unique ID is queued or running, submitting another one does not create a new job. The
    /// server answers with the handle of the existing job and the new payload is discarded.
    /// <para>
    /// Leave it null to always create a new job (a random unique ID is generated). Set it only when coalescing
    /// duplicate submissions is what you want; do not use it as a tracing / correlation identifier.
    /// </para>
    /// <para>
    /// Together with <see cref="BatchKey"/> it must not exceed 64 bytes (UTF-8), the job server's limit;
    /// see <see cref="MaxUniqueIdBytes"/>.
    /// </para>
    /// </summary>
    public string? UniqueId { get; init; }

    /// <summary>
    /// Key used by batch handlers registered with <c>ByKey = true</c> to group jobs. It is transported inside the
    /// gearman unique ID, so it shares the 64 byte limit with <see cref="UniqueId"/> (or with the 32 character
    /// random unique ID generated when <see cref="UniqueId"/> is null).
    /// </summary>
    public string? BatchKey { get; init; }
    
    public JobPriority Priority { get; init; } = JobPriority.Normal;

    /// <summary>
    /// Maximum size in bytes of the encoded unique ID (<see cref="UniqueId"/> and <see cref="BatchKey"/>)
    /// accepted by the gearman job server.
    /// </summary>
    public const int MaxUniqueIdBytes = 64;
}

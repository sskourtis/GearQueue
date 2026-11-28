namespace GearQueue.Options;

public sealed class WorkerOptions
{
    /// <summary>
    /// Options for each gearman job server.
    /// </summary>
    public List<WorkerHostsOptions> Hosts { get; set; } = new();

    /// <summary>
    /// The maximum number of jobs to be handled at a time.
    /// (Default: 1)
    /// </summary>
    public int MaxConcurrency { get; set; } = 1;

    /// <summary>
    /// Determines how <see cref="MaxConcurrency"/> limits are applied.
    /// <para>
    /// When set to <see cref="ConcurrencyStrategy.PerConnection"/>, the limit is enforced separately for each server connection.
    /// When set to <see cref="ConcurrencyStrategy.PerServer"/>, the limit is enforced across connections to a single server.
    /// When set to <see cref="ConcurrencyStrategy.AcrossServers"/>, the limit is enforced across all servers combined.
    /// </para>
    /// <para>
    /// If batching is enabled, <see cref="ConcurrencyStrategy.AcrossServers"/> is recommended: it lets batches be filled
    /// with jobs from every connection and server. With the other strategies batches only fill from a single server or
    /// connection (a warning is logged at startup).
    /// </para>
    /// </summary>
    public ConcurrencyStrategy ConcurrencyStrategy { get; set; } = ConcurrencyStrategy.AcrossServers;

    /// <summary>
    /// Used by the dependency injection extension library: when true, every job (or batch) is handled inside its own
    /// dependency injection scope, so the handler and its scoped dependencies (e.g. a DbContext) are created for
    /// the job and disposed when it completes.
    /// <para>
    /// When false, handlers are resolved from the root service provider: scoped dependencies then behave like
    /// singletons shared by all jobs, and transient handlers or dependencies implementing IDisposable are only
    /// disposed when the application stops (they accumulate in memory). Only disable it for handlers whose whole
    /// dependency graph is singleton.
    /// </para>
    /// (Default: true)
    /// </summary>
    public bool CreateScope { get; set; } = true;
}
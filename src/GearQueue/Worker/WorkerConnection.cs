using System.Net.Sockets;
using GearQueue.Logging;
using GearQueue.Network;
using GearQueue.Options;
using GearQueue.Protocol;
using GearQueue.Protocol.Request;
using GearQueue.Protocol.Response;
using Microsoft.Extensions.Logging;

namespace GearQueue.Worker;

internal class WorkerConnection(
    WorkerHostsOptions options,
    ICollection<string> functions,
    IJobManager jobManager,
    ILoggerFactory loggerFactory) : IDisposable
{
    /// <summary>
    /// Upper bound of unsolicited packets (NOOP / ERROR) tolerated while waiting for the reply to GRAB_JOB.
    /// Anything beyond that means the stream is not behaving like a gearman server.
    /// </summary>
    private const int MaxSkippedPackets = 100;

    private readonly ILogger<IWorker> _logger = loggerFactory.CreateLogger<IWorker>();
    private readonly Connection _connection = new(loggerFactory, options.Host);

    internal void RegisterResultCallback()
    {
        jobManager.Executor.RegisterAsyncResultCallback(_connection.Id, async (jobHandle, status) =>
        {
            await SendResult(jobHandle, status).ConfigureAwait(false);
        });
    }

    /// <summary>
    /// Consumes jobs until <paramref name="cancellationToken"/> is cancelled. The loop never stops because of
    /// connection or protocol errors: it reconnects instead. It returns normally on shutdown.
    /// </summary>
    internal async Task Start(CancellationToken cancellationToken = default)
    {
        await Task.Yield();

        if (!await Connect(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        JobAssign? pendingJob = null;

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                // A job received out of order after PRE_SLEEP is handled before grabbing a new one
                var job = pendingJob ?? await CheckForJob(cancellationToken).ConfigureAwait(false);
                pendingJob = null;

                var executionResult = await jobManager.ArrangeExecution(_connection.Id, job, cancellationToken).ConfigureAwait(false);

                if (job != null)
                {
                    if (executionResult.ResultingStatus.HasValue)
                    {
                        // Send the result right away when it completes synchronously
                        await SendResult(job.JobHandle, executionResult.ResultingStatus.Value).ConfigureAwait(false);
                    }

                    continue;
                }

                if (!options.UsePreSleep ||
                    // Avoid using presleep if we have to wake up less than 200ms from now, there is no benefit
                    (executionResult.MaximumSleepDelay.HasValue && executionResult.MaximumSleepDelay <= TimeSpan.FromMilliseconds(200)))
                {
                    await Task.Delay(executionResult.MaximumSleepDelay.HasValue && executionResult.MaximumSleepDelay.Value < options.PollingDelay
                            ? executionResult.MaximumSleepDelay.Value
                            : options.PollingDelay,
                        cancellationToken).ConfigureAwait(false);
                    continue;
                }

                pendingJob = await Sleep(executionResult.MaximumSleepDelay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (SocketException e)
            {
                _logger.LogSocketError(options.Host.Hostname, options.Host.Port, e);

                if (!await Connect(cancellationToken).ConfigureAwait(false))
                {
                    break;
                }
            }
            catch (Exception e) when (e is GearmanProtocolException or OperationCanceledException)
            {
                // Missing reply, out of sync stream, or a receive interrupted in the middle of a packet
                _connection.Invalidate();
                _logger.LogWorkerConnectionReset(options.Host.Hostname, options.Host.Port, e.Message);

                if (!await Connect(cancellationToken).ConfigureAwait(false))
                {
                    break;
                }
            }
            catch (Exception e)
            {
                // Anything else is unexpected. Never let it kill the connection loop: back off and start over
                // on a fresh connection, since the state of the current one is unknown.
                _connection.Invalidate();
                _logger.LogWorkerConnectionError(options.Host.Hostname, options.Host.Port, options.ReconnectTimeout, e);

                if (!await Delay(options.ReconnectTimeout, cancellationToken).ConfigureAwait(false) ||
                    !await Connect(cancellationToken).ConfigureAwait(false))
                {
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Sends PRE_SLEEP and waits until the server wakes us up with NOOP, the delay elapses or the
    /// receive timeout elapses. Returns a job if the server unexpectedly sent one while sleeping.
    /// </summary>
    private async Task<JobAssign?> Sleep(TimeSpan? maximumSleepDelay, CancellationToken cancellationToken)
    {
        await _connection.SendPacket(RequestFactory.PreSleep(), cancellationToken).ConfigureAwait(false);

        ResponsePacket? response;

        if (maximumSleepDelay.HasValue)
        {
            using var delayCts = new CancellationTokenSource(maximumSleepDelay.Value);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(delayCts.Token, cancellationToken);

            response = await _connection.GetPacket(linkedCts.Token).ConfigureAwait(false);
        }
        else
        {
            response = await _connection.GetPacket(cancellationToken).ConfigureAwait(false);
        }

        // null: nothing arrived in time, which is fine (no reply is expected unless a job becomes available)
        if (response is null)
        {
            return null;
        }

        switch (response.Value.Type)
        {
            case PacketType.Noop:
                return null;
            case PacketType.Error:
                LogServerError(response.Value);
                return null;
            case PacketType.JobAssign or PacketType.JobAssignUniq or PacketType.JobAssignAll:
                // Never sent by gearmand without GRAB_JOB, but harmless to handle
                _logger.LogUnexpectedResponseType(response.Value.Type, PacketType.Noop);
                return ParseJob(response.Value);
            default:
                throw new GearmanProtocolException($"Unexpected {response.Value.Type} packet while sleeping");
        }
    }

    private async Task SendResult(string jobHandle, JobResult jobResult)
    {
        try
        {
            if (jobResult == JobResult.Success)
            {
                await _connection.SendPacket(RequestFactory.WorkComplete(jobHandle),
                    CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                await _connection.SendPacket(RequestFactory.WorkFail(jobHandle),
                    CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (SocketException e)
        {
            _logger.LogSocketError(_connection.Options.Hostname, _connection.Options.Port, e);
        }
    }

    /// <summary>
    /// Connects and registers the functions, retrying until it succeeds.
    /// Returns false when cancellation was requested.
    /// </summary>
    private async Task<bool> Connect(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await _connection.Connect(cancellationToken).ConfigureAwait(false);

                foreach (var function in functions)
                {
                    await _connection.SendPacket(RequestFactory.CanDo(function), cancellationToken).ConfigureAwait(false);
                }

                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception e)
            {
                _logger.LogWorkerConnectFailure(_connection.Options.Hostname,
                    _connection.Options.Port,
                    options.ReconnectTimeout,
                    e);

                if (!await Delay(options.ReconnectTimeout, cancellationToken).ConfigureAwait(false))
                {
                    return false;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Sends GRAB_JOB and waits for its reply (JOB_ASSIGN* or NO_JOB). Unsolicited packets that can legitimately
    /// arrive in between (NOOP after a wake-up, ERROR for a result of a job that is no longer known to the server)
    /// are skipped so request and reply stay paired.
    /// </summary>
    /// <exception cref="GearmanProtocolException">No reply in time or an unexpected packet: the connection must be reset.</exception>
    private async Task<JobAssign?> CheckForJob(CancellationToken cancellationToken = default)
    {
        await _connection.SendPacket(jobManager.GrabJobPacket, cancellationToken).ConfigureAwait(false);

        for (var skipped = 0; skipped <= MaxSkippedPackets; skipped++)
        {
            var response = await _connection.GetPacket(cancellationToken).ConfigureAwait(false);

            if (response is null)
            {
                // The reply may still arrive later and would then be read as the reply to another request
                throw new GearmanProtocolException($"No reply to GRAB_JOB within {options.Host.ReceiveTimeout}");
            }

            switch (response.Value.Type)
            {
                case PacketType.JobAssign or PacketType.JobAssignUniq or PacketType.JobAssignAll:
                    return ParseJob(response.Value);
                case PacketType.NoJob:
                    return null;
                case PacketType.Noop:
                    continue;
                case PacketType.Error:
                    LogServerError(response.Value);
                    continue;
                default:
                    throw new GearmanProtocolException($"Unexpected {response.Value.Type} packet in reply to GRAB_JOB");
            }
        }

        throw new GearmanProtocolException("Too many unsolicited packets while waiting for the reply to GRAB_JOB");
    }

    private static JobAssign ParseJob(ResponsePacket packet) => packet.Type switch
    {
        PacketType.JobAssign => JobAssign.Create(packet.Data),
        PacketType.JobAssignUniq => JobAssign.CreateUniq(packet.Data),
        PacketType.JobAssignAll => JobAssign.CreateAll(packet.Data),
        _ => throw new ArgumentOutOfRangeException(nameof(packet), packet.Type, "Not a job assignment"),
    };

    private void LogServerError(ResponsePacket packet)
    {
        var error = Error.Create(packet.Data);
        _logger.LogServerError(options.Host.Hostname, options.Host.Port, error.ErrorCode, error.ErrorText);
    }

    private static async Task<bool> Delay(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        _connection.Dispose();
    }
}

/// <summary>
/// The server did not behave as the protocol requires (missing reply, unexpected packet).
/// The connection is out of sync and must be reset.
/// </summary>
internal sealed class GearmanProtocolException(string message) : Exception(message);

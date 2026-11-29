using System.Text.Json;
using Narwhal.Cli;
using Narwhal.Cloud;

namespace Narwhal.Reconcile;

/// <summary>The result of waiting for the signed status to reach a generation.</summary>
public sealed record StatusWaitOutcome(
    bool Reached,
    bool TimedOut,
    VerifiedStatus? Last,
    string? LastError,
    long? LastGeneration);

/// <summary>
/// Polls the signed status artifact until its active generation reaches the
/// published generation. Registry transport errors are transient; verification
/// errors are terminal. Phase is ignored: a failed or degraded status with an
/// older generation keeps waiting.
/// </summary>
public static class StatusWaiter
{
    public static async Task<StatusWaitOutcome> RunAsync(
        IStatusChannel channel,
        long minimumGeneration,
        TimeSpan timeout,
        TimeSpan interval,
        Func<TimeSpan, CancellationToken, Task> delay,
        Reporter reporter,
        CancellationToken cancellationToken)
    {
        if (minimumGeneration <= 0)
            throw new UsageException($"minimum generation must be positive, got {minimumGeneration}");

        var effectiveTimeout = timeout < interval ? interval : timeout;
        var polls = Math.Max(1, (long)Math.Ceiling(effectiveTimeout / interval));
        var warned = new HashSet<string>(StringComparer.Ordinal);
        VerifiedStatus? last = null;
        string? lastError = null;

        for (var poll = 0; poll < polls; poll++)
        {
            try
            {
                var status = await channel.FetchLatestAsync(cancellationToken);
                last = status;
                lastError = null;
                var generation = status.Document.Active?.Generation;
                if (generation is not null && generation >= minimumGeneration)
                    return new StatusWaitOutcome(true, false, last, null, generation);
            }
            catch (CloudArtifactException)
            {
                throw;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e) when (e is RegistryException or HttpRequestException or JsonException ||
                                      (e is TaskCanceledException && !cancellationToken.IsCancellationRequested))
            {
                lastError = e.Message;
                if (warned.Add(e.Message))
                    reporter.Warn($"cannot read the latest status: {e.Message}");
            }

            if (poll + 1 < polls)
                await delay(interval, cancellationToken);
        }

        return new StatusWaitOutcome(false, true, last, lastError, last?.Document.Active?.Generation);
    }
}

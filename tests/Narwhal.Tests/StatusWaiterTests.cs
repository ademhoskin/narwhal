using System.Text.Json;
using Narwhal.Cli;
using Narwhal.Cloud;
using Narwhal.Reconcile;
using Xunit;

namespace Narwhal.Tests;

public class StatusWaiterTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    [Fact]
    public async Task ReachesOnTheFirstPollWithoutDelaying()
    {
        var channel = new FakeChannel([Status(7)]);
        var delays = 0;

        var outcome = await RunAsync(channel, minimumGeneration: 7, delays: () => delays++);

        Assert.True(outcome.Reached);
        Assert.False(outcome.TimedOut);
        Assert.Equal(7, outcome.LastGeneration);
        Assert.Null(outcome.LastError);
        Assert.Same(channel.Last, outcome.Last);
        Assert.Equal(0, delays);
        Assert.Equal(1, channel.Polls);
    }

    [Fact]
    public async Task PollsThroughTransientRegistryErrorsThenReaches()
    {
        var channel = new FakeChannel(
        [
            new RegistryException("connection reset"),
            new HttpRequestException("boom"),
            new JsonException("bad json"),
            Status(4),
        ]);
        var delays = 0;

        var outcome = await RunAsync(
            channel,
            minimumGeneration: 4,
            timeout: TimeSpan.FromSeconds(30),
            delays: () => delays++);

        Assert.True(outcome.Reached);
        Assert.Equal(4, outcome.LastGeneration);
        Assert.Null(outcome.LastError);
        Assert.Equal(3, delays);
        Assert.Equal(4, channel.Polls);
    }

    [Fact]
    public async Task ANonCancelledTaskCanceledExceptionIsTransient()
    {
        var channel = new FakeChannel(
        [
            new TaskCanceledException("request timed out"),
            Status(3),
        ]);
        var delays = 0;

        var outcome = await RunAsync(channel, minimumGeneration: 3, timeout: TimeSpan.FromSeconds(10), delays: () => delays++);

        Assert.True(outcome.Reached);
        Assert.Equal(2, channel.Polls);
    }

    [Fact]
    public async Task VerificationErrorsAreRethrownImmediately()
    {
        var channel = new FakeChannel(
        [
            new CloudArtifactException(CloudArtifactErrorCodes.SignatureInvalid, "bad signature"),
            Status(9),
        ]);
        var delays = 0;

        var error = await Assert.ThrowsAsync<CloudArtifactException>(
            () => RunAsync(channel, minimumGeneration: 3, delays: () => delays++));

        Assert.Equal(CloudArtifactErrorCodes.SignatureInvalid, error.Code);
        Assert.Equal(1, channel.Polls);
        Assert.Equal(0, delays);
    }

    [Fact]
    public async Task ATimedOutWaitReturnsTheLastGenerationAndLastError()
    {
        var channel = new FakeChannel(
        [
            new RegistryException("connection reset"),
            Status(1),
            new RegistryException("still down"),
        ]);
        var delays = 0;

        var outcome = await RunAsync(
            channel,
            minimumGeneration: 5,
            timeout: TimeSpan.FromSeconds(3),
            delays: () => delays++);

        Assert.False(outcome.Reached);
        Assert.True(outcome.TimedOut);
        Assert.Equal(1, outcome.LastGeneration);
        Assert.Same(channel.Last, outcome.Last);
        Assert.Equal("still down", outcome.LastError);
        Assert.Equal(3, channel.Polls);
        Assert.Equal(2, delays);
    }

    [Fact]
    public async Task ATimedOutWaitWithNoVerifiedStatusReturnsNoGeneration()
    {
        var channel = new FakeChannel([new RegistryException("still down")]);
        var delays = 0;

        var outcome = await RunAsync(
            channel,
            minimumGeneration: 2,
            timeout: TimeSpan.FromSeconds(2),
            delays: () => delays++);

        Assert.True(outcome.TimedOut);
        Assert.Null(outcome.Last);
        Assert.Null(outcome.LastGeneration);
        Assert.Equal("still down", outcome.LastError);
        Assert.Equal(2, channel.Polls);
        Assert.Equal(1, delays);
    }

    [Fact]
    public async Task AStatusWithoutAnActiveGenerationKeepsPolling()
    {
        var channel = new FakeChannel([Status(null), Status(null), Status(9)]);
        var delays = 0;

        var outcome = await RunAsync(
            channel,
            minimumGeneration: 9,
            timeout: TimeSpan.FromSeconds(30),
            delays: () => delays++);

        Assert.True(outcome.Reached);
        Assert.Equal(9, outcome.LastGeneration);
        Assert.Equal(2, delays);
    }

    [Fact]
    public async Task AFailedPhaseWithAnOlderGenerationKeepsWaiting()
    {
        var channel = new FakeChannel([FailedStatus(2), Status(6)]);
        var delays = 0;

        var outcome = await RunAsync(
            channel,
            minimumGeneration: 6,
            timeout: TimeSpan.FromSeconds(10),
            delays: () => delays++);

        Assert.True(outcome.Reached);
        Assert.Equal(6, outcome.LastGeneration);
        Assert.Equal(1, delays);
    }

    [Fact]
    public async Task AFailedPhaseAtTheMinimumGenerationReaches()
    {
        var channel = new FakeChannel([FailedStatus(6)]);

        var outcome = await RunAsync(channel, minimumGeneration: 6, delays: () => { });

        Assert.True(outcome.Reached);
        Assert.Equal(6, outcome.LastGeneration);
    }

    [Fact]
    public async Task AnOlderGenerationNeverTimesOutAsReached()
    {
        var channel = new FakeChannel([Status(1), Status(4)]);
        var delays = 0;

        var outcome = await RunAsync(
            channel,
            minimumGeneration: 5,
            timeout: TimeSpan.FromSeconds(2),
            delays: () => delays++);

        Assert.False(outcome.Reached);
        Assert.True(outcome.TimedOut);
        Assert.Equal(4, outcome.LastGeneration);
    }

    [Fact]
    public async Task CancellationIsHonoured()
    {
        using var cancellation = new CancellationTokenSource();
        var channel = new FakeChannel([Status(1)])
        {
            OnFetch = () => cancellation.Cancel(),
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => RunAsync(
                channel,
                minimumGeneration: 5,
                timeout: TimeSpan.FromSeconds(10),
                delays: () => { },
                token: cancellation.Token));
    }

    [Fact]
    public async Task ANonPositiveMinimumGenerationIsAUsageError()
    {
        var channel = new FakeChannel([Status(1)]);

        await Assert.ThrowsAsync<UsageException>(
            () => RunAsync(channel, minimumGeneration: 0, delays: () => { }));
        await Assert.ThrowsAsync<UsageException>(
            () => RunAsync(channel, minimumGeneration: -1, delays: () => { }));
        Assert.Equal(0, channel.Polls);
    }

    [Fact]
    public async Task ATimeoutBelowOneIntervalIsClampedToOnePoll()
    {
        var channel = new FakeChannel([Status(1)]);
        var delays = 0;

        var outcome = await RunAsync(
            channel,
            minimumGeneration: 5,
            timeout: TimeSpan.FromMilliseconds(1),
            delays: () => delays++);

        Assert.True(outcome.TimedOut);
        Assert.Equal(1, channel.Polls);
        Assert.Equal(0, delays);
    }

    [Fact]
    public async Task WarnsOncePerDistinctMessage()
    {
        var stderr = new StringWriter();
        var reporter = new Reporter(json: false, verbose: false, color: false, stdout: TextWriter.Null, stderr: stderr);
        var channel = new FakeChannel(
        [
            new RegistryException("flake"),
            new RegistryException("flake"),
            new RegistryException("other"),
        ]);

        await StatusWaiter.RunAsync(
            channel,
            minimumGeneration: 3,
            timeout: TimeSpan.FromSeconds(3),
            interval: Interval,
            (_, _) => Task.CompletedTask,
            reporter,
            CancellationToken.None);

        Assert.Equal(1, Count(stderr.ToString(), "flake"));
        Assert.Equal(1, Count(stderr.ToString(), "other"));
    }

    private static int Count(string text, string needle) => text.Split(needle).Length - 1;

    private static Task<StatusWaitOutcome> RunAsync(
        FakeChannel channel,
        long minimumGeneration,
        Action delays,
        TimeSpan? timeout = null,
        CancellationToken token = default) =>
        StatusWaiter.RunAsync(
            channel,
            minimumGeneration,
            timeout ?? Interval,
            Interval,
            (interval, _) =>
            {
                Assert.Equal(Interval, interval);
                delays();
                return Task.CompletedTask;
            },
            ReconcileTestData.Reporter(),
            token);

    private static VerifiedStatus Status(long? generation, string phase = ReconcilePhases.Idle)
    {
        var document = new ReconcileStatusDocument { Phase = phase };
        if (generation is not null)
        {
            document.Active = new StatusActive
            {
                Generation = generation.Value,
                PayloadDigest = "sha256:" + new string('a', 64),
            };
        }

        return new VerifiedStatus
        {
            Document = document,
            Payload = [],
            Signature = [],
            ManifestDigest = "sha256:" + new string('b', 64),
            VerifyingKeyIds = [],
        };
    }

    private static VerifiedStatus FailedStatus(long generation) =>
        Status(generation, ReconcilePhases.Failed);

    private sealed class FakeChannel(object[] results) : IStatusChannel
    {
        private int _index;

        public int Polls { get; private set; }

        public VerifiedStatus? Last { get; private set; }

        public Action? OnFetch { get; set; }

        public Task<VerifiedStatus?> TryReadLatestAsync(CancellationToken cancellationToken) =>
            Task.FromResult<VerifiedStatus?>(null);

        public Task<VerifiedStatus> FetchLatestAsync(CancellationToken cancellationToken)
        {
            OnFetch?.Invoke();
            if (cancellationToken.IsCancellationRequested)
                return Task.FromException<VerifiedStatus>(new OperationCanceledException(cancellationToken));

            Polls++;
            var result = results[Math.Min(_index, results.Length - 1)];
            _index++;
            return result switch
            {
                VerifiedStatus status => Track(status),
                Exception exception => Task.FromException<VerifiedStatus>(exception),
                _ => throw new InvalidOperationException("unexpected fake result"),
            };

            Task<VerifiedStatus> Track(VerifiedStatus status)
            {
                Last = status;
                return Task.FromResult(status);
            }
        }

        public Task<StatusPublishResult> PublishAsync(ReconcileStatusDocument status, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}

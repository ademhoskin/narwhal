using Narwhal.Cloud;
using Narwhal.Config;
using Narwhal.Reconcile;

namespace Narwhal.Commands;

/// <summary>Reads the target's latest signed status for the operator side.</summary>
public interface IStatusRead
{
    Task<VerifiedStatus?> TryReadLatestAsync(CancellationToken cancellationToken);
}

/// <summary>The registry-backed pieces of one cloud target, shared by deploy and rollback.</summary>
/// <param name="Desired">The current desired artifact, publishing, and recheck.</param>
/// <param name="Status">The latest signed status, when the target has status keys.</param>
/// <param name="Wait">The signed-status wait.</param>
internal sealed record RegistryDeps(IDesiredArtifactStore Desired, IStatusRead Status, IStatusWait Wait);

/// <summary>Builds the registry-backed dependencies for one target from the command context.</summary>
internal static class RegistryDepsFactory
{
    public static RegistryDeps Create(CommandContext ctx, string targetName, bool verbose)
    {
        var cloud = ctx.Manifest.Cloud;
        var stateRegistry = cloud.StateRegistry ?? cloud.ImageRegistry!;
        var stateAuth = OperatorRegistryAuth.State();
        return new RegistryDeps(
            new RegistryDesiredArtifactStore(ctx, stateRegistry, stateAuth, targetName, verbose),
            new RegistryStatusReader(ctx, stateRegistry, stateAuth, targetName, verbose),
            new RegistryStatusWait(ctx, stateRegistry, stateAuth, targetName, verbose));
    }
}

/// <summary>The state-registry implementation of <see cref="IDesiredArtifactStore"/> for one target.</summary>
internal sealed class RegistryDesiredArtifactStore(
    CommandContext ctx,
    string stateRegistry,
    RegistryAuthConfig auth,
    string targetName,
    bool verbose) : IDesiredArtifactStore
{
    private readonly CloudTarget _target = ctx.Manifest.Cloud.Targets[targetName];

    public Task<FetchedDesiredArtifact?> TryReadAsync(string reference, CancellationToken cancellationToken)
    {
        var key = OperatorSigningKey.Load(DeployCommand.ExpandHome(ctx.Manifest.Cloud.SigningKey!));
        var trust = TrustSet.FromKeys([new TrustedKey { KeyId = key.KeyId, PublicKey = key.PublicKey }]);
        using var client = new OciRegistryClient(stateRegistry, auth, ctx.Reporter, verbose);
        var reader = new DesiredArtifactReader(
            client,
            DeployRepositories.DesiredRepository(ctx.Manifest.Name, _target.Target),
            trust,
            DeployRepositories.Expectation(ctx.Manifest.Name, _target.Target),
            relaxedTargetIdentity: true);
        return reader.TryReadAsync(reference, new GenerationState { HighestGeneration = 0 }, cancellationToken);
    }

    public async Task<string> PushAsync(
        long generation,
        byte[] payload,
        byte[] signature,
        byte[] manifestBytes,
        CancellationToken cancellationToken)
    {
        var repository = DeployRepositories.DesiredRepository(ctx.Manifest.Name, _target.Target);
        using var client = new OciRegistryClient(stateRegistry, auth, ctx.Reporter, verbose);
        await client.PushBlobAsync(repository, payload, cancellationToken);
        await client.PushBlobAsync(repository, signature, cancellationToken);
        await client.PushBlobAsync(repository, "{}"u8.ToArray(), cancellationToken);
        var result = await client.PushManifestAsync(
            repository, $"g{generation}", manifestBytes, DesiredArtifactManifest.ManifestMediaType, cancellationToken);
        await client.PushManifestAsync(
            repository, "desired", manifestBytes, DesiredArtifactManifest.ManifestMediaType, cancellationToken);
        return result.Digest;
    }

    public async Task<string?> RecheckAsync(string expectedDigest, long generation, CancellationToken cancellationToken)
    {
        using var client = new OciRegistryClient(stateRegistry, auth, ctx.Reporter, verbose);
        var repository = DeployRepositories.DesiredRepository(ctx.Manifest.Name, _target.Target);
        var generationDigest = await RawDigestAsync(client, repository, $"g{generation}", cancellationToken);
        if (!string.Equals(generationDigest, expectedDigest, StringComparison.Ordinal))
            throw new ReconcileException(
                "generation_conflict",
                $"the g{generation} tag resolves to {generationDigest ?? "<absent>"} instead of the published {expectedDigest}; another deploy raced this one",
                ReconcileExitCode.Verification);

        return await RawDigestAsync(client, repository, "desired", cancellationToken);
    }

    private static async Task<string?> RawDigestAsync(
        OciRegistryClient client,
        string repository,
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            var raw = await client.FetchRawManifestAsync(repository, reference, cancellationToken);
            return raw.Digest;
        }
        catch (RegistryException e) when (e.StatusCode == 404)
        {
            return null;
        }
    }
}

/// <summary>The state-registry implementation of <see cref="IStatusRead"/> for one target.</summary>
internal sealed class RegistryStatusReader(
    CommandContext ctx,
    string stateRegistry,
    RegistryAuthConfig auth,
    string targetName,
    bool verbose) : IStatusRead
{
    public async Task<VerifiedStatus?> TryReadLatestAsync(CancellationToken cancellationToken)
    {
        var target = ctx.Manifest.Cloud.Targets[targetName];
        IStatusRegistry registry = new OciRegistryClient(stateRegistry, auth, ctx.Reporter, verbose);
        var reader = new StatusReader(
            DeployRepositories.StatusRepositoryPath(ctx.Manifest.Name, target.Target),
            registry,
            target.StatusKeys,
            DeployRepositories.Expectation(ctx.Manifest.Name, target.Target),
            TimeProvider.System);
        return await reader.TryReadLatestAsync(cancellationToken);
    }
}

/// <summary>The state-registry implementation of <see cref="IStatusWait"/> for one target.</summary>
internal sealed class RegistryStatusWait(
    CommandContext ctx,
    string stateRegistry,
    RegistryAuthConfig auth,
    string targetName,
    bool verbose) : IStatusWait
{
    public async Task WaitAsync(long generation, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var target = ctx.Manifest.Cloud.Targets[targetName];

        IStatusRegistry registry = new OciRegistryClient(stateRegistry, auth, ctx.Reporter, verbose);
        var reader = new StatusReader(
            DeployRepositories.StatusRepositoryPath(ctx.Manifest.Name, target.Target),
            registry,
            target.StatusKeys,
            DeployRepositories.Expectation(ctx.Manifest.Name, target.Target),
            TimeProvider.System);
        IStatusChannel channel = new ReaderStatusChannel(reader);

        var outcome = await StatusWaiter.RunAsync(
            channel,
            generation,
            timeout,
            TimeSpan.FromSeconds(5),
            (delay, token) => Task.Delay(delay, token),
            ctx.Reporter,
            cancellationToken);
        if (outcome.Reached)
            return;

        throw new ReconcileException(
            "status_wait_timeout",
            $"timed out after {timeout.TotalSeconds:0}s waiting for active generation {generation}"
                + (outcome.LastError is null ? "" : $"; last error: {outcome.LastError}"),
            ReconcileExitCode.Runtime);
    }
}

/// <summary>A status channel that only reads; the deploy and rollback waits never publish status.</summary>
internal sealed class ReaderStatusChannel(StatusReader reader) : IStatusChannel
{
    public Task<VerifiedStatus?> TryReadLatestAsync(CancellationToken cancellationToken) =>
        reader.TryReadLatestAsync(cancellationToken);

    /// <summary>An absent status is transient (the waiter keeps polling); verification failures are terminal.</summary>
    public async Task<VerifiedStatus> FetchLatestAsync(CancellationToken cancellationToken)
    {
        var status = await reader.TryReadLatestAsync(cancellationToken);
        return status
            ?? throw new RegistryException("no status has been published yet", statusCode: 404);
    }

    public Task<StatusPublishResult> PublishAsync(ReconcileStatusDocument status, CancellationToken cancellationToken) =>
        throw new NotSupportedException("the deploy wait never publishes status");
}

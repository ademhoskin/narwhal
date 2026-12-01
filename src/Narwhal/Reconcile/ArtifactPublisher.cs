using Narwhal.Cloud;

namespace Narwhal.Reconcile;

/// <summary>The minimal registry operations that publishing a desired artifact needs.</summary>
public interface IArtifactPublishClient
{
    Task PushBlobAsync(string repository, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken);

    Task<RegistryPushResult> PushManifestAsync(
        string repository,
        string reference,
        byte[] manifest,
        string mediaType,
        CancellationToken cancellationToken);

    Task<RawManifest> FetchRawManifestAsync(string repository, string reference, CancellationToken cancellationToken);
}

/// <summary>Adapts <see cref="OciRegistryClient"/> to the publishing seam.</summary>
internal sealed class OciArtifactPublishClient(OciRegistryClient client) : IArtifactPublishClient
{
    public Task PushBlobAsync(string repository, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken) =>
        client.PushBlobAsync(repository, bytes, cancellationToken);

    public Task<RegistryPushResult> PushManifestAsync(
        string repository,
        string reference,
        byte[] manifest,
        string mediaType,
        CancellationToken cancellationToken) =>
        client.PushManifestAsync(repository, reference, manifest, mediaType, cancellationToken);

    public Task<RawManifest> FetchRawManifestAsync(
        string repository,
        string reference,
        CancellationToken cancellationToken) =>
        client.FetchRawManifestAsync(repository, reference, cancellationToken);
}

/// <summary>
/// Publishes one desired artifact under <c>g&lt;generation&gt;</c> and then <c>desired</c>, failing
/// closed when the generation tag is rejected instead of another deploy's digest.
/// </summary>
/// <remarks>
/// OCI registries have no conditional tag write, so atomicity rests on the generation tag
/// being immutable: a registry that rejects overwrites turns the push into a compare-and-set.
/// Without that policy a concurrent deploy is still detected by the re-read, but not prevented.
/// </remarks>
public sealed class ArtifactPublisher(IArtifactPublishClient client)
{
    private static readonly byte[] EmptyConfig = "{}"u8.ToArray();

    public async Task<string> PublishAsync(
        string repository,
        long generation,
        byte[] payload,
        byte[] signature,
        byte[] manifestBytes,
        CancellationToken cancellationToken)
    {
        await client.PushBlobAsync(repository, payload, cancellationToken);
        await client.PushBlobAsync(repository, signature, cancellationToken);
        await client.PushBlobAsync(repository, EmptyConfig, cancellationToken);

        var digest = CloudEncoding.Sha256Digest(manifestBytes);
        var generationReference = $"g{generation}";
        var mediaType = DesiredArtifactManifest.ManifestMediaType;

        try
        {
            await client.PushManifestAsync(
                repository, generationReference, manifestBytes, mediaType, cancellationToken);
        }
        catch (Exception e) when (e is RegistryException or RegistryManifestRejectedException)
        {
            var current = await TryReadDigestAsync(repository, generationReference, cancellationToken);
            if (!string.Equals(current, digest, StringComparison.Ordinal))
                throw Conflict(generationReference, current, digest);
        }

        var publishedGeneration = await TryReadDigestAsync(repository, generationReference, cancellationToken);
        if (!string.Equals(publishedGeneration, digest, StringComparison.Ordinal))
            throw Conflict(generationReference, publishedGeneration, digest);

        await client.PushManifestAsync(repository, "desired", manifestBytes, mediaType, cancellationToken);

        var finalGeneration = await TryReadDigestAsync(repository, generationReference, cancellationToken);
        if (!string.Equals(finalGeneration, digest, StringComparison.Ordinal))
            throw Conflict(generationReference, finalGeneration, digest);

        var desired = await TryReadDigestAsync(repository, "desired", cancellationToken);
        if (!string.Equals(desired, digest, StringComparison.Ordinal))
            throw Conflict("desired", desired, digest);

        return digest;
    }

    /// <summary>Reads a tag's digest, treating a missing tag as absent; other transport failures propagate.</summary>
    private async Task<string?> TryReadDigestAsync(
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

    private static ReconcileException Conflict(string reference, string? actual, string expected) =>
        new(
            "generation_conflict",
            $"the {reference} tag resolves to {actual ?? "<absent>"} instead of the published {expected}; another deploy raced this one",
            ReconcileExitCode.Verification);
}

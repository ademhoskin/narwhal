using System.Text.RegularExpressions;
using Narwhal.Cloud;

namespace Narwhal.Reconcile;

/// <summary>A verified desired artifact plus the raw material it was verified from.</summary>
/// <param name="Verified">The fail-closed verification result; nothing is returned before it.</param>
/// <param name="ManifestDigest">The digest of the fetched manifest, passed through unchanged.</param>
/// <param name="Payload">The payload layer bytes.</param>
/// <param name="Signature">The signature layer bytes.</param>
public sealed record FetchedDesiredArtifact(
    VerifiedDesiredArtifact Verified,
    string ManifestDigest,
    byte[] Payload,
    byte[] Signature);

/// <summary>The requested desired artifact does not exist in the registry.</summary>
public sealed class DesiredArtifactNotFoundException(string reference)
    : Exception($"no desired artifact at {reference}");

/// <summary>Fetches and verifies desired artifacts from the state registry.</summary>
/// <param name="registry">The registry client.</param>
/// <param name="repository">The desired-state repository.</param>
/// <param name="trust">The trust set the artifact must verify against.</param>
/// <param name="target">The configured target identity.</param>
/// <param name="time">Clock for trust expiry checks; defaults to the system clock.</param>
/// <param name="relaxedTargetIdentity">
/// Accepts the artifact's own target identity, for operator reads of prior artifacts whose
/// repository is shared with case-different target spellings; the signed project must still
/// match the configured project. Host-side reads must keep this off.
/// </param>
public sealed partial class DesiredArtifactReader(
    IRegistryClient registry,
    string repository,
    TrustSet trust,
    TargetExpectation target,
    TimeProvider? time = null,
    bool relaxedTargetIdentity = false)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Reads <paramref name="reference"/> and verifies it, returning null only on a registry 404.</summary>
    /// <remarks>Every error other than a not-found manifest propagates; nothing unverified is returned.</remarks>
    public async Task<FetchedDesiredArtifact?> TryReadAsync(
        string reference,
        GenerationState generation,
        CancellationToken cancellationToken) =>
        await FetchAsync(reference, generation, cancellationToken);

    /// <summary>Reads and verifies <paramref name="reference"/>; a registry 404 is a terminal exception.</summary>
    /// <exception cref="DesiredArtifactNotFoundException">The manifest is not in the registry.</exception>
    /// <exception cref="RegistryException">Registry transport error, including a missing payload or signature blob.</exception>
    /// <exception cref="CloudArtifactException">Verification failed; nothing from the artifact may be applied.</exception>
    public async Task<FetchedDesiredArtifact> ReadAsync(
        string reference,
        GenerationState generation,
        CancellationToken cancellationToken) =>
        await FetchAsync(reference, generation, cancellationToken)
            ?? throw new DesiredArtifactNotFoundException(reference);

    private async Task<FetchedDesiredArtifact?> FetchAsync(
        string reference,
        GenerationState generation,
        CancellationToken cancellationToken)
    {
        ValidateReference(reference);

        RegistryManifest manifest;
        try
        {
            manifest = await registry.GetManifestAsync(repository, reference, cancellationToken);
        }
        catch (RegistryException e) when (e.StatusCode == 404)
        {
            return null;
        }

        var payload = await registry.GetBlobAsync(repository, manifest.Selection.Payload.Digest, cancellationToken);
        var signature = await registry.GetBlobAsync(repository, manifest.Selection.Signature.Digest, cancellationToken);

        var expectation = relaxedTargetIdentity
            ? TargetValidation.AcceptingPayloadIdentity(payload, target)
            : target;
        var verified = DesiredArtifactVerifier.Verify(
            payload,
            signature,
            new ArtifactVerificationContext
            {
                TrustSet = trust,
                Target = expectation,
                Now = _time.GetUtcNow(),
                Generation = generation,
                Layers = manifest.Layers,
            });

        if (relaxedTargetIdentity &&
            !string.Equals(verified.Document.Project, target.Project, StringComparison.Ordinal))
        {
            throw new CloudArtifactException(
                CloudArtifactErrorCodes.ProjectMismatch,
                "artifact project does not match the configured project");
        }

        return new FetchedDesiredArtifact(verified, manifest.Digest, payload, signature);
    }

    private static void ValidateReference(string reference)
    {
        if (reference is null ||
            (!string.Equals(reference, "desired", StringComparison.Ordinal) &&
             !GenerationTag().IsMatch(reference) &&
             !CloudPatterns.Digest().IsMatch(reference)))
        {
            throw new CloudArtifactException(
                CloudArtifactErrorCodes.LayerInvalid,
                "reference must be 'desired', 'g<generation>', or a sha256 manifest digest");
        }
    }

    [GeneratedRegex("""^g[1-9][0-9]*$""", RegexOptions.CultureInvariant)]
    private static partial Regex GenerationTag();
}

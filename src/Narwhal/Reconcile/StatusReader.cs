using Narwhal.Cloud;

namespace Narwhal.Reconcile;

/// <summary>Reads and verifies the latest signed status for the operator side.</summary>
public sealed class StatusReader
{
    private readonly string _repository;
    private readonly IStatusRegistry _registry;
    private readonly StatusKeySet _statusKeys;
    private readonly TargetExpectation _target;
    private readonly TimeProvider _time;

    public StatusReader(
        string repository,
        IStatusRegistry registry,
        StatusKeySet statusKeys,
        TargetExpectation target,
        TimeProvider time)
    {
        _repository = repository;
        _registry = registry;
        _statusKeys = statusKeys;
        _target = target;
        _time = time;
    }

    /// <summary>Reads and verifies the latest status; returns null when the registry has none yet.</summary>
    public async Task<VerifiedStatus?> TryReadLatestAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await ReadCoreAsync(cancellationToken);
        }
        catch (RegistryException e) when (e.StatusCode == 404)
        {
            return null;
        }
    }

    /// <summary>Reads and verifies the latest status; registry and verification errors are propagated.</summary>
    public async Task<VerifiedStatus> ReadLatestAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await ReadCoreAsync(cancellationToken);
        }
        catch (RegistryException e) when (e.StatusCode == 404)
        {
            throw new CloudArtifactException(
                CloudArtifactErrorCodes.ContextInvalid,
                $"no status published to {_repository}:{StatusManifest.LatestTag} yet");
        }
    }

    private async Task<VerifiedStatus> ReadCoreAsync(CancellationToken cancellationToken)
    {
        if (_statusKeys.IsEmpty)
            throw new CloudArtifactException(
                CloudArtifactErrorCodes.SignatureInvalid,
                "no registered status public key for the target");

        var manifest = await _registry.GetStatusManifestAsync(_repository, StatusManifest.LatestTag, cancellationToken);
        var payload = await _registry.GetBlobAsync(_repository, manifest.Selection.Payload.Digest, cancellationToken);
        var signature = await _registry.GetBlobAsync(_repository, manifest.Selection.Signature.Digest, cancellationToken);
        return StatusArtifactVerifier.Verify(
            payload,
            signature,
            manifest.Layers,
            _statusKeys,
            _target,
            _time.GetUtcNow(),
            manifest.Digest);
    }
}

using Narwhal.Cloud;
using Narwhal.Reconcile;
using Xunit;

namespace Narwhal.Tests;

public class StatusReaderTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 24, 19, 0, 0, TimeSpan.Zero);

    private static TargetExpectation Target() => new()
    {
        Project = ReconcileTestData.Project,
        Provider = "aws",
        Region = "us-east-1",
        Arch = "amd64",
        Selector = new Dictionary<string, string>(StringComparer.Ordinal) { ["stack"] = "prod" },
    };

    private static StatusReader Reader(CountingStatusRegistry registry, StatusKeySet? keys = null) =>
        new(StatusTestData.Repository, registry, keys ?? StatusTestData.Keys(), Target(), new FakeTimeProvider(Now));

    [Fact]
    public async Task ReadsAndVerifiesTheLatestSignedStatus()
    {
        var registry = new CountingStatusRegistry();
        var artifact = StatusTestData.Artifact();
        registry.AddStatus(artifact);

        var verified = await Reader(registry).TryReadLatestAsync(CancellationToken.None);

        Assert.NotNull(verified);
        Assert.Equal(artifact.Document.StatusSeq, verified!.Document.StatusSeq);
        Assert.Equal(artifact.Document.Host.Id, verified.Document.Host.Id);
        Assert.Equal(artifact.ManifestDigest, verified.ManifestDigest);
        Assert.Single(verified.VerifyingKeyIds);
    }

    [Fact]
    public async Task MissingLatestTagReturnsNullFromTryReadAndThrowsFromRead()
    {
        var registry = new CountingStatusRegistry();

        Assert.Null(await Reader(registry).TryReadLatestAsync(CancellationToken.None));

        var error = await Assert.ThrowsAsync<CloudArtifactException>(
            () => Reader(registry).ReadLatestAsync(CancellationToken.None));
        Assert.Equal(CloudArtifactErrorCodes.ContextInvalid, error.Code);
    }

    [Fact]
    public async Task WronglySignedStatusThrows()
    {
        var registry = new CountingStatusRegistry();
        registry.AddStatus(StatusTestData.Artifact(seed: CloudArtifactTestData.Seed2));

        var error = await Assert.ThrowsAsync<CloudArtifactException>(
            () => Reader(registry).TryReadLatestAsync(CancellationToken.None));
        Assert.Equal(CloudArtifactErrorCodes.UnknownKey, error.Code);
    }

    [Fact]
    public async Task EmptyKeySetFailsClosedWithoutContactingTheRegistry()
    {
        var registry = new CountingStatusRegistry();
        registry.AddStatus(StatusTestData.Artifact());

        var error = await Assert.ThrowsAsync<CloudArtifactException>(
            () => Reader(registry, keys: StatusKeySet.FromKeys([])).TryReadLatestAsync(CancellationToken.None));

        Assert.Equal(CloudArtifactErrorCodes.SignatureInvalid, error.Code);
        Assert.Equal(0, registry.ManifestCalls);
        Assert.Equal(0, registry.BlobCalls);
    }

    [Fact]
    public async Task TamperedPayloadBlobFailsTheDigestCheck()
    {
        var registry = new CountingStatusRegistry();
        var artifact = StatusTestData.Artifact();
        registry.AddStatus(artifact);
        registry.TamperPayload(artifact, b => b[0] ^= 1);

        var error = await Assert.ThrowsAsync<CloudArtifactException>(
            () => Reader(registry).ReadLatestAsync(CancellationToken.None));
        Assert.Equal(CloudArtifactErrorCodes.DigestMismatch, error.Code);
    }

    [Fact]
    public async Task TamperedSignatureBlobFailsTheDigestCheck()
    {
        var registry = new CountingStatusRegistry();
        var artifact = StatusTestData.Artifact();
        registry.AddStatus(artifact);
        registry.TamperSignature(artifact, b => b[^1] ^= 1);

        var error = await Assert.ThrowsAsync<CloudArtifactException>(
            () => Reader(registry).ReadLatestAsync(CancellationToken.None));
        Assert.Equal(CloudArtifactErrorCodes.DigestMismatch, error.Code);
    }

    [Fact]
    public async Task RegistryFailuresOtherThanNotFoundPropagate()
    {
        var registry = new CountingStatusRegistry { ManifestFailure = new RegistryException("simulated registry outage") };

        await Assert.ThrowsAsync<RegistryException>(
            () => Reader(registry).TryReadLatestAsync(CancellationToken.None));
        await Assert.ThrowsAsync<RegistryException>(
            () => Reader(registry).ReadLatestAsync(CancellationToken.None));
    }

    private sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class CountingStatusRegistry : IStatusRegistry
    {
        private readonly Dictionary<string, RegistryManifest> _manifests = new(StringComparer.Ordinal);
        private readonly Dictionary<string, byte[]> _blobs = new(StringComparer.Ordinal);

        public Exception? ManifestFailure { get; init; }
        public int ManifestCalls { get; private set; }
        public int BlobCalls { get; private set; }

        public void AddStatus(TestStatusArtifact artifact, string reference = StatusManifest.LatestTag)
        {
            var layers = StatusTestData.Layers(artifact.Manifest);
            var digest = CloudEncoding.Sha256Digest(artifact.Manifest);
            _manifests[reference] = new RegistryManifest(digest, artifact.Manifest, layers, StatusArtifactLayout.Select(layers));
            _blobs[CloudEncoding.Sha256Digest(artifact.Payload)] = artifact.Payload;
            _blobs[CloudEncoding.Sha256Digest(artifact.Signature)] = artifact.Signature;
        }

        public void TamperPayload(TestStatusArtifact artifact, Action<byte[]> tamper)
        {
            tamper(artifact.Payload);
            _blobs[CloudEncoding.Sha256Digest(artifact.Payload)] = artifact.Payload;
        }

        public void TamperSignature(TestStatusArtifact artifact, Action<byte[]> tamper)
        {
            tamper(artifact.Signature);
            _blobs[CloudEncoding.Sha256Digest(artifact.Signature)] = artifact.Signature;
        }

        public Task<RegistryManifest> GetStatusManifestAsync(string repository, string reference, CancellationToken cancellationToken)
        {
            ManifestCalls++;
            if (ManifestFailure is not null)
                throw ManifestFailure;
            if (!_manifests.TryGetValue(reference, out var manifest))
                throw new RegistryException($"manifest not found: {repository}:{reference}", statusCode: 404);
            return Task.FromResult(manifest);
        }

        public Task<byte[]> GetBlobAsync(string repository, string digest, CancellationToken cancellationToken)
        {
            BlobCalls++;
            if (!_blobs.TryGetValue(digest, out var bytes))
                throw new RegistryException($"blob not found: {repository}@{digest}", statusCode: 404);
            return Task.FromResult(bytes);
        }

        public Task PushBlobAsync(string repository, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken) =>
            throw new NotSupportedException("StatusReader is read-only");

        public Task<RegistryPushResult> PushManifestAsync(
            string repository,
            string reference,
            byte[] manifest,
            string mediaType,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("StatusReader is read-only");
    }
}

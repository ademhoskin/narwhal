using Narwhal.Cloud;
using Narwhal.Commands;
using Narwhal.Reconcile;
using Xunit;

namespace Narwhal.Tests;

public class DeployArtifactStoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 24, 19, 0, 0, TimeSpan.Zero);

    private static TargetExpectation Target() => new()
    {
        Project = "shop",
        Provider = "aws",
        Region = "us-east-1",
        Arch = "amd64",
        Selector = new Dictionary<string, string>(StringComparer.Ordinal) { ["stack"] = "prod" },
    };

    private static ReaderStatusChannel Channel(IStatusRegistry registry) =>
        new(new StatusReader(
            StatusTestData.Repository,
            registry,
            StatusTestData.Keys(),
            Target(),
            new FixedTime(Now)));

    [Fact]
    public async Task FetchLatestTreatsAnAbsentStatusAsTransient()
    {
        var error = await Assert.ThrowsAsync<RegistryException>(
            () => Channel(new CountingStatusRegistry()).FetchLatestAsync(CancellationToken.None));

        Assert.Equal(404, error.StatusCode);
    }

    [Fact]
    public async Task FetchLatestStillThrowsCloudArtifactExceptionOnVerificationFailure()
    {
        var registry = new CountingStatusRegistry();
        registry.AddStatus(StatusTestData.Artifact(seed: CloudArtifactTestData.Seed2));

        var error = await Assert.ThrowsAsync<CloudArtifactException>(
            () => Channel(registry).FetchLatestAsync(CancellationToken.None));

        Assert.Equal(CloudArtifactErrorCodes.UnknownKey, error.Code);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class CountingStatusRegistry : IStatusRegistry
    {
        private readonly Dictionary<string, RegistryManifest> _manifests = new(StringComparer.Ordinal);
        private readonly Dictionary<string, byte[]> _blobs = new(StringComparer.Ordinal);

        public void AddStatus(TestStatusArtifact artifact, string reference = StatusManifest.LatestTag)
        {
            var layers = StatusTestData.Layers(artifact.Manifest);
            var digest = CloudEncoding.Sha256Digest(artifact.Manifest);
            _manifests[reference] = new RegistryManifest(digest, artifact.Manifest, layers, StatusArtifactLayout.Select(layers));
            _blobs[CloudEncoding.Sha256Digest(artifact.Payload)] = artifact.Payload;
            _blobs[CloudEncoding.Sha256Digest(artifact.Signature)] = artifact.Signature;
        }

        public Task<RegistryManifest> GetStatusManifestAsync(string repository, string reference, CancellationToken cancellationToken)
        {
            if (!_manifests.TryGetValue(reference, out var manifest))
                throw new RegistryException($"manifest not found: {repository}:{reference}", statusCode: 404);
            return Task.FromResult(manifest);
        }

        public Task<byte[]> GetBlobAsync(string repository, string digest, CancellationToken cancellationToken)
        {
            if (!_blobs.TryGetValue(digest, out var bytes))
                throw new RegistryException($"blob not found: {repository}@{digest}", statusCode: 404);
            return Task.FromResult(bytes);
        }

        public Task PushBlobAsync(string repository, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken) =>
            throw new NotSupportedException("read-only");

        public Task<RegistryPushResult> PushManifestAsync(
            string repository,
            string reference,
            byte[] manifest,
            string mediaType,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("read-only");
    }
}

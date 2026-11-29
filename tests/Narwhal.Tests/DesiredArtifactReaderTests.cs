using Narwhal.Cloud;
using Narwhal.Reconcile;
using Xunit;

namespace Narwhal.Tests;

public class DesiredArtifactReaderTests
{
    private const string Repository = "shop/state/aws-us-east-1-amd64-1a2b3c4d/desired";

    private static readonly byte[] Payload = CloudArtifactTestData.Canonicalize(CloudArtifactTestData.PayloadJson());
    private static readonly byte[] Signature = CloudArtifactTestData.Envelope(Payload);
    private static readonly byte[] BadSignature = CloudArtifactTestData.Envelope(
        CloudArtifactTestData.Canonicalize(CloudArtifactTestData.PayloadJson(generation: 43)));
    private static readonly byte[] Manifest = DesiredArtifactManifest.Write(
        new DesiredArtifactManifest.Input(
            Project: "shop",
            TargetId: "aws-us-east-1-amd64-1a2b3c4d",
            Generation: 42,
            Created: "2026-11-24T18:30:00Z",
            Payload: Payload,
            Signature: Signature));

    private static GenerationState State() => new() { HighestGeneration = 41 };

    private static DesiredArtifactReader Reader(IRegistryClient registry, bool relaxedTargetIdentity = false) =>
        new(
            registry,
            Repository,
            CloudArtifactTestData.Trust(CloudArtifactTestData.Seed1),
            CloudArtifactTestData.Target(),
            new FakeTimeProvider(CloudArtifactTestData.Now),
            relaxedTargetIdentity: relaxedTargetIdentity);

    [Fact]
    public async Task ReadsAndVerifiesASignedArtifact()
    {
        var registry = new FakeDesiredRegistry(Manifest, Payload, Signature);
        var reader = Reader(registry);

        var fetched = await reader.ReadAsync("g42", State(), CancellationToken.None);

        Assert.NotNull(fetched.Verified);
        Assert.Equal(42, fetched.Verified.Document.Generation);
        Assert.Equal(CloudEncoding.Sha256Digest(Payload), fetched.Verified.PayloadDigest);
        Assert.Equal(CloudEncoding.Sha256Digest(Manifest), fetched.ManifestDigest);
        Assert.Equal(Payload, fetched.Payload);
        Assert.Equal(Signature, fetched.Signature);
        Assert.Equal(Repository, registry.LastRepository);
    }

    [Fact]
    public async Task NotFoundReturnsNullFromTryReadAndThrowsFromRead()
    {
        var registry = new FakeDesiredRegistry(null, Payload, Signature);
        var reader = Reader(registry);

        Assert.Null(await reader.TryReadAsync("desired", State(), CancellationToken.None));
        Assert.IsType<DesiredArtifactNotFoundException>(
            await Assert.ThrowsAsync<DesiredArtifactNotFoundException>(
                () => reader.ReadAsync("g7", State(), CancellationToken.None)));
    }

    [Fact]
    public async Task TryReadReturnsNullOnlyForTheRequestedReference()
    {
        var registry = new FakeDesiredRegistry(null, Payload, Signature);
        Assert.Null(await Reader(registry).TryReadAsync("g1", State(), CancellationToken.None));
        Assert.Equal("g1", registry.LastReference);
    }

    [Fact]
    public async Task BadSignatureFailsClosed()
    {
        var manifest = BuildManifest(Payload, BadSignature);
        var registry = new FakeDesiredRegistry(manifest, Payload, BadSignature);

        var error = await Assert.ThrowsAsync<CloudArtifactException>(
            () => Reader(registry).ReadAsync("desired", State(), CancellationToken.None));
        Assert.Equal(CloudArtifactErrorCodes.DigestMismatch, error.Code);
    }

    [Fact]
    public async Task TransportErrorsOtherThanNotFoundPropagate()
    {
        var registry = new FakeDesiredRegistry(Manifest, Payload, Signature)
        {
            ManifestFailure = new RegistryException("registry unavailable", statusCode: 503),
        };

        await Assert.ThrowsAsync<RegistryException>(
            () => Reader(registry).ReadAsync("desired", State(), CancellationToken.None));
        await Assert.ThrowsAsync<RegistryException>(
            () => Reader(registry).TryReadAsync("desired", State(), CancellationToken.None));
    }

    [Fact]
    public async Task AMissingBlobIsATransportErrorEvenWhenTheManifestExists()
    {
        var registry = new FakeDesiredRegistry(Manifest, Payload, Signature)
        {
            BlobFailure = new RegistryException("blob unknown", statusCode: 404),
        };

        await Assert.ThrowsAsync<RegistryException>(
            () => Reader(registry).ReadAsync("desired", State(), CancellationToken.None));
        await Assert.ThrowsAsync<RegistryException>(
            () => Reader(registry).TryReadAsync("desired", State(), CancellationToken.None));
    }

    [Fact]
    public async Task PassesTheManifestDigestThroughUnchanged()
    {
        const string digest = "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var registry = new FakeDesiredRegistry(Manifest, Payload, Signature) { ManifestDigest = digest };
        var fetched = await Reader(registry).ReadAsync("desired", State(), CancellationToken.None);
        Assert.Equal(digest, fetched.ManifestDigest);
    }

    [Fact]
    public async Task RejectsAnUnusableReferenceLocally()
    {
        var registry = new FakeDesiredRegistry(Manifest, Payload, Signature);
        await Assert.ThrowsAsync<CloudArtifactException>(
            () => Reader(registry).ReadAsync("latest", State(), CancellationToken.None));
        await Assert.ThrowsAsync<CloudArtifactException>(
            () => Reader(registry).ReadAsync("g0", State(), CancellationToken.None));
    }

    [Fact]
    public async Task RelaxedModeReadsAnArtifactWithACaseDifferentRegion()
    {
        var payload = CloudArtifactTestData.Canonicalize(
            CloudArtifactTestData.PayloadJson(region: "US-EAST-1"));
        var signature = CloudArtifactTestData.Envelope(payload);
        var registry = new FakeDesiredRegistry(BuildManifest(payload, signature), payload, signature);

        var fetched = await Reader(registry, relaxedTargetIdentity: true)
            .ReadAsync("g42", State(), CancellationToken.None);

        Assert.Equal("US-EAST-1", fetched.Verified.Document.Target.Region);
        Assert.Equal("shop", fetched.Verified.Document.Project);
    }

    [Fact]
    public async Task StrictModeRejectsAnArtifactWithACaseDifferentRegion()
    {
        var payload = CloudArtifactTestData.Canonicalize(
            CloudArtifactTestData.PayloadJson(region: "US-EAST-1"));
        var signature = CloudArtifactTestData.Envelope(payload);
        var registry = new FakeDesiredRegistry(BuildManifest(payload, signature), payload, signature);

        var error = await Assert.ThrowsAsync<CloudArtifactException>(
            () => Reader(registry).ReadAsync("g42", State(), CancellationToken.None));

        Assert.Equal(CloudArtifactErrorCodes.TargetMismatch, error.Code);
    }

    [Fact]
    public async Task RelaxedModeStillRejectsAWrongProject()
    {
        var payload = CloudArtifactTestData.Canonicalize(
            CloudArtifactTestData.PayloadJson(project: "other"));
        var signature = CloudArtifactTestData.Envelope(payload);
        var registry = new FakeDesiredRegistry(BuildManifest(payload, signature), payload, signature);

        var error = await Assert.ThrowsAsync<CloudArtifactException>(
            () => Reader(registry, relaxedTargetIdentity: true).ReadAsync("g42", State(), CancellationToken.None));

        Assert.Equal(CloudArtifactErrorCodes.ProjectMismatch, error.Code);
    }

    private static byte[] BuildManifest(byte[] payload, byte[] signature) =>
        DesiredArtifactManifest.Write(
            new DesiredArtifactManifest.Input(
                Project: "shop",
                TargetId: "aws-us-east-1-amd64-1a2b3c4d",
                Generation: 42,
                Created: "2026-11-24T18:30:00Z",
                Payload: payload,
                Signature: signature));

    private sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeDesiredRegistry(byte[]? manifestBytes, byte[] payload, byte[] signature)
        : IRegistryClient
    {
        public string? LastRepository { get; private set; }
        public string? LastReference { get; private set; }
        public RegistryException? ManifestFailure { get; init; }
        public RegistryException? BlobFailure { get; init; }
        public string ManifestDigest { get; init; } = CloudEncoding.Sha256Digest(manifestBytes ?? []);

        public Task<RegistryManifest> GetManifestAsync(string repository, string reference, CancellationToken ct)
        {
            LastRepository = repository;
            LastReference = reference;
            if (ManifestFailure is not null)
                return Task.FromException<RegistryManifest>(ManifestFailure);
            if (manifestBytes is null)
                return Task.FromException<RegistryManifest>(
                    new RegistryException("manifest unknown", statusCode: 404));

            var layers = OciManifestParser.Parse(manifestBytes, repository, reference);
            return Task.FromResult(new RegistryManifest(ManifestDigest, manifestBytes, layers, DesiredArtifactLayout.Select(layers)));
        }

        public Task<byte[]> GetBlobAsync(string repository, string digest, CancellationToken ct)
        {
            if (BlobFailure is not null)
                return Task.FromException<byte[]>(BlobFailure);

            var payloadDigest = CloudEncoding.Sha256Digest(payload);
            return Task.FromResult(
                string.Equals(digest, payloadDigest, StringComparison.Ordinal) ? payload : signature);
        }
    }
}

using System.Text;
using Narwhal.Cloud;
using Narwhal.Reconcile;
using Xunit;

namespace Narwhal.Tests;

public class ArtifactPublisherTests
{
    private static readonly byte[] Payload = Encoding.UTF8.GetBytes("{\"generation\":3}");
    private static readonly byte[] Signature = Encoding.UTF8.GetBytes("{\"signature\":\"abc\"}");
    private static readonly byte[] Manifest = Encoding.UTF8.GetBytes("{\"schemaVersion\":2,\"layers\":[]}");
    private static readonly byte[] OtherManifest = Encoding.UTF8.GetBytes("{\"schemaVersion\":2,\"layers\":[],\"other\":true}");

    private static ArtifactPublisher Publisher(FakePublishClient client) => new(client);

    [Fact]
    public async Task FirstPublishPushesGenerationBeforeDesired()
    {
        var client = new FakePublishClient();

        var published = await Publisher(client).PublishAsync(
            "state/shop/prod", 3, Payload, Signature, Manifest, CancellationToken.None);

        Assert.Equal(CloudEncoding.Sha256Digest(Manifest), published);
        Assert.Equal(["g3", "desired"], client.PushedManifests);
        Assert.Equal(published, client.DigestOf("g3"));
        Assert.Equal(published, client.DigestOf("desired"));
        Assert.Contains(CloudEncoding.Sha256Digest(Payload), client.Blobs.Keys);
        Assert.Contains(CloudEncoding.Sha256Digest(Signature), client.Blobs.Keys);
        Assert.Contains(CloudEncoding.Sha256Digest("{}"u8.ToArray()), client.Blobs.Keys);
    }

    [Fact]
    public async Task RejectedOverwriteWithOurOwnBytesIsIdempotentSuccess()
    {
        var client = new FakePublishClient();
        client.Seed("g3", Manifest);
        client.PushRejection = (reference, existing) =>
            reference == "g3" && existing is not null
                ? new RegistryManifestRejectedException(409, "immutable tag")
                : null;

        var published = await Publisher(client).PublishAsync(
            "state/shop/prod", 3, Payload, Signature, Manifest, CancellationToken.None);

        Assert.Equal(CloudEncoding.Sha256Digest(Manifest), published);
        Assert.Equal(published, client.DigestOf("g3"));
        Assert.Equal(published, client.DigestOf("desired"));
        Assert.DoesNotContain("g3", client.PushedManifests);
        Assert.Contains("desired", client.PushedManifests);
    }

    [Fact]
    public async Task RejectedOverwriteWithAnotherDigestFailsClosedWithoutMovingDesired()
    {
        var client = new FakePublishClient();
        client.Seed("g3", OtherManifest);
        client.PushRejection = (reference, existing) =>
            reference == "g3" && existing is not null
                ? new RegistryManifestRejectedException(409, "immutable tag")
                : null;

        var error = await Assert.ThrowsAsync<ReconcileException>(() => Publisher(client).PublishAsync(
            "state/shop/prod", 3, Payload, Signature, Manifest, CancellationToken.None));

        Assert.Equal("generation_conflict", error.Code);
        Assert.Equal(ReconcileExitCode.Verification, error.ExitCode);
        Assert.Equal(CloudEncoding.Sha256Digest(OtherManifest), client.DigestOf("g3"));
        Assert.DoesNotContain("desired", client.PushedManifests);
    }

    [Fact]
    public async Task RejectedPushWhoseGenerationTagIsAbsentIsAConflict()
    {
        var client = new FakePublishClient();
        client.PushRejection = (reference, _) =>
            reference == "g3" ? new RegistryManifestRejectedException(409, "immutable tag") : null;

        var error = await Assert.ThrowsAsync<ReconcileException>(() => Publisher(client).PublishAsync(
            "state/shop/prod", 3, Payload, Signature, Manifest, CancellationToken.None));

        Assert.Equal("generation_conflict", error.Code);
        Assert.Equal(ReconcileExitCode.Verification, error.ExitCode);
        Assert.DoesNotContain("desired", client.PushedManifests);
    }

    [Fact]
    public async Task TransportFailureOnTheRereadPropagatesUnchanged()
    {
        var transport = new RegistryException("registry unavailable", statusCode: 503);
        var client = new FakePublishClient();
        client.PushRejection = (reference, _) =>
            reference == "g3" ? new RegistryManifestRejectedException(409, "immutable tag") : null;
        client.ReadFailure = reference => reference == "g3" ? transport : null;

        var error = await Assert.ThrowsAsync<RegistryException>(() => Publisher(client).PublishAsync(
            "state/shop/prod", 3, Payload, Signature, Manifest, CancellationToken.None));

        Assert.Same(transport, error);
        Assert.DoesNotContain("desired", client.PushedManifests);
    }

    [Fact]
    public async Task DesiredRecheckMismatchFailsWithGenerationConflict()
    {
        var client = new FakePublishClient();
        client.AfterPush = reference =>
        {
            if (reference == "desired")
                client.Seed("desired", OtherManifest);
        };

        var error = await Assert.ThrowsAsync<ReconcileException>(() => Publisher(client).PublishAsync(
            "state/shop/prod", 3, Payload, Signature, Manifest, CancellationToken.None));

        Assert.Equal("generation_conflict", error.Code);
        Assert.Equal(ReconcileExitCode.Verification, error.ExitCode);
    }

    private sealed class FakePublishClient : IArtifactPublishClient
    {
        private readonly Dictionary<string, byte[]> _manifests = new(StringComparer.Ordinal);

        public Dictionary<string, byte[]> Blobs { get; } = new(StringComparer.Ordinal);
        public List<string> PushedManifests { get; } = [];
        public Func<string, byte[]?, Exception?>? PushRejection { get; set; }
        public Func<string, Exception?>? ReadFailure { get; set; }
        public Action<string>? AfterPush { get; set; }

        public void Seed(string reference, byte[] manifest) => _manifests[reference] = manifest;

        public string? DigestOf(string reference) =>
            _manifests.TryGetValue(reference, out var bytes) ? CloudEncoding.Sha256Digest(bytes) : null;

        public Task PushBlobAsync(string repository, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
        {
            var copy = bytes.ToArray();
            Blobs[CloudEncoding.Sha256Digest(copy)] = copy;
            return Task.CompletedTask;
        }

        public Task<RegistryPushResult> PushManifestAsync(
            string repository,
            string reference,
            byte[] manifest,
            string mediaType,
            CancellationToken cancellationToken)
        {
            var existing = _manifests.TryGetValue(reference, out var bytes) ? bytes : null;
            if (PushRejection?.Invoke(reference, existing) is { } rejection)
                throw rejection;

            _manifests[reference] = manifest;
            PushedManifests.Add(reference);
            AfterPush?.Invoke(reference);
            return Task.FromResult(new RegistryPushResult(CloudEncoding.Sha256Digest(manifest), reference));
        }

        public Task<RawManifest> FetchRawManifestAsync(
            string repository,
            string reference,
            CancellationToken cancellationToken)
        {
            if (ReadFailure?.Invoke(reference) is { } failure)
                throw failure;
            if (!_manifests.TryGetValue(reference, out var bytes))
                throw new RegistryException($"manifest not found: {repository}:{reference}", statusCode: 404);
            return Task.FromResult(new RawManifest(CloudEncoding.Sha256Digest(bytes), bytes));
        }
    }
}

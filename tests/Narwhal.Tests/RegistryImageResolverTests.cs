using System.Text;
using Narwhal.Cloud;
using Narwhal.Reconcile;
using Xunit;

namespace Narwhal.Tests;

public class RegistryImageResolverTests
{
    private const string Digest = "sha256:4a3b2c1d0e9f8a7b6c5d4e3f2a1b0c9d8e7f6a5b4c3d2e1f0a9b8c7d6e5f4a3b";
    private const string Repository = "registry.example.com/shop/api";

    [Fact]
    public async Task ResolvesDigestAndSumsConfigAndLayerSizes()
    {
        var manifest = """
            {"schemaVersion":2,"mediaType":"application/vnd.oci.image.manifest.v1+json",
             "config":{"mediaType":"application/vnd.oci.image.config.v1+json","digest":"sha256:1111","size":4812},
             "layers":[{"mediaType":"a","digest":"sha256:2222","size":1024},
                        {"mediaType":"b","digest":"sha256:3333","size":2048}]}
            """;
        var reader = new FakeReader(manifest);

        var image = await RegistryImageResolver.ResolveAsync(reader, Repository, "latest", CancellationToken.None);

        Assert.Equal(Digest, image.Digest);
        Assert.Equal(4812 + 1024 + 2048, image.Size);
        Assert.Equal((Repository, "latest"), (reader.Repository, reader.Reference));
    }

    [Fact]
    public async Task AnEmptyLayerArrayYieldsTheConfigSize()
    {
        var reader = new FakeReader("""{"schemaVersion":2,"config":{"size":7},"layers":[]}""", digest: "sha256:dead");

        var image = await RegistryImageResolver.ResolveAsync(reader, Repository, "sha256:dead", CancellationToken.None);

        Assert.Equal(7, image.Size);
        Assert.Equal("sha256:dead", image.Digest);
    }

    [Fact]
    public async Task AnUnparseableManifestIsRejected()
    {
        var reader = new FakeReader("not json at all");

        var error = await Assert.ThrowsAsync<CloudArtifactException>(
            () => RegistryImageResolver.ResolveAsync(reader, Repository, "latest", CancellationToken.None));

        Assert.Equal(CloudArtifactErrorCodes.LayerInvalid, error.Code);
    }

    [Fact]
    public async Task AManifestWithoutAnImageConfigIsRejected()
    {
        var reader = new FakeReader("""{"schemaVersion":2,"artifactType":"application/vnd.narwhal.status.v1+json","layers":[]}""");

        var error = await Assert.ThrowsAsync<CloudArtifactException>(
            () => RegistryImageResolver.ResolveAsync(reader, Repository, "latest", CancellationToken.None));

        Assert.Equal(CloudArtifactErrorCodes.LayerInvalid, error.Code);
    }

    [Fact]
    public async Task ASchemaVersionOtherThanTwoIsRejected()
    {
        var reader = new FakeReader("""{"schemaVersion":1,"config":{"size":7},"layers":[]}""");

        await Assert.ThrowsAsync<CloudArtifactException>(
            () => RegistryImageResolver.ResolveAsync(reader, Repository, "latest", CancellationToken.None));
    }

    [Fact]
    public async Task AnInvalidLayerSizeIsRejected()
    {
        var reader = new FakeReader("""{"schemaVersion":2,"config":{"size":7},"layers":[{"size":"big"}]}""");

        var error = await Assert.ThrowsAsync<CloudArtifactException>(
            () => RegistryImageResolver.ResolveAsync(reader, Repository, "latest", CancellationToken.None));

        Assert.Equal(CloudArtifactErrorCodes.LayerInvalid, error.Code);
    }

    [Fact]
    public async Task ASizeBelowOneIsRejected()
    {
        var reader = new FakeReader("""{"schemaVersion":2,"config":{"size":0},"layers":[]}""");

        var error = await Assert.ThrowsAsync<CloudArtifactException>(
            () => RegistryImageResolver.ResolveAsync(reader, Repository, "latest", CancellationToken.None));

        Assert.Equal(CloudArtifactErrorCodes.LayerInvalid, error.Code);
    }

    [Fact]
    public async Task TheDigestPassesThroughWithoutRehashingTheBytes()
    {
        var reader = new FakeReader("""{"schemaVersion":2,"config":{"size":5},"layers":[]}""");

        var image = await RegistryImageResolver.ResolveAsync(reader, Repository, "latest", CancellationToken.None);

        Assert.Equal(Digest, image.Digest);
        Assert.NotEqual(CloudEncoding.Sha256Digest(Encoding.UTF8.GetBytes("irrelevant")), image.Digest);
    }

    private sealed class FakeReader(string manifest, string? digest = null) : IRawManifestReader
    {
        public string? Repository { get; private set; }
        public string? Reference { get; private set; }

        public Task<RawManifest> FetchRawManifestAsync(
            string repository,
            string reference,
            CancellationToken cancellationToken)
        {
            Repository = repository;
            Reference = reference;
            return Task.FromResult(new RawManifest(digest ?? Digest, Encoding.UTF8.GetBytes(manifest)));
        }
    }
}

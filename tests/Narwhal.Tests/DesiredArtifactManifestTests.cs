using System.Text;
using System.Text.Json;
using Narwhal.Cloud;
using Narwhal.Reconcile;
using Xunit;

namespace Narwhal.Tests;

public class DesiredArtifactManifestTests
{
    private static readonly byte[] Payload = CloudArtifactTestData.Canonicalize(CloudArtifactTestData.PayloadJson());
    private static readonly byte[] Signature = CloudArtifactTestData.Envelope(Payload);

    private static DesiredArtifactManifest.Input ValidInput() =>
        new(
            Project: "shop",
            TargetId: "aws-us-east-1-amd64-1a2b3c4d",
            Generation: 42,
            Created: "2026-11-24T18:30:00Z",
            Payload: Payload,
            Signature: Signature);

    [Fact]
    public void RoundTripsThroughTheParserAndSelection()
    {
        var bytes = DesiredArtifactManifest.Write(ValidInput());

        var layers = OciManifestParser.Parse(bytes, "repo", "g42");
        var selection = DesiredArtifactLayout.Select(layers);

        Assert.Equal(CloudEncoding.Sha256Digest(Payload), selection.Payload.Digest);
        Assert.Equal(Payload.Length, selection.Payload.Size);
        Assert.Equal(DesiredArtifactLayout.PayloadMediaType, selection.Payload.MediaType);
        Assert.Equal(CloudEncoding.Sha256Digest(Signature), selection.Signature.Digest);
        Assert.Equal(Signature.Length, selection.Signature.Size);
        Assert.Equal(DesiredArtifactLayout.SignatureMediaType, selection.Signature.MediaType);
    }

    [Fact]
    public void IsDeterministicAcrossCalls()
    {
        var first = DesiredArtifactManifest.Write(ValidInput());
        var second = DesiredArtifactManifest.Write(ValidInput());
        Assert.Equal(first, second);
        Assert.Equal(CloudEncoding.Sha256Digest(first), CloudEncoding.Sha256Digest(second));
    }

    [Fact]
    public void RecordsTheDocumentedShape()
    {
        var bytes = DesiredArtifactManifest.Write(ValidInput());
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;

        Assert.Equal(2, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(DesiredArtifactManifest.ManifestMediaType, root.GetProperty("mediaType").GetString());
        Assert.Equal(DesiredArtifactLayout.PayloadMediaType, root.GetProperty("artifactType").GetString());

        var config = root.GetProperty("config");
        Assert.Equal(DesiredArtifactManifest.EmptyConfigMediaType, config.GetProperty("mediaType").GetString());
        Assert.Equal(DesiredArtifactManifest.EmptyConfigDigest, config.GetProperty("digest").GetString());
        Assert.Equal(2, config.GetProperty("size").GetInt64());
        Assert.Equal(
            DesiredArtifactManifest.EmptyConfigDigest,
            CloudEncoding.Sha256Digest(Encoding.UTF8.GetBytes("{}")));

        var layers = root.GetProperty("layers");
        Assert.Equal(2, layers.GetArrayLength());
        Assert.Equal(DesiredArtifactLayout.PayloadMediaType, layers[0].GetProperty("mediaType").GetString());
        Assert.Equal(DesiredArtifactLayout.SignatureMediaType, layers[1].GetProperty("mediaType").GetString());

        var annotations = root.GetProperty("annotations");
        Assert.Equal("2026-11-24T18:30:00Z", annotations.GetProperty("org.opencontainers.image.created").GetString());
        Assert.Equal("shop", annotations.GetProperty("dev.narwhal.project").GetString());
        Assert.Equal("42", annotations.GetProperty("dev.narwhal.generation").GetString());
        Assert.Equal(
            "aws-us-east-1-amd64-1a2b3c4d",
            annotations.GetProperty("dev.narwhal.target").GetString());
    }

    [Fact]
    public void DigestsTheEmptyConfigAsTheSha256OfTwoBraces()
    {
        Assert.Equal(
            DesiredArtifactManifest.EmptyConfigDigest,
            CloudEncoding.Sha256Digest("{}"u8));
    }

    [Fact]
    public void RejectsInvalidInput()
    {
        AssertFails(input => input with { Generation = 0 });
        AssertFails(input => input with { Project = "Shop" });
        AssertFails(input => input with { Project = "" });
        AssertFails(input => input with { TargetId = "AWS_US_EAST" });
        AssertFails(input => input with { TargetId = "" });
        AssertFails(input => input with { Created = "2026-11-24T18:30:00+00:00" });
        AssertFails(input => input with { Created = "" });
        AssertFails(input => input with { Payload = [] });
        AssertFails(input => input with { Signature = [] });
    }

    private static void AssertFails(Func<DesiredArtifactManifest.Input, DesiredArtifactManifest.Input> mutate)
    {
        Assert.Throws<CloudArtifactException>(() => DesiredArtifactManifest.Write(mutate(ValidInput())));
    }
}

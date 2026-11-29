using Narwhal.Cloud;
using Xunit;

namespace Narwhal.Tests;

public class ImageReferenceTests
{
    [Theory]
    [InlineData("shop/api", "docker.io", "shop/api", "latest")]
    [InlineData("docker.io/library/postgres", "docker.io", "library/postgres", "latest")]
    [InlineData("registry.example.com/shop/api:17-alpine", "registry.example.com", "shop/api", "17-alpine")]
    [InlineData("registry.example.com:5000/shop/api", "registry.example.com:5000", "shop/api", "latest")]
    [InlineData("localhost/shop/api:dev", "localhost", "shop/api", "dev")]
    [InlineData("localhost:5000/a/b/c", "localhost:5000", "a/b/c", "latest")]
    public void ParsesExpectedShapes(string text, string registry, string repository, string tag)
    {
        var reference = ImageReference.Parse(text);

        Assert.Equal(registry, reference.Registry);
        Assert.Equal(repository, reference.Repository);
        Assert.Equal(tag, reference.Tag);
    }

    [Fact]
    public void TagDefaultsToLatest()
    {
        var reference = ImageReference.Parse("shop/api");

        Assert.Equal(ImageReference.DefaultTag, reference.Tag);
    }

    [Fact]
    public void FullRepositoryJoinsRegistryAndRepositoryPath()
    {
        var reference = ImageReference.Parse("registry.example.com:5000/shop/api:v2");

        Assert.Equal("registry.example.com:5000/shop/api", reference.FullRepository);
    }

    [Fact]
    public void WithTagReplacesTag()
    {
        var reference = ImageReference.Parse("shop/api:v1").WithTag("17-alpine");

        Assert.Equal("shop/api", reference.Repository);
        Assert.Equal("17-alpine", reference.Tag);
        Assert.Equal("docker.io/shop/api", reference.FullRepository);
    }

    [Fact]
    public void WithRegistryReplacesRegistry()
    {
        var reference = ImageReference.Parse("shop/api:v1").WithRegistry("localhost:5000");

        Assert.Equal("localhost:5000", reference.Registry);
        Assert.Equal("shop/api", reference.Repository);
        Assert.Equal("v1", reference.Tag);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Shop/api")]
    [InlineData("shop/Api:v1")]
    [InlineData("a//b")]
    [InlineData("/shop/api")]
    [InlineData("shop/api/")]
    [InlineData("shop/api:")]
    [InlineData("-shop/api")]
    [InlineData("shop-/api")]
    [InlineData("repo@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("https://registry.example.com/shop/api")]
    [InlineData("registry.example.com/shop api")]
    [InlineData(" shop/api")]
    [InlineData("shop/api:v!1")]
    [InlineData("shop/api:.1")]
    [InlineData("registry path/shop/api")]
    [InlineData("registry.example.com:999999/shop/api")]
    [InlineData("Registry.Example.com/shop/api")]
    [InlineData("registry.EXAMPLE.com/shop/api")]
    [InlineData("docker.io")]
    public void RejectsMalformedReferences(string text)
    {
        var exception = Assert.Throws<CloudArtifactException>(() => ImageReference.Parse(text));

        Assert.Equal(CloudArtifactErrorCodes.SchemaInvalid, exception.Code);
    }

    [Theory]
    [InlineData("v!1")]
    [InlineData(".1")]
    [InlineData("")]
    public void WithTagRejectsMalformedTags(string tag)
    {
        var reference = ImageReference.Parse("shop/api:v1");

        Assert.Throws<CloudArtifactException>(() => reference.WithTag(tag));
    }

    [Theory]
    [InlineData("https://registry.example.com")]
    [InlineData("registry.example.com/path")]
    [InlineData("")]
    [InlineData("reg istry")]
    [InlineData("Registry.Example.com")]
    public void WithRegistryRejectsMalformedRegistries(string registry)
    {
        var reference = ImageReference.Parse("shop/api:v1");

        Assert.Throws<CloudArtifactException>(() => reference.WithRegistry(registry));
    }

    [Fact]
    public void TagMayBeUpTo128Characters()
    {
        var tag = "a" + new string('b', 126) + "c";

        Assert.Equal(tag, ImageReference.Parse("shop/api:" + tag).Tag);
    }

    [Fact]
    public void TagLongerThan128CharactersIsRejected()
    {
        var text = "shop/api:" + "a" + new string('b', 127) + "c";

        Assert.Throws<CloudArtifactException>(() => ImageReference.Parse(text));
    }
}

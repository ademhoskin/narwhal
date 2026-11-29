using Narwhal.Cloud;
using Narwhal.Config;
using Xunit;

namespace Narwhal.Tests;

public class CloudConfigTests
{
    private static readonly byte[] StatusPublicKey =
        Convert.FromHexString("a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90");

    private static readonly string StatusKeyBase64 = Convert.ToBase64String(StatusPublicKey);

    private static string WriteManifest(string text)
    {
        var directory = Path.Combine(Path.GetTempPath(), "narwhal-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "narwhal.toml");
        File.WriteAllText(path, text);
        return path;
    }

    private static Manifest Load(string text) => ManifestLoader.Load(WriteManifest(text));

    private static Manifest LoadCloud(string cloudSection) => Load($$"""
        name = "acme"

        [[service]]
        name = "api"

        {{cloudSection}}
        """);

    private static string HappyPathCloud => $$"""
        [cloud]
        image_registry = "registry.example.com"
        state_registry = "state.example.net"
        signing_key = "~/.config/narwhal/keys/prod.pem"
        default_target = "prod"

        [cloud.targets.prod]
        provider = "aws"
        region = "us-east-1"
        arch = "amd64"
        selector = { stack = "prod" }
        ingress = [
          { protocol = "tcp", port = 8080, source = ["203.0.113.0/24", "2001:db8::/32"] },
          { protocol = "udp", port = 53, source = ["0.0.0.0/0"] }
        ]
        public_address = "203.0.113.10"
        firewall_id = "sg-0123456789abcdef0"

        [cloud.targets.prod.status_keys]
        "{{KeyId.Derive(StatusPublicKey)}}" = "{{StatusKeyBase64}}"

        [cloud.targets.stage]
        provider = "gcp"
        region = "europe-west1"
        arch = "arm64"
        selector = { stack = "stage" }
        """;

    [Fact]
    public void LoadsAFullCloudSection()
    {
        var manifest = LoadCloud(HappyPathCloud);

        Assert.Equal("registry.example.com", manifest.Cloud.ImageRegistry);
        Assert.Equal("state.example.net", manifest.Cloud.StateRegistry);
        Assert.Equal("~/.config/narwhal/keys/prod.pem", manifest.Cloud.SigningKey);
        Assert.Equal("prod", manifest.Cloud.DefaultTarget);
        Assert.Equal(["prod", "stage"], manifest.Cloud.Targets.Keys.OrderBy(k => k, StringComparer.Ordinal));

        var prod = manifest.Cloud.Targets["prod"];
        Assert.Equal("aws", prod.Target.Provider);
        Assert.Equal("us-east-1", prod.Target.Region);
        Assert.Equal("amd64", prod.Target.Arch);
        Assert.Equal("prod", prod.Target.Selector["stack"]);
        Assert.Equal("203.0.113.10", prod.PublicAddress);
        Assert.Equal("sg-0123456789abcdef0", prod.FirewallId);

        Assert.Equal(2, prod.Target.Ingress.Count);
        Assert.Equal("tcp", prod.Target.Ingress[0].Protocol);
        Assert.Equal(8080, prod.Target.Ingress[0].Port);
        Assert.Equal(["203.0.113.0/24", "2001:db8::/32"], prod.Target.Ingress[0].Source);
        Assert.Equal("udp", prod.Target.Ingress[1].Protocol);

        var key = Assert.Single(prod.StatusKeys.Keys);
        Assert.Equal(KeyId.Derive(StatusPublicKey), key.KeyId);
        Assert.Equal(StatusPublicKey, key.PublicKey);

        var stage = manifest.Cloud.Targets["stage"];
        Assert.Equal("gcp", stage.Target.Provider);
        Assert.Empty(stage.Target.Ingress);
        Assert.Null(stage.PublicAddress);
        Assert.Null(stage.FirewallId);
        Assert.True(stage.StatusKeys.IsEmpty);
    }

    [Fact]
    public void AMissingCloudSectionGivesAnEmptyConfig()
    {
        var manifest = Load("""
            name = "acme"

            [[service]]
            name = "api"
            """);

        Assert.NotNull(manifest.Cloud);
        Assert.Null(manifest.Cloud.ImageRegistry);
        Assert.Null(manifest.Cloud.StateRegistry);
        Assert.Null(manifest.Cloud.SigningKey);
        Assert.Null(manifest.Cloud.DefaultTarget);
        Assert.Empty(manifest.Cloud.Targets);
    }

    [Fact]
    public void RejectsAnUnknownCloudKey()
    {
        var error = Assert.Throws<ManifestException>(
            () => LoadCloud(HappyPathCloud.Replace("image_registry = \"registry.example.com\"", "image_registry = \"registry.example.com\"\nspurious = true")));

        Assert.Contains("unknown key 'cloud.spurious'", error.Message);
    }

    [Fact]
    public void RejectsAnUnknownTargetKey()
    {
        var error = Assert.Throws<ManifestException>(
            () => LoadCloud(HappyPathCloud.Replace("firewall_id = \"sg-0123456789abcdef0\"", "firewall_id = \"sg-0123456789abcdef0\"\nsize = \"small\"")));

        Assert.Contains("cloud.targets.prod.size", error.Message);
    }

    [Fact]
    public void RejectsAnUnknownIngressKey()
    {
        var error = Assert.Throws<ManifestException>(
            () => LoadCloud(HappyPathCloud.Replace("port = 8080, source", "port = 8080, cidr = \"x\", source")));

        Assert.Contains("cloud.targets.prod.ingress[0].cidr", error.Message);
    }

    [Fact]
    public void RejectsAnUnsupportedProvider()
    {
        var error = Assert.Throws<ManifestException>(
            () => LoadCloud(HappyPathCloud.Replace("provider = \"aws\"", "provider = \"azure\"")));

        Assert.Contains("cloud.targets.prod.provider", error.Message);
    }

    [Fact]
    public void RejectsAnUnsupportedArch()
    {
        var error = Assert.Throws<ManifestException>(
            () => LoadCloud(HappyPathCloud.Replace("arch = \"amd64\"", "arch = \"386\"")));

        Assert.Contains("cloud.targets.prod.arch", error.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    public void RejectsAnOutOfRangePort(int port)
    {
        var error = Assert.Throws<ManifestException>(
            () => LoadCloud(HappyPathCloud.Replace("port = 8080", $"port = {port}")));

        Assert.Contains("cloud.targets.prod.ingress[0].port", error.Message);
    }

    [Fact]
    public void RejectsAnInvalidProtocol()
    {
        var error = Assert.Throws<ManifestException>(
            () => LoadCloud(HappyPathCloud.Replace("protocol = \"tcp\"", "protocol = \"sctp\"")));

        Assert.Contains("cloud.targets.prod.ingress[0].protocol", error.Message);
    }

    [Theory]
    [InlineData("203.0.113.0")]
    [InlineData("300.0.0.0/8")]
    [InlineData("203.0.113.0/33")]
    [InlineData("2001:db8::/129")]
    [InlineData("/24")]
    public void RejectsAnInvalidSourceCidr(string cidr)
    {
        var error = Assert.Throws<ManifestException>(
            () => LoadCloud(HappyPathCloud.Replace("\"203.0.113.0/24\"", $"\"{cidr}\"")));

        Assert.Contains("cloud.targets.prod.ingress[0].source", error.Message);
    }

    [Fact]
    public void RejectsADuplicateIngressRule()
    {
        var error = Assert.Throws<ManifestException>(
            () => LoadCloud(HappyPathCloud.Replace(
                "{ protocol = \"udp\", port = 53, source = [\"0.0.0.0/0\"] }",
                "{ protocol = \"tcp\", port = 8080, source = [\"203.0.113.0/24\"] }")));

        Assert.Contains("repeats ingress tcp port 8080 from 203.0.113.0/24", error.Message);
    }

    [Fact]
    public void RejectsADuplicateSourceEntry()
    {
        var error = Assert.Throws<ManifestException>(
            () => LoadCloud(HappyPathCloud.Replace(
                "source = [\"203.0.113.0/24\", \"2001:db8::/32\"]",
                "source = [\"203.0.113.0/24\", \"203.0.113.0/24\"]")));

        Assert.Contains("repeats ingress tcp port 8080 from 203.0.113.0/24", error.Message);
    }

    [Fact]
    public void RejectsAnEmptySelector()
    {
        var error = Assert.Throws<ManifestException>(
            () => LoadCloud(HappyPathCloud.Replace("selector = { stack = \"prod\" }", "selector = {}")));

        Assert.Contains("cloud.targets.prod.selector", error.Message);
    }

    [Fact]
    public void RejectsAnEmptySigningKey()
    {
        var error = Assert.Throws<ManifestException>(
            () => LoadCloud(HappyPathCloud.Replace(
                "signing_key = \"~/.config/narwhal/keys/prod.pem\"",
                "signing_key = \"\"")));

        Assert.Contains("cloud.signing_key", error.Message);
    }

    [Fact]
    public void RejectsAMissingDefaultTarget()
    {
        var error = Assert.Throws<ManifestException>(
            () => LoadCloud(HappyPathCloud.Replace("default_target = \"prod\"", "default_target = \"dr\"")));

        Assert.Contains("cloud.default_target", error.Message);
    }

    [Fact]
    public void AcceptsADefaultTargetWithoutTargets()
    {
        var manifest = LoadCloud("""
            [cloud]
            default_target = "prod"
            """);

        Assert.Equal("prod", manifest.Cloud.DefaultTarget);
    }

    [Fact]
    public void RejectsAMismatchedStatusKeyId()
    {
        var otherKey = StatusPublicKey.ToArray();
        otherKey[0] ^= 1;
        var wrongId = KeyId.Derive(otherKey);

        var error = Assert.Throws<ManifestException>(
            () => LoadCloud(HappyPathCloud.Replace(
                $"\"{KeyId.Derive(StatusPublicKey)}\"",
                $"\"{wrongId}\"")));

        Assert.Contains("key ID does not match the public key", error.Message);
    }

    [Fact]
    public void RejectsAMalformedStatusKeyId()
    {
        var error = Assert.Throws<ManifestException>(
            () => LoadCloud(HappyPathCloud.Replace(
                $"\"{KeyId.Derive(StatusPublicKey)}\"",
                "\"NOTHEXIDNOTHEXID\"")));

        Assert.Contains("16-character lowercase hex", error.Message);
    }

    [Fact]
    public void RejectsAMalformedStatusPublicKey()
    {
        var error = Assert.Throws<ManifestException>(
            () => LoadCloud(HappyPathCloud.Replace(StatusKeyBase64, "AAAA")));

        Assert.Contains("canonical base64 for a 32-byte key", error.Message);
    }
}

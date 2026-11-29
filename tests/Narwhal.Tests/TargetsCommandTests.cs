using System.Text.Json;
using Narwhal.Cli;
using Narwhal.Commands;
using Narwhal.Config;
using Xunit;

namespace Narwhal.Tests;

public class TargetsCommandTests
{
    private static readonly byte[] StatusPublicKey =
        Convert.FromHexString("a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90");

    private static readonly string StatusKeyBase64 = Convert.ToBase64String(StatusPublicKey);

    private static Manifest Load(string text)
    {
        var directory = Path.Combine(Path.GetTempPath(), "narwhal-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "narwhal.toml");
        File.WriteAllText(path, text);
        return ManifestLoader.Load(path);
    }

    private static Manifest LoadCloud(string targets) => Load($$"""
        name = "acme"

        [build]
        systems = ["x86_64-linux", "aarch64-linux"]

        [[service]]
        name = "api"

        [cloud]
        image_registry = "registry.example.com"
        state_registry = "state.example.net"
        signing_key = "~/.config/narwhal/keys/prod.pem"
        default_target = "prod"

        {{targets}}
        """);

    private static string ProdTarget => $$"""
        [cloud.targets.prod]
        provider = "aws"
        region = "us-east-1"
        arch = "amd64"
        selector = { stack = "prod" }
        ingress = [
          { protocol = "tcp", port = 8080, source = ["203.0.113.0/24"] }
        ]
        public_address = "203.0.113.10"
        firewall_id = "sg-0123456789abcdef0"

        [cloud.targets.prod.status_keys]
        "{{Narwhal.Cloud.KeyId.Derive(StatusPublicKey)}}" = "{{StatusKeyBase64}}"

        [cloud.targets.stage]
        provider = "gcp"
        region = "europe-west1"
        arch = "arm64"
        selector = { stack = "stage" }
        """;

    private static (int Exit, string Output) RunText(Manifest manifest) =>
        Run(manifest, json: false);

    private static (int Exit, string Output) Run(Manifest manifest, bool json)
    {
        var output = new StringWriter();
        var reporter = new Reporter(json, false, color: false, stdout: output, stderr: TextWriter.Null);
        return (TargetsCommand.Run(manifest, json, reporter), output.ToString());
    }

    [Fact]
    public void GivenConfiguredTargetsWhenTargetsRunsInTextModeThenItListsTheDefaultMarkerAndFields()
    {
        var manifest = LoadCloud(ProdTarget);

        var (exit, output) = RunText(manifest);

        Assert.Equal(0, exit);
        Assert.Contains("prod (default)", output, StringComparison.Ordinal);
        Assert.Contains("stage\n", output, StringComparison.Ordinal);
        Assert.Contains("provider:      aws", output, StringComparison.Ordinal);
        Assert.Contains("region:        us-east-1", output, StringComparison.Ordinal);
        Assert.Contains("arch:          amd64", output, StringComparison.Ordinal);
        Assert.Contains("selector:      stack=prod", output, StringComparison.Ordinal);
        Assert.Contains("ingress:       tcp/8080 from 203.0.113.0/24", output, StringComparison.Ordinal);
        Assert.Contains("target id:     aws-us-east-1-amd64-", output, StringComparison.Ordinal);
        Assert.Contains("desired repo:  acme/state/", output, StringComparison.Ordinal);
        Assert.Contains("/desired", output, StringComparison.Ordinal);
        Assert.Contains("status repo:   acme/state/", output, StringComparison.Ordinal);
        Assert.Contains("/status", output, StringComparison.Ordinal);
        Assert.Contains("public address: 203.0.113.10", output, StringComparison.Ordinal);
        Assert.Contains("firewall:      sg-0123456789abcdef0", output, StringComparison.Ordinal);
        Assert.Contains("status keys:   1", output, StringComparison.Ordinal);
    }

    [Fact]
    public void GivenConfiguredTargetsWhenTargetsRunsInJsonModeThenItEmitsAnArray()
    {
        var manifest = LoadCloud(ProdTarget);

        var (_, output) = Run(manifest, json: true);

        using var document = JsonDocument.Parse(output);
        var targets = document.RootElement;
        Assert.Equal(JsonValueKind.Array, targets.ValueKind);
        Assert.Equal(2, targets.GetArrayLength());

        var prod = targets[0];
        Assert.Equal("prod", prod.GetProperty("name").GetString());
        Assert.True(prod.GetProperty("default").GetBoolean());
        Assert.Equal("aws", prod.GetProperty("provider").GetString());
        Assert.Equal("us-east-1", prod.GetProperty("region").GetString());
        Assert.Equal("amd64", prod.GetProperty("arch").GetString());
        Assert.Equal("prod", prod.GetProperty("selector").GetProperty("stack").GetString());

        var ingress = prod.GetProperty("ingress");
        Assert.Equal(1, ingress.GetArrayLength());
        Assert.Equal("tcp", ingress[0].GetProperty("protocol").GetString());
        Assert.Equal(8080, ingress[0].GetProperty("port").GetInt32());
        Assert.Equal("203.0.113.0/24", ingress[0].GetProperty("sources")[0].GetString());

        var targetId = prod.GetProperty("target_id").GetString()!;
        Assert.StartsWith("aws-us-east-1-amd64-", targetId);
        Assert.Equal($"acme/state/{targetId}/desired", prod.GetProperty("desired_repository").GetString());
        Assert.Equal($"acme/state/{targetId}/status", prod.GetProperty("status_repository").GetString());
        Assert.Equal("203.0.113.10", prod.GetProperty("public_address").GetString());
        Assert.Equal("sg-0123456789abcdef0", prod.GetProperty("firewall_id").GetString());
        Assert.Equal(1, prod.GetProperty("status_key_ids").GetArrayLength());

        var stage = targets[1];
        Assert.Equal("stage", stage.GetProperty("name").GetString());
        Assert.False(stage.GetProperty("default").GetBoolean());
        Assert.Throws<KeyNotFoundException>(() => stage.GetProperty("public_address"));
    }

    [Fact]
    public void GivenAManifestWithoutCloudTargetsWhenTargetsRunsThenItFails()
    {
        var manifest = Load("""
            name = "acme"

            [[service]]
            name = "api"
            """);

        var error = Assert.Throws<UsageException>(() => RunText(manifest));

        Assert.Contains("no [cloud] targets are configured", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GivenAnEmptyTargetsTableWhenTargetsRunsThenItFails()
    {
        var manifest = Load("""
            name = "acme"

            [[service]]
            name = "api"

            [cloud]
            image_registry = "registry.example.com"
            """);

        var error = Assert.Throws<UsageException>(() => RunText(manifest));

        Assert.Contains("no [cloud] targets are configured", error.Message, StringComparison.Ordinal);
    }
}

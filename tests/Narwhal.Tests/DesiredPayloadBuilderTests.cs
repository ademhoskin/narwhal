using Narwhal.Cloud;
using Narwhal.Config;
using Xunit;

namespace Narwhal.Tests;

public class DesiredPayloadBuilderTests
{
    private static readonly string ApiDigest = "sha256:" + new string('a', 64);
    private static readonly string DbDigest = "sha256:" + new string('b', 64);

    [Fact]
    public void HappyPathManifestBuildsValidCanonicalDocument()
    {
        var input = Input();
        var document = DesiredPayloadBuilder.Build(input);

        Assert.Equal("narwhal.desired/v1", document.Schema);
        Assert.Equal(1, document.Version);
        Assert.Equal("shop", document.Project);
        Assert.Equal(42, document.Generation);
        Assert.Equal("2026-11-24T18:30:00Z", document.Created);
        Assert.Equal(41, document.Previous!.Generation);
        Assert.Equal("shop-net", document.Deploy!.Network);
        Assert.Equal(90, document.Deploy.WaitSeconds);

        Assert.Equal(2, document.Images.Count);
        var apiImage = document.Images[ApiDigest];
        Assert.Equal("shop/api", apiImage.Repository);
        Assert.Equal("linux/amd64", apiImage.Platform);
        Assert.Equal(48231011, apiImage.Size);
        Assert.Equal("shop/db", document.Images[DbDigest].Repository);

        var api = document.Services["api"];
        Assert.Equal(ApiDigest, api.Image);
        Assert.Equal(["--port", "8080"], api.Command);
        Assert.Equal("/app", api.Workdir);
        Assert.Equal("1000", api.User);
        Assert.Equal("always", api.Restart);
        Assert.Equal(15, api.StopTimeout);
        Assert.Equal(["8080:8080"], api.Ports);
        Assert.Equal(["/srv/narwhal/shop/api:/data"], api.Volumes);
        Assert.Equal(["db"], api.DependsOn);
        Assert.Equal("info", api.Env!["LOG_LEVEL"]);
        Assert.Equal("curl -f http://localhost:8080/health", api.Health!.Command);
        Assert.Equal(7, api.Health.Interval);
        Assert.Equal(4, api.Health.Timeout);
        Assert.Equal(12, api.Health.Retries);
        Assert.Null(api.Health.StartPeriod);

        var db = document.Services["db"];
        Assert.Equal(DbDigest, db.Image);
        Assert.Equal("/init", db.Entrypoint);
        Assert.Equal("unless-stopped", db.Restart);
        Assert.Equal(10, db.StopTimeout);
        Assert.Null(db.Command);
        Assert.Null(db.Health);
        Assert.Null(db.Secrets);

        var bytes = DesiredDocumentWriter.Write(document);
        Assert.True(CanonicalJson.IsCanonical(bytes));

        using var json = StrictJson.Parse(bytes);
        var parsed = DesiredSchema.Validate(json.RootElement);
        DesiredSemantics.Validate(parsed);
        Assert.Equal(ApiDigest, parsed.Services["api"].Image);
        Assert.Equal(DbDigest, parsed.Services["db"].Image);
        Assert.True(parsed.Images.ContainsKey(ApiDigest));
        Assert.True(parsed.Images.ContainsKey(DbDigest));
    }

    [Fact]
    public void BuildCanonicalBytesMatchesWriteOfBuild()
    {
        var input = Input();
        var bytes = DesiredPayloadBuilder.BuildCanonicalBytes(input);
        Assert.True(CanonicalJson.IsCanonical(bytes));
        Assert.Equal(DesiredDocumentWriter.Write(DesiredPayloadBuilder.Build(input)), bytes);
    }

    [Fact]
    public void ServiceWithoutResolvedImageFailsClosed()
    {
        var input = Input() with { Images = [Image("db", "shop/db", DbDigest)] };
        Assert.Throws<CloudArtifactException>(() => DesiredPayloadBuilder.Build(input));
    }

    [Fact]
    public void SameDigestWithDifferentRepositoriesFailsClosed()
    {
        var input = Input() with
        {
            Images =
            [
                Image("api", "shop/api", ApiDigest),
                Image("db", "shop/db", ApiDigest),
            ],
        };
        Assert.Throws<CloudArtifactException>(() => DesiredPayloadBuilder.Build(input));
    }

    [Fact]
    public void MalformedDigestFailsClosed()
    {
        var input = Input() with
        {
            Images =
            [
                Image("api", "shop/api", "sha256:short"),
                Image("db", "shop/db", DbDigest),
            ],
        };
        Assert.Throws<CloudArtifactException>(() => DesiredPayloadBuilder.Build(input));
    }

    [Fact]
    public void PlatformMismatchedWithTargetArchFailsClosed()
    {
        var input = Input() with
        {
            Images =
            [
                Image("api", "shop/api", ApiDigest, "linux/arm64"),
                Image("db", "shop/db", DbDigest),
            ],
        };
        Assert.Throws<CloudArtifactException>(() => DesiredPayloadBuilder.Build(input));
    }

    [Fact]
    public void ManifestWithoutServicesFailsClosed()
    {
        var manifest = Manifest();
        manifest.Services.Clear();
        var input = Input() with { Manifest = manifest };
        Assert.Throws<CloudArtifactException>(() => DesiredPayloadBuilder.Build(input));
    }

    [Fact]
    public void BuilderOutputVerifiesThroughDesiredArtifactVerifier()
    {
        var input = Input();
        var payload = DesiredPayloadBuilder.BuildCanonicalBytes(input);
        var envelope = CloudArtifactTestData.Envelope(payload);

        var verified = DesiredArtifactVerifier.Verify(
            payload,
            envelope,
            CloudArtifactTestData.Context(
                payload,
                envelope,
                CloudArtifactTestData.Trust(CloudArtifactTestData.Seed1),
                CloudArtifactTestData.Target()));

        Assert.Equal(ApiDigest, verified.Document.Services["api"].Image);
        Assert.Contains(CloudArtifactTestData.KeyId1, verified.VerifyingKeyIds);
        Assert.NotNull(verified.NextTrustSet);
    }

    internal static DesiredPayload Input() => new(
        Project: "shop",
        Generation: 42,
        Created: CloudArtifactTestData.Now,
        Previous: new PreviousArtifact
        {
            Generation = 41,
            Digest = "sha256:" + new string('c', 64),
            ManifestDigest = "sha256:" + new string('d', 64),
        },
        Target: new TargetSpec
        {
            Provider = "aws",
            Region = "us-east-1",
            Arch = "amd64",
            Selector = new Dictionary<string, string> { ["stack"] = "prod" },
            Ingress = [new IngressRule { Protocol = "tcp", Port = 8080, Source = ["203.0.113.0/24"] }],
        },
        Trust: [new TrustedKey { KeyId = CloudArtifactTestData.KeyId1, PublicKey = CloudArtifactTestData.PublicKey1 }],
        Images:
        [
            Image("api", "shop/api", ApiDigest),
            Image("db", "shop/db", DbDigest),
        ],
        Manifest: Manifest(),
        Agent: null);

    internal static ResolvedImage Image(string service, string repository, string digest, string? platform = null) =>
        new(service, repository, digest, platform ?? "linux/amd64", 48231011);

    internal static Manifest Manifest() => new()
    {
        Name = "shop",
        Directory = "/tmp/shop",
        Path = "/tmp/shop/narwhal.toml",
        RawText = "",
        Deploy = new DeployOptions { Network = "shop-net", WaitSeconds = 90 },
        Services =
        [
            new Config.ServiceSpec
            {
                Name = "api",
                Ports = ["8080:8080"],
                Env = new Dictionary<string, string> { ["LOG_LEVEL"] = "info" },
                Volumes = ["/srv/narwhal/shop/api:/data"],
                Command = ["--port", "8080"],
                User = "1000",
                Workdir = "/app",
                Restart = "always",
                DependsOn = ["db"],
                Healthcheck = "curl -f http://localhost:8080/health",
                HealthInterval = 7,
                HealthTimeout = 4,
                HealthRetries = 12,
                StopTimeout = 15,
            },
            new Config.ServiceSpec
            {
                Name = "db",
                Entrypoint = "/init",
                Volumes = ["dbdata:/var/lib/postgresql/data"],
            },
        ],
    };
}

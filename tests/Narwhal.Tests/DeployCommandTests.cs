using System.Text.Json;
using System.Globalization;
using Narwhal.Cli;
using Narwhal.Cloud;
using Narwhal.Commands;
using Narwhal.Config;
using Narwhal.Reconcile;
using Xunit;
using ServiceSpec = Narwhal.Config.ServiceSpec;

namespace Narwhal.Tests;

public class DeployCommandTests
{
    private static readonly byte[] StatusPublicKey =
        Convert.FromHexString("a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90");

    private static readonly string StatusKeyBase64 = Convert.ToBase64String(StatusPublicKey);

    private static string DigestFor(string name) =>
        "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(name)));

    private class FakeImages : IDeployImages
    {
        public bool EnsureCalled;
        public bool EnsureRebuild;
        public List<(string Service, string Destination, string System)> Pushed = [];

        public Task EnsureAsync(string system, IReadOnlyList<ServiceSpec> services, bool rebuild, CancellationToken cancellationToken)
        {
            EnsureCalled = true;
            EnsureRebuild = rebuild;
            return Task.CompletedTask;
        }

        public virtual Task<ResolvedImage> PushAsync(ServiceSpec service, string destination, string system, CancellationToken cancellationToken)
        {
            Pushed.Add((service.Name, destination, system));
            return Task.FromResult(new ResolvedImage(
                service.Name,
                ImageReference.Parse(destination).FullRepository,
                DigestFor(service.Name),
                "linux/amd64",
                2048));
        }
    }

    private sealed class FakeStore : IDesiredArtifactStore
    {
        public FetchedDesiredArtifact? Current;
        public FetchedDesiredArtifact? GenerationTagArtifact;
        public List<string> PushedTags = [];
        public List<(long Generation, byte[] Payload, byte[] Signature, byte[] Manifest)> Published = [];
        public string? RecheckResult;
        public string? GenerationTagDigestOverride;
        public List<long> RecheckedGenerations = [];

        public Task<FetchedDesiredArtifact?> TryReadAsync(string reference, CancellationToken cancellationToken) =>
            Task.FromResult(reference == "desired" ? Current : GenerationTagArtifact);

        public Task<string> PushAsync(long generation, byte[] payload, byte[] signature, byte[] manifestBytes, CancellationToken cancellationToken)
        {
            Published.Add((generation, payload, signature, manifestBytes));
            PushedTags.Add($"g{generation}");
            PushedTags.Add("desired");
            return Task.FromResult(CloudEncoding.Sha256Digest(manifestBytes));
        }

        public Task<string?> RecheckAsync(string expectedDigest, long generation, CancellationToken cancellationToken)
        {
            RecheckedGenerations.Add(generation);
            if (GenerationTagDigestOverride is not null &&
                !string.Equals(GenerationTagDigestOverride, expectedDigest, StringComparison.Ordinal))
                throw new ReconcileException(
                    "generation_conflict",
                    $"the g{generation} tag resolves to {GenerationTagDigestOverride} instead of the published {expectedDigest}",
                    ReconcileExitCode.Verification);
            return Task.FromResult<string?>(RecheckResult ?? expectedDigest);
        }
    }

    private sealed class FakeStatusWait : IStatusWait
    {
        public long? WaitedGeneration;
        public TimeSpan WaitedTimeout;

        public Task WaitAsync(long generation, TimeSpan timeout, CancellationToken cancellationToken)
        {
            WaitedGeneration = generation;
            WaitedTimeout = timeout;
            return Task.CompletedTask;
        }
    }

    private sealed class TimingOutStatusWait : IStatusWait
    {
        public Task WaitAsync(long generation, TimeSpan timeout, CancellationToken cancellationToken) =>
            throw new ReconcileException(
                "status_wait_timeout",
                $"timed out waiting for generation {generation}",
                ReconcileExitCode.Runtime);
    }

    private sealed class UnverifiableStatusWait(CloudArtifactException error) : IStatusWait
    {
        public Task WaitAsync(long generation, TimeSpan timeout, CancellationToken cancellationToken) => throw error;
    }

    private sealed class FixedDigestImages(string digest) : FakeImages
    {
        public override Task<ResolvedImage> PushAsync(
            ServiceSpec service, string destination, string system, CancellationToken cancellationToken)
        {
            Pushed.Add((service.Name, destination, system));
            return Task.FromResult(new ResolvedImage(
                service.Name,
                ImageReference.Parse(destination).FullRepository,
                digest,
                "linux/amd64",
                2048));
        }
    }

    private sealed class InvalidRepositoryImages : FakeImages
    {
        public override Task<ResolvedImage> PushAsync(
            ServiceSpec service, string destination, string system, CancellationToken cancellationToken)
        {
            Pushed.Add((service.Name, destination, system));
            return Task.FromResult(new ResolvedImage(
                service.Name,
                "docker.io/Shop/Api",
                DigestFor(service.Name),
                "linux/amd64",
                2048));
        }
    }

    private static Manifest Load(string text, string signingKeyPath)
    {
        var directory = Path.Combine(Path.GetTempPath(), "narwhal-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "narwhal.toml");
        File.WriteAllText(path, text.Replace("__KEY__", signingKeyPath));
        return ManifestLoader.Load(path);
    }

    private static (Manifest Manifest, OperatorSigningKey Key) LoadDeployableManifest(string targets, string systems = "[\"x86_64-linux\", \"aarch64-linux\"]")
    {
        var keyDirectory = Path.Combine(Path.GetTempPath(), "narwhal-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(keyDirectory);
        var keyPath = Path.Combine(keyDirectory, "prod.pem");
        var key = OperatorSigningKey.Generate();
        key.Save(keyPath);

        var manifest = Load($$"""
            name = "acme"

            [build]
            systems = {{systems}}

            [[service]]
            name = "api"
            ports = ["8080:80"]

            [[service]]
            name = "worker"

            [cloud]
            image_registry = "registry.example.com"
            signing_key = "__KEY__"
            default_target = "prod"

            {{targets}}
            """, keyPath);
        return (manifest, key);
    }

    private static string ProdTarget => $$"""
        [cloud.targets.prod]
        provider = "aws"
        region = "us-east-1"
        arch = "amd64"
        selector = { stack = "prod" }
        ingress = [
          { protocol = "tcp", port = 8080, source = ["203.0.113.0/24"] }
        ]

        [cloud.targets.prod.status_keys]
        "{{KeyId.Derive(StatusPublicKey)}}" = "{{StatusKeyBase64}}"
        """;

    private static DeployRequest Request(
        Manifest manifest,
        bool dryRun = false,
        long? generation = null,
        bool noBuild = false,
        bool noWait = false,
        string? targetName = null,
        string? signingKeyPath = null) => new()
        {
            Manifest = manifest,
            TargetName = targetName ?? manifest.Cloud.DefaultTarget!,
            Services = manifest.Services,
            SigningKeyPath = signingKeyPath ?? manifest.Cloud.SigningKey!,
            DryRun = dryRun,
            NoBuild = noBuild,
            NoWait = noWait,
            Generation = generation is null ? null : (int)generation,
            WaitSeconds = 7,
        };

    private static async Task<(int Exit, string Output)> RunAsync(
        DeployRequest request,
        FakeImages images,
        FakeStore store,
        IStatusWait wait)
    {
        var output = new StringWriter();
        var reporter = new Reporter(json: true, verbose: false, color: false, stdout: output, stderr: TextWriter.Null);
        var exit = await DeployCommand.RunCoreAsync(request, new DeployDeps(images, store, wait), reporter);
        return (exit, output.ToString());
    }

    private static FetchedDesiredArtifact CurrentArtifact(Manifest manifest, OperatorSigningKey key, long generation)
    {
        var target = manifest.Cloud.Targets[manifest.Cloud.DefaultTarget!].Target;
        var images = manifest.Services
            .Select(service => new ResolvedImage(service.Name, $"{manifest.Cloud.ImageRegistry}/{service.Repository(manifest)}", DigestFor(service.Name), "linux/amd64", 2048))
            .ToList();
        var payload = DesiredPayloadBuilder.BuildCanonicalBytes(new DesiredPayload(
            manifest.Name, generation, DateTimeOffset.Parse("2026-01-01T00:00:00Z", CultureInfo.InvariantCulture), null, target, null, images, manifest, null));
        var digest = CloudEncoding.Sha256Digest(payload);
        var signature = SignatureEnvelopeWriter.WriteSingle(digest, key.SignDesiredPayload(payload));
        var manifestBytes = DesiredArtifactManifest.Write(new DesiredArtifactManifest.Input(
            manifest.Name,
            DeployRepositories.TargetId(target),
            generation,
            "2026-01-01T00:00:00Z",
            payload,
            signature));
        var verified = new VerifiedDesiredArtifact
        {
            Document = DesiredPayloadBuilder.Build(new DesiredPayload(
                manifest.Name, generation, DateTimeOffset.Parse("2026-01-01T00:00:00Z", CultureInfo.InvariantCulture), null, target, null, images, manifest, null)),
            PayloadDigest = digest,
            Generation = GenerationDecision.Accept,
            VerifyingKeyIds = [key.KeyId],
            Previous = null,
        };
        return new FetchedDesiredArtifact(verified, CloudEncoding.Sha256Digest(manifestBytes), payload, signature);
    }

    [Fact]
    public async Task GivenAServiceSubsetWhenDeployRunsThenItFailsWithAUsageError()
    {
        var (manifest, _) = LoadDeployableManifest(ProdTarget);
        var images = new FakeImages();
        var store = new FakeStore();
        var request = Request(manifest);
        request = request with { Services = [manifest.Services[0]] };

        var error = await Assert.ThrowsAsync<UsageException>(
            () => RunAsync(request, images, store, new FakeStatusWait()));

        Assert.Contains("service subsets are not supported", error.Message, StringComparison.Ordinal);
        Assert.False(images.EnsureCalled);
        Assert.Empty(images.Pushed);
        Assert.Empty(store.Published);
    }

    [Fact]
    public async Task GivenNoCurrentArtifactWhenDeployRunsThenGenerationIsOne()
    {
        var (manifest, _) = LoadDeployableManifest(ProdTarget);
        var images = new FakeImages();
        var store = new FakeStore();

        var (exit, output) = await RunAsync(Request(manifest), images, store, new FakeStatusWait());

        Assert.Equal(0, exit);
        Assert.Single(store.Published);
        Assert.Equal(1, store.Published[0].Generation);
        Assert.Equal(["g1", "desired"], store.PushedTags);
        Assert.Contains("\"generation\": 1", output, StringComparison.Ordinal);
        Assert.Contains(DigestFor("api"), output, StringComparison.Ordinal);
        Assert.Contains("registry.example.com/acme/api", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GivenGeneration41WhenDeployRunsThenGenerationIs42()
    {
        var (manifest, key) = LoadDeployableManifest(ProdTarget);
        var store = new FakeStore { Current = CurrentArtifact(manifest, key, 41) };

        var (exit, output) = await RunAsync(Request(manifest), images: new(), store, wait: new FakeStatusWait());

        Assert.Equal(0, exit);
        Assert.Single(store.Published);
        Assert.Equal(42, store.Published[0].Generation);
        Assert.Contains("\"generation\": 42", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GivenGeneration41WhenDeployIsAskedFor41ThenItFailsWithExitFive()
    {
        var (manifest, key) = LoadDeployableManifest(ProdTarget);
        var store = new FakeStore { Current = CurrentArtifact(manifest, key, 41) };

        var error = await Assert.ThrowsAsync<ReconcileException>(
            () => RunAsync(Request(manifest, generation: 41), new FakeImages(), store, new FakeStatusWait()));

        Assert.Equal(ReconcileExitCode.Verification, error.ExitCode);
        Assert.Empty(store.Published);
    }

    [Fact]
    public async Task GivenGeneration41WhenDeployIsAskedFor42ThenItPublishes42()
    {
        var (manifest, key) = LoadDeployableManifest(ProdTarget);
        var store = new FakeStore { Current = CurrentArtifact(manifest, key, 41) };

        var (exit, _) = await RunAsync(Request(manifest, generation: 42), new FakeImages(), store, new FakeStatusWait());

        Assert.Equal(0, exit);
        Assert.Equal(42, store.Published[0].Generation);
    }

    [Fact]
    public async Task GivenADryRunWhenDeployRunsThenNoArtifactIsPublished()
    {
        var (manifest, _) = LoadDeployableManifest(ProdTarget);
        var store = new FakeStore();

        var (exit, output) = await RunAsync(Request(manifest, dryRun: true), new FakeImages(), store, new FakeStatusWait());

        Assert.Equal(0, exit);
        Assert.Empty(store.Published);
        Assert.Empty(store.PushedTags);
        Assert.Contains("\"dry_run\": true", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GivenADryRunWithNoBuildWhenDeployRunsThenImagesAreNotBuilt()
    {
        var (manifest, _) = LoadDeployableManifest(ProdTarget);
        var images = new FakeImages();

        await RunAsync(Request(manifest, dryRun: true, noBuild: true), images, new FakeStore(), new FakeStatusWait());

        Assert.False(images.EnsureCalled);
        Assert.Equal(2, images.Pushed.Count);
    }

    [Fact]
    public async Task GivenPublishWhenDeployRunsThenTheGenerationTagIsPushedBeforeDesired()
    {
        var (manifest, _) = LoadDeployableManifest(ProdTarget);
        var store = new FakeStore();

        await RunAsync(Request(manifest), new FakeImages(), store, new FakeStatusWait());

        Assert.Equal(["g1", "desired"], store.PushedTags);
    }

    [Fact]
    public async Task GivenARecheckMismatchWhenDeployRunsThenItFailsWithExitFive()
    {
        var (manifest, _) = LoadDeployableManifest(ProdTarget);
        var store = new FakeStore { RecheckResult = "sha256:" + new string('b', 64) };

        var error = await Assert.ThrowsAsync<ReconcileException>(
            () => RunAsync(Request(manifest), new FakeImages(), store, new FakeStatusWait()));

        Assert.Equal(ReconcileExitCode.Verification, error.ExitCode);
        Assert.Equal("generation_conflict", error.Code);
    }

    [Fact]
    public async Task GivenAStatusWaitTimeoutWhenDeployRunsThenItFailsWithExitThree()
    {
        var (manifest, _) = LoadDeployableManifest(ProdTarget);

        var error = await Assert.ThrowsAsync<ReconcileException>(
            () => RunAsync(Request(manifest), new FakeImages(), new FakeStore(), new TimingOutStatusWait()));

        Assert.Equal(ReconcileExitCode.Runtime, error.ExitCode);
    }

    [Fact]
    public async Task GivenTargetsWithoutStatusKeysWhenDeployWaitsThenItFailsWithExitFive()
    {
        var noKeys = """
            [cloud.targets.prod]
            provider = "aws"
            region = "us-east-1"
            arch = "amd64"
            selector = { stack = "prod" }
            """;
        var (manifest, _) = LoadDeployableManifest(noKeys);
        var wait = new FakeStatusWait();

        var error = await Assert.ThrowsAsync<ReconcileException>(
            () => RunAsync(Request(manifest), new FakeImages(), new FakeStore(), wait));

        Assert.Equal(ReconcileExitCode.Verification, error.ExitCode);
        Assert.Contains("status_keys", error.Message, StringComparison.Ordinal);
        Assert.Null(wait.WaitedGeneration);
    }

    [Fact]
    public async Task GivenNoWaitWhenDeployRunsThenTheStatusIsNeverAwaited()
    {
        var (manifest, _) = LoadDeployableManifest(ProdTarget);
        var wait = new FakeStatusWait();

        var (exit, _) = await RunAsync(Request(manifest, noWait: true), new FakeImages(), new FakeStore(), wait);

        Assert.Equal(0, exit);
        Assert.Null(wait.WaitedGeneration);
    }

    [Fact]
    public async Task GivenUnmatchedPortsAndIngressWhenDeployRunsThenBothWarningsAreEmitted()
    {
        var mismatched = $$"""
            [cloud.targets.prod]
            provider = "aws"
            region = "us-east-1"
            arch = "amd64"
            selector = { stack = "prod" }
            ingress = [
              { protocol = "tcp", port = 9999, source = ["10.0.0.0/8"] }
            ]

            [cloud.targets.prod.status_keys]
            "{{KeyId.Derive(StatusPublicKey)}}" = "{{StatusKeyBase64}}"
            """;
        var (manifest, _) = LoadDeployableManifest(mismatched);

        var (_, output) = await RunAsync(Request(manifest), new FakeImages(), new FakeStore(), new FakeStatusWait());

        using var document = JsonDocument.Parse(output);
        var warnings = document.RootElement.GetProperty("warnings");
        Assert.Equal(2, warnings.GetArrayLength());
        Assert.Contains(warnings.EnumerateArray(), warning =>
            warning.GetString()!.Contains("publishes host port 8080", StringComparison.Ordinal));
        Assert.Contains(warnings.EnumerateArray(), warning =>
            warning.GetString()!.Contains("ingress rule tcp/9999", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GivenAnUnknownTargetWhenDeployRunsThenItFailsWithAUsageError()
    {
        var (manifest, _) = LoadDeployableManifest(ProdTarget);

        var error = await Assert.ThrowsAsync<UsageException>(
            () => RunAsync(Request(manifest, targetName: "nope"), new FakeImages(), new FakeStore(), new FakeStatusWait()));

        Assert.Contains("unknown target 'nope'", error.Message, StringComparison.Ordinal);
        Assert.Contains("prod", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GivenAMissingSigningKeyFileWhenDeployRunsThenItFailsWithAUsageError()
    {
        var (manifest, _) = LoadDeployableManifest(ProdTarget);

        var error = await Assert.ThrowsAsync<UsageException>(
            () => RunAsync(
                Request(manifest, signingKeyPath: "/nonexistent/narwhal-key.pem"),
                new FakeImages(),
                new FakeStore(),
                new FakeStatusWait()));

        Assert.Contains("signing key", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GivenATargetArchTheManifestDoesNotBuildWhenDeployRunsThenItFailsWithAUsageError()
    {
        var armOnly = ProdTarget.Replace("amd64", "arm64");
        var (manifest, _) = LoadDeployableManifest(armOnly, systems: "[\"x86_64-linux\"]");

        var error = await Assert.ThrowsAsync<UsageException>(
            () => RunAsync(Request(manifest), new FakeImages(), new FakeStore(), new FakeStatusWait()));

        Assert.Contains("aarch64-linux", error.Message, StringComparison.Ordinal);
        Assert.Contains("configured systems: x86_64-linux", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GivenAPrebuiltServiceWhenDeployRunsThenItFailsWithAUsageError()
    {
        var (manifest, _) = LoadDeployableManifest(ProdTarget);
        var withPrebuilt = Load($$"""
            name = "acme"

            [build]
            systems = ["x86_64-linux", "aarch64-linux"]

            [[service]]
            name = "api"
            ports = ["8080:80"]

            [[service]]
            name = "sidecar"
            prebuilt = true
            image = "docker.io/library/nginx"
            tag = "1"

            [cloud]
            image_registry = "registry.example.com"
            signing_key = "__KEY__"
            default_target = "prod"

            {{ProdTarget}}
            """, manifest.Cloud.SigningKey!);

        var error = await Assert.ThrowsAsync<UsageException>(
            () => RunAsync(Request(withPrebuilt), new FakeImages(), new FakeStore(), new FakeStatusWait()));

        Assert.Contains("prebuilt", error.Message, StringComparison.Ordinal);
        Assert.Contains("sidecar", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GivenAnUnverifiableStatusWhenDeployWaitsThenItFailsWithExitFive()
    {
        var (manifest, _) = LoadDeployableManifest(ProdTarget);
        var store = new FakeStore();

        var error = await Assert.ThrowsAsync<ReconcileException>(
            () => RunAsync(
                Request(manifest),
                new FakeImages(),
                store,
                new UnverifiableStatusWait(new CloudArtifactException(CloudArtifactErrorCodes.SignatureInvalid, "no status signature verified"))));

        Assert.Equal(ReconcileExitCode.Verification, error.ExitCode);
        Assert.Equal("status_verification_failed", error.Code);
        Assert.Single(store.Published);
    }

    [Fact]
    public async Task GivenAConflictingGenerationTagWhenDeployRunsThenNothingIsPublished()
    {
        var (manifest, key) = LoadDeployableManifest(ProdTarget);
        var store = new FakeStore { GenerationTagArtifact = CurrentArtifact(manifest, key, 42) };

        var error = await Assert.ThrowsAsync<ReconcileException>(
            () => RunAsync(Request(manifest, generation: 42), new FakeImages(), store, new FakeStatusWait()));

        Assert.Equal(ReconcileExitCode.Verification, error.ExitCode);
        Assert.Equal("generation_conflict", error.Code);
        Assert.Empty(store.Published);
        Assert.Empty(store.PushedTags);
    }

    [Fact]
    public async Task GivenAGenerationTagMismatchAfterPublishWhenDeployRunsThenItFailsWithExitFive()
    {
        var (manifest, _) = LoadDeployableManifest(ProdTarget);
        var store = new FakeStore { GenerationTagDigestOverride = "sha256:" + new string('c', 64) };

        var error = await Assert.ThrowsAsync<ReconcileException>(
            () => RunAsync(Request(manifest), new FakeImages(), store, new FakeStatusWait()));

        Assert.Equal(ReconcileExitCode.Verification, error.ExitCode);
        Assert.Equal("generation_conflict", error.Code);
        Assert.Single(store.Published);
    }

    [Fact]
    public async Task GivenADottedRegionWhenDeployRunsThenItFailsWithAUsageErrorBeforeAnyWork()
    {
        var (manifest, _) = LoadDeployableManifest(ProdTarget.Replace("us-east-1", "us.east.1"));
        var images = new FakeImages();
        var store = new FakeStore();

        var error = await Assert.ThrowsAsync<UsageException>(
            () => RunAsync(Request(manifest), images, store, new FakeStatusWait()));

        Assert.Contains("[cloud]", error.Message, StringComparison.Ordinal);
        Assert.Contains("target id", error.Message, StringComparison.Ordinal);
        Assert.False(images.EnsureCalled);
        Assert.Empty(images.Pushed);
        Assert.Empty(store.Published);
    }

    [Fact]
    public async Task GivenAnUnderscorePrefixedProjectNameWhenDeployRunsThenItFailsWithAUsageError()
    {
        var (manifest, _) = LoadDeployableManifest(ProdTarget);
        var web = new Manifest
        {
            Name = "_web",
            Directory = manifest.Directory,
            Path = manifest.Path,
            Flake = manifest.Flake,
            Build = manifest.Build,
            Deploy = manifest.Deploy,
            Cloud = manifest.Cloud,
            Services = manifest.Services,
            RawText = manifest.RawText,
        };
        var images = new FakeImages();
        var store = new FakeStore();

        var error = await Assert.ThrowsAsync<UsageException>(
            () => RunAsync(Request(web), images, store, new FakeStatusWait()));

        Assert.Contains("[cloud]", error.Message, StringComparison.Ordinal);
        Assert.Contains("_web", error.Message, StringComparison.Ordinal);
        Assert.Empty(images.Pushed);
        Assert.Empty(store.Published);
    }

    [Fact]
    public async Task GivenAnUppercaseResolvedRepositoryWhenDeployRunsThenItFailsWithAUsageError()
    {
        var (manifest, _) = LoadDeployableManifest(ProdTarget);
        var store = new FakeStore();

        var error = await Assert.ThrowsAsync<UsageException>(
            () => RunAsync(Request(manifest), new InvalidRepositoryImages(), store, new FakeStatusWait()));

        Assert.Contains("invalid repository", error.Message, StringComparison.Ordinal);
        Assert.Empty(store.Published);
    }

    [Fact]
    public async Task GivenAMalformedServiceImageWhenDeployRunsThenItFailsWithAUsageError()
    {
        var (manifest, _) = LoadDeployableManifest(ProdTarget);
        var withBadImage = Load($$"""
            name = "acme"

            [build]
            systems = ["x86_64-linux", "aarch64-linux"]

            [[service]]
            name = "api"
            image = "Shop/api"

            [cloud]
            image_registry = "registry.example.com"
            signing_key = "__KEY__"
            default_target = "prod"

            {{ProdTarget}}
            """, manifest.Cloud.SigningKey!);

        var error = await Assert.ThrowsAsync<UsageException>(
            () => RunAsync(Request(withBadImage), new FakeImages(), new FakeStore(), new FakeStatusWait()));

        Assert.Contains("image reference", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GivenADuplicateDigestAcrossRepositoriesWhenDeployRunsThenItFailsWithAUsageError()
    {
        var (manifest, _) = LoadDeployableManifest(ProdTarget);
        var store = new FakeStore();

        var error = await Assert.ThrowsAsync<UsageException>(
            () => RunAsync(Request(manifest), new FixedDigestImages(DigestFor("api")), store, new FakeStatusWait()));

        Assert.Contains("multiple repositories", error.Message, StringComparison.Ordinal);
        Assert.Empty(store.Published);
    }

    [Fact]
    public async Task GivenAnUpperRegistryInImageRegistryWhenDeployRunsThenItFailsWithAUsageError()
    {
        var (manifest, _) = LoadDeployableManifest(ProdTarget);
        var uppercaseRegistry = $$"""
            name = "acme"

            [build]
            systems = ["x86_64-linux", "aarch64-linux"]

            [[service]]
            name = "api"

            [cloud]
            image_registry = "Registry.Example.com"
            signing_key = "__KEY__"
            default_target = "prod"

            {{ProdTarget}}
            """;
        var upper = Load(uppercaseRegistry, manifest.Cloud.SigningKey!);
        var images = new FakeImages();
        var store = new FakeStore();

        var error = await Assert.ThrowsAsync<UsageException>(
            () => RunAsync(Request(upper), images, store, new FakeStatusWait()));

        Assert.Contains("must be lowercase", error.Message, StringComparison.Ordinal);
        Assert.Empty(images.Pushed);
        Assert.Empty(store.Published);
    }
}

public class DeployCommandLineTests
{
    [Fact]
    public void DeployParsesItsTargetAndCloudOptions()
    {
        var options = CommandLine.Parse([
            "deploy", "api", "--target", "prod", "--dry-run", "--generation", "7", "--no-wait", "--no-build"]);

        Assert.Equal("deploy", options.Command);
        Assert.Equal("prod", options.Value("target"));
        Assert.True(options.Flag("dry-run"));
        Assert.Equal(7, options.IntValue("generation"));
        Assert.True(options.Flag("no-wait"));
        Assert.True(options.Flag("no-build"));
        Assert.Equal(["api"], options.Positionals);
    }

    [Fact]
    public void DeployWithoutTargetResolvesToTheDeploySpec()
    {
        var options = CommandLine.Parse(["deploy"]);

        Assert.Equal("deploy", options.Command);
        var spec = Assert.IsType<CommandSpec>(CommandLine.Find(options.Command)!);
        Assert.Equal("deploy", spec.Name);
        Assert.Contains("--target", spec.Usage, StringComparison.Ordinal);
    }

    [Fact]
    public void UpRejectsTarget()
    {
        var error = Assert.Throws<UsageException>(() => CommandLine.Parse(["up", "--target", "prod"]));

        Assert.Contains("unknown option '--target'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void KeysGenerateParsesItsOptions()
    {
        var options = CommandLine.Parse(["keys", "generate", "--out", "/tmp/key.pem"]);

        Assert.Equal(["generate"], options.Positionals);
        Assert.Equal("/tmp/key.pem", options.Value("out"));
    }

    [Fact]
    public void TargetsParsesTheJsonFlagOnly()
    {
        var options = CommandLine.Parse(["targets", "--json"]);
        Assert.True(options.Json);
    }
}

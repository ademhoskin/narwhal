using System.Globalization;
using System.Text.Json;
using Narwhal.Cli;
using Narwhal.Cloud;
using Narwhal.Commands;
using Narwhal.Config;
using Narwhal.Reconcile;
using Xunit;
using ServiceSpec = Narwhal.Cloud.ServiceSpec;

namespace Narwhal.Tests;

public class RollbackCommandTests
{
    private static readonly byte[] StatusPublicKey =
        Convert.FromHexString("a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90");

    private static readonly string StatusKeyBase64 = Convert.ToBase64String(StatusPublicKey);

    private static readonly DateTimeOffset FixedNow =
        DateTimeOffset.Parse("2026-06-01T12:00:00Z", CultureInfo.InvariantCulture);

    private static string DigestFor(string name) =>
        "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(name)));

    private sealed class FakeStore : IDesiredArtifactStore
    {
        public Dictionary<string, FetchedDesiredArtifact> Artifacts = [];
        public List<string> PushedTags = [];
        public List<(long Generation, byte[] Payload, byte[] Signature, byte[] Manifest)> Published = [];
        public string? RecheckResult;
        public string? GenerationTagDigestOverride;

        public Task<FetchedDesiredArtifact?> TryReadAsync(string reference, CancellationToken cancellationToken) =>
            Task.FromResult(Artifacts.GetValueOrDefault(reference));

        public Task<string> PushAsync(long generation, byte[] payload, byte[] signature, byte[] manifestBytes, CancellationToken cancellationToken)
        {
            Published.Add((generation, payload, signature, manifestBytes));
            PushedTags.Add($"g{generation}");
            PushedTags.Add("desired");
            return Task.FromResult(CloudEncoding.Sha256Digest(manifestBytes));
        }

        public Task<string?> RecheckAsync(string expectedDigest, long generation, CancellationToken cancellationToken)
        {
            if (GenerationTagDigestOverride is not null &&
                !string.Equals(GenerationTagDigestOverride, expectedDigest, StringComparison.Ordinal))
                throw new ReconcileException(
                    "generation_conflict",
                    $"the g{generation} tag resolves to {GenerationTagDigestOverride} instead of the published {expectedDigest}",
                    ReconcileExitCode.Verification);
            return Task.FromResult<string?>(RecheckResult ?? expectedDigest);
        }
    }

    private sealed class FakeStatus : IStatusRead
    {
        public VerifiedStatus? Latest;

        public Task<VerifiedStatus?> TryReadLatestAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Latest);
    }

    private sealed class BrokenStatus(CloudArtifactException error) : IStatusRead
    {
        public Task<VerifiedStatus?> TryReadLatestAsync(CancellationToken cancellationToken) => throw error;
    }

    private sealed class FakeStatusWait : IStatusWait
    {
        public long? WaitedGeneration;

        public Task WaitAsync(long generation, TimeSpan timeout, CancellationToken cancellationToken)
        {
            WaitedGeneration = generation;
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

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static (Manifest Manifest, OperatorSigningKey Key) LoadRollbackableManifest()
    {
        var keyDirectory = Path.Combine(Path.GetTempPath(), "narwhal-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(keyDirectory);
        var keyPath = Path.Combine(keyDirectory, "prod.pem");
        var key = OperatorSigningKey.Generate();
        key.Save(keyPath);

        var directory = Path.Combine(Path.GetTempPath(), "narwhal-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "narwhal.toml");
        File.WriteAllText(path, $$"""
            name = "acme"

            [build]
            systems = ["x86_64-linux", "aarch64-linux"]

            [[service]]
            name = "api"
            ports = ["8080:80"]

            [[service]]
            name = "worker"

            [cloud]
            image_registry = "registry.example.com"
            signing_key = "{{keyPath}}"
            default_target = "prod"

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
            """);
        return (ManifestLoader.Load(path), key);
    }

    private static FetchedDesiredArtifact Artifact(OperatorSigningKey key, long generation)
    {
        var document = new DesiredDocument
        {
            Schema = DesiredDocument.SchemaName,
            Version = DesiredDocument.SchemaVersion,
            Project = "acme",
            Generation = generation,
            Created = "2026-01-01T00:00:00Z",
            Previous = generation > 1
                ? new PreviousArtifact
                {
                    Generation = generation - 1,
                    Digest = DigestFor($"payload-{generation - 1}"),
                    ManifestDigest = DigestFor($"manifest-{generation - 1}"),
                }
                : null,
            Target = new TargetSpec
            {
                Provider = "aws",
                Region = "us-east-1",
                Arch = "amd64",
                Selector = new Dictionary<string, string>(StringComparer.Ordinal) { ["stack"] = "prod" },
                Ingress = [new IngressRule { Protocol = "tcp", Port = 8080, Source = ["203.0.113.0/24"] }],
            },
            Trust = null,
            Images = new Dictionary<string, ImageSpec>(StringComparer.Ordinal)
            {
                [DigestFor("api")] = new() { Repository = "registry.example.com/acme/api", Platform = "linux/amd64", Size = 2048 },
                [DigestFor("worker")] = new() { Repository = "registry.example.com/acme/worker", Platform = "linux/amd64", Size = 1024 },
            },
            Services = new Dictionary<string, ServiceSpec>(StringComparer.Ordinal)
            {
                ["api"] = new() { Image = DigestFor("api"), Ports = ["8080:80"], Volumes = [], DependsOn = [] },
                ["worker"] = new() { Image = DigestFor("worker"), Ports = [], Volumes = [], DependsOn = [] },
            },
            Deploy = new DeploySpec { WaitSeconds = 30 },
            Agent = null,
        };
        var payload = DesiredDocumentWriter.Write(document);
        var digest = CloudEncoding.Sha256Digest(payload);
        var signature = SignatureEnvelopeWriter.WriteSingle(digest, key.SignDesiredPayload(payload));
        var manifestBytes = DesiredArtifactManifest.Write(new DesiredArtifactManifest.Input(
            "acme",
            "aws-us-east-1-amd64-prod",
            generation,
            "2026-01-01T00:00:00Z",
            payload,
            signature));
        var verified = new VerifiedDesiredArtifact
        {
            Document = document,
            PayloadDigest = digest,
            Generation = GenerationDecision.Accept,
            VerifyingKeyIds = [key.KeyId],
            Previous = document.Previous,
        };
        return new FetchedDesiredArtifact(verified, CloudEncoding.Sha256Digest(manifestBytes), payload, signature);
    }

    private static VerifiedStatus Status(long activeGeneration)
    {
        var document = new ReconcileStatusDocument
        {
            Project = "acme",
            Target = new StatusTarget
            {
                Provider = "aws",
                Region = "us-east-1",
                Arch = "amd64",
                Selector = new Dictionary<string, string>(StringComparer.Ordinal) { ["stack"] = "prod" },
            },
            Phase = ReconcilePhases.Idle,
            Active = new StatusActive { Generation = activeGeneration, PayloadDigest = DigestFor($"payload-{activeGeneration}") },
        };
        return new VerifiedStatus
        {
            Document = document,
            Payload = [],
            Signature = [],
            ManifestDigest = DigestFor($"status-{activeGeneration}"),
            VerifyingKeyIds = ["status-key"],
        };
    }

    private static RollbackRequest Request(
        Manifest manifest,
        int? toGeneration = null,
        bool dryRun = false,
        bool noWait = false,
        string? targetName = null) => new()
        {
            Manifest = manifest,
            TargetName = targetName ?? manifest.Cloud.DefaultTarget!,
            SigningKeyPath = manifest.Cloud.SigningKey!,
            ToGeneration = toGeneration,
            DryRun = dryRun,
            NoWait = noWait,
            WaitSeconds = 7,
        };

    private static async Task<(int Exit, string Output)> RunAsync(
        RollbackRequest request,
        FakeStore store,
        IStatusRead status,
        IStatusWait wait,
        TimeProvider? time = null)
    {
        var output = new StringWriter();
        var reporter = new Reporter(json: true, verbose: false, color: false, stdout: output, stderr: TextWriter.Null);
        var exit = await RollbackCommand.RunCoreAsync(
            request, new RollbackDeps(store, status, wait), reporter, time ?? new FixedTime(FixedNow));
        return (exit, output.ToString());
    }

    private static DesiredDocument ParseDesired(byte[] payload)
    {
        using var document = JsonDocument.Parse(payload);
        return DesiredSchema.Validate(document.RootElement);
    }

    [Fact]
    public async Task GivenDesiredGenerationFiveAndActiveGenerationSevenWhenRollbackRunsThenItRepublishesG7AsGeneration8()
    {
        var (manifest, key) = LoadRollbackableManifest();
        var store = new FakeStore();
        store.Artifacts["desired"] = Artifact(key, 5);
        store.Artifacts["g7"] = Artifact(key, 7);
        var status = new FakeStatus { Latest = Status(7) };

        var (exit, _) = await RunAsync(Request(manifest), store, status, new FakeStatusWait());

        Assert.Equal(0, exit);
        var published = Assert.Single(store.Published);
        Assert.Equal(8, published.Generation);
        Assert.Equal(["g8", "desired"], store.PushedTags);
        var document = ParseDesired(published.Payload);
        Assert.Equal(7, document.Previous!.Generation);
        Assert.Equal(store.Artifacts["g7"].Verified.PayloadDigest, document.Previous.Digest);
        Assert.Equal(store.Artifacts["g7"].ManifestDigest, document.Previous.ManifestDigest);
    }

    [Fact]
    public async Task GivenToGenerationThreeWhenRollbackRunsThenTheSourceIsG3()
    {
        var (manifest, key) = LoadRollbackableManifest();
        var store = new FakeStore();
        store.Artifacts["desired"] = Artifact(key, 5);
        store.Artifacts["g3"] = Artifact(key, 3);

        var (exit, _) = await RunAsync(Request(manifest, toGeneration: 3), store, new FakeStatus(), new FakeStatusWait());

        Assert.Equal(0, exit);
        var published = Assert.Single(store.Published);
        Assert.Equal(6, published.Generation);
        Assert.Equal(["g6", "desired"], store.PushedTags);
        var document = ParseDesired(published.Payload);
        Assert.Equal(3, document.Previous!.Generation);
        Assert.Equal(store.Artifacts["g3"].Verified.PayloadDigest, document.Previous.Digest);
    }

    [Fact]
    public async Task GivenNoActiveGenerationAndNoToGenerationWhenRollbackRunsThenItFailsWithExitFive()
    {
        var (manifest, key) = LoadRollbackableManifest();
        var store = new FakeStore();
        store.Artifacts["desired"] = Artifact(key, 5);

        var error = await Assert.ThrowsAsync<ReconcileException>(
            () => RunAsync(Request(manifest), store, new FakeStatus(), new FakeStatusWait()));

        Assert.Equal(ReconcileExitCode.Verification, error.ExitCode);
        Assert.Equal("no_active_generation", error.Code);
        Assert.Empty(store.Published);
        Assert.Empty(store.PushedTags);
    }

    [Fact]
    public async Task GivenAStatusActiveGenerationWithoutItsTagWhenRollbackRunsThenItFailsWithExitFive()
    {
        var (manifest, key) = LoadRollbackableManifest();
        var store = new FakeStore();
        store.Artifacts["desired"] = Artifact(key, 5);
        var status = new FakeStatus { Latest = Status(7) };

        var error = await Assert.ThrowsAsync<ReconcileException>(
            () => RunAsync(Request(manifest), store, status, new FakeStatusWait()));

        Assert.Equal(ReconcileExitCode.Verification, error.ExitCode);
        Assert.Equal("source_generation_missing", error.Code);
        Assert.Contains("g7", error.Message, StringComparison.Ordinal);
        Assert.Empty(store.Published);
    }

    [Fact]
    public async Task GivenTheDesiredArtifactAboveTheActiveStatusWhenRollbackRunsThenTheNewGenerationIsMaxPlusOne()
    {
        var (manifest, key) = LoadRollbackableManifest();
        var store = new FakeStore();
        store.Artifacts["desired"] = Artifact(key, 9);
        store.Artifacts["g4"] = Artifact(key, 4);
        var status = new FakeStatus { Latest = Status(4) };

        var (exit, _) = await RunAsync(Request(manifest), store, status, new FakeStatusWait());

        Assert.Equal(0, exit);
        Assert.Equal(10, store.Published[0].Generation);
        var document = ParseDesired(store.Published[0].Payload);
        Assert.Equal(4, document.Previous!.Generation);
    }

    [Fact]
    public async Task GivenARollbackWhenItPublishesThenOnlyGenerationCreatedAndPreviousChange()
    {
        var (manifest, key) = LoadRollbackableManifest();
        var store = new FakeStore();
        var source = Artifact(key, 5);
        store.Artifacts["desired"] = source;
        store.Artifacts["g5"] = source;

        var (_, output) = await RunAsync(Request(manifest), store, new FakeStatus { Latest = Status(5) }, new FakeStatusWait());

        var published = Assert.Single(store.Published);
        var sourceDocument = ParseDesired(source.Payload);
        var publishedDocument = ParseDesired(published.Payload);
        Assert.Equal(6, publishedDocument.Generation);
        Assert.Equal("2026-06-01T12:00:00Z", publishedDocument.Created);
        Assert.Equal(5, publishedDocument.Previous!.Generation);
        Assert.Equal(source.Verified.PayloadDigest, publishedDocument.Previous.Digest);
        Assert.Equal(source.ManifestDigest, publishedDocument.Previous.ManifestDigest);

        var expected = DesiredDocumentWriter.Write(new DesiredDocument
        {
            Schema = sourceDocument.Schema,
            Version = sourceDocument.Version,
            Project = sourceDocument.Project,
            Generation = 6,
            Created = "2026-06-01T12:00:00Z",
            Previous = new PreviousArtifact
            {
                Generation = 5,
                Digest = source.Verified.PayloadDigest,
                ManifestDigest = source.ManifestDigest,
            },
            Target = sourceDocument.Target,
            Trust = sourceDocument.Trust,
            Images = sourceDocument.Images,
            Services = sourceDocument.Services,
            Deploy = sourceDocument.Deploy,
            Agent = sourceDocument.Agent,
        });
        Assert.Equal(expected, published.Payload);
    }

    [Fact]
    public async Task GivenAPublishRaceWhenRollbackRunsThenItFailsWithExitFive()
    {
        var (manifest, key) = LoadRollbackableManifest();
        var store = new FakeStore { RecheckResult = "sha256:" + new string('b', 64) };
        store.Artifacts["desired"] = Artifact(key, 5);
        store.Artifacts["g7"] = Artifact(key, 7);

        var error = await Assert.ThrowsAsync<ReconcileException>(
            () => RunAsync(Request(manifest), store, new FakeStatus { Latest = Status(7) }, new FakeStatusWait()));

        Assert.Equal(ReconcileExitCode.Verification, error.ExitCode);
        Assert.Equal("generation_conflict", error.Code);
    }

    [Fact]
    public async Task GivenAStatusWaitTimeoutWhenRollbackRunsThenItFailsWithExitThree()
    {
        var (manifest, key) = LoadRollbackableManifest();
        var store = new FakeStore();
        store.Artifacts["desired"] = Artifact(key, 5);
        store.Artifacts["g7"] = Artifact(key, 7);

        var error = await Assert.ThrowsAsync<ReconcileException>(
            () => RunAsync(Request(manifest), store, new FakeStatus { Latest = Status(7) }, new TimingOutStatusWait()));

        Assert.Equal(ReconcileExitCode.Runtime, error.ExitCode);
    }

    [Fact]
    public async Task GivenATargetWithoutStatusKeysWhenRollbackWaitsThenItFailsWithExitFive()
    {
        var (manifest, _) = LoadRollbackableManifestWithoutStatusKeys();
        var store = new FakeStore();
        var artifact = Artifact(OperatorSigningKey.FromSeed(Convert.FromHexString(new string('7', 64))), 5);
        store.Artifacts["desired"] = artifact;
        store.Artifacts["g5"] = artifact;

        var error = await Assert.ThrowsAsync<ReconcileException>(
            () => RunAsync(Request(manifest, toGeneration: 5), store, new FakeStatus(), new FakeStatusWait()));

        Assert.Equal(ReconcileExitCode.Verification, error.ExitCode);
        Assert.Contains("status_keys", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GivenNoWaitWhenRollbackRunsThenTheStatusIsNeverAwaited()
    {
        var (manifest, key) = LoadRollbackableManifest();
        var store = new FakeStore();
        store.Artifacts["desired"] = Artifact(key, 5);
        store.Artifacts["g7"] = Artifact(key, 7);
        var wait = new FakeStatusWait();

        var (exit, _) = await RunAsync(
            Request(manifest, noWait: true), store, new FakeStatus { Latest = Status(7) }, wait);

        Assert.Equal(0, exit);
        Assert.Null(wait.WaitedGeneration);
        Assert.Single(store.Published);
    }

    [Fact]
    public async Task GivenADryRunWhenRollbackRunsThenNothingIsPublished()
    {
        var (manifest, key) = LoadRollbackableManifest();
        var store = new FakeStore();
        store.Artifacts["desired"] = Artifact(key, 5);
        store.Artifacts["g7"] = Artifact(key, 7);

        var (exit, output) = await RunAsync(
            Request(manifest, dryRun: true), store, new FakeStatus { Latest = Status(7) }, new FakeStatusWait());

        Assert.Equal(0, exit);
        Assert.Empty(store.Published);
        Assert.Empty(store.PushedTags);
        using var document = JsonDocument.Parse(output);
        Assert.True(document.RootElement.GetProperty("dry_run").GetBoolean());
        Assert.Equal(7, document.RootElement.GetProperty("source_generation").GetInt64());
        Assert.Equal(8, document.RootElement.GetProperty("generation").GetInt64());
        Assert.Equal(7, document.RootElement.GetProperty("previous").GetProperty("generation").GetInt64());
        Assert.Matches("^sha256:[0-9a-f]{64}$", document.RootElement.GetProperty("payload_digest").GetString()!);
        Assert.NotEqual(store.Artifacts["g7"].Verified.PayloadDigest, document.RootElement.GetProperty("payload_digest").GetString());
    }

    [Fact]
    public async Task GivenAnUnknownTargetWhenRollbackRunsThenItFailsWithAUsageError()
    {
        var (manifest, _) = LoadRollbackableManifest();

        var error = await Assert.ThrowsAsync<UsageException>(
            () => RunAsync(Request(manifest, targetName: "nope"), new FakeStore(), new FakeStatus(), new FakeStatusWait()));

        Assert.Contains("unknown target 'nope'", error.Message, StringComparison.Ordinal);
        Assert.Contains("prod", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GivenAnUnverifiableStatusWhenRollbackRunsThenItFailsWithExitFive()
    {
        var (manifest, key) = LoadRollbackableManifest();
        var store = new FakeStore();
        store.Artifacts["desired"] = Artifact(key, 5);
        store.Artifacts["g7"] = Artifact(key, 7);
        var status = new BrokenStatus(new CloudArtifactException(CloudArtifactErrorCodes.SignatureInvalid, "no status signature verified"));

        var error = await Assert.ThrowsAsync<ReconcileException>(
            () => RunAsync(Request(manifest), store, status, new FakeStatusWait()));

        Assert.Equal(ReconcileExitCode.Verification, error.ExitCode);
        Assert.Equal("status_verification_failed", error.Code);
        Assert.Empty(store.Published);
    }

    [Fact]
    public async Task GivenAnUnverifiableStatusWaitWhenRollbackRunsThenItFailsWithExitFive()
    {
        var (manifest, key) = LoadRollbackableManifest();
        var store = new FakeStore();
        store.Artifacts["desired"] = Artifact(key, 5);
        store.Artifacts["g7"] = Artifact(key, 7);

        var error = await Assert.ThrowsAsync<ReconcileException>(
            () => RunAsync(
                Request(manifest),
                store,
                new FakeStatus { Latest = Status(7) },
                new UnverifiableStatusWait(new CloudArtifactException(CloudArtifactErrorCodes.SignatureInvalid, "no status signature verified"))));

        Assert.Equal(ReconcileExitCode.Verification, error.ExitCode);
        Assert.Equal("status_verification_failed", error.Code);
        Assert.Single(store.Published);
    }

    [Fact]
    public async Task GivenAConflictingGenerationTagWhenRollbackRunsThenNothingIsPublished()
    {
        var (manifest, key) = LoadRollbackableManifest();
        var store = new FakeStore();
        store.Artifacts["desired"] = Artifact(key, 5);
        store.Artifacts["g7"] = Artifact(key, 7);
        store.Artifacts["g8"] = Artifact(key, 9);

        var error = await Assert.ThrowsAsync<ReconcileException>(
            () => RunAsync(Request(manifest), store, new FakeStatus { Latest = Status(7) }, new FakeStatusWait()));

        Assert.Equal(ReconcileExitCode.Verification, error.ExitCode);
        Assert.Equal("generation_conflict", error.Code);
        Assert.Empty(store.Published);
        Assert.Empty(store.PushedTags);
    }

    [Fact]
    public async Task GivenAGenerationTagMismatchAfterPublishWhenRollbackRunsThenItFailsWithExitFive()
    {
        var (manifest, key) = LoadRollbackableManifest();
        var store = new FakeStore { GenerationTagDigestOverride = "sha256:" + new string('c', 64) };
        store.Artifacts["desired"] = Artifact(key, 5);
        store.Artifacts["g7"] = Artifact(key, 7);

        var error = await Assert.ThrowsAsync<ReconcileException>(
            () => RunAsync(Request(manifest), store, new FakeStatus { Latest = Status(7) }, new FakeStatusWait()));

        Assert.Equal(ReconcileExitCode.Verification, error.ExitCode);
        Assert.Equal("generation_conflict", error.Code);
        Assert.Single(store.Published);
    }

    private static (Manifest Manifest, OperatorSigningKey Key) LoadRollbackableManifestWithoutStatusKeys()
    {
        var keyDirectory = Path.Combine(Path.GetTempPath(), "narwhal-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(keyDirectory);
        var keyPath = Path.Combine(keyDirectory, "prod.pem");
        var key = OperatorSigningKey.Generate();
        key.Save(keyPath);

        var directory = Path.Combine(Path.GetTempPath(), "narwhal-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "narwhal.toml");
        File.WriteAllText(path, $$"""
            name = "acme"

            [build]
            systems = ["x86_64-linux", "aarch64-linux"]

            [[service]]
            name = "api"
            ports = ["8080:80"]

            [cloud]
            image_registry = "registry.example.com"
            signing_key = "{{keyPath}}"
            default_target = "prod"

            [cloud.targets.prod]
            provider = "aws"
            region = "us-east-1"
            arch = "amd64"
            selector = { stack = "prod" }
            """);
        return (ManifestLoader.Load(path), key);
    }
}

using System.Globalization;
using System.Text;
using System.Text.Json;
using Narwhal.Cli;
using Narwhal.Cloud;
using Narwhal.Config;
using Narwhal.Reconcile;
using ServiceSpec = Narwhal.Config.ServiceSpec;

namespace Narwhal.Commands;

/// <summary>Builds and pushes images for the deploy target system.</summary>
public interface IDeployImages
{
    Task EnsureAsync(string system, IReadOnlyList<ServiceSpec> services, bool rebuild, CancellationToken cancellationToken);

    /// <summary>Pushes one service's image to an explicit destination, returning the registry-resolved reference.</summary>
    Task<ResolvedImage> PushAsync(ServiceSpec service, string destination, string system, CancellationToken cancellationToken);
}

/// <summary>The state-registry side of a deploy: the current desired artifact, publishing, and rechecking.</summary>
public interface IDesiredArtifactStore
{
    Task<FetchedDesiredArtifact?> TryReadAsync(string reference, CancellationToken cancellationToken);

    /// <summary>Publishes the payload, signature and manifest at <c>g&lt;generation&gt;</c> and then at <c>desired</c>; returns the manifest digest.</summary>
    Task<string> PushAsync(long generation, byte[] payload, byte[] signature, byte[] manifestBytes, CancellationToken cancellationToken);

    /// <summary>Re-reads the raw <c>desired</c> tag; returns its current digest, or null when it is absent.</summary>
    Task<string?> RecheckAsync(string expectedDigest, CancellationToken cancellationToken);
}

/// <summary>Waits for the target's signed status to reach a generation; a timeout is a runtime (exit 3) failure.</summary>
public interface IStatusWait
{
    Task WaitAsync(long generation, TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>The orchestrator inputs, separated from the CLI so tests can drive it with fakes.</summary>
public sealed record DeployRequest
{
    public required Manifest Manifest { get; init; }
    public required string TargetName { get; init; }
    public required IReadOnlyList<ServiceSpec> Services { get; init; }
    public required string SigningKeyPath { get; init; }
    public bool DryRun { get; init; }
    public bool NoBuild { get; init; }
    public bool Rebuild { get; init; }
    public bool NoWait { get; init; }
    public int? Generation { get; init; }
    public int? WaitSeconds { get; init; }
}

/// <summary>The registry implementations the deploy orchestrator is driven through.</summary>
public sealed record DeployDeps(IDeployImages Images, IDesiredArtifactStore Desired, IStatusWait StatusWait);

/// <summary>The cloud deploy path: build, push, sign, publish and wait.</summary>
public static class DeployCommand
{
    public static async Task<int> RunAsync(CommandContext ctx, CliOptions options, CancellationToken cancellationToken)
    {
        var cloud = ctx.Manifest.Cloud;
        var rebuild = options.Flag("build");
        var noBuild = options.Flag("no-build");
        if (rebuild && noBuild)
            throw new UsageException("--build and --no-build cannot be combined");

        if (cloud.SigningKey is null)
            throw new UsageException("cloud.signing_key is not configured in the manifest");
        if (cloud.ImageRegistry is null)
            throw new UsageException("cloud.image_registry is not configured in the manifest");

        var targetName = options.Value("target") ?? cloud.DefaultTarget
            ?? throw new UsageException("no deploy target: pass --target <name> or set cloud.default_target");
        var request = new DeployRequest
        {
            Manifest = ctx.Manifest,
            TargetName = targetName,
            Services = ctx.Select(options.Positionals),
            SigningKeyPath = cloud.SigningKey,
            DryRun = options.Flag("dry-run"),
            NoBuild = noBuild,
            Rebuild = rebuild,
            NoWait = options.Flag("no-wait"),
            Generation = options.IntValue("generation", 1),
            WaitSeconds = options.IntValue("wait", 0, 3600),
        };

        return await RunCoreAsync(
            request,
            ResolveDeps(ctx, options, targetName),
            ctx.Reporter,
            cancellationToken: cancellationToken);
    }

    /// <summary>The pure orchestrator: every registry or runtime dependency arrives through <paramref name="deps"/>.</summary>
    public static async Task<int> RunCoreAsync(
        DeployRequest request,
        DeployDeps deps,
        Reporter reporter,
        TimeProvider? time = null,
        CancellationToken cancellationToken = default)
    {
        time ??= TimeProvider.System;
        var manifest = request.Manifest;
        var cloud = manifest.Cloud;
        var name = request.TargetName;
        if (!cloud.Targets.TryGetValue(name, out var target))
            throw new UsageException(
                $"unknown target '{name}' (known: {string.Join(", ", cloud.Targets.Keys.OrderBy(key => key, StringComparer.Ordinal))})");
        if (cloud.ImageRegistry is null)
            throw new UsageException("cloud.image_registry is not configured in the manifest");
        if (!manifest.Build.Systems.Contains(SystemForArch(target.Target.Arch), StringComparer.Ordinal))
            throw new UsageException(
                $"target '{name}' needs arch '{target.Target.Arch}' ({SystemForArch(target.Target.Arch)}) but it is not in build.systems; configured systems: {string.Join(", ", manifest.Build.Systems)}");

        var key = LoadKey(request.SigningKeyPath);
        var targetId = DeployRepositories.TargetId(target.Target);
        var created = time.GetUtcNow();

        List<string> warnings;
        byte[] payload;
        long generation;
        string payloadDigest;
        IReadOnlyList<ResolvedImage> images;
        try
        {
            var system = SystemForArch(target.Target.Arch);
            if (request.NoBuild && request.Rebuild)
                throw new UsageException("--build and --no-build cannot be combined");

            foreach (var service in request.Services.Where(s => s.Prebuilt))
                throw new UsageException(
                    $"service '{service.Name}' is prebuilt; narwhal deploy v1 cannot push an image it did not build");

            var buildable = request.Services.Where(s => !s.Prebuilt).ToList();
            if (!request.NoBuild)
                await deps.Images.EnsureAsync(system, buildable, request.Rebuild, cancellationToken);

            var resolvedImages = new List<ResolvedImage>();
            foreach (var service in buildable)
            {
                var parsed = ImageReference.Parse(service.Reference(manifest));
                var destination = parsed.WithRegistry(cloud.ImageRegistry);
                resolvedImages.Add(await deps.Images.PushAsync(service, destination.FullRepository + ":" + parsed.Tag, system, cancellationToken));
            }
            images = resolvedImages;

            var current = await deps.Desired.TryReadAsync("desired", cancellationToken);
            var currentGeneration = current?.Verified.Document.Generation ?? 0;
            if (request.Generation is { } requested)
            {
                if (requested <= currentGeneration)
                    throw new ReconcileException(
                        "generation_conflict",
                        $"generation {requested} is not above the current generation {currentGeneration}",
                        ReconcileExitCode.Verification);
                generation = requested;
            }
            else
            {
                generation = currentGeneration + 1;
            }

            payload = DesiredPayloadBuilder.BuildCanonicalBytes(new DesiredPayload(
                manifest.Name,
                generation,
                created,
                current is null
                    ? null
                    : new PreviousArtifact
                    {
                        Generation = currentGeneration,
                        Digest = current.Verified.PayloadDigest,
                        ManifestDigest = current.ManifestDigest,
                    },
                target.Target,
                Trust: null,
                Images: images,
                Manifest: manifest,
                Agent: null));
            payloadDigest = CloudEncoding.Sha256Digest(payload);
            warnings = IngressWarnings(manifest, name, target);
        }
        catch (CloudArtifactException e)
        {
            throw new ReconcileException("artifact_verification_failed", e.Message, ReconcileExitCode.Verification);
        }

        reporter.Detail("boot-pinned trust is unchanged: the payload trust array is omitted in v1");

        if (request.DryRun)
        {
            await WriteResultAsync(reporter, request, name, targetId, generation, payloadDigest, key.KeyId, images, warnings, published: null);
            return 0;
        }

        var signature = SignatureEnvelopeWriter.WriteSingle(payloadDigest, key.SignDesiredPayload(payload));
        var manifestBytes = DesiredArtifactManifest.Write(new DesiredArtifactManifest.Input(
            manifest.Name,
            targetId,
            generation,
            created.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            payload,
            signature));

        string published;
        try
        {
            published = await deps.Desired.PushAsync(generation, payload, signature, manifestBytes, cancellationToken);
            var reread = await deps.Desired.RecheckAsync(published, cancellationToken);
            if (reread is null || !string.Equals(reread, published, StringComparison.Ordinal))
                throw new ReconcileException(
                    "generation_conflict",
                    $"the desired tag resolves to {reread ?? "<absent>"} instead of the published {published}; another deploy raced this one",
                    ReconcileExitCode.Verification);
        }
        catch (CloudArtifactException e)
        {
            throw new ReconcileException("artifact_verification_failed", e.Message, ReconcileExitCode.Verification);
        }

        if (!request.NoWait)
        {
            if (target.StatusKeys.IsEmpty)
                throw new ReconcileException(
                    "status_keys_missing",
                    $"target '{name}' has no configured status_keys; an unverifiable status cannot be awaited (pass --no-wait)",
                    ReconcileExitCode.Verification);

            var timeout = TimeSpan.FromSeconds(request.WaitSeconds ?? manifest.Deploy.WaitSeconds);
            await deps.StatusWait.WaitAsync(generation, timeout, cancellationToken);
        }

        await WriteResultAsync(reporter, request, name, targetId, generation, payloadDigest, key.KeyId, images, warnings, published);
        return 0;
    }

    /// <summary>Expands a leading <c>~/</c> to the user's home directory.</summary>
    internal static string ExpandHome(string path)
    {
        if (!path.StartsWith("~/", StringComparison.Ordinal))
            return path;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return home.Length == 0 ? path : Path.Combine(home, path[2..]);
    }

    private static string SystemForArch(string arch) => arch switch
    {
        "amd64" => "x86_64-linux",
        "arm64" => "aarch64-linux",
        _ => throw new UsageException($"target arch must be \"amd64\" or \"arm64\", found \"{arch}\""),
    };

    private static OperatorSigningKey LoadKey(string path)
    {
        var expanded = ExpandHome(path);
        try
        {
            return OperatorSigningKey.Load(expanded);
        }
        catch (CloudArtifactException e)
        {
            throw new UsageException($"cannot load the desired-state signing key: {e.Message}");
        }
    }

    private static List<string> IngressWarnings(Manifest manifest, string targetName, CloudTarget target)
    {
        var warnings = new List<string>();
        var hostPorts = new HashSet<int>();
        foreach (var service in manifest.Services)
        {
            foreach (var port in service.Ports)
            {
                var hostText = port.Contains(':', StringComparison.Ordinal) ? port[..port.IndexOf(':')] : port;
                if (!int.TryParse(hostText, CultureInfo.InvariantCulture, out var hostPort))
                    continue;
                hostPorts.Add(hostPort);
                if (target.Target.Ingress.All(rule => rule.Port != hostPort))
                    warnings.Add(
                        $"service '{service.Name}' publishes host port {hostPort} but target '{targetName}' has no matching ingress rule");
            }
        }

        foreach (var rule in target.Target.Ingress)
            if (!hostPorts.Contains(rule.Port))
                warnings.Add(
                    $"target '{targetName}' ingress rule {rule.Protocol}/{rule.Port} does not match a port any service publishes");

        return warnings;
    }

    private static async Task WriteResultAsync(
        Reporter reporter,
        DeployRequest request,
        string targetName,
        string targetId,
        long generation,
        string payloadDigest,
        string keyId,
        IReadOnlyList<ResolvedImage> images,
        IReadOnlyList<string> warnings,
        string? published)
    {
        if (reporter.Json)
        {
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                writer.WriteString("project", request.Manifest.Name);
                writer.WriteString("target", targetName);
                writer.WriteString("target_id", targetId);
                writer.WriteNumber("generation", generation);
                writer.WriteBoolean("dry_run", request.DryRun);
                writer.WriteString("payload_digest", payloadDigest);
                writer.WriteString("key_id", keyId);
                writer.WriteStartArray("images");
                foreach (var image in images)
                {
                    writer.WriteStartObject();
                    writer.WriteString("service", image.Service);
                    writer.WriteString("repository", image.Repository);
                    writer.WriteString("digest", image.Digest);
                    writer.WriteString("platform", image.Platform);
                    writer.WriteNumber("size", image.Size);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteStartArray("warnings");
                foreach (var warning in warnings)
                    writer.WriteStringValue(warning);
                writer.WriteEndArray();
                if (published is not null)
                    writer.WriteString("published", published);
                writer.WriteEndObject();
            }
            reporter.Data(Encoding.UTF8.GetString(buffer.ToArray()));
            return;
        }

        reporter.Step($"deploying {request.Manifest.Name} to {targetName} ({targetId})");
        reporter.Ok($"generation {generation} payload {payloadDigest[..19]} signed by {keyId}");
        foreach (var image in images)
            reporter.Ok($"{image.Service} -> {image.Repository} {image.Digest} ({image.Platform})");
        foreach (var warning in warnings)
            reporter.Warn(warning);
        if (published is not null)
            reporter.Ok($"published generation {generation} as {published}");
    }

    private static DeployDeps ResolveDeps(CommandContext ctx, CliOptions options, string targetName)
    {
        var cloud = ctx.Manifest.Cloud;
        var imageRegistry = cloud.ImageRegistry!;
        var stateRegistry = cloud.StateRegistry ?? imageRegistry;
        var stateAuth = OperatorRegistryAuth.State();
        var imageAuth = OperatorRegistryAuth.Image(
            stateAuth,
            string.Equals(imageRegistry, stateRegistry, StringComparison.Ordinal));

        return new DeployDeps(
            new CommandImages(ctx, imageAuth, options.Verbose),
            new RegistryDesiredArtifactStore(ctx, stateRegistry, stateAuth, targetName, options.Verbose),
            new RegistryStatusWait(ctx, stateRegistry, stateAuth, targetName, options.Verbose));
    }

    private sealed class CommandImages(CommandContext ctx, RegistryAuthConfig imageAuth, bool verbose) : IDeployImages
    {
        public async Task EnsureAsync(string system, IReadOnlyList<ServiceSpec> services, bool rebuild, CancellationToken cancellationToken)
        {
            if (services.Count == 0)
                return;

            var args = new List<string> { "build" };
            args.AddRange(services.Select(service => service.Name));
            args.Add("--system");
            args.Add(system);
            if (rebuild)
                args.Add("--rebuild");

            await BuildCommands.BuildAsync(ctx, CommandLine.Parse([.. args]), cancellationToken);
        }

        public async Task<ResolvedImage> PushAsync(
            ServiceSpec service,
            string destination,
            string system,
            CancellationToken cancellationToken)
        {
            await BuildCommands.PushServiceAsync(ctx, service, system, destination, cancellationToken);

            var parsed = ImageReference.Parse(destination);
            using var client = new OciRegistryClient(parsed.Registry, imageAuth, ctx.Reporter, verbose);
            var resolved = await RegistryImageResolver.ResolveAsync(client, parsed.Repository, parsed.Tag, cancellationToken);
            return new ResolvedImage(
                service.Name,
                parsed.FullRepository,
                resolved.Digest,
                NixPlatform.ToOciPlatform(system),
                resolved.Size);
        }
    }

    private sealed class RegistryDesiredArtifactStore(
        CommandContext ctx,
        string stateRegistry,
        RegistryAuthConfig auth,
        string targetName,
        bool verbose) : IDesiredArtifactStore
    {
        private readonly CloudTarget _target = ctx.Manifest.Cloud.Targets[targetName];

        public Task<FetchedDesiredArtifact?> TryReadAsync(string reference, CancellationToken cancellationToken)
        {
            var key = OperatorSigningKey.Load(DeployCommand.ExpandHome(ctx.Manifest.Cloud.SigningKey!));
            var trust = TrustSet.FromKeys([new TrustedKey { KeyId = key.KeyId, PublicKey = key.PublicKey }]);
            using var client = new OciRegistryClient(stateRegistry, auth, ctx.Reporter, verbose);
            var reader = new DesiredArtifactReader(
                client,
                DeployRepositories.DesiredRepository(ctx.Manifest.Name, _target.Target),
                trust,
                DeployRepositories.Expectation(ctx.Manifest.Name, _target.Target));
            return reader.TryReadAsync(reference, new GenerationState { HighestGeneration = 0 }, cancellationToken);
        }

        public async Task<string> PushAsync(
            long generation,
            byte[] payload,
            byte[] signature,
            byte[] manifestBytes,
            CancellationToken cancellationToken)
        {
            var repository = DeployRepositories.DesiredRepository(ctx.Manifest.Name, _target.Target);
            using var client = new OciRegistryClient(stateRegistry, auth, ctx.Reporter, verbose);
            await client.PushBlobAsync(repository, payload, cancellationToken);
            await client.PushBlobAsync(repository, signature, cancellationToken);
            await client.PushBlobAsync(repository, "{}"u8.ToArray(), cancellationToken);
            var result = await client.PushManifestAsync(
                repository, $"g{generation}", manifestBytes, DesiredArtifactManifest.ManifestMediaType, cancellationToken);
            await client.PushManifestAsync(
                repository, "desired", manifestBytes, DesiredArtifactManifest.ManifestMediaType, cancellationToken);
            return result.Digest;
        }

        public async Task<string?> RecheckAsync(string expectedDigest, CancellationToken cancellationToken)
        {
            using var client = new OciRegistryClient(stateRegistry, auth, ctx.Reporter, verbose);
            try
            {
                var raw = await client.FetchRawManifestAsync(
                    DeployRepositories.DesiredRepository(ctx.Manifest.Name, _target.Target), "desired", cancellationToken);
                return raw.Digest;
            }
            catch (RegistryException e) when (e.StatusCode == 404)
            {
                return null;
            }
        }

    }

    private sealed class RegistryStatusWait(
        CommandContext ctx,
        string stateRegistry,
        RegistryAuthConfig auth,
        string targetName,
        bool verbose) : IStatusWait
    {
        public async Task WaitAsync(long generation, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var target = ctx.Manifest.Cloud.Targets[targetName];

            IStatusRegistry registry = new OciRegistryClient(stateRegistry, auth, ctx.Reporter, verbose);
            var reader = new StatusReader(
                DeployRepositories.StatusRepositoryPath(ctx.Manifest.Name, target.Target),
                registry,
                target.StatusKeys,
                DeployRepositories.Expectation(ctx.Manifest.Name, target.Target),
                TimeProvider.System);
            IStatusChannel channel = new ReaderStatusChannel(reader);

            var outcome = await StatusWaiter.RunAsync(
                channel,
                generation,
                timeout,
                TimeSpan.FromSeconds(5),
                (delay, token) => Task.Delay(delay, token),
                ctx.Reporter,
                cancellationToken);
            if (outcome.Reached)
                return;

            throw new ReconcileException(
                "status_wait_timeout",
                $"timed out after {timeout.TotalSeconds:0}s waiting for active generation {generation}"
                    + (outcome.LastError is null ? "" : $"; last error: {outcome.LastError}"),
                ReconcileExitCode.Runtime);
        }
    }

    private sealed class ReaderStatusChannel(StatusReader reader) : IStatusChannel
    {
        public Task<VerifiedStatus?> TryReadLatestAsync(CancellationToken cancellationToken) =>
            reader.TryReadLatestAsync(cancellationToken);

        public Task<VerifiedStatus> FetchLatestAsync(CancellationToken cancellationToken) =>
            reader.ReadLatestAsync(cancellationToken);

        public Task<StatusPublishResult> PublishAsync(ReconcileStatusDocument status, CancellationToken cancellationToken) =>
            throw new NotSupportedException("the deploy wait never publishes status");
    }
}

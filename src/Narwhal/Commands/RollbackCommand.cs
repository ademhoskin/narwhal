using System.Globalization;
using System.Text;
using System.Text.Json;
using Narwhal.Cli;
using Narwhal.Cloud;
using Narwhal.Config;
using Narwhal.Reconcile;

namespace Narwhal.Commands;

/// <summary>The rollback orchestrator inputs, separated from the CLI so tests can drive it with fakes.</summary>
public sealed record RollbackRequest
{
    public required Manifest Manifest { get; init; }
    public required string TargetName { get; init; }
    public required string SigningKeyPath { get; init; }
    public int? ToGeneration { get; init; }
    public bool DryRun { get; init; }
    public bool NoWait { get; init; }
    public int? WaitSeconds { get; init; }
}

/// <summary>The registry implementations the rollback orchestrator is driven through.</summary>
public sealed record RollbackDeps(IDesiredArtifactStore Desired, IStatusRead Status, IStatusWait StatusWait);

/// <summary>The cloud rollback path: republish a previous generation's desired state as a new generation.</summary>
public static class RollbackCommand
{
    public static async Task<int> RunAsync(CommandContext ctx, CliOptions options, CancellationToken cancellationToken)
    {
        var cloud = ctx.Manifest.Cloud;
        if (cloud.SigningKey is null)
            throw new UsageException("cloud.signing_key is not configured in the manifest");
        if (cloud.ImageRegistry is null && cloud.StateRegistry is null)
            throw new UsageException("cloud.state_registry or cloud.image_registry is not configured in the manifest");

        var targetName = options.Value("target") ?? cloud.DefaultTarget
            ?? throw new UsageException("no rollback target: pass --target <name> or set cloud.default_target");
        var request = new RollbackRequest
        {
            Manifest = ctx.Manifest,
            TargetName = targetName,
            SigningKeyPath = cloud.SigningKey,
            ToGeneration = options.IntValue("to-generation", 1),
            DryRun = options.Flag("dry-run"),
            NoWait = options.Flag("no-wait"),
            WaitSeconds = options.IntValue("wait", 0, 3600),
        };

        var registries = RegistryDepsFactory.Create(ctx, targetName, options.Verbose);
        return await RunCoreAsync(
            request,
            new RollbackDeps(registries.Desired, registries.Status, registries.Wait),
            ctx.Reporter,
            cancellationToken: cancellationToken);
    }

    /// <summary>The pure orchestrator: every registry or runtime dependency arrives through <paramref name="deps"/>.</summary>
    public static async Task<int> RunCoreAsync(
        RollbackRequest request,
        RollbackDeps deps,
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

        var key = LoadKey(request.SigningKeyPath);
        var targetId = DeployRepositories.TargetId(target.Target);
        try
        {
            OperatorInputValidation.ValidateIdentity(manifest.Name, targetId);
        }
        catch (CloudArtifactException e)
        {
            throw new UsageException(e.Message);
        }
        var created = time.GetUtcNow();
        var createdText = created.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

        long generation;
        long sourceGeneration;
        PreviousArtifact previous;
        byte[] payload;
        string payloadDigest;
        try
        {
            var desired = await deps.Desired.TryReadAsync("desired", cancellationToken);
            var currentGeneration = desired?.Verified.Document.Generation ?? 0;
            var activeGeneration = await ReadActiveGenerationAsync(deps, target, cancellationToken);
            if (activeGeneration is { } active && active > currentGeneration)
                currentGeneration = active;
            generation = currentGeneration + 1;

            // The default source is the last successfully applied payload, named by signed
            // status. Status never lowers the generation, but only signed data provides it.
            sourceGeneration = request.ToGeneration ?? activeGeneration
                ?? throw new ReconcileException(
                    "no_active_generation",
                    $"target '{name}' has no signed active generation to roll back to (pass --to-generation <n>)",
                    ReconcileExitCode.Verification);
            var sourceReference = $"g{sourceGeneration}";
            var source = await deps.Desired.TryReadAsync(sourceReference, cancellationToken)
                ?? throw new ReconcileException(
                    "source_generation_missing",
                    $"no desired artifact at {sourceReference} for target '{name}'",
                    ReconcileExitCode.Verification);

            // Rollback republishes the old desired state; only generation, created, and
            // previous are rewritten. Nothing is re-rendered from the manifest.
            var sourceDocument = source.Verified.Document;
            previous = new PreviousArtifact
            {
                Generation = sourceDocument.Generation,
                Digest = source.Verified.PayloadDigest,
                ManifestDigest = source.ManifestDigest,
            };

            // Rollback republishes the old desired state; only generation, created, and
            // previous are rewritten. Nothing is re-rendered from the manifest.
            payload = DesiredDocumentWriter.Write(new DesiredDocument
            {
                Schema = sourceDocument.Schema,
                Version = sourceDocument.Version,
                Project = sourceDocument.Project,
                Generation = generation,
                Created = createdText,
                Previous = previous,
                Target = sourceDocument.Target,
                Trust = sourceDocument.Trust,
                Images = sourceDocument.Images,
                Services = sourceDocument.Services,
                Deploy = sourceDocument.Deploy,
                Agent = sourceDocument.Agent,
            });
            payloadDigest = CloudEncoding.Sha256Digest(payload);
        }
        catch (CloudArtifactException e)
        {
            throw new ReconcileException("artifact_verification_failed", e.Message, ReconcileExitCode.Verification);
        }

        try
        {
            OperatorInputValidation.ValidatePayloadRoundTrip(payload);
        }
        catch (CloudArtifactException e)
        {
            throw new UsageException($"the rollback payload is not publishable: {e.Message}");
        }

        if (request.DryRun)
        {
            WriteResult(reporter, request, name, targetId, sourceGeneration, generation, previous, payloadDigest, key.KeyId, published: null);
            return 0;
        }

        var signature = SignatureEnvelopeWriter.WriteSingle(payloadDigest, key.SignDesiredPayload(payload));
        var manifestBytes = DesiredArtifactManifest.Write(new DesiredArtifactManifest.Input(
            manifest.Name,
            targetId,
            generation,
            createdText,
            payload,
            signature));

        string publishedDigest;
        try
        {
            var manifestDigest = CloudEncoding.Sha256Digest(manifestBytes);
            var existing = await deps.Desired.TryReadAsync($"g{generation}", cancellationToken);
            if (existing is not null && !string.Equals(existing.ManifestDigest, manifestDigest, StringComparison.Ordinal))
                throw new ReconcileException(
                    "generation_conflict",
                    $"the g{generation} tag already holds a different artifact ({existing.ManifestDigest}); refusing to overwrite it",
                    ReconcileExitCode.Verification);

            publishedDigest = await deps.Desired.PushAsync(generation, payload, signature, manifestBytes, cancellationToken);
            var reread = await deps.Desired.RecheckAsync(publishedDigest, generation, cancellationToken);
            if (reread is null || !string.Equals(reread, publishedDigest, StringComparison.Ordinal))
                throw new ReconcileException(
                    "generation_conflict",
                    $"the desired tag resolves to {reread ?? "<absent>"} instead of the published {publishedDigest}; another publish raced this one",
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
            try
            {
                await deps.StatusWait.WaitAsync(generation, timeout, cancellationToken);
            }
            catch (CloudArtifactException e)
            {
                throw new ReconcileException("status_verification_failed", e.Message, ReconcileExitCode.Verification);
            }
        }

        WriteResult(reporter, request, name, targetId, sourceGeneration, generation, previous, payloadDigest, key.KeyId, publishedDigest);
        return 0;
    }

    /// <summary>The signed status active generation, or null when the target has no status keys or no status yet.</summary>
    /// <remarks>A verification failure is terminal; an unreadable status only forfeits the active generation.</remarks>
    private static async Task<long?> ReadActiveGenerationAsync(
        RollbackDeps deps,
        CloudTarget target,
        CancellationToken cancellationToken)
    {
        if (target.StatusKeys.IsEmpty)
            return null;
        try
        {
            return (await deps.Status.TryReadLatestAsync(cancellationToken))?.Document.ActiveGeneration;
        }
        catch (CloudArtifactException e)
        {
            throw new ReconcileException("status_verification_failed", e.Message, ReconcileExitCode.Verification);
        }
        catch (RegistryException)
        {
            return null;
        }
    }

    private static OperatorSigningKey LoadKey(string path)
    {
        var expanded = DeployCommand.ExpandHome(path);
        try
        {
            return OperatorSigningKey.Load(expanded);
        }
        catch (CloudArtifactException e)
        {
            throw new UsageException($"cannot load the desired-state signing key: {e.Message}");
        }
    }

    private static void WriteResult(
        Reporter reporter,
        RollbackRequest request,
        string targetName,
        string targetId,
        long sourceGeneration,
        long generation,
        PreviousArtifact previous,
        string payloadDigest,
        string keyId,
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
                writer.WriteNumber("source_generation", sourceGeneration);
                writer.WriteNumber("generation", generation);
                writer.WriteBoolean("dry_run", request.DryRun);
                writer.WriteString("payload_digest", payloadDigest);
                writer.WriteString("key_id", keyId);
                writer.WriteStartObject("previous");
                writer.WriteNumber("generation", previous.Generation);
                writer.WriteString("digest", previous.Digest);
                writer.WriteString("manifest_digest", previous.ManifestDigest);
                writer.WriteEndObject();
                if (published is not null)
                    writer.WriteString("published", published);
                writer.WriteEndObject();
            }
            reporter.Data(Encoding.UTF8.GetString(buffer.ToArray()));
            return;
        }

        reporter.Step($"rolling back {request.Manifest.Name} on {targetName} ({targetId})");
        reporter.Ok(
            $"generation {generation} from g{sourceGeneration} payload {payloadDigest[..19]} signed by {keyId}");
        reporter.Ok(
            $"previous: g{previous.Generation} payload {previous.Digest[..19]} manifest {previous.ManifestDigest[..19]}");
        if (published is not null)
            reporter.Ok($"published generation {generation} as {published}");
    }
}

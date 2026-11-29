using Narwhal.Config;

namespace Narwhal.Cloud;

/// <summary>An image resolved from the manifest plus a registry, pinned by digest.</summary>
public sealed record ResolvedImage(
    string Service,
    string Repository,
    string Digest,
    string Platform,
    long Size);

/// <summary>The inputs needed to build a desired-state payload.</summary>
public sealed record DesiredPayload(
    string Project,
    long Generation,
    DateTimeOffset Created,
    PreviousArtifact? Previous,
    TargetSpec Target,
    IReadOnlyList<TrustedKey>? Trust,
    IReadOnlyList<ResolvedImage> Images,
    Manifest Manifest,
    AgentSpec? Agent);

/// <summary>
/// Builds a semantically valid <c>narwhal.desired/v1</c> payload from a manifest and
/// registry-resolved images. All validation failures throw
/// <see cref="CloudArtifactException"/>, so an invalid input can never yield a payload.
/// </summary>
public static class DesiredPayloadBuilder
{
    private const string Amd64 = "linux/amd64";
    private const string Arm64 = "linux/arm64";

    public static DesiredDocument Build(DesiredPayload input)
    {
        var images = new Dictionary<string, ImageSpec>(StringComparer.Ordinal);

        foreach (var resolved in input.Images)
        {
            if (!CloudPatterns.Digest().IsMatch(resolved.Digest))
                throw Invalid($"images.{resolved.Digest}", "image digest is malformed");

            if (images.TryGetValue(resolved.Digest, out var existing))
            {
                if (!string.Equals(existing.Repository, resolved.Repository, StringComparison.Ordinal))
                    throw Invalid($"images.{resolved.Digest}", "the same digest resolves to multiple repositories");
                continue;
            }

            var expectedPlatform = input.Target.Arch switch
            {
                "amd64" => Amd64,
                "arm64" => Arm64,
                _ => throw Invalid("payload.target.arch", "unsupported target architecture"),
            };
            if (!string.Equals(resolved.Platform, expectedPlatform, StringComparison.Ordinal))
                throw Invalid($"images.{resolved.Digest}", $"platform '{resolved.Platform}' does not match target arch '{input.Target.Arch}'");

            images[resolved.Digest] = new ImageSpec
            {
                Repository = resolved.Repository,
                Platform = resolved.Platform,
                Size = resolved.Size,
            };
        }

        if (input.Manifest.Services.Count == 0)
            throw Invalid("payload.services", "the manifest has no services");

        var services = new Dictionary<string, ServiceSpec>(StringComparer.Ordinal);
        foreach (var service in input.Manifest.Services)
        {
            var resolved = input.Images.FirstOrDefault(image =>
                string.Equals(image.Service, service.Name, StringComparison.Ordinal));
            if (resolved is null)
                throw Invalid($"services.{service.Name}.image", $"service '{service.Name}' has no resolved image");

            services[service.Name] = new ServiceSpec
            {
                Image = resolved.Digest,
                Command = service.Command is { Count: > 0 } command ? command : null,
                Entrypoint = service.Entrypoint,
                Env = service.Env is { Count: > 0 } env ? env : null,
                Secrets = null,
                Ports = service.Ports,
                Volumes = service.Volumes,
                Health = service.Healthcheck is { } healthcheck
                    ? new HealthSpec
                    {
                        Command = healthcheck,
                        Interval = service.HealthInterval,
                        Timeout = service.HealthTimeout,
                        Retries = service.HealthRetries,
                    }
                    : null,
                DependsOn = service.DependsOn,
                Restart = service.RestartPolicy(input.Manifest),
                User = service.User,
                Workdir = service.Workdir,
                StopTimeout = service.StopTimeout,
            };
        }

        var document = new DesiredDocument
        {
            Schema = DesiredDocument.SchemaName,
            Version = DesiredDocument.SchemaVersion,
            Project = input.Project,
            Generation = input.Generation,
            Created = Timestamp(input.Created),
            Previous = input.Previous,
            Target = input.Target,
            Trust = input.Trust,
            Images = images,
            Services = services,
            Deploy = new DeploySpec
            {
                Network = input.Manifest.Deploy.Network,
                WaitSeconds = input.Manifest.Deploy.WaitSeconds,
            },
            Agent = input.Agent,
        };

        DesiredSemantics.Validate(document);
        return document;
    }

    public static byte[] BuildCanonicalBytes(DesiredPayload input) =>
        DesiredDocumentWriter.Write(Build(input));

    private static string Timestamp(DateTimeOffset timestamp) =>
        timestamp.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);

    private static CloudArtifactException Invalid(string path, string reason) =>
        JsonShape.Error(CloudArtifactErrorCodes.SchemaInvalid, path, reason);
}

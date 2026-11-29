using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Narwhal.Cloud;

namespace Narwhal.Reconcile;

/// <summary>Builds the OCI image manifest for a desired-state artifact (design section 2.1).</summary>
public static partial class DesiredArtifactManifest
{
    public const string ManifestMediaType = "application/vnd.oci.image.manifest.v1+json";
    public const string EmptyConfigMediaType = "application/vnd.oci.empty.v1+json";
    public const string EmptyConfigDigest =
        "sha256:44136fa355b3678a1146ad16f7e8649e94fb4fc21fe77e8310c060f61caaff8a";

    /// <summary>Everything the manifest records about one signed desired artifact.</summary>
    /// <param name="Project">Manifest project name, <c>^[a-z0-9]([a-z0-9._-]{0,61}[a-z0-9])?$</c>.</param>
    /// <param name="TargetId">Repository-safe target id, <c>[a-z0-9-]+</c>.</param>
    /// <param name="Generation">Artifact generation, at least 1.</param>
    /// <param name="Created">RFC 3339 UTC timestamp with a <c>Z</c> suffix.</param>
    /// <param name="Payload">Canonical payload bytes, non-empty.</param>
    /// <param name="Signature">Signature envelope bytes, non-empty.</param>
    public sealed record Input(
        string Project,
        string TargetId,
        long Generation,
        string Created,
        byte[] Payload,
        byte[] Signature);

    /// <summary>Returns the deterministic manifest bytes for the given input.</summary>
    /// <exception cref="CloudArtifactException">The input is not a publishable artifact.</exception>
    public static byte[] Write(Input input)
    {
        Validate(input);

        var payloadDigest = CloudEncoding.Sha256Digest(input.Payload);
        var signatureDigest = CloudEncoding.Sha256Digest(input.Signature);

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", 2);
            writer.WriteString("mediaType", ManifestMediaType);
            writer.WriteString("artifactType", DesiredArtifactLayout.PayloadMediaType);
            writer.WriteStartObject("config");
            writer.WriteString("mediaType", EmptyConfigMediaType);
            writer.WriteString("digest", EmptyConfigDigest);
            writer.WriteNumber("size", 2);
            writer.WriteEndObject();
            writer.WriteStartArray("layers");
            WriteLayer(writer, DesiredArtifactLayout.PayloadMediaType, payloadDigest, input.Payload.Length);
            WriteLayer(writer, DesiredArtifactLayout.SignatureMediaType, signatureDigest, input.Signature.Length);
            writer.WriteEndArray();
            writer.WriteStartObject("annotations");
            writer.WriteString("org.opencontainers.image.created", input.Created);
            writer.WriteString("dev.narwhal.project", input.Project);
            writer.WriteString("dev.narwhal.generation", input.Generation.ToString(CultureInfo.InvariantCulture));
            writer.WriteString("dev.narwhal.target", input.TargetId);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    private static void WriteLayer(Utf8JsonWriter writer, string mediaType, string digest, long size)
    {
        writer.WriteStartObject();
        writer.WriteString("mediaType", mediaType);
        writer.WriteString("digest", digest);
        writer.WriteNumber("size", size);
        writer.WriteEndObject();
    }

    [GeneratedRegex("^[a-z0-9-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex TargetId();

    private static void Validate(Input input)
    {
        if (input.Project is null || !CloudPatterns.ProjectName().IsMatch(input.Project))
            throw Invalid("project name is invalid");
        if (input.TargetId is null || !TargetId().IsMatch(input.TargetId))
            throw Invalid("target id must match [a-z0-9-]+");
        if (input.Generation < 1)
            throw Invalid("generation must be at least 1");
        if (input.Created is null || !CloudEncoding.TryParseUtcTimestamp(input.Created, out _))
            throw Invalid("created must be an RFC 3339 UTC timestamp with a Z suffix");
        if (input.Payload is null || input.Payload.Length == 0)
            throw Invalid("payload must not be empty");
        if (input.Signature is null || input.Signature.Length == 0)
            throw Invalid("signature must not be empty");
    }

    private static CloudArtifactException Invalid(string message) =>
        new(CloudArtifactErrorCodes.SchemaInvalid, message);
}

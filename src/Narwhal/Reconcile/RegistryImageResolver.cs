using System.Text.Json;
using Narwhal.Cloud;

namespace Narwhal.Reconcile;

/// <summary>An image manifest resolved to its registry digest and total compressed size.</summary>
public sealed record ResolvedRegistryImage(string Digest, long Size);

/// <summary>
/// Resolves a registry reference to its manifest digest and total compressed size
/// (config plus every layer) without fetching any blobs. Size feeds the desired
/// payload's <c>images.size</c>, whose schema requires a minimum of 1.
/// </summary>
public static class RegistryImageResolver
{
    public static async Task<ResolvedRegistryImage> ResolveAsync(
        IRawManifestReader reader,
        string repository,
        string reference,
        CancellationToken cancellationToken)
    {
        var raw = await reader.FetchRawManifestAsync(repository, reference, cancellationToken);
        return new ResolvedRegistryImage(raw.Digest, ImageSize(raw.Bytes, repository, reference));
    }

    private static long ImageSize(byte[] bytes, string repository, string reference)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(bytes);
        }
        catch (JsonException e)
        {
            throw Invalid(repository, reference, $"manifest is not JSON: {e.Message}");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("schemaVersion", out var schema) ||
                !schema.TryGetInt32(out var schemaVersion) ||
                schemaVersion != 2)
            {
                throw Invalid(repository, reference, "manifest schemaVersion must be 2");
            }

            if (!root.TryGetProperty("config", out var config) || config.ValueKind != JsonValueKind.Object)
                throw Invalid(repository, reference, "manifest is not an OCI/Docker image manifest: no config");

            var size = DescriptorSize(config, "config", repository, reference);
            if (!root.TryGetProperty("layers", out var layers) || layers.ValueKind != JsonValueKind.Array)
                throw Invalid(repository, reference, "manifest has no layers array");

            foreach (var layer in layers.EnumerateArray())
            {
                if (layer.ValueKind != JsonValueKind.Object)
                    throw Invalid(repository, reference, "manifest layer is not an object");
                size += DescriptorSize(layer, "layer", repository, reference);
            }

            if (size < 1)
                throw Invalid(repository, reference, $"image size {size} is below 1");

            return size;
        }
    }

    private static long DescriptorSize(JsonElement descriptor, string kind, string repository, string reference)
    {
        if (!descriptor.TryGetProperty("size", out var sizeElement) ||
            sizeElement.ValueKind != JsonValueKind.Number ||
            !sizeElement.TryGetInt64(out var size) ||
            size < 0)
        {
            throw Invalid(repository, reference, $"manifest {kind} size is invalid");
        }

        return size;
    }

    private static CloudArtifactException Invalid(string repository, string reference, string message) =>
        new(
            CloudArtifactErrorCodes.LayerInvalid,
            $"image manifest for {repository}:{reference} cannot be resolved: {message}");
}

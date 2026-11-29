using System.Text.RegularExpressions;

namespace Narwhal.Cloud;

/// <summary>
/// A parsed OCI image reference split into registry host, repository path, and tag.
/// </summary>
/// <param name="Registry">Registry hostname with optional port, e.g. <c>registry.example.com:5000</c>.</param>
/// <param name="Repository">Repository path only, e.g. <c>shop/api</c>; what registry client calls take.</param>
/// <param name="Tag">Image tag; defaults to <c>latest</c>.</param>
public sealed partial record ImageReference(string Registry, string Repository, string Tag)
{
    public const string DefaultRegistry = "docker.io";
    public const string DefaultTag = "latest";

    /// <exception cref="CloudArtifactException">
    /// The reference is empty, is a digest reference, or its registry, repository, or tag is malformed.
    /// </exception>
    public static ImageReference Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw Invalid("image reference must not be empty");
        if (text.Contains('@'))
            throw Invalid($"digest references are not supported: '{text}'");
        if (text.Any(char.IsWhiteSpace))
            throw Invalid($"image reference must not contain whitespace: '{text}'");

        var (remainder, tag) = SplitTag(text);
        tag ??= DefaultTag;
        if (tag.Length == 0)
            throw Invalid($"image reference tag must not be empty: '{text}'");

        var slash = remainder.IndexOf('/');
        string registry;
        string repository;
        if (slash < 0)
        {
            // A single segment can only be a registry when it looks like a host;
            // otherwise the whole text is a docker.io repository path.
            if (LooksLikeRegistry(remainder))
            {
                registry = remainder;
                repository = string.Empty;
            }
            else
            {
                registry = DefaultRegistry;
                repository = remainder;
            }
        }
        else
        {
            var first = remainder[..slash];
            if (LooksLikeRegistry(first))
            {
                registry = first;
                repository = remainder[(slash + 1)..];
            }
            else
            {
                registry = DefaultRegistry;
                repository = remainder;
            }
        }

        return new ImageReference(ValidateRegistry(registry, text), ValidateRepository(repository, text), ValidateTag(tag, text));
    }

    /// <summary>The registry-qualified repository, e.g. <c>registry.example.com:5000/shop/api</c>; the signed artifact's <c>images[].repository</c> value.</summary>
    public string FullRepository => Registry + "/" + Repository;

    /// <exception cref="CloudArtifactException">The tag is malformed.</exception>
    public ImageReference WithTag(string tag) => new(Registry, Repository, ValidateTag(tag, tag));

    /// <exception cref="CloudArtifactException">The registry is malformed.</exception>
    public ImageReference WithRegistry(string registry) => new(ValidateRegistry(registry, registry), Repository, Tag);

    private static bool LooksLikeRegistry(string segment) =>
        segment.Contains('.') || segment.Contains(':') || segment.Equals("localhost", StringComparison.Ordinal);

    // The tag is the part after the last ':' that follows the last '/', so a
    // registry port such as localhost:5000 is never mistaken for a tag.
    private static (string Remainder, string? Tag) SplitTag(string text)
    {
        var lastSlash = text.LastIndexOf('/');
        var lastColon = text.LastIndexOf(':');
        if (lastColon <= lastSlash)
            return (text, null);
        return (text[..lastColon], text[(lastColon + 1)..]);
    }

    private static string ValidateRegistry(string registry, string source)
    {
        if (!RegistryPattern().IsMatch(registry))
            throw Invalid($"image reference registry must be a hostname with optional port: '{source}'");
        if (!string.Equals(registry, registry.ToLowerInvariant(), StringComparison.Ordinal))
            throw Invalid(
                $"image reference registry must be lowercase (registries are lowercase in the signed artifact): '{source}'");
        return registry;
    }

    private static string ValidateRepository(string repository, string source)
    {
        if (string.IsNullOrEmpty(repository))
            throw Invalid($"image reference must include a repository path: '{source}'");
        foreach (var segment in repository.Split('/'))
        {
            if (!RepositorySegmentPattern().IsMatch(segment))
                throw Invalid($"image reference repository segment '{segment}' is invalid: '{source}'");
        }

        return repository;
    }

    private static string ValidateTag(string tag, string source)
    {
        if (!TagPattern().IsMatch(tag))
            throw Invalid($"image reference tag '{tag}' is invalid: '{source}'");
        return tag;
    }

    private static CloudArtifactException Invalid(string message) =>
        new(CloudArtifactErrorCodes.SchemaInvalid, message);

    [GeneratedRegex("""^[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?)*(:[0-9]{1,5})?$""", RegexOptions.CultureInvariant)]
    private static partial Regex RegistryPattern();

    [GeneratedRegex("""^[a-z0-9]+([._-][a-z0-9]+)*$""", RegexOptions.CultureInvariant)]
    private static partial Regex RepositorySegmentPattern();

    [GeneratedRegex("""^[A-Za-z0-9_][A-Za-z0-9._-]{0,127}$""", RegexOptions.CultureInvariant)]
    private static partial Regex TagPattern();
}

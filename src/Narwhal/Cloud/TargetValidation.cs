namespace Narwhal.Cloud;

using System.Text.Json;
using System.Text.RegularExpressions;

/// <summary>The configured identity of the host that accepts an artifact.</summary>
public sealed class TargetExpectation
{
    public required string Project { get; init; }
    public required string Provider { get; init; }
    public required string Region { get; init; }
    public required string Arch { get; init; }
    public required IReadOnlyDictionary<string, string> Selector { get; init; }
}

/// <summary>Compares a signed target with the local configuration.</summary>
public static class TargetValidation
{
    public static void Validate(DesiredDocument document, TargetExpectation expectation)
    {
        if (!string.Equals(document.Project, expectation.Project, StringComparison.Ordinal))
            throw new CloudArtifactException(
                CloudArtifactErrorCodes.ProjectMismatch,
                "artifact project does not match the configured project");

        if (!string.Equals(document.Target.Provider, expectation.Provider, StringComparison.Ordinal) ||
            !string.Equals(document.Target.Region, expectation.Region, StringComparison.Ordinal) ||
            !string.Equals(document.Target.Arch, expectation.Arch, StringComparison.Ordinal))
        {
            throw Mismatch("artifact provider, region, or arch does not match the configured target");
        }

        foreach (var (key, value) in document.Target.Selector)
        {
            if (!expectation.Selector.TryGetValue(key, out var expected) ||
                !string.Equals(expected, value, StringComparison.Ordinal))
            {
                throw Mismatch("artifact selector does not match the configured target");
            }
        }
    }

    private static CloudArtifactException Mismatch(string message) =>
        new(CloudArtifactErrorCodes.TargetMismatch, message);

    /// <summary>
    /// Builds an expectation that accepts the payload's own target identity, for operator
    /// reads of prior artifacts whose repository is shared with case-different target
    /// spellings. The caller must still require the verified document's project to match
    /// the configured project; host-side reads never use this.
    /// </summary>
    public static TargetExpectation AcceptingPayloadIdentity(byte[] payload, TargetExpectation fallback)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            var target = root.GetProperty("target");
            var selector = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var member in target.GetProperty("selector").EnumerateObject())
                selector[member.Name] = member.Value.GetString() ?? "";
            return new TargetExpectation
            {
                Project = root.GetProperty("project").GetString() ?? fallback.Project,
                Provider = target.GetProperty("provider").GetString() ?? fallback.Provider,
                Region = target.GetProperty("region").GetString() ?? fallback.Region,
                Arch = target.GetProperty("arch").GetString() ?? fallback.Arch,
                Selector = selector,
            };
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return fallback;
        }
    }
}

/// <summary>Operator-side validation of manifest-authored values, run before anything is pushed or signed.</summary>
public static partial class OperatorInputValidation
{
    /// <summary>Rejects a project name or derived target id that no host could ever accept.</summary>
    /// <exception cref="CloudArtifactException">The project or target id is not publishable.</exception>
    public static void ValidateIdentity(string project, string targetId)
    {
        if (!CloudPatterns.ProjectName().IsMatch(project))
            throw new CloudArtifactException(
                CloudArtifactErrorCodes.SchemaInvalid,
                $"[cloud] project '{project}' cannot be published; the project name must be lowercase letters, digits, '.', '_' or '-' (1 to 63 characters, starting and ending alphanumeric)");
        if (targetId is null || !TargetId().IsMatch(targetId))
            throw new CloudArtifactException(
                CloudArtifactErrorCodes.SchemaInvalid,
                $"[cloud] target id '{targetId}' cannot be published; provider, region and arch must derive an id of lowercase letters, digits or '-'; check the target's region spelling");
    }

    /// <summary>Re-validates an authored payload through schema and semantics before it is signed.</summary>
    /// <exception cref="CloudArtifactException">The payload is not a publishable narwhal.desired/v1 document.</exception>
    public static void ValidatePayloadRoundTrip(byte[] payload)
    {
        using var document = JsonDocument.Parse(payload);
        DesiredSemantics.Validate(DesiredSchema.Validate(document.RootElement));
    }

    [GeneratedRegex("""^[a-z0-9-]+$""", RegexOptions.CultureInvariant)]
    private static partial Regex TargetId();
}

using Narwhal.Cloud;

namespace Narwhal.Config;

/// <summary>The <c>[cloud]</c> section: registry endpoints, signing key, and named VM targets.</summary>
public sealed class CloudConfig
{
    /// <summary>Registry that holds service and agent images. May be null until cloud deploy is used.</summary>
    public string? ImageRegistry { get; init; }

    /// <summary>Registry that holds desired-state and status artifacts; defaults to <see cref="ImageRegistry"/>.</summary>
    public string? StateRegistry { get; init; }

    /// <summary>Path to the Ed25519 desired-state signing key, exactly as written (no <c>~</c> expansion).</summary>
    public string? SigningKey { get; init; }

    /// <summary>Target used when <c>--target</c> is omitted.</summary>
    public string? DefaultTarget { get; init; }

    public IReadOnlyDictionary<string, CloudTarget> Targets { get; init; } =
        new Dictionary<string, CloudTarget>(StringComparer.Ordinal);
}

/// <summary>One named VM target: the signed target identity plus infrastructure outputs.</summary>
public sealed class CloudTarget
{
    /// <summary>Identity that is signed into the desired artifact and compared on the host.</summary>
    public required TargetSpec Target { get; init; }

    /// <summary>OpenTofu <c>public_address</c> output; reachability only, never signed.</summary>
    public string? PublicAddress { get; init; }

    /// <summary>OpenTofu firewall resource id, for provider firewall reconciliation.</summary>
    public string? FirewallId { get; init; }

    /// <summary>Per-host status public keys trusted for this target. Empty when none are configured.</summary>
    public StatusKeySet StatusKeys { get; init; } =
        StatusKeySet.FromKeys([]);
}

using System.Text.RegularExpressions;

namespace Narwhal.Config;

/// <summary>A user-defined service container: a project name plus its services.</summary>
public sealed class Manifest
{
    public required string Name { get; init; }
    public required string Directory { get; init; }
    public required string Path { get; init; }
    public string Flake { get; init; } = ".";
    public string Runtime { get; init; } = "podman";
    public BuildOptions Build { get; init; } = new();
    public DeployOptions Deploy { get; init; } = new();
    public CloudConfig Cloud { get; init; } = new();
    public List<ServiceSpec> Services { get; init; } = [];
    public required string RawText { get; init; }

    public string LockPath { get; set; } = "";
    public string ContentHash => Hashing.Sha256Hex(RawText);

    public ServiceSpec? Find(string name) => Services.FirstOrDefault(s => s.Name == name);

    /// <summary>Topologically ordered services, dependencies first.</summary>
    public IReadOnlyList<ServiceSpec> Ordered()
    {
        var byName = Services.ToDictionary(s => s.Name, StringComparer.Ordinal);
        var ordered = new List<ServiceSpec>(Services.Count);
        var state = new Dictionary<string, int>(StringComparer.Ordinal); // 1 = visiting, 2 = done

        void Visit(ServiceSpec service, Stack<string> path)
        {
            if (state.TryGetValue(service.Name, out var current))
            {
                if (current == 2)
                    return;
                var cycle = string.Join(" -> ", path.Reverse().Append(service.Name));
                throw new ManifestException($"dependency cycle detected: {cycle}");
            }

            state[service.Name] = 1;
            path.Push(service.Name);
            foreach (var dependency in service.DependsOn)
                Visit(byName[dependency], path);
            path.Pop();
            state[service.Name] = 2;
            ordered.Add(service);
        }

        foreach (var service in Services)
            Visit(service, new Stack<string>());

        return ordered;
    }
}

public sealed class BuildOptions
{
    /// <summary>Flake attribute prefix that holds the image set. Default: narwhal.images.</summary>
    public string AttrPrefix { get; init; } = "narwhal.images";

    /// <summary>
    /// Nix systems to build images for, in manifest order. Defaults to the current
    /// architecture with a linux OS, since that is what containers run.
    /// </summary>
    public IReadOnlyList<string> Systems { get; init; } = [NixPlatform.ContainerSystem];

    /// <summary>The host system when configured, otherwise the first configured system.</summary>
    public string PrimarySystem =>
        Systems.Contains(NixPlatform.ContainerSystem, StringComparer.Ordinal)
            ? NixPlatform.ContainerSystem
            : Systems[0];

    /// <summary>Extra arguments appended to every <c>nix build</c> invocation.</summary>
    public List<string> ExtraArgs { get; init; } = [];

    /// <summary>Pass <c>--impure</c> to nix (needed by flakes that read the environment).</summary>
    public bool Impure { get; init; }
}

public sealed class DeployOptions
{
    /// <summary>Podman network for the project. Default: narwhal-&lt;project&gt;.</summary>
    public string? Network { get; init; }

    /// <summary>Default restart policy for services. Default: unless-stopped.</summary>
    public string Restart { get; init; } = "unless-stopped";

    /// <summary>How long to wait for a dependency to become ready, in seconds.</summary>
    public int WaitSeconds { get; init; } = 60;
}

public sealed class ServiceSpec
{
    public required string Name { get; init; }
    public string? Description { get; init; }
    public string? Flake { get; init; }

    /// <summary>Flake attribute path for the image, e.g. narwhal.images.api.</summary>
    public string? Attr { get; init; }

    /// <summary>Image repository without tag. Default: &lt;project&gt;/&lt;service&gt;.</summary>
    public string? Image { get; init; }

    public string Tag { get; init; } = "latest";

    /// <summary>Skip nix builds; pull the image from a registry instead.</summary>
    public bool Prebuilt { get; init; }

    public List<string> Ports { get; init; } = [];
    public Dictionary<string, string> Env { get; init; } = new(StringComparer.Ordinal);
    public List<string> Volumes { get; init; } = [];
    public List<string> Command { get; init; } = [];
    public string? Entrypoint { get; init; }
    public string? User { get; init; }
    public string? Workdir { get; init; }
    public string? Restart { get; init; }
    public List<string> DependsOn { get; init; } = [];
    public string? Healthcheck { get; init; }
    public int HealthInterval { get; init; } = 5;
    public int HealthRetries { get; init; } = 24;
    public int HealthTimeout { get; init; } = 3;
    public int StopTimeout { get; init; } = 10;

    public string Repository(Manifest manifest) => Image ?? $"{manifest.Name}/{Name}";
    public string Reference(Manifest manifest) => $"{Repository(manifest)}:{Tag}";

    /// <summary>Flake attribute for <paramref name="system"/>; <c>{system}</c> is substituted in an explicit attr.</summary>
    public string AttrPath(Manifest manifest, string system)
    {
        if (Attr is not { } attr)
            return $"{manifest.Build.AttrPrefix}.{system}.{Name}";

        if (attr.Contains("{system}", StringComparison.Ordinal))
            return attr.Replace("{system}", system, StringComparison.Ordinal);

        if (manifest.Build.Systems.Count > 1)
            throw new ManifestException(
                $"service '{Name}' has attr '{attr}' without '{{system}}' but the manifest builds {manifest.Build.Systems.Count} systems; add '{{system}}' to the attr");

        return attr;
    }

    /// <summary>Flake attribute for the manifest's primary system.</summary>
    public string AttrPath(Manifest manifest) => AttrPath(manifest, manifest.Build.PrimarySystem);

    public string FlakeRef(Manifest manifest) => Flake ?? manifest.Flake;
    public string RestartPolicy(Manifest manifest) => Restart ?? manifest.Deploy.Restart;
}

public sealed class ManifestException(string message) : Exception(message);

/// <summary>Nix system strings for the machine narwhal runs on.</summary>
public static class NixPlatform
{
    private static readonly IReadOnlyDictionary<string, string> OciPlatforms =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["x86_64-linux"] = "linux/amd64",
            ["aarch64-linux"] = "linux/arm64",
            ["i686-linux"] = "linux/386",
            ["armv7l-linux"] = "linux/arm/v7",
            ["riscv64-linux"] = "linux/riscv64",
            ["ppc64le-linux"] = "linux/ppc64le",
            ["s390x-linux"] = "linux/s390x",
        };

    /// <summary>Nix systems narwhal can build images for, in stable order.</summary>
    public static IReadOnlyCollection<string> SupportedSystems => OciPlatforms.Keys.ToArray();

    /// <summary>Comma-separated supported systems, for error messages.</summary>
    public static string SupportedSystemsHint => string.Join(", ", OciPlatforms.Keys);

    /// <summary>Map a Nix system to its OCI platform string.</summary>
    /// <exception cref="ManifestException">The system is not one of <see cref="SupportedSystems"/>.</exception>
    public static string ToOciPlatform(string system)
    {
        if (OciPlatforms.TryGetValue(system, out var platform))
            return platform;

        throw new ManifestException(
            $"unsupported nix system '{system}'; supported systems: {SupportedSystemsHint}");
    }

    public static bool IsSupported(string system) => OciPlatforms.ContainsKey(system);

    public static string ContainerSystem
    {
        get
        {
            var overridden = Environment.GetEnvironmentVariable("NARWHAL_SYSTEM");
            if (!string.IsNullOrWhiteSpace(overridden))
                return overridden;

            var architecture = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture;
            var arch = architecture switch
            {
                System.Runtime.InteropServices.Architecture.X64 => "x86_64",
                System.Runtime.InteropServices.Architecture.Arm64 => "aarch64",
                System.Runtime.InteropServices.Architecture.Arm => "armv7l",
                System.Runtime.InteropServices.Architecture.X86 => "i686",
                _ => "x86_64",
            };

            // Containers always run on linux, even when driven from macOS.
            return $"{arch}-linux";
        }
    }
}

internal static partial class Hashing
{
    public static string Sha256Hex(string text)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text));
        return Convert.ToHexStringLower(bytes);
    }

    [GeneratedRegex("^[a-z0-9]([a-z0-9._-]{0,61}[a-z0-9])?$")]
    public static partial Regex ServiceName();

    public static bool IsValidServiceName(string name) => ServiceName().IsMatch(name);
}

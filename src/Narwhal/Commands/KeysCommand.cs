using System.Text;
using System.Text.Json;
using Narwhal.Cli;
using Narwhal.Cloud;
using Narwhal.Reconcile;

namespace Narwhal.Commands;

/// <summary>Operator-side registry credentials from <c>NARWHAL_REGISTRY_*</c> and <c>NARWHAL_IMAGE_REGISTRY_*</c>.</summary>
public static class OperatorRegistryAuth
{
    /// <summary>State-registry credentials; the desired and status artifacts use these.</summary>
    public static RegistryAuthConfig State() => FromEnvironment("NARWHAL_REGISTRY_");

    /// <summary>
    /// Image-registry credentials. When the image registry equals the state registry and no
    /// image-specific credentials are configured, the state-registry credentials are reused.
    /// </summary>
    public static RegistryAuthConfig Image(RegistryAuthConfig state, bool sameRegistry)
    {
        var image = FromEnvironment("NARWHAL_IMAGE_REGISTRY_");
        return image.Configured || !sameRegistry ? image : state;
    }

    private static RegistryAuthConfig FromEnvironment(string prefix)
    {
        var username = Environment.GetEnvironmentVariable(prefix + "USERNAME");
        var password = Environment.GetEnvironmentVariable(prefix + "PASSWORD");
        return new RegistryAuthConfig
        {
            Username = username,
            Password = password,
            Token = Environment.GetEnvironmentVariable(prefix + "TOKEN"),
            CredentialHelper = Environment.GetEnvironmentVariable(prefix + "CREDENTIAL_HELPER"),
            Insecure = Environment.GetEnvironmentVariable(prefix + "INSECURE") is "1" or "true",
            Configured = username is not null || password is not null ||
                Environment.GetEnvironmentVariable(prefix + "TOKEN") is not null ||
                Environment.GetEnvironmentVariable(prefix + "CREDENTIAL_HELPER") is not null ||
                Environment.GetEnvironmentVariable(prefix + "INSECURE") is not null,
        };
    }
}

/// <summary>Generates and exports the operator's Ed25519 desired-state signing key.</summary>
public static class KeysCommand
{
    public static int Run(CliOptions options, Reporter reporter)
    {
        if (options.Positionals.Count == 0)
            throw new UsageException($"narwhal keys needs a subcommand\n\n{Usage()}");
        if (options.Positionals.Count > 1)
            throw new UsageException($"narwhal keys {options.Positionals[0]} takes no further arguments\n\n{Usage()}");

        try
        {
            return options.Positionals[0] switch
            {
                "generate" => Generate(options, reporter),
                "export-public" => ExportPublic(options, reporter),
                _ => throw new UsageException($"unknown keys subcommand '{options.Positionals[0]}'\n\n{Usage()}"),
            };
        }
        catch (CloudArtifactException e)
        {
            throw new UsageException(e.Message);
        }
        catch (IOException e)
        {
            throw new UsageException($"cannot write the key: {e.Message}");
        }
    }

    private static int Generate(CliOptions options, Reporter reporter)
    {
        var path = options.Value("out")
            ?? throw new UsageException("narwhal keys generate requires --out <path>");
        if (options.Value("key") is not null)
            throw new UsageException("narwhal keys generate does not take --key");
        if (File.Exists(path) && !options.Flag("force"))
            throw new UsageException($"{path} already exists; pass --force to overwrite it");

        var key = OperatorSigningKey.Generate();
        key.Save(path);

        if (reporter.Json)
        {
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                writer.WriteString("key_id", key.KeyId);
                writer.WriteString("public_key", Convert.ToBase64String(key.PublicKey));
                writer.WriteString("trust_entry", key.ToTrustEntry());
                writer.WriteEndObject();
            }
            reporter.Data(Encoding.UTF8.GetString(buffer.ToArray()));
        }
        else
        {
            reporter.Raw($"key id: {key.KeyId}");
            reporter.Raw($"trust entry: {key.ToTrustEntry()}");
        }

        return 0;
    }

    private static int ExportPublic(CliOptions options, Reporter reporter)
    {
        var path = options.Value("key")
            ?? throw new UsageException("narwhal keys export-public requires --key <path>");
        if (options.Value("out") is not null)
            throw new UsageException("narwhal keys export-public does not take --out");
        if (!File.Exists(path))
            throw new UsageException($"key file not found: {path}");

        var key = OperatorSigningKey.Load(path);
        if (reporter.Json)
        {
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                writer.WriteString("key_id", key.KeyId);
                writer.WriteString("public_key", Convert.ToBase64String(key.PublicKey));
                writer.WriteEndObject();
            }
            reporter.Data(Encoding.UTF8.GetString(buffer.ToArray()));
        }
        else
        {
            reporter.Raw($"key id: {key.KeyId}");
            reporter.Raw(key.ToTrustEntry());
        }

        return 0;
    }

    private static string Usage() => CommandLine.Usage(CommandLine.Find("keys")!);
}

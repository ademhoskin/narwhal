using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Narwhal.Cloud;

/// <summary>Serializes a <see cref="DesiredDocument"/> into canonical JSON bytes.</summary>
public static class DesiredDocumentWriter
{
    private static readonly JsonWriterOptions Options = new()
    {
        // Utf8JsonWriter's escaping rules differ from RFC 8785 for control
        // characters, so the final bytes are passed through CanonicalJson.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Returns the canonical JSON form of <paramref name="document"/>.</summary>
    public static byte[] Write(DesiredDocument document)
    {
        var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, Options))
        {
            writer.WriteStartObject();
            writer.WriteString("schema", document.Schema);
            writer.WriteNumber("version", document.Version);
            writer.WriteString("project", document.Project);
            writer.WriteNumber("generation", document.Generation);
            writer.WriteString("created", document.Created);

            if (document.Previous is { } previous)
            {
                writer.WriteStartObject("previous");
                writer.WriteNumber("generation", previous.Generation);
                writer.WriteString("digest", previous.Digest);
                writer.WriteString("manifest_digest", previous.ManifestDigest);
                writer.WriteEndObject();
            }

            var target = document.Target;
            writer.WriteStartObject("target");
            writer.WriteString("provider", target.Provider);
            writer.WriteString("region", target.Region);
            writer.WriteString("arch", target.Arch);
            writer.WriteStartObject("selector");
            foreach (var (name, value) in Sorted(target.Selector))
                writer.WriteString(name, value);
            writer.WriteEndObject();
            writer.WriteStartArray("ingress");
            foreach (var rule in target.Ingress)
            {
                writer.WriteStartObject();
                writer.WriteString("protocol", rule.Protocol);
                writer.WriteNumber("port", rule.Port);
                writer.WriteStartArray("source");
                foreach (var source in rule.Source)
                    writer.WriteStringValue(source);
                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();

            if (document.Trust is { } trust)
            {
                writer.WriteStartArray("trust");
                foreach (var key in trust)
                {
                    writer.WriteStartObject();
                    writer.WriteString("key_id", key.KeyId);
                    writer.WriteString("public_key", Convert.ToBase64String(key.PublicKey));
                    if (key.NotAfter is { } notAfter)
                        writer.WriteString("not_after", Timestamp(notAfter));
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            writer.WriteStartObject("images");
            foreach (var (digest, image) in Sorted(document.Images))
            {
                writer.WriteStartObject(digest);
                writer.WriteString("repository", image.Repository);
                writer.WriteString("platform", image.Platform);
                writer.WriteNumber("size", image.Size);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();

            writer.WriteStartObject("services");
            foreach (var (name, service) in Sorted(document.Services))
                WriteService(writer, name, service);
            writer.WriteEndObject();

            if (document.Deploy is { } deploy)
            {
                writer.WriteStartObject("deploy");
                if (deploy.Network is not null)
                    writer.WriteString("network", deploy.Network);
                if (deploy.WaitSeconds is not null)
                    writer.WriteNumber("wait_seconds", deploy.WaitSeconds.Value);
                writer.WriteEndObject();
            }

            if (document.Agent is { } agent)
            {
                writer.WriteStartObject("agent");
                writer.WriteString("version", agent.Version);
                writer.WriteString("repository", agent.Repository);
                writer.WriteString("digest", agent.Digest);
                writer.WriteString("binary_sha256", agent.BinarySha256);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        return CanonicalJson.Canonicalize(buffer.ToArray());
    }

    private static void WriteService(Utf8JsonWriter writer, string name, ServiceSpec service)
    {
        writer.WriteStartObject(name);
        writer.WriteString("image", service.Image);

        if (service.Command is { Count: > 0 } command)
        {
            writer.WriteStartArray("command");
            foreach (var argument in command)
                writer.WriteStringValue(argument);
            writer.WriteEndArray();
        }

        if (service.Entrypoint is not null)
            writer.WriteString("entrypoint", service.Entrypoint);

        if (service.Env is { Count: > 0 } env)
        {
            writer.WriteStartObject("env");
            foreach (var (key, value) in Sorted(env))
                writer.WriteString(key, value);
            writer.WriteEndObject();
        }

        if (service.Secrets is { Count: > 0 } secrets)
        {
            writer.WriteStartObject("secrets");
            foreach (var (key, secret) in Sorted(secrets))
            {
                writer.WriteStartObject(key);
                writer.WriteString("source", secret.Source);
                writer.WriteString("id", secret.Id);
                if (secret.Version is not null)
                    writer.WriteString("version", secret.Version);
                if (secret.Key is not null)
                    writer.WriteString("key", secret.Key);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        WriteStringArray(writer, "ports", service.Ports);
        WriteStringArray(writer, "volumes", service.Volumes);

        if (service.Health is { } health)
        {
            writer.WriteStartObject("health");
            writer.WriteString("command", health.Command);
            writer.WriteNumber("interval", health.Interval);
            writer.WriteNumber("timeout", health.Timeout);
            writer.WriteNumber("retries", health.Retries);
            if (health.StartPeriod is not null)
                writer.WriteNumber("start_period", health.StartPeriod.Value);
            writer.WriteEndObject();
        }

        WriteStringArray(writer, "depends_on", service.DependsOn);

        if (service.Restart is not null)
            writer.WriteString("restart", service.Restart);
        if (service.User is not null)
            writer.WriteString("user", service.User);
        if (service.Workdir is not null)
            writer.WriteString("workdir", service.Workdir);
        if (service.StopTimeout is not null)
            writer.WriteNumber("stop_timeout", service.StopTimeout.Value);

        writer.WriteEndObject();
    }

    private static void WriteStringArray(Utf8JsonWriter writer, string name, IReadOnlyList<string> values)
    {
        if (values.Count == 0)
            return;

        writer.WriteStartArray(name);
        foreach (var value in values)
            writer.WriteStringValue(value);
        writer.WriteEndArray();
    }

    private static string Timestamp(DateTimeOffset timestamp) =>
        timestamp.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static IEnumerable<KeyValuePair<string, T>> Sorted<T>(IReadOnlyDictionary<string, T> map) =>
        map.OrderBy(pair => pair.Key, StringComparer.Ordinal);
}

using System.Text;
using System.Text.Json;
using Narwhal.Cli;
using Narwhal.Cloud;
using Narwhal.Config;
using Narwhal.Reconcile;

namespace Narwhal.Commands;

/// <summary>The registry repository layout the operator side publishes to, for one target.</summary>
public static class DeployRepositories
{
    public static string TargetId(TargetSpec target) =>
        StatusRepository.TargetId(ToTargetConfig(target));

    public static string DesiredRepository(string project, TargetSpec target) =>
        $"{project}/state/{TargetId(target)}/desired";

    public static string StatusRepositoryPath(string project, TargetSpec target) =>
        StatusRepository.Derive(project, ToTargetConfig(target));

    public static TargetConfig ToTargetConfig(TargetSpec target) => new()
    {
        Provider = target.Provider,
        Region = target.Region,
        Arch = target.Arch,
        Selector = target.Selector,
    };

    public static TargetExpectation Expectation(string project, TargetSpec target) => new()
    {
        Project = project,
        Provider = target.Provider,
        Region = target.Region,
        Arch = target.Arch,
        Selector = target.Selector,
    };
}

/// <summary>Lists the configured <c>[cloud]</c> targets and their derived repository layout.</summary>
public static class TargetsCommand
{
    public static int Run(Manifest manifest, bool json, Reporter reporter) =>
        json ? RunJson(manifest, reporter) : RunText(manifest, reporter);

    public static int Run(CommandContext ctx, CliOptions options, Reporter reporter)
    {
        if (options.Positionals.Count > 0)
            throw new UsageException($"narwhal targets takes no arguments\n\n{Usage()}");
        return Run(ctx.Manifest, options.Json, reporter);
    }

    private static int RunText(Manifest manifest, Reporter reporter)
    {
        foreach (var (name, target) in Ordered(manifest))
        {
            var isDefault = manifest.Cloud.DefaultTarget == name;
            reporter.Raw($"{name}{(isDefault ? " (default)" : "")}");
            reporter.Raw($"  target id:     {DeployRepositories.TargetId(target.Target)}");
            reporter.Raw($"  provider:      {target.Target.Provider}");
            reporter.Raw($"  region:        {target.Target.Region}");
            reporter.Raw($"  arch:          {target.Target.Arch}");
            reporter.Raw($"  selector:      {Selector(target.Target.Selector)}");
            foreach (var rule in target.Target.Ingress)
                reporter.Raw($"  ingress:       {rule.Protocol}/{rule.Port} from {string.Join(", ", rule.Source)}");
            if (target.Target.Ingress.Count == 0)
                reporter.Raw("  ingress:       none");
            reporter.Raw($"  desired repo:  {DeployRepositories.DesiredRepository(manifest.Name, target.Target)}");
            reporter.Raw($"  status repo:   {DeployRepositories.StatusRepositoryPath(manifest.Name, target.Target)}");
            reporter.Raw($"  status keys:   {target.StatusKeys.Keys.Count}");
            if (target.PublicAddress is { } address)
                reporter.Raw($"  public address: {address}");
            if (target.FirewallId is { } firewall)
                reporter.Raw($"  firewall:      {firewall}");
        }

        return 0;
    }

    private static int RunJson(Manifest manifest, Reporter reporter)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartArray();
            foreach (var (name, target) in Ordered(manifest))
            {
                writer.WriteStartObject();
                writer.WriteString("name", name);
                writer.WriteBoolean("default", manifest.Cloud.DefaultTarget == name);
                writer.WriteString("target_id", DeployRepositories.TargetId(target.Target));
                writer.WriteString("provider", target.Target.Provider);
                writer.WriteString("region", target.Target.Region);
                writer.WriteString("arch", target.Target.Arch);
                writer.WriteStartObject("selector");
                foreach (var (key, value) in target.Target.Selector.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                    writer.WriteString(key, value);
                writer.WriteEndObject();
                writer.WriteStartArray("ingress");
                foreach (var rule in target.Target.Ingress)
                {
                    writer.WriteStartObject();
                    writer.WriteString("protocol", rule.Protocol);
                    writer.WriteNumber("port", rule.Port);
                    writer.WriteStartArray("sources");
                    foreach (var source in rule.Source)
                        writer.WriteStringValue(source);
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteString("desired_repository", DeployRepositories.DesiredRepository(manifest.Name, target.Target));
                writer.WriteString("status_repository", DeployRepositories.StatusRepositoryPath(manifest.Name, target.Target));
                writer.WriteStartArray("status_key_ids");
                foreach (var key in target.StatusKeys.Keys)
                    writer.WriteStringValue(key.KeyId);
                writer.WriteEndArray();
                if (target.PublicAddress is { } address)
                    writer.WriteString("public_address", address);
                if (target.FirewallId is { } firewall)
                    writer.WriteString("firewall_id", firewall);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        reporter.Data(Encoding.UTF8.GetString(buffer.ToArray()));
        return 0;
    }

    private static IOrderedEnumerable<KeyValuePair<string, CloudTarget>> Ordered(Manifest manifest)
    {
        if (manifest.Cloud.Targets.Count == 0)
            throw new UsageException("no [cloud] targets are configured; add a [cloud.targets.<name>] table first");

        return manifest.Cloud.Targets.OrderBy(pair => pair.Key, StringComparer.Ordinal);
    }

    private static string Selector(IReadOnlyDictionary<string, string> selector) =>
        string.Join(", ", selector.Select(pair => $"{pair.Key}={pair.Value}"));

    private static string Usage() => CommandLine.Usage(CommandLine.Find("targets")!);
}

using System.Text.Json;
using Narwhal.Cli;
using Narwhal.Commands;
using Xunit;

namespace Narwhal.Tests;

public class KeysCommandTests
{
    private static (int Exit, string Output) Run(CliOptions options, bool json = false)
    {
        var output = new StringWriter();
        var reporter = new Reporter(json, false, color: false, stdout: output, stderr: TextWriter.Null);
        return (KeysCommand.Run(options, reporter), output.ToString());
    }

    private static string TemporaryKeyPath()
    {
        var path = Path.Combine(Path.GetTempPath(), "narwhal-tests", Guid.NewGuid().ToString("n"), "prod.pem");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

    [Fact]
    public void GivenATemporaryDirectoryWhenKeysGenerateRunsThenTheKeyRoundTrips()
    {
        var path = TemporaryKeyPath();
        var options = CommandLine.Parse(["keys", "generate", "--out", path]);

        var (exit, output) = Run(options);
        var exported = Run(CommandLine.Parse(["keys", "export-public", "--key", path]));

        Assert.Equal(0, exit);
        Assert.True(File.Exists(path));
        Assert.Equal(0, exported.Exit);
        Assert.Contains("key id: ", output, StringComparison.Ordinal);
        Assert.Contains("trust entry: ", output, StringComparison.Ordinal);

        using var document = JsonDocument.Parse(
            exported.Output[exported.Output.IndexOf('{')..(exported.Output.LastIndexOf('}') + 1)]);
        var keyId = document.RootElement.GetProperty("key_id").GetString();
        Assert.NotNull(keyId);
        Assert.Contains(keyId, output, StringComparison.Ordinal);
        Assert.Contains(keyId, exported.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void GivenAGeneratedKeyWhenTheFileModeIsCheckedThenItIsPrivate()
    {
        if (OperatingSystem.IsWindows())
            return;

        var path = TemporaryKeyPath();
        Run(CommandLine.Parse(["keys", "generate", "--out", path]));

        var mode = File.GetUnixFileMode(path);
        Assert.Equal(System.IO.UnixFileMode.UserRead | System.IO.UnixFileMode.UserWrite, mode);
    }

    [Fact]
    public void GivenAnExistingKeyFileWhenGenerateRunsAgainWithoutForceThenItRefuses()
    {
        var path = TemporaryKeyPath();
        Run(CommandLine.Parse(["keys", "generate", "--out", path]));
        var original = File.ReadAllText(path);

        var error = Assert.Throws<UsageException>(
            () => Run(CommandLine.Parse(["keys", "generate", "--out", path])));

        Assert.Contains("already exists", error.Message, StringComparison.Ordinal);
        Assert.Contains("--force", error.Message, StringComparison.Ordinal);
        Assert.Equal(original, File.ReadAllText(path));
    }

    [Fact]
    public void GivenAnExistingKeyFileWhenGenerateRunsWithForceThenItOverwrites()
    {
        var path = TemporaryKeyPath();
        Run(CommandLine.Parse(["keys", "generate", "--out", path]));
        var original = File.ReadAllText(path);

        var (exit, _) = Run(CommandLine.Parse(["keys", "generate", "--out", path, "--force"]));

        Assert.Equal(0, exit);
        Assert.NotEqual(original, File.ReadAllText(path));
    }

    [Fact]
    public void GivenAMissingKeyFileWhenExportPublicRunsThenItFails()
    {
        var missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("n") + ".pem");

        var error = Assert.Throws<UsageException>(
            () => Run(CommandLine.Parse(["keys", "export-public", "--key", missing])));

        Assert.Contains("key file not found", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GivenNoSubcommandWhenKeysRunsThenItFails()
    {
        var error = Assert.Throws<UsageException>(() => Run(CommandLine.Parse(["keys"])));

        Assert.Contains("keys needs a subcommand", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GivenAnUnknownSubcommandWhenKeysRunsThenItFails()
    {
        var error = Assert.Throws<UsageException>(() => Run(CommandLine.Parse(["keys", "rotate"])));

        Assert.Contains("unknown keys subcommand 'rotate'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GivenExportPublicWhenJsonIsRequestedThenItEmitsKeyIdAndPublicKey()
    {
        var path = TemporaryKeyPath();
        Run(CommandLine.Parse(["keys", "generate", "--out", path]));

        var (_, output) = Run(CommandLine.Parse(["keys", "export-public", "--key", path]), json: true);

        using var document = JsonDocument.Parse(output);
        Assert.Equal(32, Convert.FromBase64String(document.RootElement.GetProperty("public_key").GetString()!).Length);
        Assert.Matches("^[0-9a-f]{16}$", document.RootElement.GetProperty("key_id").GetString()!);
    }
}

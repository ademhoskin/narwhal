using System.Runtime.InteropServices;
using System.Text;
using Narwhal.Cloud;
using Xunit;

namespace Narwhal.Tests;

public class OperatorSigningKeyTests
{
    [DllImport("libc", SetLastError = true)]
    private static extern int umask(int mask);

    private static int Umask(int mask) => OperatingSystem.IsWindows() ? mask : umask(mask);
    private static string TempPath(string fileName)
    {
        var directory = Path.Combine(Path.GetTempPath(), "narwhal-operator-key", Guid.NewGuid().ToString("n"));
        return Path.Combine(directory, fileName);
    }

    private static void Cleanup(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (directory is not null && Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public void GenerateDerivesPublicKeyAndKeyId()
    {
        var key = OperatorSigningKey.Generate();

        Assert.Equal(32, key.PublicKey.Length);
        Assert.Equal(KeyId.Derive(key.PublicKey), key.KeyId);
    }

    [Fact]
    public void SavesAndReloadsRoundTrip()
    {
        var path = TempPath("operator-key.pem");
        try
        {
            var key = OperatorSigningKey.Generate();
            key.Save(path);

            var loaded = OperatorSigningKey.Load(path);
            Assert.Equal(key.PublicKey, loaded.PublicKey);
            Assert.Equal(key.KeyId, loaded.KeyId);
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void PrivatePemHasTheExactShape()
    {
        var path = TempPath("operator-key.pem");
        try
        {
            OperatorSigningKey.FromSeed(CloudArtifactTestData.Seed1).Save(path);

            var lines = File.ReadAllLines(path);
            Assert.Equal("-----BEGIN PRIVATE KEY-----", lines[0]);
            Assert.Equal("-----END PRIVATE KEY-----", lines[^1]);
            Assert.True(lines.Length >= 3);

            var der = Convert.FromBase64String(string.Join("", lines[1..^1]));
            // 302e020100300506032b657004220420 followed by the 32-byte seed.
            Assert.Equal(48, der.Length);
            Assert.Equal("302e020100300506032b657004220420", Convert.ToHexStringLower(der[..16]));
            Assert.Equal(CloudArtifactTestData.Seed1, der[16..]);
            Assert.Equal(64, lines[1].Length);
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void SavedKeyFileIsMode0600OnUnix()
    {
        if (OperatingSystem.IsWindows())
            return;

        var path = TempPath("operator-key.pem");
        try
        {
            OperatorSigningKey.Generate().Save(path);

            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(path));
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void SavedKeyFileIsMode0600UnderAPermissiveUmaskOnUnix()
    {
        if (OperatingSystem.IsWindows())
            return;

        var path = TempPath("operator-key.pem");
        try
        {
            var previous = Umask(0);
            try
            {
                OperatorSigningKey.Generate().Save(path);

                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    File.GetUnixFileMode(path));
            }
            finally
            {
                Umask(previous);
            }
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void CreatedParentDirectoryIsMode0700OnUnix()
    {
        if (OperatingSystem.IsWindows())
            return;

        var path = TempPath("operator-key.pem");
        try
        {
            OperatorSigningKey.Generate().Save(path);

            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                new DirectoryInfo(Path.GetDirectoryName(path)!).UnixFileMode);
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Theory]
    [InlineData("bad-prefix")]
    [InlineData("truncated-der")]
    [InlineData("trailing-bytes")]
    [InlineData("bad-base64")]
    public void RejectsCorruptPrivatePem(string corruption)
    {
        var path = TempPath("operator-key.pem");
        try
        {
            var key = OperatorSigningKey.FromSeed(CloudArtifactTestData.Seed1);
            key.Save(path);

            var lines = File.ReadAllLines(path).ToList();
            var der = Convert.FromHexString("302e020100300506032b657004220420" + CloudArtifactTestData.Key1SeedHex);

            switch (corruption)
            {
                case "bad-prefix":
                    lines[0] = "-----BEGIN EC PRIVATE KEY-----";
                    break;
                case "truncated-der":
                    lines[1] = Convert.ToBase64String(der[..40]);
                    lines.RemoveAt(2);
                    break;
                case "trailing-bytes":
                    lines.Insert(lines.Count - 1, Convert.ToBase64String(new byte[1]));
                    break;
                case "bad-base64":
                    lines[1] = "not!!valid!!base64!!padding!!padding!!padding!!padding!!paddi";
                    lines.RemoveAt(2);
                    break;
            }

            File.WriteAllLines(path, lines);

            var error = Assert.Throws<CloudArtifactException>(() => OperatorSigningKey.Load(path));
            Assert.Equal(CloudArtifactErrorCodes.SignatureInvalid, error.Code);
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void RejectsAWrongLengthDer()
    {
        var path = TempPath("operator-key.pem");
        try
        {
            var der = new byte[16 + 31];
            var prefix = Convert.FromHexString("302e020100300506032b657004220420");
            prefix.CopyTo(der);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllLines(path, ["-----BEGIN PRIVATE KEY-----", Convert.ToBase64String(der), "-----END PRIVATE KEY-----"]);

            Assert.Throws<CloudArtifactException>(() => OperatorSigningKey.Load(path));
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void PublicKeyPemRoundTrips()
    {
        var path = TempPath("operator-key.pub.pem");
        try
        {
            var key = OperatorSigningKey.FromSeed(CloudArtifactTestData.Seed1);
            key.SavePublicKey(path);

            var lines = File.ReadAllLines(path);
            Assert.Equal("-----BEGIN PUBLIC KEY-----", lines[0]);
            Assert.Equal("-----END PUBLIC KEY-----", lines[^1]);

            var der = Convert.FromBase64String(string.Join("", lines[1..^1]));
            // 302a300506032b6570032100 followed by the 32-byte public key.
            Assert.Equal(44, der.Length);
            Assert.Equal("302a300506032b6570032100", Convert.ToHexStringLower(der[..12]));

            Assert.Equal(CloudArtifactTestData.PublicKey1, OperatorSigningKey.LoadPublicKey(path));
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void SignsTheDesiredDomainSeparator()
    {
        var key = OperatorSigningKey.FromSeed(CloudArtifactTestData.Seed1);
        var payload = Encoding.UTF8.GetBytes("""{"desired":true}""");

        var signature = key.SignDesiredPayload(payload);

        Assert.Equal(SignatureEnvelope.Ed25519Algorithm, signature.Algorithm);
        Assert.Equal(key.KeyId, signature.KeyId);
        Assert.Equal(64, signature.Signature.Length);

        var message = new byte[DesiredArtifactVerifier.DomainSeparator.Length + payload.Length];
        Encoding.ASCII.GetBytes(DesiredArtifactVerifier.DomainSeparator, message);
        payload.CopyTo(message.AsSpan(DesiredArtifactVerifier.DomainSeparator.Length));

        Assert.True(Ed25519.Verify(key.PublicKey, message, signature.Signature));
    }

    [Fact]
    public void SignatureFailsForADifferentPayload()
    {
        var key = OperatorSigningKey.FromSeed(CloudArtifactTestData.Seed1);
        var payload = Encoding.UTF8.GetBytes("""{"desired":true}""");
        var other = Encoding.UTF8.GetBytes("""{"desired":false}""");

        var signature = key.SignDesiredPayload(payload);

        var message = new byte[DesiredArtifactVerifier.DomainSeparator.Length + other.Length];
        Encoding.ASCII.GetBytes(DesiredArtifactVerifier.DomainSeparator, message);
        other.CopyTo(message.AsSpan(DesiredArtifactVerifier.DomainSeparator.Length));

        Assert.False(Ed25519.Verify(key.PublicKey, message, signature.Signature));
    }

    [Fact]
    public void TrustEntryMatchesTheTestShape()
    {
        var key = OperatorSigningKey.FromSeed(CloudArtifactTestData.Seed1);

        Assert.Equal(
            CloudArtifactTestData.TrustEntry(CloudArtifactTestData.PublicKey1),
            key.ToTrustEntry());
    }
}

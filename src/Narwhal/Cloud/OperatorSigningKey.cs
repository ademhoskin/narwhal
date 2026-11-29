// SPDX-License-Identifier: MIT
// Copyright (c) 2026 narwhal contributors
//
// The operator-side Ed25519 signing key for `narwhal deploy`, persisted as a
// PKCS#8 Ed25519 private key in PEM.

using System.Security.Cryptography;
using System.Text;

namespace Narwhal.Cloud;

/// <summary>The operator Ed25519 key that signs desired-artifact payloads.</summary>
public sealed class OperatorSigningKey
{
    // PKCS#8 EdPrivateKeyInfo for Ed25519: SEQUENCE { INTEGER 0, SEQUENCE {
    // OID 1.3.101.112 }, OCTET STRING { OCTET STRING (32-byte seed) } }.
    private static ReadOnlySpan<byte> PrivateDerPrefix =>
        [0x30, 0x2e, 0x02, 0x01, 0x00, 0x30, 0x05, 0x06, 0x03, 0x2b, 0x65, 0x70, 0x04, 0x22, 0x04, 0x20];

    // SubjectPublicKeyInfo for Ed25519: SEQUENCE { SEQUENCE { OID
    // 1.3.101.112 }, BIT STRING (32-byte public key) }.
    private static ReadOnlySpan<byte> PublicDerPrefix =>
        [0x30, 0x2a, 0x30, 0x05, 0x06, 0x03, 0x2b, 0x65, 0x70, 0x03, 0x21, 0x00];

    private const string PrivatePemBegin = "-----BEGIN PRIVATE KEY-----";
    private const string PrivatePemEnd = "-----END PRIVATE KEY-----";
    private const string PublicPemBegin = "-----BEGIN PUBLIC KEY-----";
    private const string PublicPemEnd = "-----END PUBLIC KEY-----";

    private readonly byte[] _seed;

    private OperatorSigningKey(byte[] seed)
    {
        _seed = seed;
        PublicKey = Ed25519.PublicKeyFromSeed(seed);
        KeyId = Cloud.KeyId.Derive(PublicKey);
    }

    public byte[] PublicKey { get; }

    public string KeyId { get; }

    /// <summary>Builds a key from a fresh 32-byte cryptographic random seed.</summary>
    public static OperatorSigningKey Generate()
    {
        Span<byte> seed = stackalloc byte[32];
        RandomNumberGenerator.Fill(seed);
        return new(seed.ToArray());
    }

    internal static OperatorSigningKey FromSeed(byte[] seed) => new(seed);

    /// <summary>Loads a PKCS#8 Ed25519 private key PEM, rejecting any deviation from the exact DER form.</summary>
    /// <exception cref="CloudArtifactException">The file is not an exact Ed25519 PKCS#8 PEM.</exception>
    public static OperatorSigningKey Load(string path)
    {
        var der = ReadPem(path, PrivatePemBegin, PrivatePemEnd);
        if (der.Length != PrivateDerPrefix.Length + 32 || !der.AsSpan(0, PrivateDerPrefix.Length).SequenceEqual(PrivateDerPrefix))
            throw Invalid($"{path} is not a PKCS#8 Ed25519 private key");

        return new(der.AsSpan(PrivateDerPrefix.Length, 32).ToArray());
    }

    /// <summary>Loads a public key PEM, returning the 32-byte Ed25519 public key.</summary>
    /// <exception cref="CloudArtifactException">The file is not an exact Ed25519 SubjectPublicKeyInfo PEM.</exception>
    public static byte[] LoadPublicKey(string path)
    {
        var der = ReadPem(path, PublicPemBegin, PublicPemEnd);
        if (der.Length != PublicDerPrefix.Length + 32 || !der.AsSpan(0, PublicDerPrefix.Length).SequenceEqual(PublicDerPrefix))
            throw Invalid($"{path} is not an Ed25519 public key");

        return der.AsSpan(PublicDerPrefix.Length, 32).ToArray();
    }

    /// <summary>Writes the private key as a mode 0600 PEM, creating the parent directory 0700 on Unix.</summary>
    public void Save(string path)
    {
        var der = new byte[PrivateDerPrefix.Length + _seed.Length];
        PrivateDerPrefix.CopyTo(der);
        _seed.CopyTo(der.AsSpan(PrivateDerPrefix.Length));
        WritePem(path, PrivatePemBegin, PrivatePemEnd, der, privateFile: true);
    }

    /// <summary>Writes the public key as a world-readable PEM, creating the parent directory 0700 on Unix.</summary>
    public void SavePublicKey(string path)
    {
        var der = new byte[PublicDerPrefix.Length + PublicKey.Length];
        PublicDerPrefix.CopyTo(der);
        PublicKey.CopyTo(der.AsSpan(PublicDerPrefix.Length));
        WritePem(path, PublicPemBegin, PublicPemEnd, der, privateFile: false);
    }

    /// <summary>The trust entry JSON member for this key, as consumed by the desired-artifact trust set.</summary>
    public string ToTrustEntry() =>
        $$"""{"key_id":"{{KeyId}}","public_key":"{{Convert.ToBase64String(PublicKey)}}"}""";

    /// <summary>Signs the domain-separated desired-artifact payload.</summary>
    public EnvelopeSignature SignDesiredPayload(ReadOnlySpan<byte> canonicalPayload)
    {
        var separator = DesiredArtifactVerifier.DomainSeparator;
        var message = new byte[Encoding.ASCII.GetByteCount(separator) + canonicalPayload.Length];
        var separatorLength = Encoding.ASCII.GetBytes(separator, message);
        canonicalPayload.CopyTo(message.AsSpan(separatorLength));

        return new EnvelopeSignature
        {
            Algorithm = SignatureEnvelope.Ed25519Algorithm,
            KeyId = KeyId,
            Signature = Ed25519.Sign(_seed, message),
        };
    }

    private static byte[] ReadPem(string path, string begin, string end)
    {
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw Invalid($"cannot read key file {path}: {e.Message}");
        }

        if (text.EndsWith('\n'))
            text = text[..^1];
        if (text.EndsWith('\r'))
            text = text[..^1];

        var lines = text.Split('\n');
        if (lines.Length < 3 || lines[0] != begin || lines[^1] != end)
            throw Invalid($"{path} is not a PEM document with a {begin} block");

        var base64 = new StringBuilder();
        for (var i = 1; i < lines.Length - 1; i++)
        {
            var line = lines[i].TrimEnd('\r');
            // PEM body lines are at most 64 characters, and only the final one may be shorter.
            if (line.Length is < 1 or > 64 || (i < lines.Length - 2 && line.Length != 64))
                throw Invalid($"{path} has a malformed PEM body");
            base64.Append(line);
        }

        if (!CloudEncoding.TryDecodeBase64(base64.ToString(), out var der))
            throw Invalid($"{path} has invalid base64 in its PEM body");

        return der;
    }

    private static void WritePem(string path, string begin, string end, byte[] der, bool privateFile)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
        {
            Directory.CreateDirectory(parent);
            if (!OperatingSystem.IsWindows())
                new DirectoryInfo(parent).UnixFileMode =
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        }

        var text = new StringBuilder();
        text.Append(begin).Append('\n');
        var base64 = Convert.ToBase64String(der);
        for (var offset = 0; offset < base64.Length; offset += 64)
        {
            text.Append(base64, offset, Math.Min(64, base64.Length - offset)).Append('\n');
        }

        text.Append(end).Append('\n');

        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            using var stream = new FileStream(path, options);
            using var writer = new StreamWriter(stream);
            writer.Write(text.ToString());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw Invalid($"cannot write key file {path}: {e.Message}");
        }

        if (!OperatingSystem.IsWindows())
        {
            // Private key material must not be readable by group or other, even under a permissive umask.
            File.SetUnixFileMode(
                path,
                privateFile
                    ? UnixFileMode.UserRead | UnixFileMode.UserWrite
                    : UnixFileMode.UserRead | UnixFileMode.UserWrite |
                      UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }
    }

    private static CloudArtifactException Invalid(string message) =>
        new(CloudArtifactErrorCodes.SignatureInvalid, message);
}

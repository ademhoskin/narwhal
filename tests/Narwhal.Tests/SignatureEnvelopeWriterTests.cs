using System.Text;
using Narwhal.Cloud;
using Xunit;

namespace Narwhal.Tests;

public class SignatureEnvelopeWriterTests
{
    private const string Digest =
        "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Fact]
    public void RoundTripsThroughTheParser()
    {
        var key = OperatorSigningKey.FromSeed(CloudArtifactTestData.Seed1);
        var other = OperatorSigningKey.FromSeed(CloudArtifactTestData.Seed2);
        var payload = Encoding.UTF8.GetBytes("""{"desired":true}""");

        var envelope = SignatureEnvelopeWriter.Write(
            CloudEncoding.Sha256Digest(payload),
            [key.SignDesiredPayload(payload), other.SignDesiredPayload(payload)]);

        var parsed = SignatureEnvelope.Parse(envelope);
        Assert.Equal(CloudEncoding.Sha256Digest(payload), parsed.PayloadDigest);
        Assert.Equal(2, parsed.Signatures.Count);
        Assert.Equal(key.KeyId, parsed.Signatures[0].KeyId);
        Assert.Equal(other.KeyId, parsed.Signatures[1].KeyId);
        Assert.Equal(key.SignDesiredPayload(payload).Signature, parsed.Signatures[0].Signature);
        Assert.Equal(SignatureEnvelope.Ed25519Algorithm, parsed.Signatures[1].Algorithm);
    }

    [Fact]
    public void WriteSingleRoundTrips()
    {
        var key = OperatorSigningKey.FromSeed(CloudArtifactTestData.Seed1);
        var payload = Encoding.UTF8.GetBytes("""{"desired":true}""");

        var envelope = SignatureEnvelopeWriter.WriteSingle(
            CloudEncoding.Sha256Digest(payload),
            key.SignDesiredPayload(payload));

        var parsed = SignatureEnvelope.Parse(envelope);
        var signature = Assert.Single(parsed.Signatures);
        Assert.Equal(key.KeyId, signature.KeyId);
        Assert.True(Ed25519.Verify(key.PublicKey, DomainSeparated(payload), signature.Signature));
    }

    [Fact]
    public void OutputIsCanonicalJson()
    {
        var key = OperatorSigningKey.FromSeed(CloudArtifactTestData.Seed1);
        var payload = Encoding.UTF8.GetBytes("""{"desired":true}""");

        var envelope = SignatureEnvelopeWriter.WriteSingle(Digest, key.SignDesiredPayload(payload));

        Assert.True(CanonicalJson.IsCanonical(envelope));
        Assert.Equal(
            $$"""{"payload_digest":"{{Digest}}","schema":"narwhal.signature/v1","signatures":[{"alg":"ed25519","key_id":"{{key.KeyId}}","sig":"{{CloudEncoding.ToBase64Url(key.SignDesiredPayload(payload).Signature)}}"}]}""",
            Encoding.UTF8.GetString(envelope));
    }

    [Fact]
    public void RejectsAnEmptySignatureList()
    {
        var error = Assert.Throws<CloudArtifactException>(
            () => SignatureEnvelopeWriter.Write(Digest, Array.Empty<EnvelopeSignature>()));

        Assert.Equal(CloudArtifactErrorCodes.SignatureInvalid, error.Code);
    }

    [Theory]
    [InlineData("")]
    [InlineData("sha256:short")]
    [InlineData("not-a-digest")]
    [InlineData("sha256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")]
    public void RejectsAMalformedDigest(string digest)
    {
        var key = OperatorSigningKey.FromSeed(CloudArtifactTestData.Seed1);
        var payload = Encoding.UTF8.GetBytes("""{"desired":true}""");

        var error = Assert.Throws<CloudArtifactException>(
            () => SignatureEnvelopeWriter.Write(digest, [key.SignDesiredPayload(payload)]));

        Assert.Equal(CloudArtifactErrorCodes.SignatureInvalid, error.Code);
    }

    [Fact]
    public void SignatureDoesNotVerifyAgainstADifferentPayload()
    {
        var key = OperatorSigningKey.FromSeed(CloudArtifactTestData.Seed1);
        var payload = Encoding.UTF8.GetBytes("""{"desired":true}""");
        var other = Encoding.UTF8.GetBytes("""{"desired":false}""");

        var envelope = SignatureEnvelopeWriter.WriteSingle(
            CloudEncoding.Sha256Digest(other),
            key.SignDesiredPayload(payload));

        var parsed = SignatureEnvelope.Parse(envelope);
        Assert.NotEqual(CloudEncoding.Sha256Digest(payload), parsed.PayloadDigest);
        Assert.False(Ed25519.Verify(key.PublicKey, DomainSeparated(other), Assert.Single(parsed.Signatures).Signature));
        Assert.True(Ed25519.Verify(key.PublicKey, DomainSeparated(payload), Assert.Single(parsed.Signatures).Signature));
    }

    private static byte[] DomainSeparated(ReadOnlySpan<byte> payload)
    {
        var message = new byte[DesiredArtifactVerifier.DomainSeparator.Length + payload.Length];
        Encoding.ASCII.GetBytes(DesiredArtifactVerifier.DomainSeparator, message);
        payload.CopyTo(message.AsSpan(DesiredArtifactVerifier.DomainSeparator.Length));
        return message;
    }
}

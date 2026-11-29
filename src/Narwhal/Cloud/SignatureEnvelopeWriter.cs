// SPDX-License-Identifier: MIT
// Copyright (c) 2026 narwhal contributors
//
// Writes the narwhal.signature/v1 envelope for desired-artifact payloads.

using System.Text.Json;

namespace Narwhal.Cloud;

/// <summary>Builds canonical <c>narwhal.signature/v1</c> envelope bytes.</summary>
public static class SignatureEnvelopeWriter
{
    /// <summary>Writes the canonical envelope for one or more signatures over a payload digest.</summary>
    /// <exception cref="CloudArtifactException">The digest is malformed or there are no signatures.</exception>
    public static byte[] Write(string payloadDigest, IEnumerable<EnvelopeSignature> signatures)
    {
        if (!CloudPatterns.Digest().IsMatch(payloadDigest))
            throw Invalid("payload digest is not a sha256 digest");

        var entries = signatures as IReadOnlyList<EnvelopeSignature> ?? signatures.ToList();
        if (entries.Count == 0)
            throw Invalid("signature envelope needs at least one signature");

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("schema", SignatureEnvelope.SchemaName);
            writer.WriteString("payload_digest", payloadDigest);
            writer.WriteStartArray("signatures");
            foreach (var signature in entries)
            {
                if (signature.Algorithm != SignatureEnvelope.Ed25519Algorithm ||
                    !CloudPatterns.KeyId().IsMatch(signature.KeyId) ||
                    signature.Signature.Length != 64)
                    throw Invalid("signature entry is not a valid Ed25519 signature");

                writer.WriteStartObject();
                writer.WriteString("alg", SignatureEnvelope.Ed25519Algorithm);
                writer.WriteString("key_id", signature.KeyId);
                writer.WriteString("sig", CloudEncoding.ToBase64Url(signature.Signature));
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return CanonicalJson.Canonicalize(buffer.ToArray());
    }

    /// <summary>Writes the canonical envelope for a single signature.</summary>
    public static byte[] WriteSingle(string payloadDigest, EnvelopeSignature signature) =>
        Write(payloadDigest, [signature]);

    private static CloudArtifactException Invalid(string message) =>
        new(CloudArtifactErrorCodes.SignatureInvalid, message);
}

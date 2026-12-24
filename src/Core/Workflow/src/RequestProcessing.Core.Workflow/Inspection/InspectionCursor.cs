using System.Security.Cryptography;
using System.Text.Json;

namespace RequestProcessing.Core.Workflow.Inspection;

/// <summary>Binds an encrypted keyset position to the exact query, live grant and visible evidence.</summary>
internal sealed class InspectionCursor
{
    private readonly byte[] key;

    /// <summary>Copies a host-owned random key dedicated to inspection tokens.</summary>
    internal InspectionCursor(byte[] secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        if (secret.Length != 32)
        {
            throw new ArgumentException("Expected a 256-bit inspection key.", nameof(secret));
        }
        key = secret.ToArray();
    }

    /// <summary>Captures the time used to evaluate age and the last returned stable sort key.</summary>
    internal sealed record Position(DateTimeOffset AsOfUtc, string After);

    /// <summary>Protects the query-specific position with fresh randomness on every page.</summary>
    internal string Seal(Position position, byte[] binding)
    {
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(position);
        byte[] envelope = new byte[28 + plain.Length];
        RandomNumberGenerator.Fill(envelope.AsSpan(0, 12));
        using var cipher = new AesGcm(key, 16);
        cipher.Encrypt(envelope.AsSpan(0, 12), plain, envelope.AsSpan(28), envelope.AsSpan(12, 16), binding);
        return System.Buffers.Text.Base64Url.EncodeToString(envelope);
    }

    /// <summary>Rejects altered, non-canonical, cross-query and expired continuations uniformly.</summary>
    internal Position Open(string? token, byte[] binding, DateTimeOffset now)
    {
        if (token == null)
        {
            return new(now, "");
        }
        if (token.Length is > 40 and <= 1024)
        {
            try
            {
                var bytes = System.Buffers.Text.Base64Url.DecodeFromChars(token);
                if (System.Buffers.Text.Base64Url.EncodeToString(bytes) == token)
                {
                    byte[] plain = new byte[bytes.Length - 28];
                    using var cipher = new AesGcm(key, 16);
                    cipher.Decrypt(bytes.AsSpan(0, 12), bytes.AsSpan(28), bytes.AsSpan(12, 16), plain, binding);
                    if (JsonSerializer.Deserialize<Position>(plain) is { } position &&
                        now >= position.AsOfUtc && now - position.AsOfUtc < TimeSpan.FromMinutes(5))
                    {
                        return position;
                    }
                }
            }
            catch (Exception e) when (e is CryptographicException or FormatException or JsonException or ArgumentException)
            {
                // Keep the refusal identical regardless of the failed check.
            }
        }
        throw new InspectionFailure("restart-page");
    }
}

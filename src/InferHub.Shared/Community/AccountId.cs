using System.Security.Cryptography;
using System.Text;

namespace InferHub.Shared.Community;

/// <summary>
/// Phase 175 D3: who points belong to — <c>ih1</c> and 39 characters of base32 over 20 bytes of the SHA-256 of a P-256 public
/// key and a 4-byte check. Derived from a key its owner holds, so spending or paying out can later be proved by a signature
/// rather than by the coordinator's word; the check turns a mistyped account into a start-up error.
/// </summary>
public static class AccountId
{
    public const string Prefix = "ih1";

    /// <summary>Where the points of an earning come from while nobody pays for the work yet.</summary>
    public const string Issuance = "issuance";

    /// <summary>
    /// Phase 177 D4: where what payers spent goes before the nodes that did the work are paid from it, in the same window — so no
    /// entry pairs a payer with a node, and it is back at zero at the end of every window.
    /// </summary>
    public const string Clearing = "clearing";

    /// <summary>Phase 182 D3: where points paid out of the book go. What it holds is everything ever withdrawn; nothing leaves it.</summary>
    public const string Settled = "settled";

    private const string Alphabet = "abcdefghijklmnopqrstuvwxyz234567";
    private const int BodyBytes = 20;
    private const int CheckBytes = 4;
    private const int EncodedLength = 39;

    public static string FromPublicKey(ReadOnlySpan<byte> subjectPublicKeyInfo)
    {
        var payload = new byte[BodyBytes + CheckBytes];
        SHA256.HashData(subjectPublicKeyInfo).AsSpan(0, BodyBytes).CopyTo(payload);
        Check(payload.AsSpan(0, BodyBytes)).CopyTo(payload, BodyBytes);
        return Prefix + Encode(payload);
    }

    /// <summary>The account as it is kept (lowercase, trimmed), or null when it is not one.</summary>
    public static string? Normalize(string? value)
    {
        var id = value?.Trim().ToLowerInvariant();

        if (id is null || id.Length != Prefix.Length + EncodedLength || !id.StartsWith(Prefix, StringComparison.Ordinal)
            || Decode(id.AsSpan(Prefix.Length)) is not { } payload)
        {
            return null;
        }

        // Encoding again catches the unused bits of the last character: one account, one spelling.
        return payload.AsSpan(BodyBytes).SequenceEqual(Check(payload.AsSpan(0, BodyBytes))) && Prefix + Encode(payload) == id ? id : null;
    }

    private static byte[] Check(ReadOnlySpan<byte> body) =>
        SHA256.HashData([.. Encoding.ASCII.GetBytes(Prefix), .. body])[..CheckBytes];

    private static string Encode(ReadOnlySpan<byte> bytes)
    {
        var text = new StringBuilder(EncodedLength);
        var buffer = 0;
        var bits = 0;

        foreach (var b in bytes)
        {
            buffer = (buffer << 8) | b;
            bits += 8;

            while (bits >= 5)
            {
                bits -= 5;
                text.Append(Alphabet[(buffer >> bits) & 31]);
            }

            buffer &= (1 << bits) - 1;
        }

        if (bits > 0)
        {
            text.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        }

        return text.ToString();
    }

    private static byte[]? Decode(ReadOnlySpan<char> text)
    {
        var bytes = new byte[BodyBytes + CheckBytes];
        var buffer = 0;
        var bits = 0;
        var at = 0;

        foreach (var c in text)
        {
            var value = Alphabet.IndexOf(c);

            if (value < 0)
            {
                return null;
            }

            buffer = (buffer << 5) | value;
            bits += 5;

            if (bits >= 8)
            {
                bits -= 8;

                if (at == bytes.Length)
                {
                    return null;
                }

                bytes[at++] = (byte)(buffer >> bits);
                buffer &= (1 << bits) - 1;
            }
        }

        return at == bytes.Length ? bytes : null;
    }
}

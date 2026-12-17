using System.Globalization;
using System.Security.Cryptography;

namespace InferHub.Shared.Community;

/// <summary>
/// Phase 177 D1: an account's word that requests carrying this may spend its points at one coordinator until a time. Made by
/// whoever holds the account's key — a node does it on its control API — and sent as <c>X-InferHub-Points</c>, a static header
/// every client library can add. It proves the key, not the request: anyone holding the token spends with it until it expires,
/// which is why it names one coordinator and why that coordinator takes no token that lives long.
/// </summary>
/// <param name="Key">The account's public key (SubjectPublicKeyInfo, base64). The account is derived from it, never sent beside it.</param>
/// <param name="Hub">The fingerprint of the receipt key of the one coordinator that takes it (<see cref="PointsReceipt.Fingerprint"/>).</param>
public sealed record PointsToken(string Key, string Account, string Hub, DateTimeOffset Expires)
{
    public const string Prefix = "ihp1";

    /// <summary><c>ihp1.&lt;key&gt;.&lt;hub&gt;.&lt;expires, unix seconds&gt;.&lt;signature&gt;</c>, base64url where it is base64.</summary>
    public static string Create(ECDsa key, string hub, DateTimeOffset expires)
    {
        var publicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        var seconds = expires.ToUnixTimeSeconds();
        var signature = key.SignData(Signed(publicKey, hub, seconds), HashAlgorithmName.SHA256);
        return string.Join('.', Prefix, Url(publicKey), hub, seconds.ToString(CultureInfo.InvariantCulture), Url(Convert.ToBase64String(signature)));
    }

    /// <summary>The token, when it is one and its key signed it; otherwise null and why.</summary>
    public static PointsToken? Read(string? text, out string problem)
    {
        var parts = text?.Trim().Split('.') ?? [];

        if (parts.Length != 5 || parts[0] != Prefix || parts[2].Length == 0
            || !long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
        {
            problem = $"it is not a points token ({Prefix}.<key>.<coordinator>.<expires>.<signature>)";
            return null;
        }

        try
        {
            var publicKey = Base64(parts[1]);
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);

            if (key.KeySize != 256 || !key.VerifyData(Signed(publicKey, parts[2], seconds), Convert.FromBase64String(Base64(parts[4])), HashAlgorithmName.SHA256))
            {
                problem = "its signature does not match it";
                return null;
            }

            problem = "";
            return new PointsToken(publicKey, AccountId.FromPublicKey(Convert.FromBase64String(publicKey)), parts[2],
                DateTimeOffset.FromUnixTimeSeconds(seconds));
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            problem = "its key or its signature cannot be read";
            return null;
        }
    }

    /// <summary>Why the coordinator whose fingerprint is <paramref name="hub"/> does not take it now; null when it does.</summary>
    public string? Problem(string hub, DateTimeOffset now, TimeSpan longest) =>
        Hub != hub ? $"it was made for another coordinator ({Hub}); this one is {hub}"
        : Expires <= now ? $"it expired at {Expires:u}"
        : Expires - now > longest ? $"it lives until {Expires:u}, and this coordinator takes none that lives longer than {longest.TotalDays:0.##} days"
        : null;

    private static byte[] Signed(string publicKey, string hub, long expires)
    {
        var fields = new HashedFields("inferhub-points-token-v1");
        fields.Add(publicKey);
        fields.Add(hub);
        fields.Add(expires);
        return fields.Bytes();
    }

    private static string Url(string base64) => base64.TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Base64(string url)
    {
        var text = url.Replace('-', '+').Replace('_', '/');
        return text.PadRight(text.Length + ((4 - (text.Length % 4)) % 4), '=');
    }
}

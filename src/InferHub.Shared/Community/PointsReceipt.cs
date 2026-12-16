using System.Security.Cryptography;

namespace InferHub.Shared.Community;

/// <summary>
/// Phase 176 D5: a coordinator's signed word about one account — what it had when the book ended at <paramref name="Seq"/> with
/// <paramref name="Hash"/>. The chain makes that one hash stand for every entry before it, so a node needs only its last receipt:
/// the next one repeats what the book has at that entry, and a book rewritten in between cannot repeat it.
/// </summary>
/// <param name="Key">The coordinator's public key (SubjectPublicKeyInfo, base64).</param>
/// <param name="KnownSeq">The entry of the receipt the asker already had; 0 when it had none.</param>
/// <param name="KnownHash">What the book has there now; null when it has no such entry any more.</param>
/// <param name="Signature">ECDSA P-256 over SHA-256 of the fields before it, r and s side by side, base64.</param>
public sealed record PointsReceipt(
    string Key,
    string Account,
    long MicroPoints,
    long Seq,
    string Hash,
    DateTimeOffset At,
    long KnownSeq,
    string? KnownHash,
    string Signature)
{
    public static PointsReceipt Sign(ECDsa key, string account, long microPoints, long seq, string hash, DateTimeOffset at, long knownSeq, string? knownHash)
    {
        var receipt = new PointsReceipt(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()), account, microPoints, seq, hash,
            DateTimeOffset.FromUnixTimeMilliseconds(at.ToUnixTimeMilliseconds()), knownSeq, knownHash, "");
        return receipt with { Signature = Convert.ToBase64String(key.SignData(receipt.Signed(), HashAlgorithmName.SHA256)) };
    }

    /// <summary>A key in a form people can compare: the first 32 characters of its SHA-256.</summary>
    public static string Fingerprint(string key) => Convert.ToHexStringLower(SHA256.HashData(Convert.FromBase64String(key)))[..32];

    /// <summary>Whether the key in it really signed it. A receipt that fails this proves nothing about anybody.</summary>
    public bool IsSigned()
    {
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(Key), out _);
            return key.VerifyData(Signed(), Convert.FromBase64String(Signature), HashAlgorithmName.SHA256);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentNullException)
        {
            return false;
        }
    }

    /// <summary>Why <paramref name="next"/>, asked for with this receipt in hand, cannot be about the same book; null when it can.</summary>
    public string? Contradiction(PointsReceipt next) =>
        next.Key != Key ? "the coordinator signs with another key"
        : next.KnownSeq != Seq ? $"the coordinator was asked about entry {Seq} and answered about entry {next.KnownSeq}"
        : next.KnownHash is null || next.Seq < Seq ? $"the book no longer has entry {Seq}"
        : next.KnownHash != Hash || (next.Seq == Seq && next.Hash != Hash) ? $"the book was changed at or before entry {Seq}"
        : next.Seq == Seq && next.MicroPoints != MicroPoints ? $"the same book gives the account another balance at entry {Seq}"
        : null;

    private byte[] Signed()
    {
        var fields = new HashedFields("inferhub-receipt-v1");
        fields.Add(Key);
        fields.Add(Account);
        fields.Add(MicroPoints);
        fields.Add(Seq);
        fields.Add(Hash);
        fields.Add(At.ToUnixTimeMilliseconds());
        fields.Add(KnownSeq);
        fields.Add(KnownHash ?? "");
        return fields.Bytes();
    }
}

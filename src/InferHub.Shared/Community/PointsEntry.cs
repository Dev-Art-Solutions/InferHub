using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace InferHub.Shared.Community;

/// <summary>What an earning was for: counts over one window, never a request and never who sent it (rule 7).</summary>
public sealed record PointsWork(string Model, string Kind, long Requests, long PromptTokens, long GeneratedTokens);

/// <summary>
/// Phase 175 D4: one line of the book — <paramref name="MicroPoints"/> moved from one account to another. Every entry has
/// both sides, so the balances always sum to zero and a later payer replaces <see cref="AccountId.Issuance"/>, not the book.
/// </summary>
/// <param name="Previous">The hash of the entry before it; 64 zeros for the first.</param>
public sealed record PointsEntry(
    long Seq,
    DateTimeOffset At,
    string Type,
    string From,
    string To,
    long MicroPoints,
    PointsWork? Work,
    string Previous,
    string Hash)
{
    public const string Earn = "earn";
}

/// <summary>
/// Phase 175 D4: each entry's hash covers the one before it, so one hash fixes everything up to it. Plain SHA-256 over
/// length-prefixed fields rather than over JSON — anyone can verify a book in any language, with no hub and no serializer's
/// opinion about spacing.
/// </summary>
public static class PointsChain
{
    public const long MicroPerPoint = 1_000_000;

    public static readonly string Genesis = new('0', 64);

    public static PointsEntry Seal(long seq, DateTimeOffset at, string type, string from, string to, long microPoints, PointsWork? work, string previous)
    {
        // Milliseconds: what is hashed is exactly what a reader of the file can write down again.
        var when = DateTimeOffset.FromUnixTimeMilliseconds(at.ToUnixTimeMilliseconds());
        var entry = new PointsEntry(seq, when, type, from, to, microPoints, work, previous, "");
        return entry with { Hash = HashOf(entry) };
    }

    public static string HashOf(PointsEntry entry)
    {
        var text = new StringBuilder("inferhub-points-v1");

        void Add(string value) => text.Append('|').Append(Encoding.UTF8.GetByteCount(value).ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
        void Number(long value) => Add(value.ToString(CultureInfo.InvariantCulture));

        Number(entry.Seq);
        Number(entry.At.ToUnixTimeMilliseconds());
        Add(entry.Type);
        Add(entry.From);
        Add(entry.To);
        Number(entry.MicroPoints);

        if (entry.Work is { } work)
        {
            Add(work.Model);
            Add(work.Kind);
            Number(work.Requests);
            Number(work.PromptTokens);
            Number(work.GeneratedTokens);
        }

        Add(entry.Previous);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    /// <summary>Why <paramref name="entry"/> cannot follow an entry numbered <paramref name="lastSeq"/> with that hash, or null when it can.</summary>
    public static string? Problem(PointsEntry entry, long lastSeq, string lastHash) =>
        entry.Seq != lastSeq + 1 ? $"entry {entry.Seq} follows entry {lastSeq}"
        : entry.Previous != lastHash ? $"entry {entry.Seq} does not follow the entry before it"
        : entry.MicroPoints <= 0 ? $"entry {entry.Seq} moves {entry.MicroPoints} micro-points"
        : HashOf(entry) != entry.Hash ? $"entry {entry.Seq} was changed after it was written"
        : null;
}

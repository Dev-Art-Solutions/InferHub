using System.Security.Cryptography;

namespace InferHub.Shared.Community;

/// <summary>
/// Phase 182 D2: one account in a statement — what it had when the period ended, and all it had withdrawn by then. A payout contract
/// can pay either way: the balance, or everything withdrawn so far less what it already paid.
/// </summary>
public sealed record PointsLeaf(string Account, long MicroPoints, long Withdrawn)
{
    public string Hash()
    {
        var fields = new HashedFields("inferhub-statement-leaf-v1");
        fields.Add(Account);
        fields.Add(MicroPoints);
        fields.Add(Withdrawn);
        return Convert.ToHexStringLower(SHA256.HashData([0, .. fields.Bytes()]));
    }
}

/// <summary>One step from a leaf to the root: the hash beside it, and whether that hash stands on the left.</summary>
public sealed record ProofStep(string Hash, bool Left);

/// <summary>
/// Phase 182 D1: a coordinator's signed word about its whole book at the end of a period — the last entry before <see cref="End"/>,
/// its hash, and the root of a tree over every account's balance. Published to anybody, one line per period, so two owners shown
/// two books can tell; each account proves its own line against <see cref="Root"/> with <see cref="StatementTree.Proof"/>.
/// </summary>
/// <param name="Number">1 for the first statement of a book, one more for each after it.</param>
/// <param name="Start">Where the period begins: the previous statement's end, so no time falls between two statements.</param>
/// <param name="Seq">The last entry the statement covers, and every one before it: the last written before <paramref name="End"/>.</param>
/// <param name="BookHash">That entry's hash, which fixes every entry before it (175 D4).</param>
/// <param name="Accounts">How many leaves the tree has: every account that appears in the book up to <paramref name="Seq"/>.</param>
/// <param name="Issued">What <see cref="AccountId.Issuance"/> is down by: every point ever put into the book.</param>
/// <param name="Withdrawn">What <see cref="AccountId.Settled"/> holds: every point ever paid out of it.</param>
public sealed record PointsStatement(
    long Number,
    string Key,
    DateTimeOffset Start,
    DateTimeOffset End,
    long Seq,
    string BookHash,
    string Root,
    int Accounts,
    long Issued,
    long Withdrawn,
    DateTimeOffset At,
    string Signature)
{
    public static PointsStatement Sign(ECDsa key, long number, DateTimeOffset start, DateTimeOffset end, long seq, string bookHash,
        IReadOnlyList<PointsLeaf> leaves, DateTimeOffset at)
    {
        static DateTimeOffset Ms(DateTimeOffset t) => DateTimeOffset.FromUnixTimeMilliseconds(t.ToUnixTimeMilliseconds());

        var statement = new PointsStatement(number, Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()), Ms(start), Ms(end), seq, bookHash,
            StatementTree.Root(leaves), leaves.Count,
            -leaves.FirstOrDefault(l => l.Account == AccountId.Issuance)?.MicroPoints ?? 0,
            leaves.FirstOrDefault(l => l.Account == AccountId.Settled)?.MicroPoints ?? 0,
            Ms(at), "");
        return statement with { Signature = Convert.ToBase64String(key.SignData(statement.Signed(), HashAlgorithmName.SHA256)) };
    }

    /// <summary>Whether the key in it really signed it. Which key that should be is the reader's to know (its fingerprint).</summary>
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

    /// <summary>Why <paramref name="next"/> cannot be the statement after this one of the same book; null when it can.</summary>
    public string? Gap(PointsStatement next) =>
        next.Key != Key ? $"statement {next.Number} is signed with another key"
        : next.Number != Number + 1 ? $"statement {next.Number} follows statement {Number}"
        : next.Start != End ? $"statement {next.Number} starts at {next.Start:O}, not where statement {Number} ended"
        : next.Seq < Seq ? $"statement {next.Number} covers fewer entries than statement {Number}"
        : null;

    private byte[] Signed()
    {
        var fields = new HashedFields("inferhub-statement-v1");
        fields.Add(Number);
        fields.Add(Key);
        fields.Add(Start.ToUnixTimeMilliseconds());
        fields.Add(End.ToUnixTimeMilliseconds());
        fields.Add(Seq);
        fields.Add(BookHash);
        fields.Add(Root);
        fields.Add(Accounts);
        fields.Add(Issued);
        fields.Add(Withdrawn);
        fields.Add(At.ToUnixTimeMilliseconds());
        return fields.Bytes();
    }
}

/// <summary>
/// Phase 182 D2: a tree over the leaves in account order. A leaf is SHA-256 of a 0 byte and its fields, a node SHA-256 of a 1 byte and
/// its two children, and an odd one at the end of a level goes up as it is — so no leaf can pass for a node, and no account appears twice.
/// Everything a contract or a script needs to check a line, with no hub.
/// </summary>
public static class StatementTree
{
    public static string Root(IReadOnlyList<PointsLeaf> leaves)
    {
        if (leaves.Count == 0)
        {
            return PointsChain.Genesis;
        }

        var level = leaves.Select(l => l.Hash()).ToList();

        while (level.Count > 1)
        {
            level = Up(level);
        }

        return level[0];
    }

    /// <summary>The steps from the leaf at <paramref name="index"/> to the root.</summary>
    public static IReadOnlyList<ProofStep> Proof(IReadOnlyList<PointsLeaf> leaves, int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, leaves.Count);

        var steps = new List<ProofStep>();
        var level = leaves.Select(l => l.Hash()).ToList();

        while (level.Count > 1)
        {
            var sibling = index ^ 1;

            // The odd one at the end has nobody beside it and goes up as it is: no step.
            if (sibling < level.Count)
            {
                steps.Add(new ProofStep(level[sibling], Left: sibling < index));
            }

            level = Up(level);
            index /= 2;
        }

        return steps;
    }

    /// <summary>Whether the leaf, with these steps, ends at the statement's root. The signature is checked apart: <see cref="PointsStatement.IsSigned"/>.</summary>
    public static bool Verify(string root, PointsLeaf leaf, IEnumerable<ProofStep> steps)
    {
        var hash = leaf.Hash();

        foreach (var step in steps)
        {
            hash = step.Left ? Node(step.Hash, hash) : Node(hash, step.Hash);
        }

        return hash == root;
    }

    /// <summary>
    /// The leaves the entries add up to: every account that appears, in ordinal order, with what it has and what it withdrew. Feed it the
    /// book up to a statement's <see cref="PointsStatement.Seq"/> and the root comes out the same, or the book is not the one signed.
    /// </summary>
    public static IReadOnlyList<PointsLeaf> Leaves(IEnumerable<PointsEntry> entries)
    {
        var tally = new PointsTally();

        foreach (var entry in entries)
        {
            tally.Add(entry);
        }

        return tally.Leaves();
    }

    private static List<string> Up(List<string> level)
    {
        var next = new List<string>((level.Count + 1) / 2);

        for (var i = 0; i < level.Count; i += 2)
        {
            next.Add(i + 1 < level.Count ? Node(level[i], level[i + 1]) : level[i]);
        }

        return next;
    }

    private static string Node(string left, string right) =>
        Convert.ToHexStringLower(SHA256.HashData([1, .. Convert.FromHexString(left), .. Convert.FromHexString(right)]));
}

/// <summary>Phase 182: balances and withdrawals added up entry by entry, so a reader checks every statement of a book in one pass.</summary>
public sealed class PointsTally
{
    private readonly SortedDictionary<string, (long Balance, long Withdrawn)> accounts = new(StringComparer.Ordinal);

    public void Add(PointsEntry entry)
    {
        var from = accounts.GetValueOrDefault(entry.From);
        accounts[entry.From] = (from.Balance - entry.MicroPoints, from.Withdrawn + (entry.Type == PointsEntry.Withdraw ? entry.MicroPoints : 0));
        var to = accounts.GetValueOrDefault(entry.To);
        accounts[entry.To] = (to.Balance + entry.MicroPoints, to.Withdrawn);
    }

    public IReadOnlyList<PointsLeaf> Leaves() => accounts.Select(a => new PointsLeaf(a.Key, a.Value.Balance, a.Value.Withdrawn)).ToArray();
}

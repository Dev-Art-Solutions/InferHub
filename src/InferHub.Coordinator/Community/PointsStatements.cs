using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InferHub.Shared.Community;

namespace InferHub.Coordinator.Community;

/// <summary>A statement, one account's line in it, and the steps from that line to the statement's root.</summary>
public sealed record StatementProof(PointsStatement Statement, PointsLeaf Leaf, IReadOnlyList<ProofStep> Proof);

/// <summary>
/// Phase 182 D1: the book's statements, one per period, in <c>statements.jsonl</c> beside it. Written once, when a period is over, and
/// never changed; opening them checks each one against the book, and a book that no longer says what was signed stops the start, as a
/// book that does not add up does (175 D4). The book's lock is held around every call that writes.
/// </summary>
public sealed class PointsStatements
{
    public const string FileName = "statements.jsonl";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly string path;
    private readonly ECDsa key;
    private readonly long periodMs;
    private readonly ILogger logger;
    private readonly List<PointsStatement> list = [];
    private readonly object cacheGate = new();
    private (long Number, IReadOnlyList<PointsLeaf> Leaves)? cached;

    public PointsStatements(string directory, ECDsa key, int periodHours, ILogger logger)
    {
        path = Path.Combine(directory, FileName);
        this.key = key;
        periodMs = periodHours * 3_600_000L;
        this.logger = logger;
    }

    public PointsStatement? Latest
    {
        get
        {
            lock (list)
            {
                return list.Count == 0 ? null : list[^1];
            }
        }
    }

    /// <summary>
    /// Reads the file and checks it against <paramref name="book"/> in one pass: signed by this key, numbered and joined without a gap, and
    /// each root, hash and total what the entries up to its <see cref="PointsStatement.Seq"/> add up to.
    /// </summary>
    public void Load(IEnumerable<PointsEntry> book)
    {
        if (!File.Exists(path))
        {
            return;
        }

        DropCutLine();
        var own = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        var tally = new PointsTally();
        using var entries = book.GetEnumerator();
        var last = (Seq: 0L, Hash: PointsChain.Genesis);
        PointsStatement? previous = null;
        var line = 0;

        foreach (var text in File.ReadLines(path, Encoding.UTF8).Where(l => l.Length > 0))
        {
            line++;
            var statement = Parse(text);
            var problem = statement is null ? $"line {line} is not a statement"
                : !statement.IsSigned() ? $"statement {statement.Number} does not match its signature"
                : statement.Key != own ? $"statement {statement.Number} is signed with another key than the one beside the book"
                : previous is null ? (statement.Number != 1 ? $"the first statement is numbered {statement.Number}" : null)
                : previous.Gap(statement);

            while (problem is null && last.Seq < statement!.Seq)
            {
                if (!entries.MoveNext())
                {
                    problem = $"statement {statement.Number} covers entry {statement.Seq}, and the book ends at entry {last.Seq}";
                    break;
                }

                tally.Add(entries.Current);
                last = (entries.Current.Seq, entries.Current.Hash);
            }

            if (problem is null)
            {
                var leaves = tally.Leaves();
                problem = last.Hash != statement!.BookHash ? $"the book has another entry {statement.Seq} than statement {statement.Number} signed"
                    : StatementTree.Root(leaves) != statement.Root || leaves.Count != statement.Accounts
                        ? $"the balances at entry {statement.Seq} are not the ones statement {statement.Number} signed"
                    : null;
            }

            if (problem is not null)
            {
                throw new InvalidOperationException(
                    $"The statements {path} do not agree with the points book: {problem}. Nothing was changed. Put back the book they were "
                    + "signed from; moving the statements away starts them again at 1, and whoever kept the old ones will see it.");
            }

            list.Add(statement!);
            previous = statement;
        }
    }

    /// <summary>
    /// Writes the statement of every period that is over and has none: one statement from where the last ended to the last whole period
    /// before <paramref name="now"/>, so a hub that was down writes one over the gap, never one for a period still running. The first starts
    /// at the period of the book's first entry.
    /// </summary>
    public PointsStatement? CloseDue(DateTimeOffset now, IEnumerable<PointsEntry> book)
    {
        var end = Floor(now);
        var latest = Latest;
        var tally = new PointsTally();
        var covered = (Seq: latest?.Seq ?? 0, Hash: latest?.BookHash ?? PointsChain.Genesis);
        DateTimeOffset? start = latest?.End;

        if (start >= end)
        {
            return null;
        }

        foreach (var entry in book)
        {
            start ??= Floor(entry.At);

            // What was written after the end belongs to the next statement: the first entry dated at or after it closes this one.
            if (entry.At >= end || start >= end)
            {
                break;
            }

            tally.Add(entry);
            covered = (entry.Seq, entry.Hash);
        }

        if (start is null || start >= end)
        {
            return null;
        }

        var leaves = tally.Leaves();
        var statement = PointsStatement.Sign(key, (latest?.Number ?? 0) + 1, start.Value, end, covered.Seq, covered.Hash, leaves, now);
        Append(statement);

        lock (list)
        {
            list.Add(statement);
        }

        lock (cacheGate)
        {
            cached = (statement.Number, leaves);
        }

        logger.LogInformation("Statement {Number} signed: {Start:O} to {End:O}, the book to entry {Seq}, {Accounts} accounts, root {Root}",
            statement.Number, statement.Start, statement.End, statement.Seq, statement.Accounts, statement.Root);
        return statement;
    }

    public IReadOnlyList<PointsStatement> After(long number, int limit)
    {
        lock (list)
        {
            return list.Where(s => s.Number > number).Take(Math.Clamp(limit, 1, 1000)).ToArray();
        }
    }

    public PointsStatement? Get(long number)
    {
        lock (list)
        {
            return number >= 1 && number <= list.Count ? list[(int)number - 1] : null;
        }
    }

    /// <summary>
    /// The account's line in statement <paramref name="number"/> and its way to the root; null when there is no such statement. An account
    /// the book had never named by then gets no line: there is nothing to prove, and a proof of zero would be a line the tree does not have.
    /// </summary>
    public StatementProof? Proof(long number, string account, Func<IEnumerable<PointsEntry>> book, out bool unknownAccount)
    {
        unknownAccount = false;

        if (Get(number) is not { } statement)
        {
            return null;
        }

        IReadOnlyList<PointsLeaf>? leaves = null;

        lock (cacheGate)
        {
            if (cached is { } c && c.Number == number)
            {
                leaves = c.Leaves;
            }
        }

        if (leaves is null)
        {
            leaves = StatementTree.Leaves(book().TakeWhile(e => e.Seq <= statement.Seq));

            lock (cacheGate)
            {
                cached = (number, leaves);
            }
        }

        var index = -1;

        for (var i = 0; i < leaves.Count && index < 0; i++)
        {
            index = leaves[i].Account == account ? i : -1;
        }

        if (index < 0)
        {
            unknownAccount = true;
            return null;
        }

        return new StatementProof(statement, leaves[index], StatementTree.Proof(leaves, index));
    }

    private DateTimeOffset Floor(DateTimeOffset at) => DateTimeOffset.FromUnixTimeMilliseconds(at.ToUnixTimeMilliseconds() / periodMs * periodMs);

    private void Append(PointsStatement statement)
    {
        using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        stream.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(statement, Json) + "\n"));
        stream.Flush(flushToDisk: true);
    }

    /// <summary>A statement cut short by a crash was never shown to anybody; the next write signs that period again.</summary>
    private void DropCutLine()
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        var end = stream.Length;

        while (end > 0)
        {
            stream.Position = end - 1;

            if (stream.ReadByte() == '\n')
            {
                break;
            }

            end--;
        }

        if (end != stream.Length)
        {
            logger.LogWarning("The last line of {Path} was cut short; it is dropped and that period is signed again", path);
            stream.SetLength(end);
            stream.Flush(flushToDisk: true);
        }
    }

    private static PointsStatement? Parse(string line)
    {
        try
        {
            return JsonSerializer.Deserialize<PointsStatement>(line, Json) is { Key: not null, BookHash: not null, Root: not null, Signature: not null } s ? s : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

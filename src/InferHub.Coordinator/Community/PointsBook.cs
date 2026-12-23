using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using InferHub.Shared.Community;
using Microsoft.Extensions.Options;

namespace InferHub.Coordinator.Community;

/// <param name="PendingMicroPoints">Earned less spent in the window not yet written.</param>
/// <param name="HeldMicroPoints">Phase 177: held for requests on their way; not spent, and not available either.</param>
/// <param name="UncheckedMicroPoints">Phase 178 D1: earned and waiting for a check; not pending yet, and a failed check takes it.</param>
public sealed record PointsBalance(string Account, long MicroPoints, long PendingMicroPoints, long HeldMicroPoints = 0, long UncheckedMicroPoints = 0)
{
    /// <summary>What a request may hold now: the book's balance, less what is spent and not written, less what is held.</summary>
    public long AvailableMicroPoints => MicroPoints + Math.Min(0, PendingMicroPoints) - HeldMicroPoints;
}

/// <summary>Phase 178 D4: an account that failed a check, until when, and which check — a model and a kind, never a request.</summary>
public sealed record Bench(DateTimeOffset Until, string Reason);

/// <summary>
/// Phase 175 D4: the book. Entries are only ever appended — to <c>points.jsonl</c> under <c>Community:DataDirectory</c>, or in
/// memory with <c>Persistence=none</c> — and balances are what the entries add up to, never kept beside them. Opening it
/// verifies the whole chain: a book that does not add up stops the coordinator, because a wrong balance served quietly is worse.
/// </summary>
public sealed class PointsBook : BackgroundService
{
    public const string FileName = "points.jsonl";
    public const string KeyFileName = "receipt-key.pem";

    /// <summary>Where every so-many-th entry begins is remembered, so one entry is found without reading the whole file.</summary>
    private const int Stride = 256;

    /// <summary>Without a file the latest entries are all there is to show; the balances and the chain go on past them.</summary>
    private const int KeptInMemory = 10_000;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly CommunityOptions options;
    private readonly TimeProvider time;
    private readonly ILogger<PointsBook> logger;
    private readonly object gate = new();
    private readonly Queue<PointsEntry> latest = new();
    private readonly Dictionary<string, long> balances = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Account, string Model, string Kind), Tally> pending = [];
    private readonly List<long> marks = [];
    private readonly Dictionary<string, long> spent = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, Held> holds = [];
    private readonly List<Unchecked> waiting = [];
    private readonly Dictionary<string, Bench> benched = new(StringComparer.Ordinal);
    private readonly string? path;
    private readonly ECDsa? key;
    private readonly PointsStatements? statements;
    private FileStream? file;
    private long seq;
    private string head = PointsChain.Genesis;

    private sealed record Held(string Account, long MicroPoints, DateTimeOffset Lapses);

    /// <summary>Phase 178 D1: one worker's share of one answer, and who pays for it, waiting for its check.</summary>
    private sealed record Unchecked(string Account, string? Payer, long MicroPoints, string Model, string Kind, long Prompt, long Generated, DateTimeOffset Matures);

    private sealed class Tally
    {
        public long Micro;
        public long Requests;
        public long Prompt;
        public long Generated;
    }

    public PointsBook(IOptions<CommunityOptions> options, TimeProvider time, ILogger<PointsBook> logger)
    {
        this.options = options.Value;
        this.time = time;
        this.logger = logger;

        if (this.options is { Enabled: true, Persists: true })
        {
            path = Path.GetFullPath(Path.Combine(this.options.DataDirectory, FileName));
            file = Open(path);

            try
            {
                key = OwnerOnlyKey.LoadOrCreate(Path.Combine(Path.GetDirectoryName(path)!, KeyFileName), out var created);
                PublicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());

                if (created)
                {
                    logger.LogWarning("Made the key that signs receipts, beside the book {Path}. Keep both: with another key every node that holds a receipt will say so", path);
                }

                // Phase 182 D1: the statements are checked against the book before anything is served, as the book itself is.
                if (this.options.Statements.Enabled)
                {
                    statements = new PointsStatements(Path.GetDirectoryName(path)!, key, this.options.Statements.PeriodHours, logger);
                    statements.Load(ReadFile(path));
                }
            }
            catch
            {
                file.Dispose();
                key?.Dispose();
                throw;
            }
        }
    }

    /// <summary>The key receipts are signed with (base64), or null when the book is not kept in a file.</summary>
    public string? PublicKey { get; }

    public bool Enabled => options.Enabled;

    /// <summary>Phase 182: the signed statements, or null when they are not kept.</summary>
    public PointsStatements? Statements => statements;

    public int SpendingTokenMaxDays => options.Spending.TokenMaxDays;

    /// <summary>Phase 177: requests pay for community work, and points appear only by <see cref="Grant"/>.</summary>
    public bool Spending => options is { Enabled: true, Spending.Enabled: true } && PublicKey is not null;

    /// <summary>What a token must name to be taken here: the fingerprint of the receipt key, which a node already compares.</summary>
    public string? Fingerprint => PublicKey is { } key ? PointsReceipt.Fingerprint(key) : null;

    /// <summary>Phase 178: earnings wait for a check before they reach the window's tally.</summary>
    public bool Checking => options is { Enabled: true, Checking.Enabled: true };

    /// <summary>Phase 178: all that waits for a check now, over every account.</summary>
    public long UncheckedMicroPoints
    {
        get
        {
            lock (gate)
            {
                return waiting.Sum(w => w.MicroPoints);
            }
        }
    }

    /// <summary>Where an earning comes from: what requests spent while spending is on (D4), the operator's rates otherwise (175).</summary>
    private string EarnedFrom => Spending ? AccountId.Clearing : AccountId.Issuance;

    /// <summary>All that is held now, over every account.</summary>
    public long HeldMicroPoints
    {
        get
        {
            lock (gate)
            {
                return holds.Values.Sum(h => h.MicroPoints);
            }
        }
    }
    public (long Seq, string Hash) Head
    {
        get
        {
            lock (gate)
            {
                return (seq, head);
            }
        }
    }

    /// <summary>All points ever issued: what <see cref="AccountId.Issuance"/> is down by.</summary>
    public long Issued
    {
        get
        {
            lock (gate)
            {
                return -balances.GetValueOrDefault(AccountId.Issuance);
            }
        }
    }

    /// <summary>Adds work to the window's tally: the account's at once, as pending, and in the book at the next write.</summary>
    public void Earn(string account, string model, string kind, long microPoints, long promptTokens, long generatedTokens)
    {
        if (!Enabled || microPoints <= 0)
        {
            return;
        }

        lock (gate)
        {
            Owe(account, null, model, kind, microPoints, promptTokens, generatedTokens);
        }
    }

    /// <summary>
    /// Phase 177 D2: sets aside <paramref name="microPoints"/> of the account for one request before it is sent. Null when the
    /// account has less than that available; <paramref name="available"/> says how much it has.
    /// </summary>
    public Guid? Hold(string account, long microPoints, out long available)
    {
        lock (gate)
        {
            Lapse();
            available = AvailableOf(account);

            if (!Spending || microPoints <= 0 || microPoints > available)
            {
                return null;
            }

            var id = Guid.NewGuid();
            holds[id] = new Held(account, microPoints, time.GetUtcNow().AddMinutes(options.Spending.HoldMinutes));
            return id;
        }
    }

    /// <summary>A request that ended without an answer: what it held is available again, and nothing moved.</summary>
    public void Release(Guid hold)
    {
        lock (gate)
        {
            holds.Remove(hold);
        }
    }

    /// <summary>
    /// Phase 177 D2/D4: the answer arrived. The payer spends what the work cost — never more than it held — and the workers earn it,
    /// both in the window's tally; in the book the payer pays <see cref="AccountId.Clearing"/> and clearing pays the workers.
    /// A hold that lapsed meanwhile pays from what the account still has, up to what it held.
    /// </summary>
    public long Settle(Guid hold, long heldMicroPoints, string payer, string model, string kind, IReadOnlyList<(string Account, long MicroPoints)> pay,
        long promptTokens, long generatedTokens)
    {
        lock (gate)
        {
            var cap = holds.Remove(hold, out var held) ? held.MicroPoints : Math.Clamp(AvailableOf(payer), 0, heldMicroPoints);
            var total = pay.Sum(p => Math.Max(0, p.MicroPoints));

            if (!Spending || total <= 0 || cap <= 0)
            {
                return 0;
            }

            var paid = 0L;

            foreach (var (account, micro) in pay.Where(p => p.MicroPoints > 0))
            {
                // Scaled down together when the answer cost more than was held: whole micro-points, rounded towards the payer.
                var share = total > cap ? (long)((decimal)micro * cap / total) : micro;

                if (share > 0 && Owe(account, payer, model, kind, share, promptTokens, generatedTokens))
                {
                    paid += share;
                }
            }

            return paid;
        }
    }

    /// <summary>
    /// Phase 178 D4: a check this account failed. Everything it earned that still waits is dropped — never written, and its payers
    /// never charged for it — and it earns nothing more until the bench ends. Answers what was dropped.
    /// </summary>
    public long Forfeit(string account, string reason)
    {
        lock (gate)
        {
            var until = time.GetUtcNow().AddMinutes(options.Checking.BenchMinutes);
            benched[account] = new Bench(until, reason);
            var dropped = waiting.Where(w => w.Account == account).Sum(w => w.MicroPoints);
            waiting.RemoveAll(w => w.Account == account);
            return dropped;
        }
    }

    /// <summary>Phase 178 D4: until when and why this account is sent no community work; null when it is not benched.</summary>
    public Bench? BenchOf(string? account)
    {
        if (account is null)
        {
            return null;
        }

        lock (gate)
        {
            return BenchLocked(account);
        }
    }

    /// <summary>Phase 178: the benches that have not ended, for an admin.</summary>
    public IReadOnlyList<(string Account, Bench Bench)> Benches()
    {
        lock (gate)
        {
            var list = new List<(string Account, Bench Bench)>();

            foreach (var account in benched.Keys.Order(StringComparer.Ordinal).ToArray())
            {
                if (BenchLocked(account) is { } bench)
                {
                    list.Add((account, bench));
                }
            }

            return list;
        }
    }

    /// <summary>Phase 178 D1: earnings whose wait is over reach the window's tally, and their payers' spend with them.</summary>
    public void Mature(bool all = false)
    {
        lock (gate)
        {
            var now = time.GetUtcNow();

            foreach (var due in waiting.Where(w => all || w.Matures <= now).ToArray())
            {
                AddTally(due.Account, due.Model, due.Kind, due.MicroPoints, due.Prompt, due.Generated);

                if (due.Payer is { } payer)
                {
                    spent[payer] = spent.GetValueOrDefault(payer) + due.MicroPoints;
                }

                waiting.Remove(due);
            }
        }
    }

    /// <summary>Phase 177 D3: points the operator puts into an account — the one way points appear. Written at once.</summary>
    public PointsEntry Grant(string account, long microPoints)
    {
        if (!Enabled || microPoints <= 0)
        {
            throw new InvalidOperationException("a grant needs Community:Enabled and a positive amount");
        }

        lock (gate)
        {
            var entry = PointsChain.Seal(seq + 1, time.GetUtcNow(), PointsEntry.Grant, AccountId.Issuance, account, microPoints, null, head);
            Append(entry);
            Apply(entry);
            return entry;
        }
    }
    /// <summary>
    /// Phase 182 D3: points paid out of an account, to <see cref="AccountId.Settled"/>, written at once. Never more than the account has
    /// available — what it holds for requests on their way, or spent and not yet written, is not its to take. Null when it has less;
    /// <paramref name="available"/> says how much it has.
    /// </summary>
    public PointsEntry? Withdraw(string account, long microPoints, out long available)
    {
        if (!Enabled || microPoints <= 0)
        {
            throw new InvalidOperationException("a withdrawal needs Community:Enabled and a positive amount");
        }

        lock (gate)
        {
            available = AvailableOf(account);

            if (microPoints > available)
            {
                return null;
            }

            var entry = PointsChain.Seal(seq + 1, time.GetUtcNow(), PointsEntry.Withdraw, account, AccountId.Settled, microPoints, null, head);
            Append(entry);
            Apply(entry);
            available -= microPoints;
            return entry;
        }
    }

    /// <summary>Phase 182 D1: signs the statement of every period that is over and has none. Called with every write.</summary>
    public PointsStatement? CloseStatements()
    {
        if (statements is null || path is null)
        {
            return null;
        }

        lock (gate)
        {
            var last = seq;
            return statements.CloseDue(time.GetUtcNow(), ReadFile(path).TakeWhile(e => e.Seq <= last));
        }
    }

    /// <summary>Phase 182 D2: an account's line in a statement and its way to the root, read from this book.</summary>
    public StatementProof? StatementProof(long number, string account, out bool unknownAccount)
    {
        unknownAccount = false;
        return statements is null || path is null ? null : statements.Proof(number, account, () => ReadFile(path), out unknownAccount);
    }

    /// <summary>Writes the window: one entry per account, model and kind, in an order that does not say who answered first.</summary>
    public void Write()
    {
        lock (gate)
        {
            // What was spent first, then what was earned from it: clearing is back at zero once both are written.
            foreach (var payer in spent.Keys.Order(StringComparer.Ordinal).ToArray())
            {
                var entry = PointsChain.Seal(seq + 1, time.GetUtcNow(), PointsEntry.Spend, payer, AccountId.Clearing, spent[payer], null, head);
                Append(entry);
                Apply(entry);
                spent.Remove(payer);
            }

            var keys = pending.Keys
                .OrderBy(k => k.Account, StringComparer.Ordinal).ThenBy(k => k.Model, StringComparer.Ordinal).ThenBy(k => k.Kind, StringComparer.Ordinal)
                .ToArray();

            foreach (var key in keys)
            {
                var tally = pending[key];
                var entry = PointsChain.Seal(seq + 1, time.GetUtcNow(), PointsEntry.Earn, EarnedFrom, key.Account, tally.Micro,
                    new PointsWork(key.Model, key.Kind, tally.Requests, tally.Prompt, tally.Generated), head);

                Append(entry);
                Apply(entry);
                pending.Remove(key);
            }
        }
    }

    public PointsBalance BalanceOf(string account)
    {
        lock (gate)
        {
            return BalanceLocked(account);
        }
    }

    /// <summary>
    /// Phase 176 D5: what the account has at the end of the book, signed, with the hash the book has now at
    /// <paramref name="knownSeq"/>. Null without a file — a book in memory ends with the process, and every receipt with it.
    /// </summary>
    public PointsReceipt? Receipt(string account, long knownSeq)
    {
        if (key is null || knownSeq < 0)
        {
            return null;
        }

        lock (gate)
        {
            var balance = balances.GetValueOrDefault(account);
            return balance == 0 && knownSeq == 0 ? null : PointsReceipt.Sign(key, account, balance, seq, head, time.GetUtcNow(), knownSeq, HashAt(knownSeq));
        }
    }

    /// <summary>Why a receipt somebody shows is not what this book says, or null when it is.</summary>
    public string? Problem(PointsReceipt receipt)
    {
        if (!receipt.IsSigned())
        {
            return "its signature does not match it";
        }

        if (receipt.Key != PublicKey)
        {
            return "it is signed with another key than this coordinator's";
        }

        var last = Head.Seq;
        var hash = receipt.Seq == 0 ? PointsChain.Genesis : null;
        var balance = 0L;

        foreach (var entry in ReadFile(path!).TakeWhile(e => e.Seq <= last && e.Seq <= receipt.Seq))
        {
            balance += entry.To == receipt.Account ? entry.MicroPoints : entry.From == receipt.Account ? -entry.MicroPoints : 0;
            hash = entry.Seq == receipt.Seq ? entry.Hash : null;
        }

        return hash is null ? $"this book has no entry {receipt.Seq}"
            : hash != receipt.Hash ? $"this book was changed at or before entry {receipt.Seq}"
            : balance != receipt.MicroPoints ? $"the account has {balance} micro-points at entry {receipt.Seq} in this book"
            : null;
    }

    /// <summary>Every account that has earned, most first. <see cref="AccountId.Issuance"/> is the other side, not an account.</summary>
    public IReadOnlyList<PointsBalance> Balances()
    {
        lock (gate)
        {
            return balances.Keys.Concat(pending.Keys.Select(k => k.Account)).Concat(spent.Keys).Concat(holds.Values.Select(h => h.Account))
                .Concat(waiting.Select(w => w.Account))
                .Distinct(StringComparer.Ordinal)
                .Where(a => a is not AccountId.Issuance and not AccountId.Clearing and not AccountId.Settled)
                .Select(BalanceLocked)
                .OrderByDescending(b => b.MicroPoints + b.PendingMicroPoints).ThenBy(b => b.Account, StringComparer.Ordinal)
                .ToArray();
        }
    }

    /// <summary>Entries after <paramref name="after"/>, in order: from the file, or the latest kept in memory without one.</summary>
    public IReadOnlyList<PointsEntry> Entries(long after, int limit, string? account = null)
    {
        IEnumerable<PointsEntry> source;
        long last;

        lock (gate)
        {
            last = seq;
            source = path is null ? latest.ToArray() : ReadFile(path);
        }

        // Up to the last entry known complete: a line being written while this reads is not read.
        return source
            .TakeWhile(e => e.Seq <= last)
            .Where(e => e.Seq > after && (account is null || e.To == account || e.From == account))
            .Take(Math.Clamp(limit, 1, 1000))
            .ToArray();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Enabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.EntrySeconds), time);

        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            TryWrite();
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);

        // Phase 178 D1: a graceful stop pays what still waits. No check failed it, and a check that was running cannot end now.
        Mature(all: true);
        TryWrite();
    }

    public override void Dispose()
    {
        lock (gate)
        {
            file?.Dispose();
            file = null;
            key?.Dispose();
        }

        base.Dispose();
    }

    private void TryWrite()
    {
        lock (gate)
        {
            Lapse();
        }

        Mature();

        try
        {
            Write();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "Could not write earned points to the book; they stay pending and are tried again");
        }

        try
        {
            CloseStatements();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "Could not write a statement beside the book; the period is signed at the next write");
        }
    }

    private void Append(PointsEntry entry)
    {
        if (path is null)
        {
            latest.Enqueue(entry);

            if (latest.Count > KeptInMemory)
            {
                latest.Dequeue();
            }

            return;
        }

        if (file is null)
        {
            throw new IOException("the points book is closed");
        }

        var before = file.Length;

        try
        {
            file.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entry, Json) + "\n"));
            file.Flush(flushToDisk: true);
            Mark(entry.Seq, before);
        }
        catch (IOException)
        {
            // Half a line must not stay in the middle of the chain: the same tally is written again later.
            file.SetLength(before);
            file.Position = before;
            throw;
        }
    }

    private void Apply(PointsEntry entry)
    {
        balances[entry.From] = balances.GetValueOrDefault(entry.From) - entry.MicroPoints;
        balances[entry.To] = balances.GetValueOrDefault(entry.To) + entry.MicroPoints;
        seq = entry.Seq;
        head = entry.Hash;
    }

    private void Mark(long entry, long at)
    {
        if ((entry - 1) % Stride == 0)
        {
            marks.Add(at);
        }
    }

    private string? HashAt(long wanted)
    {
        if (wanted == seq)
        {
            return head;
        }

        if (wanted == 0)
        {
            return PointsChain.Genesis;
        }

        if (wanted > seq)
        {
            return null;
        }

        string? From(long at) => Lines(path!, at).Take(Stride).Select(Parse).FirstOrDefault(e => e?.Seq == wanted)?.Hash;

        // The marks count one byte for a line's end. A file somebody saved with two is still a good book, and is read from its start.
        return From(marks[(int)((wanted - 1) / Stride)]) ?? ReadFile(path!).FirstOrDefault(e => e.Seq == wanted)?.Hash;
    }

    private long PendingOf(string account) => pending.Where(p => p.Key.Account == account).Sum(p => p.Value.Micro) - spent.GetValueOrDefault(account);

    // Phase 178: what a payer owes for answers still waiting for their check is held, not spent: a failed check gives it back.
    private long HeldOf(string account) =>
        holds.Values.Where(h => h.Account == account).Sum(h => h.MicroPoints) + waiting.Where(w => w.Payer == account).Sum(w => w.MicroPoints);

    private PointsBalance BalanceLocked(string account) =>
        new(account, balances.GetValueOrDefault(account), PendingOf(account), HeldOf(account), waiting.Where(w => w.Account == account).Sum(w => w.MicroPoints));

    private Bench? BenchLocked(string account)
    {
        if (!benched.TryGetValue(account, out var bench))
        {
            return null;
        }

        if (bench.Until > time.GetUtcNow())
        {
            return bench;
        }

        benched.Remove(account);
        return null;
    }

    /// <summary>
    /// An earning: to the window's tally, or with checking on to wait for its check (178 D1). A benched account earns nothing, and its
    /// payer pays nothing for it. False when nothing was owed.
    /// </summary>
    private bool Owe(string account, string? payer, string model, string kind, long microPoints, long promptTokens, long generatedTokens)
    {
        if (!Checking)
        {
            AddTally(account, model, kind, microPoints, promptTokens, generatedTokens);

            if (payer is not null)
            {
                spent[payer] = spent.GetValueOrDefault(payer) + microPoints;
            }

            return true;
        }

        if (BenchLocked(account) is not null)
        {
            return false;
        }

        waiting.Add(new Unchecked(account, payer, microPoints, model, kind, promptTokens, generatedTokens,
            time.GetUtcNow().AddMinutes(options.Checking.UncheckedMinutes)));
        return true;
    }

    private long AvailableOf(string account) => BalanceLocked(account).AvailableMicroPoints;

    private void AddTally(string account, string model, string kind, long microPoints, long promptTokens, long generatedTokens)
    {
        if (!pending.TryGetValue((account, model, kind), out var tally))
        {
            pending[(account, model, kind)] = tally = new Tally();
        }

        tally.Micro += microPoints;
        tally.Requests++;
        tally.Prompt += promptTokens;
        tally.Generated += generatedTokens;
    }

    /// <summary>A hold whose request was lost on a path that never said so gives its points back; it moved none.</summary>
    private void Lapse()
    {
        var now = time.GetUtcNow();

        foreach (var (id, hold) in holds.Where(h => h.Value.Lapses <= now).ToArray())
        {
            holds.Remove(id);
            logger.LogInformation("A hold of {MicroPoints} micro-points for {Account} lapsed without an answer; it is available again", hold.MicroPoints, hold.Account);
        }
    }

    private FileStream Open(string book)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(book)!);

        // Other readers are welcome — the file is meant to be checked by others. A second writer is not.
        var stream = new FileStream(book, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);

        try
        {
            DropCutLine(stream, book);
            var line = 0L;
            var at = 0L;

            foreach (var text in Lines(book))
            {
                line++;
                var entry = Parse(text);
                var problem = entry is null ? $"line {line} is not an entry" : PointsChain.Problem(entry, seq, head);

                if (problem is not null)
                {
                    throw new InvalidOperationException(
                        $"The points book {book} does not add up: {problem}. Nothing was changed. Put back a copy of the file that does, "
                        + "or move it away to start a new book.");
                }

                Mark(entry!.Seq, at);
                at += Encoding.UTF8.GetByteCount(text) + 1;
                Apply(entry);
            }

            stream.Position = stream.Length;
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>Only a write cut short leaves a last line without its end; that entry was never confirmed to anybody.</summary>
    private void DropCutLine(FileStream stream, string book)
    {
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
            logger.LogWarning("The last line of {Path} was cut short ({Bytes} bytes); it is dropped and the book goes on before it", book, stream.Length - end);
            stream.SetLength(end);
            stream.Flush(flushToDisk: true);
        }
    }

    private static IEnumerable<PointsEntry> ReadFile(string book) => Lines(book).Select(line => Parse(line)).TakeWhile(entry => entry is not null)!;

    private static IEnumerable<string> Lines(string book, long from = 0)
    {
        using var stream = new FileStream(book, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        stream.Position = from;
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (reader.ReadLine() is { } line)
        {
            yield return line;
        }
    }

    private static PointsEntry? Parse(string line)
    {
        try
        {
            return JsonSerializer.Deserialize<PointsEntry>(line, Json) is { Type: not null, From: not null, To: not null, Previous: not null, Hash: not null } entry
                ? entry
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

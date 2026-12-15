using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using InferHub.Shared.Community;
using Microsoft.Extensions.Options;

namespace InferHub.Coordinator.Community;

public sealed record PointsBalance(string Account, long MicroPoints, long PendingMicroPoints);

/// <summary>
/// Phase 175 D4: the book. Entries are only ever appended — to <c>points.jsonl</c> under <c>Community:DataDirectory</c>, or in
/// memory with <c>Persistence=none</c> — and balances are what the entries add up to, never kept beside them. Opening it
/// verifies the whole chain: a book that does not add up stops the coordinator, because a wrong balance served quietly is worse.
/// </summary>
public sealed class PointsBook : BackgroundService
{
    public const string FileName = "points.jsonl";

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
    private readonly string? path;
    private FileStream? file;
    private long seq;
    private string head = PointsChain.Genesis;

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
        }
    }

    public bool Enabled => options.Enabled;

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
            if (!pending.TryGetValue((account, model, kind), out var tally))
            {
                pending[(account, model, kind)] = tally = new Tally();
            }

            tally.Micro += microPoints;
            tally.Requests++;
            tally.Prompt += promptTokens;
            tally.Generated += generatedTokens;
        }
    }

    /// <summary>Writes the window: one entry per account, model and kind, in an order that does not say who answered first.</summary>
    public void Write()
    {
        lock (gate)
        {
            var keys = pending.Keys
                .OrderBy(k => k.Account, StringComparer.Ordinal).ThenBy(k => k.Model, StringComparer.Ordinal).ThenBy(k => k.Kind, StringComparer.Ordinal)
                .ToArray();

            foreach (var key in keys)
            {
                var tally = pending[key];
                var entry = PointsChain.Seal(seq + 1, time.GetUtcNow(), PointsEntry.Earn, AccountId.Issuance, key.Account, tally.Micro,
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
            return new PointsBalance(account, balances.GetValueOrDefault(account), PendingOf(account));
        }
    }

    /// <summary>Every account that has earned, most first. <see cref="AccountId.Issuance"/> is the other side, not an account.</summary>
    public IReadOnlyList<PointsBalance> Balances()
    {
        lock (gate)
        {
            return balances.Keys.Concat(pending.Keys.Select(k => k.Account)).Distinct(StringComparer.Ordinal)
                .Where(a => a != AccountId.Issuance)
                .Select(a => new PointsBalance(a, balances.GetValueOrDefault(a), PendingOf(a)))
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
        TryWrite();
    }

    public override void Dispose()
    {
        lock (gate)
        {
            file?.Dispose();
            file = null;
        }

        base.Dispose();
    }

    private void TryWrite()
    {
        try
        {
            Write();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "Could not write earned points to the book; they stay pending and are tried again");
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

    private long PendingOf(string account) => pending.Where(p => p.Key.Account == account).Sum(p => p.Value.Micro);

    private FileStream Open(string book)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(book)!);

        // Other readers are welcome — the file is meant to be checked by others. A second writer is not.
        var stream = new FileStream(book, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);

        try
        {
            DropCutLine(stream, book);
            var line = 0L;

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

                Apply(entry!);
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

    private static IEnumerable<string> Lines(string book)
    {
        using var reader = new StreamReader(new FileStream(book, FileMode.Open, FileAccess.Read, FileShare.ReadWrite), Encoding.UTF8);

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

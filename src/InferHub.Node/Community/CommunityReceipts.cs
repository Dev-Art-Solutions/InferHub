using System.Text.Json;
using InferHub.Node.Configuration;
using InferHub.Shared.Community;
using Microsoft.Extensions.Options;

namespace InferHub.Node.Community;

/// <summary>Two signed receipts of one coordinator that cannot both be about the same book.</summary>
public sealed record ReceiptDispute(DateTimeOffset At, string Problem, PointsReceipt Held, PointsReceipt Got);

/// <summary>What one coordinator last signed for one account, and where it contradicted itself.</summary>
public sealed record HeldReceipt(string Coordinator, PointsReceipt Receipt, IReadOnlyList<ReceiptDispute> Disputes);

/// <summary>
/// Phase 176 D5: the receipts this node holds, <c>&lt;DataDirectory&gt;/community/receipts.json</c> — the last of each coordinator,
/// because its one hash stands for the whole book before it, and every contradiction with both its sides.
/// </summary>
public sealed class CommunityReceipts
{
    public const string FileName = "receipts.json";

    /// <summary>The first ones are kept: a coordinator cannot push its first contradiction out by making more.</summary>
    private const int MostDisputes = 20;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly object gate = new();
    private readonly string path;
    private readonly ILogger<CommunityReceipts> logger;
    private readonly List<HeldReceipt> held = [];

    public CommunityReceipts(IOptions<NodeOptions> options, IHostEnvironment environment, ILogger<CommunityReceipts> logger)
    {
        var root = string.IsNullOrWhiteSpace(options.Value.DataDirectory) ? environment.ContentRootPath : options.Value.DataDirectory;
        path = Path.Combine(root, "community", FileName);
        this.logger = logger;

        if (!options.Value.Community.Enabled || !File.Exists(path))
        {
            return;
        }

        try
        {
            held.AddRange((JsonSerializer.Deserialize<List<HeldReceipt>>(File.ReadAllText(path), Json) ?? [])
                .Where(h => h is { Coordinator: not null, Receipt: not null, Disputes: not null }));
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // Set aside, not overwritten: it may be somebody's only proof of what they earned.
            var aside = $"{path}.unreadable-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
            logger.LogError(ex, "Could not read the receipts in {Path}; the file is kept as {Aside} and new ones are collected", path, aside);
            TryMove(path, aside);
        }
    }

    public HeldReceipt? Of(string coordinator, string? account)
    {
        lock (gate)
        {
            return held.FirstOrDefault(h => h.Coordinator == coordinator && h.Receipt.Account == account);
        }
    }

    /// <summary>Checks a receipt against the one held and keeps it. False when it is not one: not signed, or about another account.</summary>
    public bool Take(string coordinator, string account, PointsReceipt receipt)
    {
        if (receipt.Account != account || !receipt.IsSigned())
        {
            logger.LogWarning("The coordinator {Coordinator} sent a receipt that is not signed for {Account}; it is ignored", coordinator, account);
            return false;
        }

        lock (gate)
        {
            var index = held.FindIndex(h => h.Coordinator == coordinator && h.Receipt.Account == account);
            var before = index < 0 ? null : held[index];
            IReadOnlyList<ReceiptDispute> disputes = before?.Disputes ?? [];

            if (before?.Receipt.Contradiction(receipt) is { } problem)
            {
                logger.LogError(
                    "The coordinator {Coordinator} contradicts its own receipt: {Problem}. It signed {Had} points at entry {Entry} on {When:u} and now signs {Has}. Both receipts are kept in {Path}",
                    coordinator, problem, Points(before.Receipt), before.Receipt.Seq, before.Receipt.At, Points(receipt), path);

                if (disputes.Count < MostDisputes)
                {
                    disputes = [.. disputes, new ReceiptDispute(DateTimeOffset.UtcNow, problem, before.Receipt, receipt)];
                }
            }

            var next = new HeldReceipt(coordinator, receipt, disputes);

            if (index < 0)
            {
                held.Add(next);
            }
            else
            {
                held[index] = next;
            }

            Save();
            return true;
        }
    }

    private static decimal Points(PointsReceipt receipt) => receipt.MicroPoints / (decimal)PointsChain.MicroPerPoint;

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(held, Json));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "Could not write the receipts to {Path}; they are held in memory until the next one", path);
        }
    }

    private static void TryMove(string from, string to)
    {
        try
        {
            File.Move(from, to);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

using InferHub.Coordinator.Services;
using InferHub.Shared.Community;
using Microsoft.Extensions.Options;

namespace InferHub.Coordinator.Community;

/// <summary>Phase 175: the book for an admin — the accounts and the rates, and the entries themselves with their hashes.</summary>
public static class CommunityEndpoints
{
    public static RouteGroupBuilder MapCommunity(this RouteGroupBuilder group)
    {
        group.MapGet("/community", (IServiceProvider services, INodeRegistry registry) =>
        {
            var nodes = registry.Snapshot(DateTimeOffset.UtcNow)
                .Where(n => n.Community is not null)
                .Select(n => new { nodeId = n.NodeId, name = n.Name, account = AccountId.Normalize(n.Community!.Account) })
                .ToArray();

            if (services.GetService<PointsBook>() is not { Enabled: true } book)
            {
                return Results.Ok(new { enabled = false, nodes });
            }

            var options = services.GetRequiredService<IOptions<CommunityOptions>>().Value;
            var (seq, hash) = book.Head;

            return Results.Ok(new
            {
                enabled = true,
                persisted = options.Persists,
                issued = Points(book.Issued),
                head = new { seq, hash },
                rates = new
                {
                    promptPer1K = options.Rates.PromptPer1K,
                    generatedPer1K = options.Rates.GeneratedPer1K,
                    models = options.Rates.Models.Select(m => new { model = m.Model, multiplier = m.Multiplier }).ToArray()
                },
                accounts = book.Balances().Select(b => new
                {
                    account = b.Account,
                    points = Points(b.MicroPoints),
                    pending = Points(b.PendingMicroPoints),
                    nodes = nodes.Where(n => n.account == b.Account).Select(n => n.name).ToArray()
                }).ToArray(),
                nodes
            });
        });

        // The entries as they are in the file, hashes included: a reader can verify the chain without this coordinator.
        group.MapGet("/community/ledger", (IServiceProvider services, long? after, int? limit, string? account) =>
        {
            if (services.GetService<PointsBook>() is not { Enabled: true } book)
            {
                return Results.NotFound(new { error = "this coordinator keeps no points (Community:Enabled=false)" });
            }

            var (seq, hash) = book.Head;
            var entries = book.Entries(after ?? 0, limit ?? 100, string.IsNullOrWhiteSpace(account) ? null : account.Trim());
            return Results.Ok(new { head = new { seq, hash }, entries });
        });

        return group;
    }

    private static decimal Points(long micro) => micro / (decimal)PointsChain.MicroPerPoint;
}

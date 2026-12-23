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
                .Select(n => new { nodeId = n.NodeId, name = n.Name, account = AccountId.Normalize(n.Community!.Account), guest = n.Community.Guest })
                .ToArray();
            var guests = services.GetService<CommunityDoor>();
            var door = new
            {
                open = !string.IsNullOrWhiteSpace(services.GetService<IOptionsMonitor<Auth.ApiKeyOptions>>()?.CurrentValue.CommunityEnrollmentSecret),
                connections = guests?.Count ?? 0,
                maxNodes = guests?.MaxNodes ?? 0
            };

            // Phase 180: what is looked for, and how often it was — counts, never a value.
            var keeper = services.GetService<NameKeeper>();
            var names = keeper is null ? null : new { find = keeper.Patterns, finderModel = keeper.FinderModel, counts = keeper.Counts };

            if (services.GetService<PointsBook>() is not { Enabled: true } book)
            {
                return Results.Ok(new { enabled = false, door, nodes, names });
            }

            var options = services.GetRequiredService<IOptions<CommunityOptions>>().Value;
            var (seq, hash) = book.Head;

            return Results.Ok(new
            {
                enabled = true,
                persisted = options.Persists,
                issued = Points(book.Issued),
                // Phase 177: whether requests pay, what is held for requests on their way, and what a token must name.
                spending = new
                {
                    enabled = book.Spending,
                    held = Points(book.HeldMicroPoints),
                    generatedTokensHeld = options.Spending.GeneratedTokensHeld,
                    holdMinutes = options.Spending.HoldMinutes,
                    tokenMaxDays = options.Spending.TokenMaxDays,
                    coordinator = book.Fingerprint
                },
                // Phase 178: whether answers are checked, what waits for a check, the counts, and who lost their turn and why.
                checking = Checking(book, options, services.GetService<CommunityChecks>()),
                head = new { seq, hash },
                // Phase 182: the last statement signed, and how long a period is.
                statements = Statements(book, options),
                // What a node's owner compares with the key their receipts name.
                receiptKey = book.PublicKey is { } key ? PointsReceipt.Fingerprint(key) : null,
                door,
                names,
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
                    held = Points(b.HeldMicroPoints),
                    @unchecked = Points(b.UncheckedMicroPoints),
                    benchedUntil = book.BenchOf(b.Account)?.Until,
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

        // A receipt somebody shows: is it this coordinator's, and does the book still say the same.
        group.MapPost("/community/receipt", (PointsReceipt receipt, IServiceProvider services) =>
            services.GetService<PointsBook>() is { Enabled: true, PublicKey: not null } book
                ? book.Problem(receipt) is { } problem
                    ? Results.Ok(new { agrees = false, problem = (string?)problem })
                    : Results.Ok(new { agrees = true, problem = (string?)null })
                : Results.NotFound(new { error = "this coordinator keeps no points in a file, so it signs no receipts" }));

        // Phase 182 D3: what the operator paid out of an account — the settlement program's half, written back once the payout is done.
        group.MapPost("/community/withdraw", (GrantRequest request, IServiceProvider services) =>
        {
            if (services.GetService<PointsBook>() is not { Enabled: true } book)
            {
                return Results.NotFound(new { error = "this coordinator keeps no points (Community:Enabled=false)" });
            }

            if (AccountId.Normalize(request.Account) is not { } account)
            {
                return Results.BadRequest(new { error = $"'{request.Account}' is not a community account (ih1…, 42 characters)" });
            }

            if (request.Points is not > 0 || request.Points > 1_000_000_000m || decimal.Floor(request.Points.Value * PointsChain.MicroPerPoint) <= 0)
            {
                return Results.BadRequest(new { error = "points must be more than 0 and at most 1000000000" });
            }

            var entry = book.Withdraw(account, (long)decimal.Floor(request.Points.Value * PointsChain.MicroPerPoint), out var available);
            return entry is null
                ? Results.Conflict(new { error = $"the account has {Points(available)} points available; a withdrawal takes no more", available = Points(available) })
                : Results.Ok(new { entry, available = Points(available) });
        });

        // Phase 182 D2: any account's line, for the settlement program that pays it.
        group.MapGet("/community/statements/{number:long}/proof", (long number, string? account, IServiceProvider services) =>
            AccountId.Normalize(account) is { } id || IsBookAccount(account, out id)
                ? Proof(services, number, id)
                : Results.BadRequest(new { error = $"'{account}' is not a community account (ih1…, 42 characters)" }));

        // Phase 177 D3: the one way points appear. An entry from issuance, written at once and answered with its hash.
        group.MapPost("/community/grant", (GrantRequest request, IServiceProvider services) =>
        {
            if (services.GetService<PointsBook>() is not { Enabled: true } book)
            {
                return Results.NotFound(new { error = "this coordinator keeps no points (Community:Enabled=false)" });
            }

            if (AccountId.Normalize(request.Account) is not { } account)
            {
                return Results.BadRequest(new { error = $"'{request.Account}' is not a community account (ih1…, 42 characters)" });
            }

            // Whole micro-points, and not past what a long can count: a grant that overflowed would be a negative balance somewhere.
            if (request.Points is not > 0 || request.Points > 1_000_000_000m || decimal.Floor(request.Points.Value * PointsChain.MicroPerPoint) <= 0)
            {
                return Results.BadRequest(new { error = "points must be more than 0 and at most 1000000000" });
            }

            var entry = book.Grant(account, (long)decimal.Floor(request.Points.Value * PointsChain.MicroPerPoint));
            return Results.Ok(new { entry, balance = Points(book.BalanceOf(account).MicroPoints) });
        });

        return group;
    }

    /// <summary>
    /// Phase 177: what a client needs to pay — whether this coordinator charges, the fingerprint a token must name — and, with a token,
    /// what its account has. Behind the client keys, like every other <c>/api</c> route.
    /// </summary>
    public static void MapCommunityClient(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/community", (IServiceProvider services) =>
        {
            var book = services.GetService<PointsBook>();
            var options = services.GetRequiredService<IOptions<CommunityOptions>>().Value;

            return Results.Ok(new
            {
                spending = book is { Spending: true },
                coordinator = book?.Fingerprint,
                tokenMaxDays = options.Spending.TokenMaxDays,
                // Phase 182: whether this coordinator signs statements, and the last one it signed.
                statements = new { enabled = book?.Statements is not null, periodHours = options.Statements.PeriodHours, latest = book?.Statements?.Latest },
                // Phase 179: what a scattered batch or document gets when its sender names no share.
                scatter = new { maxShare = options.Scatter.MaxShare, partChars = options.Scatter.PartChars, maxDocumentChars = options.Scatter.MaxDocumentChars },
                // Phase 180: what X-InferHub-Names finds here — the patterns, and whether names are looked for at home (never by which model).
                names = new { find = options.Names.Patterns, finder = !string.IsNullOrWhiteSpace(options.Names.FinderModel), finderMaxChars = options.Names.FinderMaxChars },
                rates = new
                {
                    promptPer1K = options.Rates.PromptPer1K,
                    generatedPer1K = options.Rates.GeneratedPer1K,
                    models = options.Rates.Models.Select(m => new { model = m.Model, multiplier = m.Multiplier }).ToArray()
                }
            });
        });

        app.MapPost("/api/community/scatter", DocumentScatter.HandleAsync);

        // Phase 182 D1: the statements as they were signed, to anybody with a client key — one line per period, the same for everybody.
        app.MapGet("/api/community/statements", (IServiceProvider services, long? after, int? limit) =>
            services.GetService<PointsBook>() is { Statements: { } statements } book
                ? Results.Ok(new { coordinator = book.Fingerprint, statements = statements.After(after ?? 0, limit ?? 100) })
                : Results.NotFound(new { error = NoStatements }));

        // Phase 182 D2: an account's own line, to the holder of its key — proved by a token, whether or not this coordinator charges.
        app.MapGet("/api/community/statements/{number:long}/proof", (long number, HttpContext http, IServiceProvider services) =>
        {
            if (services.GetService<PointsBook>() is not { Statements: not null } book)
            {
                return Results.NotFound(new { error = NoStatements });
            }

            var header = http.Request.Headers[CommunityConsent.PointsHeader].ToString();
            var token = PointsToken.Read(header, out var problem);
            var refusal = string.IsNullOrWhiteSpace(header)
                ? $"send a token made with the account's key in {CommunityConsent.PointsHeader} (a node makes one: POST /api/control/community/token)"
                : token is null ? problem
                : token.Problem(book.Fingerprint!, services.GetService<TimeProvider>()?.GetUtcNow() ?? DateTimeOffset.UtcNow, TimeSpan.FromDays(book.SpendingTokenMaxDays));

            return refusal is not null
                ? Results.Json(new { error = $"{CommunityConsent.PointsHeader} is not accepted: {refusal}" }, statusCode: StatusCodes.Status401Unauthorized)
                : Proof(services, number, token!.Account);
        });

        // Phase 180 D5: a text as a machine of another owner would be sent it, with the sender's words, the patterns and the finder.
        app.MapPost("/api/community/names", async (NamesPreview request, HttpContext http, INodeRegistry registry, IDispatcher dispatcher, NameKeeper keeper, CancellationToken token) =>
        {
            if (string.IsNullOrEmpty(request.Text))
            {
                return Results.BadRequest(new { error = "text is required" });
            }

            var ask = CommunityNames.Current ?? new NamesAsk([], keeper);
            IReadOnlyList<FoundName> found;

            try
            {
                found = await keeper.FindAsync(request.Text, registry, dispatcher, token);
            }
            catch (NamesNotKeptException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: ex.Status);
            }

            var map = new NameMap(ask.Words, found, ask.Patterns, request.Text);
            var sent = map.Replace(request.Text);
            return Results.Ok(new { sent, replaced = map.Count, finder = keeper.FinderModel is not null });
        });

        // The account is the one the middleware proved from the token; a request without one has nothing to ask about.
        app.MapGet("/api/community/balance", (IServiceProvider services) =>
        {
            if (services.GetService<PointsBook>() is not { Spending: true } book)
            {
                return Results.NotFound(new { error = "this coordinator does not charge points (Community:Spending:Enabled=false)" });
            }

            if (CommunityConsent.Payer is not { } account)
            {
                return Results.BadRequest(new { error = $"send the token in {CommunityConsent.PointsHeader} to see its account" });
            }

            var balance = book.BalanceOf(account);
            return Results.Ok(new
            {
                account,
                points = Points(balance.MicroPoints),
                pending = Points(balance.PendingMicroPoints),
                held = Points(balance.HeldMicroPoints),
                available = Points(balance.AvailableMicroPoints),
                // Phase 178: what this account earned that still waits for a check.
                @unchecked = Points(balance.UncheckedMicroPoints)
            });
        });
    }

    public sealed record GrantRequest(string? Account, decimal? Points);

    private const string NoStatements = "this coordinator signs no statements (Community:Statements:Enabled=false, or the book is not kept in a file)";

    private static object? Statements(PointsBook book, CommunityOptions options) => book.Statements is { } statements
        ? new { enabled = true, periodHours = options.Statements.PeriodHours, latest = statements.Latest }
        : new { enabled = false, periodHours = options.Statements.PeriodHours, latest = (PointsStatement?)null };

    /// <summary>The book's own accounts — issuance, clearing, settled — have lines too, and the settlement program may ask for them.</summary>
    private static bool IsBookAccount(string? value, out string account)
    {
        account = value?.Trim().ToLowerInvariant() ?? "";
        return account is AccountId.Issuance or AccountId.Clearing or AccountId.Settled;
    }

    private static IResult Proof(IServiceProvider services, long number, string account)
    {
        if (services.GetService<PointsBook>() is not { Statements: not null } book)
        {
            return Results.NotFound(new { error = NoStatements });
        }

        var proof = book.StatementProof(number, account, out var unknown);
        return proof is not null
            ? Results.Ok(new { statement = proof.Statement, leaf = proof.Leaf, proof = proof.Proof })
            : unknown
                ? Results.NotFound(new { error = $"statement {number} has no line for {account}: the book had not named it by then" })
                : Results.NotFound(new { error = $"there is no statement {number}" });
    }

    public sealed record NamesPreview(string? Text);

    private static object Checking(PointsBook book, CommunityOptions options, CommunityChecks? checks) => new
    {
        enabled = book.Checking,
        @unchecked = Points(book.UncheckedMicroPoints),
        uncheckedMinutes = options.Checking.UncheckedMinutes,
        benchMinutes = options.Checking.BenchMinutes,
        secondOpinionShare = options.Checking.SecondOpinionShare,
        probeMinutes = options.Checking.ProbeMinutes,
        // How many, for which models — never the questions: a node that read them could pass them.
        knownAnswers = options.Checking.KnownAnswers.GroupBy(k => k.Model.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => new { model = g.Key, count = g.Count() }).ToArray(),
        counts = checks?.Counts,
        benched = book.Benches().Select(b => new { account = b.Account, until = b.Bench.Until, reason = b.Bench.Reason }).ToArray()
    };

    private static decimal Points(long micro) => micro / (decimal)PointsChain.MicroPerPoint;
}

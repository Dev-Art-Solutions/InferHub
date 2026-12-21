using InferHub.Coordinator.Endpoints;
using InferHub.Shared.Community;

namespace InferHub.Coordinator.Community;

/// <summary>
/// Phase 175 D1: whether the request being served said it may go to machines of other owners. The registry reads it where every
/// route finds its nodes, so a route nobody thought of asks too — and a flow with no request behind it has no word, which is no.
/// Since 177 the word carries who pays: where the coordinator charges for community work, a request without a token is not sent.
/// </summary>
public static class CommunityConsent
{
    /// <summary>Phase 177 D1: the header that carries a <see cref="PointsToken"/>.</summary>
    public const string PointsHeader = "X-InferHub-Points";

    private static readonly AsyncLocal<Word?> current = new();

    /// <summary>What a request said: may it leave the operator's machines, which account pays, and did it say yes without paying.</summary>
    /// <remarks>Since 180 the word also carries what the sender asked to keep at home, so work that outlives its request keeps it too.</remarks>
    public sealed record Word(bool Accepted, string? Payer = null, bool Unpaid = false, NamesAsk? Names = null);

    public static bool Accepted => current.Value?.Accepted == true;

    /// <summary>Phase 177: the account whose token this request carries, proved with its key; null without one.</summary>
    public static string? Payer => current.Value?.Payer;

    /// <summary>For work that outlives the request that asked for it (a text job, a batch line): its word goes with it.</summary>
    public static IDisposable Enter(bool value, string? payer = null, bool unpaid = false)
    {
        var previous = current.Value;
        current.Value = new Word(value, payer, unpaid);
        return new Restore(previous);
    }

    public static bool SaidBy(HttpContext context) =>
        string.Equals(context.Request.Headers[InferenceCore.CommunityHeader].ToString().Trim(), "accept", StringComparison.OrdinalIgnoreCase);

    /// <summary>What the middleware decided for this request; without it (a test's context), the header alone.</summary>
    public static Word Of(HttpContext context) => context.Items[typeof(Word)] as Word ?? new Word(SaidBy(context));

    /// <summary>Phase 179: the most of this work one account may be sent, as the middleware read it; null when it is not to be split.</summary>
    public static decimal? ScatterOf(HttpContext context) => context.Items[typeof(ScatterPlan)] as decimal?;

    /// <summary>402 when the sender said yes and the coordinator charges for it; 403 when the sender did not say yes.</summary>
    public static int RefusalStatus => current.Value?.Unpaid == true ? StatusCodes.Status402PaymentRequired : StatusCodes.Status403Forbidden;

    /// <summary>The refusal of a model only community nodes hold, in the words 138 D4 uses for a community group.</summary>
    public static string Refusal(string model) =>
        current.Value?.Unpaid == true
            ? $"model '{model}' is held only by community nodes, and this coordinator charges points for their work: add the header "
              + $"{PointsHeader} with a token made with your account's key (a node makes one: POST /api/control/community/token)"
            : $"model '{model}' is held only by community nodes: machines of other owners, and the one that answers can see this prompt "
              + $"and the answer. To send it anyway, add the header {InferenceCore.CommunityHeader}: accept";

    private sealed class Restore(Word? previous) : IDisposable
    {
        public void Dispose() => current.Value = previous;
    }
}

public sealed class CommunityConsentMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var said = CommunityConsent.SaidBy(context);
        var book = context.RequestServices?.GetService<PointsBook>();
        string? payer = null;
        var header = context.Request.Headers[CommunityConsent.PointsHeader].ToString();

        // A token where nothing is charged costs nothing and is not read. Where something is, a bad one is refused rather than
        // read as no token: a request that meant to pay must not go elsewhere, or nowhere, without saying why.
        if (book is { Spending: true } && !string.IsNullOrWhiteSpace(header))
        {
            var token = PointsToken.Read(header, out var problem);
            var refusal = token is null
                ? problem
                : token.Problem(book.Fingerprint!, context.RequestServices.GetService<TimeProvider>()?.GetUtcNow() ?? DateTimeOffset.UtcNow,
                    TimeSpan.FromDays(book.SpendingTokenMaxDays));

            if (refusal is not null)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsJsonAsync(new { error = $"{CommunityConsent.PointsHeader} is not accepted: {refusal}" });
                return;
            }

            payer = token!.Account;
        }

        // Phase 179 D2: on a route that splits nothing the header is refused, never ignored: the request would go whole to one machine.
        if (HttpMethods.IsPost(context.Request.Method) && context.Request.Headers.ContainsKey(CommunityScatter.Header))
        {
            var standard = context.RequestServices?.GetService<Microsoft.Extensions.Options.IOptions<CommunityOptions>>()?.Value.Scatter.MaxShare
                ?? new CommunityScatterOptions().MaxShare;
            var share = CommunityScatter.ShareOf(context.Request, standard, out var wrong);

            if (wrong is null && share is not null && !CommunityScatter.TakesHeader(context.Request.Path))
            {
                wrong = $"{CommunityScatter.Header} splits a batch (POST /v1/batches) or a document (POST /api/community/scatter); a single request goes whole to one machine";
            }

            if (wrong is not null)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsJsonAsync(new { error = wrong });
                return;
            }

            context.Items[typeof(ScatterPlan)] = share;
        }

        // Phase 180: asked per request; refused, never ignored, where it cannot be kept — a vector of placeholders is not the one asked for.
        var names = CommunityNames.AskOf(context.Request, context.RequestServices?.GetService<NameKeeper>(), out var namesProblem);

        if (namesProblem is null && names is not null && CommunityNames.IsEmbedding(context.Request.Path))
        {
            namesProblem = $"{CommunityNames.Header} keeps names from a chat or a completion; an embedding of placeholders is not the embedding asked for. "
                + $"Send it without the header, or without {InferenceCore.CommunityHeader} so that it stays on this operator's nodes";
        }

        if (namesProblem is not null)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = namesProblem });
            return;
        }

        var charged = book is { Spending: true };
        var word = new CommunityConsent.Word(said && (!charged || payer is not null), payer, Unpaid: said && charged && payer is null, names);
        context.Items[typeof(CommunityConsent.Word)] = word;

        using var consent = CommunityConsent.Enter(word.Accepted, word.Payer, word.Unpaid);
        using var kept = CommunityNames.Enter(names);
        await next(context);
    }
}

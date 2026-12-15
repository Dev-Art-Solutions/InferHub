using InferHub.Coordinator.Endpoints;

namespace InferHub.Coordinator.Community;

/// <summary>
/// Phase 175 D1: whether the request being served said it may go to machines of other owners. The registry reads it where every
/// route finds its nodes, so a route nobody thought of asks too — and a flow with no request behind it has no word, which is no.
/// </summary>
public static class CommunityConsent
{
    private static readonly AsyncLocal<bool> accepted = new();

    public static bool Accepted => accepted.Value;

    /// <summary>For work that outlives the request that asked for it (a text job, a batch line): its word goes with it.</summary>
    public static IDisposable Enter(bool value)
    {
        var previous = accepted.Value;
        accepted.Value = value;
        return new Restore(previous);
    }

    public static bool SaidBy(HttpContext context) =>
        string.Equals(context.Request.Headers[InferenceCore.CommunityHeader].ToString().Trim(), "accept", StringComparison.OrdinalIgnoreCase);

    /// <summary>The 403 of a model only community nodes hold, in the words 138 D4 uses for a community group.</summary>
    public static string Refusal(string model) =>
        $"model '{model}' is held only by community nodes: machines of other owners, and the one that answers can see this prompt "
        + $"and the answer. To send it anyway, add the header {InferenceCore.CommunityHeader}: accept";

    private sealed class Restore(bool previous) : IDisposable
    {
        public void Dispose() => accepted.Value = previous;
    }
}

public sealed class CommunityConsentMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        using var consent = CommunityConsent.Enter(CommunityConsent.SaidBy(context));
        await next(context);
    }
}

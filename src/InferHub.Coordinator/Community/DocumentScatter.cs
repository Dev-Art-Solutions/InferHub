using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using InferHub.Coordinator.Endpoints;
using InferHub.Coordinator.Observability;
using InferHub.Coordinator.Services;
using InferHub.Shared.Contracts;
using Microsoft.Extensions.Options;

namespace InferHub.Coordinator.Community;

/// <param name="Instruction">What to do with each part. Every machine that gets a part sees it.</param>
/// <param name="Combine">What to do with the answers, on the operator's own nodes only; without it they are joined in the document's order.</param>
/// <param name="CombineModel">The model that combines, when the one that reads the parts is held only by community nodes.</param>
/// <param name="Options">Ollama's <c>options</c>, sent with every part.</param>
public sealed record ScatterRequest(
    string? Model, string? Instruction, string? Document, decimal? MaxShare = null, int? PartChars = null, string? Combine = null,
    string? CombineModel = null, JsonObject? Options = null);

/// <summary>
/// Phase 179 D4: <c>POST /api/community/scatter</c>. A document is cut into parts, each part is the blocking chat <see cref="InferenceCore"/>
/// already runs — so limits, queues, holds and checks are a chat's own — under a <see cref="ScatterPlan"/>, and the answers are put
/// together here. Nothing of it is kept once the request ends, and nothing but counts is logged (rule 7).
/// </summary>
public static class DocumentScatter
{
    /// <summary>Shorter than this a part is not worth a machine, and the instruction outweighs it.</summary>
    public const int LeastPartChars = 200;

    private sealed record PartAnswer(string? Text, int Status, string? Error);

    public static async Task<IResult> HandleAsync(ScatterRequest request, HttpContext http, CancellationToken cancellationToken)
    {
        var services = http.RequestServices;
        var settings = services.GetRequiredService<IOptions<CommunityOptions>>().Value.Scatter;
        var registry = services.GetRequiredService<INodeRegistry>();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(DocumentScatter));
        var context = InferenceCore.ClientContext.From(http);

        static IResult Refuse(int status, string error) => Results.Json(new { error }, statusCode: status);

        IResult NotNow(string error)
        {
            http.Response.Headers.RetryAfter = "60";
            return Refuse(StatusCodes.Status503ServiceUnavailable, error);
        }

        if (string.IsNullOrWhiteSpace(request.Model) || string.IsNullOrWhiteSpace(request.Instruction) || string.IsNullOrWhiteSpace(request.Document))
        {
            return Refuse(400, "model, instruction and document are required");
        }

        if (request.Document.Length > settings.MaxDocumentChars)
        {
            return Refuse(413, $"the document has {request.Document.Length} characters and Community:Scatter:MaxDocumentChars is {settings.MaxDocumentChars}");
        }

        var share = request.MaxShare ?? CommunityConsent.ScatterOf(http) ?? settings.MaxShare;

        if (!CommunityScatter.IsShare(share))
        {
            return Refuse(400, $"maxShare is the most of the document one account may be sent, from {CommunityScatter.LeastShare} to {CommunityScatter.MostShare}");
        }

        if (request.PartChars is < LeastPartChars)
        {
            return Refuse(400, $"partChars must be at least {LeastPartChars}");
        }

        // D3: one vendor would read all of it.
        if (ProviderSteer.From(http.Request).ProviderId is not null)
        {
            return Refuse(400, $"a scattered document goes to no provider; send it without {ProviderSteer.HeaderName}");
        }

        if (context.CommunityWord?.Unpaid == true)
        {
            return Refuse(402, $"this coordinator charges points for community work: add the header {CommunityConsent.PointsHeader} with a token made with your account's key");
        }

        if (!context.CommunityAccepted)
        {
            return Refuse(403, "this splits a document between machines of other owners, and each can read the instruction and the parts it gets. "
                + $"To send it, add the header {InferenceCore.CommunityHeader}: accept");
        }

        var parts = DocumentParts.Split(request.Document, request.PartChars ?? settings.PartChars, share);
        var plan = new ScatterPlan(parts.Select(p => (long)p.Text.Length).ToArray(), share);

        if (plan.Limit == 0)
        {
            return Refuse(400, $"the document is too short to split so that nobody gets more than {share:0.##} of it");
        }

        var model = context.Names?.Resolve(request.Model, CapabilityKinds.Chat, context.Client, nodeOnly: true) ?? request.Model;

        if (ModelAllowlist.Allows(context.Client, model)
            && CommunityScatter.Shortage(registry, plan, model, CapabilityKinds.Chat, parts.Count) is var (status, message))
        {
            return status == StatusCodes.Status503ServiceUnavailable ? NotNow(message) : Refuse(status, message);
        }

        // D4: whoever combines reads every answer, so that is only ever a node of the operator's — and it is known before a part is paid for.
        var combiner = context with { CommunityAccepted = false, CommunityWord = null };
        var combineModel = string.IsNullOrWhiteSpace(request.CombineModel) ? request.Model : request.CombineModel;

        if (!string.IsNullOrWhiteSpace(request.Combine))
        {
            using var home = CommunityConsent.Enter(false);
            var served = context.Names?.Resolve(combineModel, CapabilityKinds.Chat, context.Client, nodeOnly: true) ?? combineModel;

            if (!ModelAllowlist.Allows(context.Client, served) || registry.FindNodesWithModel(served, CapabilityKinds.Chat).Count == 0)
            {
                return NotNow($"combine reads every answer, so it runs only on this coordinator's own nodes, and none of them can run '{combineModel}' now: "
                    + "name one they hold in combineModel, or leave combine out to get the answers joined in order");
            }
        }

        async Task<PartAnswer> Ask(string asked, string prompt, InferenceCore.ClientContext caller, CancellationToken token)
        {
            var body = new JsonObject
            {
                ["model"] = asked,
                ["stream"] = false,
                ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = prompt })
            };

            if (request.Options is { } options)
            {
                body["options"] = options.DeepClone();
            }

            var json = body.ToJsonString();
            var deadline = DateTimeOffset.UtcNow.AddSeconds(settings.WaitSeconds);
            var failures = 0;

            while (true)
            {
                var outcome = await InferenceCore.DispatchAsync(
                    "chat", json, asked, stream: false, conversationKey: null, caller,
                    services.GetRequiredService<Services.IRouter>(), registry, services.GetRequiredService<IDispatcher>(),
                    services.GetRequiredService<IProviderDispatcher>(), services.GetRequiredService<Metrics>(), logger, token, new ProviderSteer(null, NodeOnly: true));

                if (!outcome.IsError)
                {
                    return new PartAnswer(ContentOf(outcome.ResponseJson), 200, null);
                }

                var left = deadline - DateTimeOffset.UtcNow;

                // "Not now" is waited out, as a batch line waits (161 D2). A machine that broke on a part costs one more try, not the document.
                if (outcome.ErrorStatus is 503 or 429 ? left > TimeSpan.Zero : outcome.ErrorStatus >= 500 && failures++ == 0)
                {
                    var wait = TimeSpan.FromSeconds(Math.Clamp(outcome.RetryAfterSeconds ?? 1, 1, 5));
                    await Task.Delay(left > TimeSpan.Zero && left < wait ? left : wait, token);
                    continue;
                }

                return new PartAnswer(null, outcome.ErrorStatus!.Value, outcome.ErrorMessage);
            }
        }

        var answers = new PartAnswer?[parts.Count];
        var failed = 0;

        logger.LogInformation("Scattering a document for client {ClientId}: {Parts} parts for {Model}, at most {Limit} for each account", context.Client.Id, parts.Count, model, plan.Limit);

        using (var places = new SemaphoreSlim(settings.Parallel))
        {
            await Task.WhenAll(parts.Select(async (part, index) =>
            {
                await places.WaitAsync(cancellationToken);

                try
                {
                    // Once a part failed the document cannot be whole: the rest are not sent, and not paid for.
                    if (Volatile.Read(ref failed) != 0)
                    {
                        return;
                    }

                    using var scattered = CommunityScatter.Enter(plan, index);
                    answers[index] = await Ask(request.Model, $"{request.Instruction.Trim()}\n\n{part.Text}", context, cancellationToken);

                    if (answers[index]!.Error is not null)
                    {
                        Volatile.Write(ref failed, 1);
                    }
                }
                finally
                {
                    places.Release();
                }
            }));
        }

        var report = plan.Report();
        var listed = answers.Select((answer, index) => new { index, response = answer?.Text, error = answer is null ? "not sent: another part failed" : answer.Error }).ToArray();

        logger.LogInformation("Scattered a document for client {ClientId}: {Answered} of {Parts} parts answered, {Accounts} accounts, the largest got {Largest}, {AtHome} at home",
            context.Client.Id, answers.Count(a => a?.Text is not null), report.Parts, report.Accounts, report.Largest, report.AtHome);

        if (failed != 0)
        {
            // What did come back was paid for, so it is given.
            var first = answers.Select((answer, index) => (answer, index)).First(a => a.answer?.Error is not null);
            return Results.Json(
                new { error = $"part {first.index} was not answered: {first.answer!.Error}", model = request.Model, parts = listed, scatter = report },
                statusCode: first.answer.Status >= 400 ? first.answer.Status : StatusCodes.Status502BadGateway);
        }

        if (string.IsNullOrWhiteSpace(request.Combine))
        {
            var joined = new StringBuilder();

            for (var i = 0; i < parts.Count; i++)
            {
                joined.Append(answers[i]!.Text!.Trim()).Append(i == parts.Count - 1 ? "" : parts[i].Break);
            }

            return Results.Json(new { model = request.Model, response = joined.ToString(), combined = false, parts = listed, scatter = report });
        }

        using var atHome = CommunityConsent.Enter(false);
        var whole = await Ask(combineModel, $"{request.Combine.Trim()}\n\n{string.Join("\n\n", answers.Select(a => a!.Text!.Trim()))}", combiner, cancellationToken);

        return whole.Error is not null
            ? Results.Json(new { error = $"the parts were answered and combining them failed: {whole.Error}", model = request.Model, parts = listed, scatter = report }, statusCode: whole.Status)
            : Results.Json(new { model = request.Model, response = whole.Text, combined = true, combineModel, parts = listed, scatter = report });
    }

    private static string ContentOf(string? json)
    {
        try
        {
            return (JsonNode.Parse(json ?? "{}")?["message"]?["content"] as JsonValue)?.TryGetValue<string>(out var text) == true ? text : "";
        }
        catch (JsonException)
        {
            return "";
        }
    }
}

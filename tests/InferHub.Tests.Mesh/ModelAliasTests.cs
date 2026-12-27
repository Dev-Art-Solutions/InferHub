using System.Net;
using System.Text;
using System.Text.Json;
using InferHub.Coordinator.Auth;
using InferHub.Coordinator.Endpoints;
using InferHub.Coordinator.Services;
using InferHub.Shared.Contracts;
using InferHub.Shared.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace InferHub.Tests;

/// <summary>
/// Phase 171: a name that is not a model, answered by the model the operator named for it — on every dialect, on the hub and
/// on a solo node, over real Kestrel.
/// </summary>
public class ModelAliasTests
{
    private const string Answer = """
    {"model":"llama3","created_at":"2026-01-01T00:00:00Z","message":{"role":"assistant","content":"Hi."},"response":"Hi.","done":true,"done_reason":"stop","prompt_eval_count":11,"eval_count":4}
    """;

    private static readonly string[] Stream =
    [
        """{"model":"llama3","message":{"role":"assistant","content":"Hi"},"done":false}""",
        """{"model":"llama3","message":{"role":"assistant","content":""},"done":true,"done_reason":"stop"}"""
    ];

    private static readonly (string Name, string[] Models)[] Aliases =
    [
        ("claude-*", ["not-here", "llama3"]),
        ("smart", ["llama3"]),
        ("gone", ["not-here"])
    ];

    public static TheoryData<string, string> Surfaces => new()
    {
        { "/api/chat", """{"model":"claude-haiku-9","stream":false,"messages":[{"role":"user","content":"hi"}]}""" },
        { "/api/generate", """{"model":"claude-haiku-9","stream":false,"prompt":"hi"}""" },
        { "/v1/chat/completions", """{"model":"claude-haiku-9","messages":[{"role":"user","content":"hi"}]}""" },
        { "/v1/completions", """{"model":"claude-haiku-9","prompt":"hi"}""" },
        { "/v1/messages", """{"model":"claude-haiku-9","max_tokens":9,"messages":[{"role":"user","content":"hi"}]}""" },
        { "/v1/responses", """{"model":"claude-haiku-9","input":"hi"}""" },
        { "/v1beta/models/claude-haiku-9:generateContent", """{"contents":[{"parts":[{"text":"hi"}]}]}""" }
    };

    [Theory]
    [MemberData(nameof(Surfaces))]
    public async Task EveryDialectIsAnsweredByTheModelUnderTheNameAskedFor(string path, string body)
    {
        await using var hub = await Hub(Answer);
        await using var solo = await Solo(new ScriptedBackend { BlockingResponse = Answer });

        foreach (var (client, sent) in new (HttpClient, Func<string?>)[] { (hub.Client, () => hub.LastJobJson), (solo.Client, () => solo.Backend.LastRequestJson) })
        {
            using var response = await client.PostAsync(path, Json(body));
            var text = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("llama3", response.Headers.GetValues(ModelNameJson.Header).Single());
            Assert.Equal("llama3", JsonDocument.Parse(sent()!).RootElement.GetProperty("model").GetString());

            // Both hosts keep the caller's name in the body, as each dialect spells it.
            Assert.Contains("claude-haiku-9", text);
            Assert.DoesNotContain("llama3", text);
        }
    }

    [Fact]
    public async Task AStreamCarriesTheNameAskedForInEveryPiece()
    {
        await using var hub = await Hub(Answer, Stream);
        await using var solo = await Solo(new ScriptedBackend().Streaming(Stream));

        foreach (var client in new[] { hub.Client, solo.Client })
        {
            using var response = await client.PostAsync("/api/chat", Json("""{"model":"smart","messages":[{"role":"user","content":"hi"}]}"""));
            var lines = (await response.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);

            Assert.Equal("llama3", response.Headers.GetValues(ModelNameJson.Header).Single());
            Assert.Equal(2, lines.Length);
            Assert.All(lines, line => Assert.Equal("smart", JsonDocument.Parse(line).RootElement.GetProperty("model").GetString()));
        }
    }

    [Fact]
    public async Task ARealModelIsItselfAndSaysNothingNew()
    {
        // The alias of the same name never takes it: an operator who pulls a model called 'smart' gets that model.
        await using var hub = await Hub(Answer, models: [new ModelInfo("smart", "d", 1), new ModelInfo("llama3", "d", 1)]);
        await using var solo = await Solo(new ScriptedBackend { BlockingResponse = Answer, Models = [new ModelInfo("smart", "d", 1), new ModelInfo("llama3", "d", 1)] });

        foreach (var (client, sent) in new (HttpClient, Func<string?>)[] { (hub.Client, () => hub.LastJobJson), (solo.Client, () => solo.Backend.LastRequestJson) })
        {
            using var response = await client.PostAsync("/api/chat", Json("""{"model":"smart","stream":false,"messages":[{"role":"user","content":"hi"}]}"""));

            Assert.False(response.Headers.Contains(ModelNameJson.Header));
            Assert.Equal("smart", JsonDocument.Parse(sent()!).RootElement.GetProperty("model").GetString());
        }
    }

    [Fact]
    public async Task AnEmbeddingTakesTheFirstModelAndNeverASecond()
    {
        // The first is not here and the second is: a chat moves on, an embedding must not — its vectors are another space's.
        await using var hub = await Hub(Answer);
        var names = hub.Services.GetRequiredService<ModelNames>();

        Assert.Equal("llama3", names.Resolve("claude-x", CapabilityKinds.Chat, ResolvedClient.Anonymous));
        Assert.Equal("not-here", names.Resolve("claude-x", CapabilityKinds.Embed, ResolvedClient.Anonymous));

        await using var solo = await Solo(new ScriptedBackend());
        await solo.Client.PostAsync("/api/embed", Json("""{"model":"claude-x","input":"hi"}"""));
        Assert.Equal("not-here", JsonDocument.Parse(solo.Backend.LastRequestJson!).RootElement.GetProperty("model").GetString());

        using var embedded = await solo.Client.PostAsync("/api/embed", Json("""{"model":"smart","input":"hi"}"""));
        Assert.Equal("llama3", embedded.Headers.GetValues(ModelNameJson.Header).Single());
        Assert.Equal("smart", JsonDocument.Parse(await embedded.Content.ReadAsStringAsync()).RootElement.GetProperty("model").GetString());
    }

    [Fact]
    public async Task AnAllowlistIsAboutModelsNotNames()
    {
        await using var hub = await Hub(Answer);
        var names = hub.Services.GetRequiredService<ModelNames>();

        // Allowed the model: the alias works. Allowed only the alias's name, or another model: it is not an alias for this key.
        Assert.Equal("llama3", names.Resolve("smart", CapabilityKinds.Chat, Only("llama3")));
        Assert.Equal("smart", names.Resolve("smart", CapabilityKinds.Chat, Only("smart")));
        Assert.Equal("smart", names.Resolve("smart", CapabilityKinds.Chat, Only("other")));
    }

    [Fact]
    public async Task ACloudModelAnswersOnlyWhereItIsListedAndMappedAndNotWhenTheCallerStaysLocal()
    {
        var providers = new ProviderOptions();
        providers.Entries["cloud"] = new ProviderDefinition
        {
            Enabled = true,
            Type = ProviderDefinition.TypeOpenAiCompatible,
            BaseUrl = "http://127.0.0.1:1/v1",
            ModelMap = { ["big-cloud"] = "vendor-model" }
        };
        await using var hub = await Hub(Answer, providers: providers, aliases: [("smart", ["not-here", "big-cloud"]), ("typo", ["vendor-model"])]);
        var names = hub.Services.GetRequiredService<ModelNames>();

        Assert.Equal("big-cloud", names.Resolve("smart", CapabilityKinds.Chat, ResolvedClient.Anonymous));
        Assert.Equal("not-here", names.Resolve("smart", CapabilityKinds.Chat, ResolvedClient.Anonymous, nodeOnly: true));
        Assert.Equal("vendor-model", names.Resolve("typo", CapabilityKinds.Chat, ResolvedClient.Anonymous));
        Assert.Null(names.States().Single(s => s.Name == "typo").AnsweredBy);
        Assert.Equal("provider:cloud", names.States().Single(s => s.Name == "smart").Models[1].Source);
    }

    [Fact]
    public async Task AModelThatIsHereButCannotAnswerNowIsPassedOverAndOneThatIsBusyIsNot()
    {
        await using var hub = await Hub(Answer, models: [new ModelInfo("first", "d", 1)], aliases: [("smart", ["first", "second"])]);
        var registry = (NodeRegistry)hub.Services.GetRequiredService<INodeRegistry>();
        var names = hub.Services.GetRequiredService<ModelNames>();
        var now = DateTimeOffset.UtcNow;
        registry.Upsert("conn-2", new NodeRegistration("node-2", "second", "http://localhost:11434/", "test"), now);
        registry.ReportModels("conn-2", new NodeModels("node-2", [new ModelInfo("second", "d", 1)], now), now);

        registry.IncrementInFlight("conn-1");
        Assert.Equal("first", names.Resolve("smart", CapabilityKinds.Chat, ResolvedClient.Anonymous));

        registry.Remove("conn-1");
        Assert.Equal("second", names.Resolve("smart", CapabilityKinds.Chat, ResolvedClient.Anonymous));
    }

    [Fact]
    public async Task ListsShowTheExactNamesThatHaveAnAnswerAndNotThePatterns()
    {
        await using var hub = await Hub(Answer);
        await using var solo = await Solo(new ScriptedBackend());

        foreach (var client in new[] { hub.Client, solo.Client })
        {
            var tags = JsonDocument.Parse(await client.GetStringAsync("/api/tags")).RootElement.GetProperty("models").EnumerateArray().Select(m => m.GetProperty("name").GetString());
            var list = JsonDocument.Parse(await client.GetStringAsync("/v1/models")).RootElement.GetProperty("data").EnumerateArray().ToArray();

            Assert.Equal(["llama3", "smart"], tags);
            Assert.Equal(["llama3", "smart"], list.Select(m => m.GetProperty("id").GetString()));
            Assert.Equal(list[0].GetProperty("capabilities").GetRawText(), list[1].GetProperty("capabilities").GetRawText());
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/v1/models/smart")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/v1/models/gone")).StatusCode);
        }
    }

    /// <summary>Phase 185: Ollama answers to <c>llama3</c> and lists <c>llama3:latest</c>; a solo node's model lookup now does too.</summary>
    [Fact]
    public async Task ASoloNodeFindsAModelListedUnderItsLatest()
    {
        await using var solo = await Solo(new ScriptedBackend { Models = [new ModelInfo("llama3:latest", "d", 1)] });

        Assert.Equal("llama3", JsonDocument.Parse(await solo.Client.GetStringAsync("/v1/models/llama3")).RootElement.GetProperty("id").GetString());
        Assert.Equal("models/llama3", JsonDocument.Parse(await solo.Client.GetStringAsync("/v1beta/models/llama3")).RootElement.GetProperty("name").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await solo.Client.GetAsync("/v1/models/llama3:8b")).StatusCode);
    }

    [Fact]
    public async Task TheAdminViewSaysWhatEachNameIsNow()
    {
        await using var hub = await Hub(Answer);
        var rows = JsonDocument.Parse(await hub.Client.GetStringAsync("/api/admin/model-aliases")).RootElement.GetProperty("aliases").EnumerateArray().ToArray();

        Assert.Equal(["claude-*", "smart", "gone"], rows.Select(r => r.GetProperty("name").GetString()));
        Assert.Equal("llama3", rows[0].GetProperty("answeredBy").GetString());
        Assert.Equal(JsonValueKind.Null, rows[0].GetProperty("models")[0].GetProperty("source").ValueKind);
        Assert.Equal("node", rows[0].GetProperty("models")[1].GetProperty("source").GetString());
        Assert.Equal(JsonValueKind.Null, rows[2].GetProperty("answeredBy").ValueKind);
    }

    /// <summary>D6: found in phase 170 and older than it — a solo node answered a model it does not have with a 502.</summary>
    [Theory]
    [InlineData("/api/chat", """{"model":"nope","stream":false,"messages":[{"role":"user","content":"hi"}]}""")]
    [InlineData("/api/chat", """{"model":"nope","messages":[{"role":"user","content":"hi"}]}""")]
    [InlineData("/api/embed", """{"model":"nope","input":"hi"}""")]
    [InlineData("/v1/chat/completions", """{"model":"nope","messages":[{"role":"user","content":"hi"}]}""")]
    [InlineData("/v1/chat/completions", """{"model":"nope","stream":true,"messages":[{"role":"user","content":"hi"}]}""")]
    [InlineData("/v1/completions", """{"model":"nope","prompt":"hi"}""")]
    [InlineData("/v1/messages", """{"model":"nope","max_tokens":9,"stream":true,"messages":[{"role":"user","content":"hi"}]}""")]
    [InlineData("/v1/responses", """{"model":"nope","input":"hi"}""")]
    [InlineData("/v1beta/models/nope:generateContent", """{"contents":[{"parts":[{"text":"hi"}]}]}""")]
    public async Task ASoloNodeAnswersAModelItDoesNotHaveWithA404(string path, string body)
    {
        await using var solo = await Solo(new ScriptedBackend { Failure = new InvalidOperationException("""{"error":"model 'nope' not found"}""") });

        using var response = await solo.Client.PostAsync(path, Json(body));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("not found", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AFailureThatOnlySaysNotFoundIsStillA502()
    {
        // The model is on the box; what was not found is something else.
        await using var solo = await Solo(new ScriptedBackend { Failure = new InvalidOperationException("libcublas.so.12 not found") });

        using var response = await solo.Client.PostAsync("/v1/chat/completions", Json("""{"model":"llama3","messages":[{"role":"user","content":"hi"}]}"""));

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
    }

    [Fact]
    public async Task ASoloNodeRefusesToStartOnAnAliasThatNamesNothing()
    {
        var failure = await SoloHost.StartExpectingFailureAsync(
            "--LocalApi:Enabled=true", "--Coordinator:Enabled=false", "--Models:Aliases:0:Name=cl*ude", "--Models:Aliases:0:Models:0=x");

        Assert.Contains("'*' may only be the last character", failure.ToString());
    }

    private static Task<HubHost> Hub(
        string blocking,
        string[]? chunks = null,
        IReadOnlyList<ModelInfo>? models = null,
        ProviderOptions? providers = null,
        (string, string[])[]? aliases = null) =>
        HubHost.StartAsync(
            blocking,
            chunks,
            models: models,
            providers: providers,
            configure: builder =>
            {
                builder.Services.Configure<ModelAliasOptions>(options =>
                    options.Aliases = [.. (aliases ?? Aliases).Select(a => new ModelAlias { Name = a.Item1, Models = [.. a.Item2] })]);
                builder.Services.AddSingleton<ModelNames>();
            },
            map: app => app.MapModelAliasEndpoints());

    private static Task<SoloHost> Solo(ScriptedBackend backend) =>
        SoloHost.StartAsync(
            backend,
            [.. Aliases.SelectMany((alias, i) => alias.Models
                .Select((model, m) => $"--Models:Aliases:{i}:Models:{m}={model}")
                .Prepend($"--Models:Aliases:{i}:Name={alias.Name}"))]);

    private static ResolvedClient Only(string model) =>
        ResolvedClient.Anonymous with { Limits = new ClientLimits { AllowedModels = [model] } };

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");
}

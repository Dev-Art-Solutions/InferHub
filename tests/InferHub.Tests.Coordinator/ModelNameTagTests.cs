using System.Net;
using System.Text;
using System.Text.Json;
using InferHub.Coordinator.Auth;
using InferHub.Coordinator.Endpoints;
using InferHub.Coordinator.Services;
using InferHub.Shared.Contracts;
using InferHub.Shared.Ingestion;
using InferHub.Shared.Models;
using InferHub.Shared.Vector;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace InferHub.Tests;

/// <summary>
/// Phase 185: <c>name</c> and <c>name:latest</c> are one model. The spelling somebody holds always wins; the other is taken only
/// when nobody holds the one asked for, the node is sent the name it lists, and the caller gets back the name it wrote.
/// </summary>
public class ModelNameTagTests
{
    private const string Answer = """
    {"model":"llama3:latest","message":{"role":"assistant","content":"Hi."},"response":"Hi.","done":true,"done_reason":"stop","prompt_eval_count":11,"eval_count":4}
    """;

    private const string Vectors = """{"model":"bge:latest","embeddings":[[0.1,0.2,0.3]],"prompt_eval_count":4}""";

    public static TheoryData<string, string> Surfaces => new()
    {
        { "/api/chat", """{"model":"llama3","stream":false,"messages":[{"role":"user","content":"hi"}]}""" },
        { "/api/generate", """{"model":"llama3","stream":false,"prompt":"hi"}""" },
        { "/v1/chat/completions", """{"model":"llama3","messages":[{"role":"user","content":"hi"}]}""" },
        { "/v1/messages", """{"model":"llama3","max_tokens":9,"messages":[{"role":"user","content":"hi"}]}""" },
        { "/v1/responses", """{"model":"llama3","input":"hi"}""" },
        { "/v1beta/models/llama3:generateContent", """{"contents":[{"parts":[{"text":"hi"}]}]}""" }
    };

    [Theory]
    [MemberData(nameof(Surfaces))]
    public async Task ABareNameReachesTheNodeThatListsItsLatest(string path, string body)
    {
        await using var hub = await Hub(["llama3:latest"]);

        using var response = await hub.Client.PostAsync(path, Json(body));
        var text = await response.Content.ReadAsStringAsync();

        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        Assert.Equal("llama3:latest", Sent(hub));
        Assert.Equal("llama3:latest", response.Headers.GetValues(ModelNameJson.Header).Single());
        Assert.DoesNotContain("llama3:latest", text);
    }

    [Fact]
    public async Task ATagReachesTheNodeThatListsTheBareName()
    {
        await using var hub = await Hub(["llama3"]);

        using var response = await hub.Client.PostAsync("/api/chat", Json(Chat("llama3:latest")));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("llama3", Sent(hub));
    }

    [Theory]
    [InlineData("llama3")]
    [InlineData("llama3:latest")]
    public async Task TheSpellingSomebodyHoldsIsNeverChanged(string asked)
    {
        await using var hub = await Hub(["llama3", "llama3:latest"]);

        using var response = await hub.Client.PostAsync("/api/chat", Json(Chat(asked)));

        Assert.Equal(asked, Sent(hub));
        Assert.False(response.Headers.Contains(ModelNameJson.Header));
    }

    [Fact]
    public async Task AnotherTagIsAnotherModel()
    {
        await using var hub = await Hub(["llama3:latest"]);

        using var response = await hub.Client.PostAsync("/api/chat", Json(Chat("llama3:8b")));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Null(hub.LastJobJson);
    }

    [Fact]
    public async Task AModelHeldButNotServingIsA503UnderEitherName()
    {
        await using var hub = await Hub(["llama3:latest"]);
        hub.Services.GetRequiredService<INodeRegistry>().Touch("conn-1", new Heartbeat("node-1", DateTimeOffset.UtcNow, 0, BackendHealth.Unreachable), DateTimeOffset.UtcNow);

        using var response = await hub.Client.PostAsync("/api/chat", Json(Chat("llama3")));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Theory]
    [InlineData("llama3", "llama3")]
    [InlineData("llama3", "llama3:latest")]
    [InlineData("llama3:latest", "llama3")]
    public async Task AnAllowlistNamesTheModelInEitherSpelling(string listed, string asked)
    {
        await using var hub = await Hub(["llama3:latest"], new ClientLimits { AllowedModels = [listed] });

        using var response = await hub.Client.PostAsync("/api/chat", Json(Chat(asked)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("/api/chat", """{"model":"llama3","stream":false,"messages":[{"role":"user","content":"hi"}]}""")]
    [InlineData("/api/embed", """{"model":"llama3","input":"hi"}""")]
    public async Task OutsideTheListTheAnswerIsTheOneForAModelNobodyHolds(string path, string body)
    {
        var limits = new ClientLimits { AllowedModels = ["other"] };
        await using var held = await Hub(["llama3:latest"], limits);
        await using var missing = await Hub(["something-else"], limits);

        using var refused = await held.Client.PostAsync(path, Json(body));
        using var unknown = await missing.Client.PostAsync(path, Json(body));

        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        Assert.Equal(await unknown.Content.ReadAsStringAsync(), await refused.Content.ReadAsStringAsync());
        Assert.Null(held.LastJobJson);
    }

    [Fact]
    public async Task AnAliasStillWinsAndItsTargetMayBeWrittenEitherWay()
    {
        await using var hub = await Hub(
            ["llama3:latest", "qwen3:latest"],
            aliases: [new ModelAlias { Name = "llama3", Models = ["qwen3"] }, new ModelAlias { Name = "smart", Models = ["qwen3"] }]);
        var names = hub.Services.GetRequiredService<ModelNames>();

        // What the operator wrote for this very name answered it before this phase, and still does.
        Assert.Equal("qwen3:latest", names.Resolve("llama3", CapabilityKinds.Chat, ResolvedClient.Anonymous));
        Assert.Equal("qwen3:latest", names.Resolve("smart", CapabilityKinds.Embed, ResolvedClient.Anonymous));
        Assert.Equal("node", names.States().Single(s => s.Name == "smart").Models.Single().Source);
        Assert.Contains(names.Listed(), entry => entry == ("smart", "qwen3:latest"));
    }

    [Fact]
    public async Task AProviderIsNeverReachedByTheOtherSpelling()
    {
        var providers = new ProviderOptions();
        providers.Entries["cloud"] = new ProviderDefinition
        {
            Enabled = true,
            Type = ProviderDefinition.TypeOpenAiCompatible,
            BaseUrl = "http://127.0.0.1:1/v1",
            ModelMap = { ["big:latest"] = "vendor-model" }
        };
        await using var hub = await Hub(["llama3:latest"], providers: providers);

        Assert.Equal("big", hub.Services.GetRequiredService<ModelNames>().Resolve("big", CapabilityKinds.Chat, ResolvedClient.Anonymous));
    }

    [Fact]
    public async Task AskingAboutOneModelFindsItAndTheListIsAsItWas()
    {
        await using var hub = await Hub(["llama3:latest"]);

        var one = JsonDocument.Parse(await hub.Client.GetStringAsync("/v1/models/llama3")).RootElement;
        var tags = JsonDocument.Parse(await hub.Client.GetStringAsync("/api/tags")).RootElement.GetProperty("models");

        Assert.Equal("llama3", one.GetProperty("id").GetString());
        Assert.Equal("models/llama3", JsonDocument.Parse(await hub.Client.GetStringAsync("/v1beta/models/llama3")).RootElement.GetProperty("name").GetString());
        Assert.Equal("llama3:latest", Assert.Single(tags.EnumerateArray()).GetProperty("name").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await hub.Client.GetAsync("/v1/models/llama3:8b")).StatusCode);
    }

    // ---- what the hub embeds beside a request ------------------------------------------------------

    [Theory]
    [InlineData("/api/vector/docs/upsert", """{"id":"a","text":"hello"}""")]
    [InlineData("/api/vector/docs/query", """{"text":"hello","model":"bge","k":3}""")]
    [InlineData("/api/collections/docs/search", """{"query":"hello"}""")]
    [InlineData("/api/collections/docs/documents", """{"id":"doc-1","text":"hello there, a short document","model":"bge"}""")]
    [InlineData("/api/embed", """{"model":"bge","input":"hello"}""")]
    public async Task RetrievalFindsTheEmbeddingModelUnderItsLatest(string route, string body)
    {
        // The operator's default is written bare, as nomic-embed-text is in the shipped settings; the key's list holds neither.
        await using var hub = await Hub(["bge:latest"], route == "/api/embed" ? null : new ClientLimits { AllowedModels = ["llama3"] }, answer: Vectors);

        using var response = await hub.Client.PostAsync(route, Json(body));

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal("embed", hub.Dispatcher.LastJobKind);
        Assert.Equal("bge:latest", Sent(hub));
    }

    // ---- harness -----------------------------------------------------------------------------------

    private static async Task<HubHost> Hub(
        string[] models,
        ClientLimits? limits = null,
        List<ModelAlias>? aliases = null,
        ProviderOptions? providers = null,
        string answer = Answer)
    {
        var client = new ResolvedClient("team-a", limits);

        var hub = await HubHost.StartAsync(
            answer,
            models: [.. models.Select(name => new ModelInfo(name, "d", 1))],
            retrieval: true,
            providers: providers,
            configure: builder =>
            {
                builder.Services.Configure<ModelAliasOptions>(o => o.Aliases = aliases ?? []);
                builder.Services.AddSingleton<ModelNames>();
                builder.Services.Configure<VectorStoreOptions>(o => o.DefaultEmbeddingModel = "bge");
                builder.Services.AddHttpContextAccessor();
                builder.Services.AddSingleton<IRouter>(sp =>
                {
                    var routing = Options.Create(new RouterOptions());
                    return new Router(sp.GetRequiredService<INodeRegistry>(), new ConversationAffinity(routing), new ThroughputTracker(), routing);
                });
                // The container's own choice of constructor, as in the shipped host: the registry has to arrive without being passed.
                builder.Services.AddSingleton<IEmbeddingDispatcher, EmbeddingDispatcher>();
            },
            map: app => app.Use(async (context, next) =>
            {
                context.Items[BearerApiKeyMiddleware.ClientItemKey] = client;
                await next();
            }));

        await hub.CreateCollectionAsync("docs", 3);
        return hub;
    }

    private static string Chat(string model) => $$"""{"model":"{{model}}","stream":false,"messages":[{"role":"user","content":"hi"}]}""";

    private static string? Sent(HubHost hub) => JsonDocument.Parse(hub.LastJobJson!).RootElement.GetProperty("model").GetString();

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");
}

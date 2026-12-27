using InferHub.Shared.Batches;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using InferHub.Coordinator.Cluster;
using InferHub.Coordinator.Observability;
using InferHub.Coordinator.Services;
using InferHub.Shared.Contracts;
using InferHub.Shared.Images;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace InferHub.Tests;

/// <summary>
/// Phase 132 D3–D4, across real sockets: a member passes on what its own nodes cannot serve, streams the answer back as it
/// comes, never passes a request on twice, serves it itself when the other member does not answer, and finds a job id on
/// whichever member holds it.
/// </summary>
public sealed class ClusterForwardingTests : IAsyncLifetime
{
    private static readonly Guid JobOnPeerB = Guid.Parse("0b6a9a9e-0000-4000-8000-000000000132");
    private static readonly Guid TextJobOnPeerB = Guid.Parse("0b6a9a9e-0000-4000-8000-000000000160");

    private readonly ConcurrentQueue<Seen> seenByB = new();
    private readonly TaskCompletionSource secondChunk = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private WebApplication peerA = null!;
    private WebApplication peerB = null!;
    private WebApplication member = null!;
    private HttpClient client = null!;

    public async Task InitializeAsync()
    {
        // hub-a holds no job and answers 404 to every job id; it is listed first, so a job lookup must go past it.
        peerA = await StartAsync(_ => { }, app => app.Run(context =>
        {
            context.Response.StatusCode = context.Request.Path.StartsWithSegments("/api/images/jobs")
                || context.Request.Path.StartsWithSegments("/api/jobs") || context.Request.Path.StartsWithSegments("/v1/jobs")
                || context.Request.Path.StartsWithSegments("/v1/files") || context.Request.Path.StartsWithSegments("/v1/batches") ? 404 : 500;
            return Task.CompletedTask;
        }));

        peerB = await StartAsync(_ => { }, app => app.Run(async context =>
        {
            using var reader = new StreamReader(context.Request.Body);
            seenByB.Enqueue(new Seen(
                context.Request.Method,
                context.Request.Path + context.Request.QueryString,
                context.Request.Headers.Authorization.ToString(),
                context.Request.Headers[ClusterForwardingMiddleware.ForwardedByHeader].ToString(),
                await reader.ReadToEndAsync()));

            if (context.Request.Path.StartsWithSegments("/api/images/jobs"))
            {
                context.Response.StatusCode = context.Request.Path.Value!.Contains(JobOnPeerB.ToString()) ? 200 : 404;
                await context.Response.WriteAsync("job on hub-b");
                return;
            }

            if (context.Request.Path.StartsWithSegments("/api/jobs") || context.Request.Path.StartsWithSegments("/v1/jobs"))
            {
                if (HttpMethods.IsPost(context.Request.Method))
                {
                    context.Response.StatusCode = 202;
                    context.Response.Headers.Location = $"/api/jobs/{TextJobOnPeerB}";
                    await context.Response.WriteAsync("text job accepted on hub-b");
                    return;
                }

                context.Response.StatusCode = context.Request.Path.Value!.Contains(TextJobOnPeerB.ToString()) ? 200 : 404;
                await context.Response.WriteAsync("text job on hub-b");
                return;
            }

            if (context.Request.Path.StartsWithSegments("/v1/files") || context.Request.Path.StartsWithSegments("/v1/batches"))
            {
                var mine = context.Request.Path.Value!.Contains("_onB") || context.Request.Path.Value.Contains("-onB") || seenByB.Last().Body.Contains("file-onB");
                context.Response.StatusCode = mine ? 200 : 404;
                await context.Response.WriteAsync("batch on hub-b");
                return;
            }

            context.Response.Headers["X-Peer"] = "hub-b";
            context.Response.Headers[ClusterRoleMiddleware.RoleHeader] = "active";
            context.Response.ContentType = "application/x-ndjson";
            await context.Response.WriteAsync("first\n");
            await context.Response.Body.FlushAsync();
            await secondChunk.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await context.Response.WriteAsync("second\n");
        }));

        member = await StartAsync(
            builder =>
            {
                var membership = new ClusterMembership("hub-m", activeActive: true);
                membership.MarkActive(0, DateTimeOffset.UtcNow);
                var registry = new NodeRegistry();
                var now = DateTimeOffset.UtcNow;
                registry.Upsert("c1", new NodeRegistration("n1", "node-1", "http://localhost:11434/", "3.92.0"), now);
                registry.ReportModels("c1", new NodeModels("n1", [new ModelInfo("local-model", "d", 1)], now), now);
                var peers = new ClusterPeers();
                peers.Replace(
                [
                    new ClusterMemberRow("hub-a", Address(peerA), TimeSpan.Zero, "[]"),
                    new ClusterMemberRow("hub-b", Address(peerB), TimeSpan.Zero,
                        ClusterPeers.Describe([new PeerModel(new ModelInfo("peer-model", "p", 2), null), new PeerModel(new ModelInfo("local-model", "x", 3), null)])),
                    new ClusterMemberRow("hub-dead", "http://127.0.0.1:1/", TimeSpan.Zero,
                        ClusterPeers.Describe([new PeerModel(new ModelInfo("dead-model", "q", 4), null)]))
                ], "hub-m", TimeSpan.FromSeconds(15));

                builder.Services.AddSingleton<IClusterMembership>(membership);
                builder.Services.AddSingleton(peers);
                builder.Services.AddSingleton<INodeRegistry>(registry);
                builder.Services.AddSingleton(Jobs(registry));
                builder.Services.Configure<InferHub.Shared.Models.ModelAliasOptions>(options => options.Aliases =
                [
                    new() { Name = "smart", Models = ["nobody-has-it", "peer-model"] },
                    new() { Name = "near", Models = ["local-model", "peer-model"] }
                ]);
                builder.Services.AddSingleton<ModelNames>();
                builder.Services.AddSingleton(Batches(registry));
                builder.Services.AddHttpClient(ClusterForwardingMiddleware.ClientName, http => http.Timeout = Timeout.InfiniteTimeSpan);
            },
            app =>
            {
                app.UseMiddleware<ClusterForwardingMiddleware>();
                app.Run(async context =>
                {
                    using var reader = new StreamReader(context.Request.Body);
                    context.Response.Headers["X-Served-Here"] = "hub-m";
                    await context.Response.WriteAsync("here:" + await reader.ReadToEndAsync());
                });
            });

        client = new HttpClient { BaseAddress = new Uri(Address(member)) };
    }

    public async Task DisposeAsync()
    {
        secondChunk.TrySetResult();
        client.Dispose();

        foreach (var app in new[] { member, peerB, peerA })
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task AModelOnlyAnotherMembersNodesHoldIsServedThereAndStreamedBackAsItComes()
    {
        using var request = Chat("peer-model", "/v1/chat/completions?x=1");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "client-key");

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        using var body = new StreamReader(await response.Content.ReadAsStreamAsync());

        // The first chunk arrives while hub-b is still holding the second back: nothing on the way buffers the answer.
        Assert.Equal("first", await body.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        secondChunk.TrySetResult();
        Assert.Equal("second", await body.ReadLineAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("hub-b", response.Headers.GetValues(ClusterForwardingMiddleware.ForwardedToHeader).Single());
        Assert.Equal("hub-b", response.Headers.GetValues("X-Peer").Single());
        Assert.False(response.Headers.Contains(ClusterRoleMiddleware.RoleHeader), "the other member's role is not this one's");

        var seen = Assert.Single(seenByB);
        Assert.Equal("/v1/chat/completions?x=1", seen.PathAndQuery);
        Assert.Equal("Bearer client-key", seen.Authorization);
        Assert.Equal("hub-m", seen.ForwardedBy);
        Assert.Contains("\"peer-model\"", seen.Body);
    }

    /// <summary>
    /// Phase 170: Google's API names its model in the path, never in the body. Read from the body alone, every Gemini
    /// request for a model another member holds would have been served here — and answered 404.
    /// </summary>
    [Theory]
    [InlineData("/v1beta/models/peer-model:streamGenerateContent?alt=sse")]
    [InlineData("/v1/models/peer-model:generateContent")]
    public async Task AGeminiRequestIsPassedOnByTheModelInItsPath(string path)
    {
        secondChunk.TrySetResult();
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent("""{"contents":[{"parts":[{"text":"hi"}]}]}""", Encoding.UTF8, "application/json")
        };
        request.Headers.Add("x-goog-api-key", "client-key");

        using var response = await client.SendAsync(request);

        Assert.Equal("hub-b", response.Headers.GetValues(ClusterForwardingMiddleware.ForwardedToHeader).Single());
        Assert.Equal(path, Assert.Single(seenByB).PathAndQuery);
    }

    /// <summary>Phase 171: no member lists an alias, so it is looked for as its model — and the body goes on as it came.</summary>
    [Theory]
    [InlineData("smart", true)]
    [InlineData("near", false)]
    // Phase 185: a name as the member that has it lists it, and this member's own node first.
    [InlineData("peer-model:latest", true)]
    [InlineData("local-model:latest", false)]
    public async Task AnAliasIsPassedOnToTheMemberThatHasItsModel(string alias, bool passedOn)
    {
        secondChunk.TrySetResult();
        using var response = await client.SendAsync(Chat(alias));

        Assert.Equal(passedOn, response.Headers.Contains(ClusterForwardingMiddleware.ForwardedToHeader));

        if (passedOn)
        {
            Assert.Contains($"\"{alias}\"", Assert.Single(seenByB).Body);
        }
    }

    [Theory]
    [InlineData("/v1beta/models/local-model:generateContent")]
    [InlineData("/v1beta/models/nobody-has-it:generateContent")]
    public async Task AGeminiRequestThisMemberCanServeOrNobodyCanStaysHere(string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent("""{"contents":[{"parts":[{"text":"hi"}]}]}""", Encoding.UTF8, "application/json")
        };

        using var response = await client.SendAsync(request);

        Assert.Equal("hub-m", response.Headers.GetValues("X-Served-Here").Single());
        Assert.Empty(seenByB);
    }

    [Theory]
    [InlineData("local-model", null)]
    [InlineData("nobody-has-it", null)]
    [InlineData("peer-model", "hub-x")]
    public async Task ThisMembersOwnNodesAnUnknownModelAndAPassedOnRequestAreServedHere(string model, string? forwardedBy)
    {
        using var request = Chat(model);

        if (forwardedBy is not null)
        {
            request.Headers.Add(ClusterForwardingMiddleware.ForwardedByHeader, forwardedBy);
        }

        using var response = await client.SendAsync(request);

        Assert.Equal("hub-m", response.Headers.GetValues("X-Served-Here").Single());
        Assert.Contains($"\"{model}\"", await response.Content.ReadAsStringAsync());
        Assert.Empty(seenByB);
    }

    [Fact]
    public async Task AMemberThatDoesNotAnswerLeavesTheRequestToThisOneWithItsBodyIntact()
    {
        using var response = await client.SendAsync(Chat("dead-model"));

        Assert.Equal("hub-m", response.Headers.GetValues("X-Served-Here").Single());
        Assert.Equal("here:{\"model\":\"dead-model\",\"stream\":true}", await response.Content.ReadAsStringAsync());
        Assert.Equal(1, member.Services.GetRequiredService<ClusterPeers>().Forwarded().Single(entry => entry.Key == ("hub-dead", "unreachable")).Value);
    }

    [Fact]
    public async Task AJobIdThisMemberNeverIssuedIsFoundOnTheMemberThatHoldsIt()
    {
        using var held = await client.GetAsync($"/api/images/jobs/{JobOnPeerB}");
        Assert.Equal(HttpStatusCode.OK, held.StatusCode);
        Assert.Equal("job on hub-b", await held.Content.ReadAsStringAsync());
        Assert.Equal("hub-b", held.Headers.GetValues(ClusterForwardingMiddleware.ForwardedToHeader).Single());

        using var nowhere = await client.GetAsync($"/api/images/jobs/{Guid.NewGuid()}");
        Assert.Equal("hub-m", nowhere.Headers.GetValues("X-Served-Here").Single());

        var counted = member.Services.GetRequiredService<ClusterPeers>().Forwarded().ToDictionary(entry => entry.Key, entry => entry.Value);
        Assert.Equal(2, counted[("hub-a", "missing")]);
        Assert.Equal(1, counted[("hub-b", "missing")]);
        Assert.Equal(1, counted[("hub-b", "served")]);
    }

    [Theory]
    [InlineData("/api/jobs")]
    [InlineData("/v1/jobs")]
    public async Task ATextJobForAModelOnlyAnotherMembersNodesHoldIsSubmittedThere(string prefix)
    {
        // 160 D1: the model is the job's request.model — a top-level one would never be there, so before 160 this stayed here.
        using var response = await client.SendAsync(Job("peer-model", prefix));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("hub-b", response.Headers.GetValues(ClusterForwardingMiddleware.ForwardedToHeader).Single());
        Assert.Equal($"/api/jobs/{TextJobOnPeerB}", response.Headers.Location!.OriginalString);

        var seen = Assert.Single(seenByB);
        Assert.Equal(("POST", prefix, "hub-m"), (seen.Method, seen.PathAndQuery, seen.ForwardedBy));
        Assert.Contains("\"peer-model\"", seen.Body);
    }

    [Theory]
    [InlineData("local-model")]
    [InlineData("nobody-has-it")]
    public async Task ATextJobThisMembersNodesCanRunOrNobodyCanStaysHere(string model)
    {
        using var response = await client.SendAsync(Job(model, "/api/jobs"));

        Assert.Equal("hub-m", response.Headers.GetValues("X-Served-Here").Single());
        Assert.Empty(seenByB);
    }

    [Theory]
    [InlineData("GET", "/api/jobs/{0}")]
    [InlineData("GET", "/api/jobs/{0}/result")]
    [InlineData("GET", "/v1/jobs/{0}/events")]
    [InlineData("DELETE", "/api/jobs/{0}")]
    public async Task ATextJobIdThisMemberNeverIssuedIsFoundOnTheMemberThatHoldsIt(string method, string path)
    {
        using var held = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), string.Format(path, TextJobOnPeerB)));
        Assert.Equal(HttpStatusCode.OK, held.StatusCode);
        Assert.Equal("text job on hub-b", await held.Content.ReadAsStringAsync());
        Assert.Equal("hub-b", held.Headers.GetValues(ClusterForwardingMiddleware.ForwardedToHeader).Single());

        // Nobody holds it: this member answers — its own 404, or (160 D3) the cluster's Postgres.
        using var nowhere = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), string.Format(path, Guid.NewGuid())));
        Assert.Equal("hub-m", nowhere.Headers.GetValues("X-Served-Here").Single());
    }

    [Theory]
    [InlineData("GET", "/v1/files/file-onB")]
    [InlineData("GET", "/v1/files/file-onB/content")]
    [InlineData("DELETE", "/v1/files/file-onB")]
    [InlineData("GET", "/v1/batches/batch_onB")]
    [InlineData("POST", "/v1/batches/batch_onB/cancel")]
    public async Task ABatchOrAFileThisMemberDoesNotHoldIsFoundOnTheMemberThatHoldsIt(string method, string path)
    {
        // 161 D5.
        using var held = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));
        Assert.Equal(HttpStatusCode.OK, held.StatusCode);
        Assert.Equal("batch on hub-b", await held.Content.ReadAsStringAsync());
        Assert.Equal("hub-b", held.Headers.GetValues(ClusterForwardingMiddleware.ForwardedToHeader).Single());

        using var nowhere = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path.Replace("onB", "nowhere")));
        Assert.Equal("hub-m", nowhere.Headers.GetValues("X-Served-Here").Single());
    }

    [Fact]
    public async Task ABatchIsCreatedOnTheMemberThatHoldsItsInputFileAndAFileHeldHereStaysHere()
    {
        using var there = await client.SendAsync(CreateBatch("file-onB"));
        Assert.Equal("hub-b", there.Headers.GetValues(ClusterForwardingMiddleware.ForwardedToHeader).Single());
        Assert.Contains("\"file-onB\"", seenByB.Single(s => s.Method == "POST").Body);

        var local = member.Services.GetRequiredService<BatchRegistry>().FilesOf("anonymous").Single().Id;
        using var here = await client.SendAsync(CreateBatch(local));
        Assert.Equal("hub-m", here.Headers.GetValues("X-Served-Here").Single());
        Assert.Contains(local, await here.Content.ReadAsStringAsync());

        // The list is this member's own (132 D6).
        using var list = await client.GetAsync("/v1/batches");
        Assert.Equal("hub-m", list.Headers.GetValues("X-Served-Here").Single());
    }

    private static HttpRequestMessage CreateBatch(string file) => new(HttpMethod.Post, "/v1/batches")
    {
        Content = new StringContent($"{{\"input_file_id\":\"{file}\",\"endpoint\":\"/v1/chat/completions\",\"completion_window\":\"24h\"}}", Encoding.UTF8, "application/json")
    };

    private static BatchRegistry Batches(NodeRegistry registry)
    {
        var batches = new BatchRegistry(Options.Create(new BatchesOptions()), null!, registry, null!, null!, null!, new Metrics(), NullLogger<BatchRegistry>.Instance);
        batches.Upload("anonymous", "batch", "local.jsonl", Encoding.UTF8.GetBytes("{}\n"));
        return batches;
    }

    private static HttpRequestMessage Job(string model, string prefix)
        => new(HttpMethod.Post, prefix)
        {
            Content = new StringContent($"{{\"kind\":\"chat\",\"request\":{{\"model\":\"{model}\",\"messages\":[]}}}}", Encoding.UTF8, "application/json")
        };

    private static HttpRequestMessage Chat(string model, string path = "/api/chat")
        => new(HttpMethod.Post, path) { Content = new StringContent($"{{\"model\":\"{model}\",\"stream\":true}}", Encoding.UTF8, "application/json") };

    private static ImageJobRegistry Jobs(NodeRegistry registry)
    {
        var routerOptions = Options.Create(new RouterOptions());
        return new ImageJobRegistry(
            Options.Create(new ImageEdgeOptions()),
            new Router(registry, new ConversationAffinity(routerOptions), new ThroughputTracker(), routerOptions),
            registry,
            null!,
            TestUsage.Meter(),
            new Metrics(),
            new NoImageJobArchive(),
            NullLogger<ImageJobRegistry>.Instance);
    }

    private static async Task<WebApplication> StartAsync(Action<WebApplicationBuilder> services, Action<WebApplication> pipeline)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        services(builder);
        var app = builder.Build();
        pipeline(app);
        await app.StartAsync();
        return app;
    }

    private static string Address(WebApplication app)
        => app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First() + "/";

    private sealed record Seen(string Method, string PathAndQuery, string Authorization, string ForwardedBy, string Body);
}

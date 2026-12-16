using InferHub.Coordinator.Community;
using InferHub.Coordinator.Services;
using InferHub.Shared.Contracts;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace InferHub.Tests;

/// <summary>
/// Phase 176 across real SignalR: a machine that came with the community's secret answers and earns, holds a receipt — and
/// nothing else it asks is heard, whoever wrote its node.
/// </summary>
public sealed class CommunityDoorMeshTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "inferhub-door-mesh-" + Guid.NewGuid().ToString("N"));

    private Task<ConcurrentJobsMeshTests.JobMesh> StartAsync(bool community, CommunityDoorOptions? door = null) => ConcurrentJobsMeshTests.JobMesh.StartAsync(
        services: services =>
        {
            var options = new CommunityOptions { Enabled = true, DataDirectory = directory, Door = door ?? new CommunityDoorOptions() };
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton(Options.Create(options));
            services.AddSingleton<PointsBook>();
            services.AddSingleton<CommunityMeter>();
            services.AddSingleton<IOptionsMonitor<CommunityOptions>>(new Monitor(options));
            services.AddSingleton<CommunityDoor>();
        },
        waitForRegistration: false,
        community: community,
        guest: true);

    private static HubConnection Caller(ConcurrentJobsMeshTests.JobMesh mesh, string secret) => new HubConnectionBuilder()
        .WithUrl(mesh.Url + "/hubs/node", options => options.Headers["X-Node-Enrollment-Secret"] = secret)
        .Build();

    [Fact]
    public async Task AGuestAnswersEarnsAndHoldsAReceipt()
    {
        await using var mesh = await StartAsync(community: true);
        mesh.Backend.Answer = """{"model":"llama3","message":{"role":"assistant","content":"ok, done"},"done":true,"prompt_eval_count":10,"eval_count":3}""";
        mesh.Backend.Release();
        await mesh.WaitForAsync(() => mesh.Registry.DistinctModels().Count > 0);

        var node = Assert.Single(mesh.Registry.Snapshot(DateTimeOffset.UtcNow));
        Assert.StartsWith("guest-", node.NodeId);
        Assert.True(node.Community!.Guest);
        Assert.Equal(2, node.MaxConcurrency);
        Assert.False(node.SupportsModelManagement);

        const string body = """{"model":"llama3","messages":[{"role":"user","content":"hello there"}],"stream":false}""";
        var route = new RoutableNode(node.ConnectionId, node.NodeId, node.Name);
        Assert.True((await mesh.Dispatcher.DispatchAsync(route, new InferenceJob(Guid.NewGuid(), "chat", body), CancellationToken.None)).Success);

        // The streamed way back is a hub method too, and has to be on the list.
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var stream = await mesh.Dispatcher.DispatchStreamAsync(route, new InferenceJob(Guid.NewGuid(), "chat", body), patience.Token);
        var pieces = 0;

        await foreach (var _ in stream.ReadAllAsync(patience.Token))
        {
            pieces++;
        }

        Assert.True(pieces > 0);

        var book = mesh.Services.GetRequiredService<PointsBook>();
        book.Write();
        var earned = book.BalanceOf(mesh.Community!.Account!).MicroPoints;
        Assert.True(earned >= 5_000);
        await mesh.WaitForAsync(() => mesh.Community.Receipt is { } held && held.Receipt.MicroPoints == earned);
        Assert.Null(book.Problem(mesh.Community.Receipt!.Receipt));
        Assert.Empty(mesh.Community.Receipt.Disputes);
    }

    [Fact]
    public async Task WhateverElseAGuestCallsIsNotHeard()
    {
        await using var mesh = await StartAsync(community: true);
        await mesh.WaitForAsync(() => mesh.Registry.Snapshot(DateTimeOffset.UtcNow).Count == 1);
        var profiles = mesh.Services.GetRequiredService<IProfileRegistry>();
        profiles.Put("secret-plans", new NodeProfile("secret-plans", 0, new NodeProfileSelector("operators-gpu")));

        async Task<NodeProfileAssignment?> Ask(string secret, string reports)
        {
            await using var hub = Caller(mesh, secret);
            await hub.StartAsync();
            // Dropped, not refused: a node that reports what every node reports keeps working.
            await hub.InvokeAsync("ReportProfileState", new NodeProfileState(reports, null, 0, [], [], [], null, DateTimeOffset.UtcNow));
            return await hub.InvokeAsync<NodeProfileAssignment?>("RequestNodeProfile", "operators-gpu");
        }

        Assert.Equal("secret-plans", (await Ask(ConcurrentJobsMeshTests.JobMesh.Secret, "own"))?.Profile?.Name);
        Assert.Null(await Ask(ConcurrentJobsMeshTests.JobMesh.GuestSecret, "guest"));
        Assert.NotNull(profiles.StateOf("own"));
        Assert.Null(profiles.StateOf("guest"));
    }

    [Fact]
    public async Task ANodeWhoseOwnerSaidNothingIsRefusedWithTheReasonAndClosed()
    {
        await using var mesh = await StartAsync(community: false);
        await using var hub = Caller(mesh, ConcurrentJobsMeshTests.JobMesh.GuestSecret);
        var closed = new TaskCompletionSource();
        hub.Closed += _ =>
        {
            closed.TrySetResult();
            return Task.CompletedTask;
        };
        await hub.StartAsync();

        var refused = await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync("Register", new NodeRegistration("n", "n", "", "3.136.0")));
        Assert.Contains("Node:Community:Enabled=true", refused.Message);
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(mesh.Registry.Snapshot(DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task AFullDoorLetsNobodyMoreIn()
    {
        await using var mesh = await StartAsync(community: true, new CommunityDoorOptions { MaxNodes = 1 });
        await mesh.WaitForAsync(() => mesh.Registry.Snapshot(DateTimeOffset.UtcNow).Count == 1);

        await using var hub = Caller(mesh, ConcurrentJobsMeshTests.JobMesh.GuestSecret);
        var ended = new TaskCompletionSource<Exception?>();
        hub.Closed += why =>
        {
            ended.TrySetResult(why);
            return Task.CompletedTask;
        };

        // The refusal of a connection arrives with the start or right after it.
        try
        {
            await hub.StartAsync();
            await ended.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception ex) when (ex is not TimeoutException)
        {
        }

        Assert.NotEqual(HubConnectionState.Connected, hub.State);
        Assert.Equal(1, mesh.Services.GetRequiredService<CommunityDoor>().Count);
    }

    private sealed class Monitor(CommunityOptions value) : IOptionsMonitor<CommunityOptions>
    {
        public CommunityOptions CurrentValue => value;

        public CommunityOptions Get(string? name) => value;

        public IDisposable? OnChange(Action<CommunityOptions, string?> listener) => null;
    }

    public void Dispose()
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}

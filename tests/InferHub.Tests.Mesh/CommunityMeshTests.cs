using InferHub.Coordinator.Community;
using InferHub.Coordinator.Services;
using InferHub.Shared.Community;
using InferHub.Shared.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace InferHub.Tests;

/// <summary>
/// Phase 175 across real SignalR: a node registers as a community node with the account of its own key, its answer earns that
/// account, and the node can ask what it has.
/// </summary>
public sealed class CommunityMeshTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "inferhub-community-mesh-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task ANodesAnswerEarnsTheAccountItRegisteredWithAndTheNodeIsTold()
    {
        await using var mesh = await ConcurrentJobsMeshTests.JobMesh.StartAsync(
            services: services =>
            {
                services.AddSingleton(TimeProvider.System);
                services.AddSingleton(Options.Create(new CommunityOptions { Enabled = true, DataDirectory = directory }));
                services.AddSingleton<PointsBook>();
                services.AddSingleton<CommunityMeter>();
            },
            community: true);
        mesh.Backend.Answer = """{"model":"llama3","message":{"role":"assistant","content":"ok, done"},"done":true,"prompt_eval_count":10,"eval_count":3}""";
        mesh.Backend.Release();

        var node = Assert.Single(mesh.Registry.Snapshot(DateTimeOffset.UtcNow));
        var account = node.Community?.Account;
        Assert.Equal(mesh.Community!.Account, account);
        Assert.NotNull(AccountId.Normalize(account));

        await mesh.WaitForAsync(() => mesh.Registry.DistinctModels().Count > 0);
        Assert.Empty(mesh.Registry.FindNodesWithModel("llama3", CapabilityKinds.Chat));

        using (CommunityConsent.Enter(true))
        {
            Assert.Single(mesh.Registry.FindNodesWithModel("llama3", CapabilityKinds.Chat));
        }

        var job = new InferenceJob(Guid.NewGuid(), "chat", """{"model":"llama3","messages":[{"role":"user","content":"hello there"}],"stream":false}""");
        Assert.True((await mesh.Dispatcher.DispatchAsync(mesh.Node(), job, CancellationToken.None)).Success);

        // Asked over the node's own connection, on its heartbeat.
        await mesh.WaitForAsync(() => mesh.Community.Standing is { Earning: true, PendingMicroPoints: 5_000 });
        Assert.Equal(account, mesh.Community.Standing!.Account);
    }

    public void Dispose()
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}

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

    /// <summary>
    /// Phase 177 across real SignalR: a payer granted points spends them on a node's answer, with a token checked by the same code
    /// the middleware runs; the node's own key makes a token for its own account, and a hub that charges sends nothing unpaid.
    /// </summary>
    [Fact]
    public async Task APayerSpendsGrantedPointsOnANodesAnswerAndTheNodesKeyMakesATokenForItsAccount()
    {
        var options = new CommunityOptions { Enabled = true, DataDirectory = directory, Spending = new CommunitySpendingOptions { Enabled = true } };
        await using var mesh = await ConcurrentJobsMeshTests.JobMesh.StartAsync(
            services: services =>
            {
                services.AddSingleton(TimeProvider.System);
                services.AddSingleton(Options.Create(options));
                services.AddSingleton<PointsBook>();
                services.AddSingleton<CommunityMeter>();
            },
            community: true);
        mesh.Backend.Answer = """{"model":"llama3","message":{"role":"assistant","content":"ok, done"},"done":true,"prompt_eval_count":10,"eval_count":3}""";
        mesh.Backend.Release();
        await mesh.WaitForAsync(() => mesh.Registry.DistinctModels().Count > 0);

        var book = mesh.Services.GetRequiredService<PointsBook>();
        var earner = mesh.Community!.Account!;

        // The node's key signs for the node's account, for this coordinator.
        var own = PointsToken.Read(mesh.Community.CreateToken(book.Fingerprint!, DateTimeOffset.UtcNow.AddHours(1)), out _);
        Assert.Equal(earner, own?.Account);
        Assert.Null(own!.Problem(book.Fingerprint!, DateTimeOffset.UtcNow, TimeSpan.FromDays(30)));

        using var payerKey = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var payer = AccountId.FromPublicKey(payerKey.ExportSubjectPublicKeyInfo());
        book.Grant(payer, PointsChain.MicroPerPoint);

        // A yes without a token finds nobody here.
        using (CommunityConsent.Enter(false, unpaid: true))
        {
            Assert.Empty(mesh.Registry.FindNodesWithModel("llama3", CapabilityKinds.Chat));
        }

        using (CommunityConsent.Enter(true, payer))
        {
            var job = new InferenceJob(Guid.NewGuid(), "chat", """{"model":"llama3","messages":[{"role":"user","content":"hello there"}],"stream":false,"options":{"num_predict":20}}""");
            Assert.True((await mesh.Dispatcher.DispatchAsync(mesh.Node(), job, CancellationToken.None)).Success);
        }

        book.Write();
        Assert.Equal(0, book.HeldMicroPoints);
        Assert.Equal(5_000, book.BalanceOf(earner).MicroPoints);
        Assert.Equal(PointsChain.MicroPerPoint - 5_000, book.BalanceOf(payer).MicroPoints);
        Assert.Equal(PointsChain.MicroPerPoint, book.Issued);
        await mesh.WaitForAsync(() => mesh.Community.Standing is { Earning: true, MicroPoints: 5_000 });
    }

    public void Dispose()
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}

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
    /// Phase 180 across real SignalR: a community node's engine receives placeholders for the sender's words and an address, never the
    /// values, and the answer that comes back over the wire has them again.
    /// </summary>
    [Fact]
    public async Task ACommunityNodesEngineIsSentPlaceholdersAndTheAnswerComesBackWithTheValues()
    {
        await using var mesh = await ConcurrentJobsMeshTests.JobMesh.StartAsync(community: true);
        mesh.Backend.Answer = """{"model":"llama3","message":{"role":"assistant","content":"Dear NAME_1, we wrote to EMAIL_1."},"done":true}""";
        mesh.Backend.Release();
        await mesh.WaitForAsync(() => mesh.Registry.DistinctModels().Count > 0);

        using var consent = CommunityConsent.Enter(true);
        using var names = CommunityNames.Enter(new NamesAsk(["Elena Dimitrova"], null));
        var job = new InferenceJob(Guid.NewGuid(), "chat", """{"model":"llama3","messages":[{"role":"user","content":"Write to Elena Dimitrova at elena@example.org"}],"stream":false}""");
        var result = await mesh.Dispatcher.DispatchAsync(mesh.Node(), job, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("Write to NAME_1 at EMAIL_1", mesh.Backend.LastRequest);
        Assert.DoesNotContain("Elena", mesh.Backend.LastRequest);
        Assert.DoesNotContain("example.org", mesh.Backend.LastRequest);
        Assert.Contains("Dear Elena Dimitrova, we wrote to elena@example.org.", result.ResponseJson);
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

    /// <summary>
    /// Phase 178 across real SignalR: a known-answer question goes to a real node, is paid to nobody, and an answer without what it
    /// expects benches the node's account — which the node is told on its next heartbeat, with the check it failed.
    /// </summary>
    [Fact]
    public async Task ANodeThatMissesAKnownAnswerLosesWhatWaitsAndItsTurnAndIsToldWhy()
    {
        var options = new CommunityOptions
        {
            Enabled = true,
            DataDirectory = directory,
            Checking = new CommunityCheckingOptions
            {
                Enabled = true,
                SecondOpinionShare = 0,
                KnownAnswers = [new CommunityKnownAnswer { Model = "llama3", Prompt = "What is the capital of France?", Expect = ["Paris"] }]
            }
        };
        await using var mesh = await ConcurrentJobsMeshTests.JobMesh.StartAsync(
            services: services =>
            {
                services.AddSingleton(TimeProvider.System);
                services.AddSingleton(Options.Create(options));
                services.AddSingleton<PointsBook>();
                services.AddSingleton<CommunityChecks>();
                services.AddSingleton<CommunityMeter>();
            },
            community: true);
        mesh.Backend.Answer = """{"model":"llama3","message":{"role":"assistant","content":"ok, done"},"done":true,"prompt_eval_count":10,"eval_count":3}""";
        mesh.Backend.Release();
        await mesh.WaitForAsync(() => mesh.Registry.DistinctModels().Count > 0);

        var book = mesh.Services.GetRequiredService<PointsBook>();
        var checks = mesh.Services.GetRequiredService<CommunityChecks>();
        var account = mesh.Community!.Account!;
        mesh.Registry.Benched = a => book.BenchOf(AccountId.Normalize(a)) is not null;

        // A real answer first: it earns, and waits for its check.
        var job = new InferenceJob(Guid.NewGuid(), "chat", """{"model":"llama3","messages":[{"role":"user","content":"hello there"}],"stream":false}""");

        using (CommunityConsent.Enter(true))
        {
            Assert.True((await mesh.Dispatcher.DispatchAsync(mesh.Node(), job, CancellationToken.None)).Success);
        }

        Assert.Equal(5_000, book.BalanceOf(account).UncheckedMicroPoints);
        await mesh.WaitForAsync(() => mesh.Community.Standing is { UncheckedMicroPoints: 5_000 });

        await checks.ProbeAsync(force: true, CancellationToken.None);

        Assert.Equal((1L, 1L), (checks.Counts.Probes, checks.Counts.ProbesFailed));
        Assert.Equal(new PointsBalance(account, 0, 0), book.BalanceOf(account) with { HeldMicroPoints = 0 });

        using (CommunityConsent.Enter(true))
        {
            Assert.Empty(mesh.Registry.FindNodesWithModel("llama3", CapabilityKinds.Chat));
        }

        await mesh.WaitForAsync(() => mesh.Community.Standing is { BenchedUntil: not null });
        Assert.Contains("known-answer question for llama3", mesh.Community.Standing!.BenchedFor);

        book.Mature(all: true);
        book.Write();
        Assert.Empty(book.Entries(0, 10));
    }

    /// <summary>
    /// Phase 179 D1 across real SignalR: the dispatcher itself counts a part against the account it is sent to, so a node chosen before
    /// another part took its last place is not sent this one.
    /// </summary>
    [Fact]
    public async Task ANodeThatHasItsShareIsNotSentAnotherPart()
    {
        await using var mesh = await ConcurrentJobsMeshTests.JobMesh.StartAsync(community: true);
        mesh.Backend.Answer = """{"model":"llama3","message":{"role":"assistant","content":"ok"},"done":true,"prompt_eval_count":10,"eval_count":3}""";
        mesh.Backend.Release();
        await mesh.WaitForAsync(() => mesh.Registry.DistinctModels().Count > 0);

        static InferenceJob Job() => new(Guid.NewGuid(), "chat", """{"model":"llama3","messages":[{"role":"user","content":"a part"}],"stream":false}""");
        var plan = new ScatterPlan([1, 1], 0.5m);
        var chosen = mesh.Node();
        using var consent = CommunityConsent.Enter(true);

        using (CommunityScatter.Enter(plan, 0))
        {
            Assert.True((await mesh.Dispatcher.DispatchAsync(chosen, Job(), CancellationToken.None)).Success);
        }

        using (CommunityScatter.Enter(plan, 1))
        {
            Assert.Empty(mesh.Registry.FindNodesWithModel("llama3", CapabilityKinds.Chat));
            await Assert.ThrowsAsync<ScatterFullException>(() => mesh.Dispatcher.DispatchAsync(chosen, Job(), CancellationToken.None));
            await Assert.ThrowsAsync<ScatterFullException>(() => mesh.Dispatcher.DispatchStreamAsync(chosen, Job(), CancellationToken.None));
        }

        Assert.Equal((1, 1), (plan.Report().Accounts, plan.Report().Largest));
        Assert.Single(mesh.Registry.FindNodesWithModel("llama3", CapabilityKinds.Chat));
        Assert.Equal(0, mesh.Registry.GetLocalInFlight(chosen.ConnectionId));
    }

    public void Dispose()
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}

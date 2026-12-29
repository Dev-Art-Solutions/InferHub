using System.Collections.Concurrent;
using InferHub.Node.Configuration;
using InferHub.Node.Resources;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace InferHub.Tests;

/// <summary>
/// Phase 187, <c>Node:OnDemand:BudgetMiB</c>: several services on one card while their declared figures
/// fit, and when they do not, the idle one with the lowest class and the oldest use goes first. The
/// v3.147 behaviour (budget 0) is <see cref="GpuArbiterTests"/>, unchanged.
/// </summary>
public class GpuBudgetTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(5);

    private static GpuArbiter Arbiter(
        int budget,
        (int MiB, string Class)? backend = null,
        Dictionary<string, (int MiB, string Class)>? tools = null,
        int releaseAfter = 600,
        int switchWait = 5) =>
        new(
            Microsoft.Extensions.Options.Options.Create(new NodeOptions
            {
                OnDemand = new OnDemandOptions
                {
                    Enabled = true,
                    ReleaseAfterSeconds = releaseAfter,
                    SwitchWaitSeconds = switchWait,
                    BudgetMiB = budget,
                    Backend = backend is { } b ? new OnDemandTenantOptions { VramMiB = b.MiB, Class = b.Class } : new(),
                    Tools = (tools ?? new()).ToDictionary(
                        pair => pair.Key,
                        pair => new OnDemandTenantOptions { VramMiB = pair.Value.MiB, Class = pair.Value.Class })
                }
            }),
            TimeProvider.System,
            NullLogger<GpuArbiter>.Instance);

    private sealed class Releases
    {
        public ConcurrentQueue<string> Log { get; } = new();

        public void Register(GpuArbiter arbiter, string tenant, params string[] kinds) =>
            arbiter.RegisterReleaser(tenant, _ =>
            {
                Log.Enqueue(tenant);
                return Task.CompletedTask;
            }, () => kinds);
    }

    private static async Task Use(GpuArbiter arbiter, string tenant) =>
        await (await arbiter.AcquireAsync(tenant, CancellationToken.None).WaitAsync(Soon)).DisposeAsync();

    [Fact]
    public async Task ServicesThatFitHoldTheCardSideBySide()
    {
        await using var arbiter = Arbiter(24_000, backend: (9_000, "interactive"), tools: new() { ["whisper"] = (2_000, "normal") });
        var releases = new Releases();
        releases.Register(arbiter, "ollama", "chat");
        releases.Register(arbiter, "tool:whisper", "transcribe");

        var chat = await arbiter.AcquireAsync("ollama", CancellationToken.None);
        var transcribe = await arbiter.AcquireAsync("tool:whisper", CancellationToken.None).WaitAsync(Soon);

        var state = arbiter.Snapshot()!;
        Assert.Equal(["tool:whisper", "ollama"], state.Holders);
        Assert.Equal("tool:whisper", state.Holder);
        Assert.Equal(["transcribe", "chat"], state.WarmFor);
        Assert.Equal(24_000, state.BudgetMiB);
        Assert.Equal(11_000, state.HeldMiB);
        Assert.False(state.Switching);

        await chat.DisposeAsync();
        await transcribe.DisposeAsync();
        await Task.Delay(100);
        Assert.Empty(releases.Log);
    }

    [Fact]
    public async Task WhenRoomIsNeededTheIdleServiceWithTheLowestClassGoesFirstEvenIfUsedMoreRecently()
    {
        await using var arbiter = Arbiter(
            20_000,
            backend: (9_000, "interactive"),
            tools: new() { ["piper"] = (1_000, "background"), ["diffusion"] = (11_000, "normal") });
        var releases = new Releases();
        releases.Register(arbiter, "ollama");
        releases.Register(arbiter, "tool:piper");
        releases.Register(arbiter, "tool:diffusion");

        await Use(arbiter, "ollama");
        await Use(arbiter, "tool:piper");

        // 9 000 + 1 000 + 11 000 = 21 000 > 20 000: one must go, and it is the background one,
        // although chat was used longer ago. Freeing piper is enough, so chat stays.
        await Use(arbiter, "tool:diffusion");

        Assert.Equal(["tool:piper"], releases.Log);
        Assert.Equal(["tool:diffusion", "ollama"], arbiter.Holders);
    }

    [Fact]
    public async Task WithinOneClassTheServiceUsedLongestAgoGoesFirst()
    {
        await using var arbiter = Arbiter(10_000, tools: new() { ["a"] = (4_000, "normal"), ["b"] = (4_000, "normal"), ["c"] = (4_000, "normal") });
        var releases = new Releases();
        releases.Register(arbiter, "tool:a");
        releases.Register(arbiter, "tool:b");
        releases.Register(arbiter, "tool:c");

        await Use(arbiter, "tool:a");
        await Use(arbiter, "tool:b");
        await Use(arbiter, "tool:a");
        await Use(arbiter, "tool:c");

        Assert.Equal(["tool:b"], releases.Log);
        Assert.Equal(["tool:c", "tool:a"], arbiter.Holders);
    }

    [Fact]
    public async Task ABusyServiceIsNeverFreedAndAnIdleOneIsNotFreedForNothing()
    {
        await using var arbiter = Arbiter(12_000, tools: new() { ["video"] = (8_000, "background"), ["piper"] = (1_000, "background"), ["image"] = (6_000, "interactive") });
        var releases = new Releases();
        releases.Register(arbiter, "tool:video");
        releases.Register(arbiter, "tool:piper");
        releases.Register(arbiter, "tool:image");

        var video = await arbiter.AcquireAsync("tool:video", CancellationToken.None);
        await Use(arbiter, "tool:piper");

        // 8 000 busy + 1 000 idle + 6 000 > 12 000. Freeing piper alone would still not admit the
        // picture, so piper keeps its warmth until the video ends.
        var image = arbiter.AcquireAsync("tool:image", CancellationToken.None);
        await Task.Delay(300);
        Assert.False(image.IsCompleted, "a running clip is never stopped for a picture");
        Assert.Empty(releases.Log);

        await video.DisposeAsync();
        await using (await image.WaitAsync(Soon))
        {
            // Both are background and piper was used longer ago, but freeing piper is not enough and
            // freeing the video is: only the video goes.
            Assert.Equal(["tool:video"], releases.Log);
            Assert.Equal(["tool:image", "tool:piper"], arbiter.Holders);
        }
    }

    [Fact]
    public async Task AServiceWithNoFigureTakesTheWholeCard()
    {
        await using var arbiter = Arbiter(24_000, backend: (9_000, "interactive"), tools: new() { ["whisper"] = (2_000, "normal") });
        var releases = new Releases();
        releases.Register(arbiter, "ollama");
        releases.Register(arbiter, "tool:whisper");
        releases.Register(arbiter, "tool:unknown");

        await Use(arbiter, "ollama");
        await Use(arbiter, "tool:whisper");
        await Use(arbiter, "tool:unknown");

        Assert.Equal(["tool:unknown"], arbiter.Holders);
        Assert.Equal(new[] { "ollama", "tool:whisper" }, releases.Log.Order());
        Assert.Equal(24_000, arbiter.Snapshot()!.HeldMiB);
    }

    [Fact]
    public async Task ASmallServiceThatWouldFitQueuesBehindALargeOneAlreadyWaiting()
    {
        await using var arbiter = Arbiter(12_000, tools: new() { ["video"] = (8_000, "normal"), ["image"] = (6_000, "normal"), ["piper"] = (1_000, "normal") });

        var video = await arbiter.AcquireAsync("tool:video", CancellationToken.None);
        var image = arbiter.AcquireAsync("tool:image", CancellationToken.None);
        await Task.Delay(100);

        // 8 000 + 1 000 fits, but admitting piper now would take room the picture is waiting for.
        var speech = arbiter.AcquireAsync("tool:piper", CancellationToken.None);
        await Task.Delay(200);
        Assert.False(speech.IsCompleted);

        await video.DisposeAsync();
        await using var imageLease = await image.WaitAsync(Soon);
        await using var speechLease = await speech.WaitAsync(Soon);
        Assert.Equal(["tool:piper", "tool:image"], arbiter.Holders);
    }

    [Fact]
    public async Task WaitingPastTheBudgetNamesTheRoomItNeeded()
    {
        await using var arbiter = Arbiter(10_000, tools: new() { ["video"] = (8_000, "normal"), ["image"] = (6_000, "normal") }, switchWait: 1);

        await using var video = await arbiter.AcquireAsync("tool:video", CancellationToken.None);
        var refused = await Assert.ThrowsAsync<GpuBusyException>(() => arbiter.AcquireAsync("tool:image", CancellationToken.None));

        Assert.Contains("6000 of 10000 MiB", refused.Message);
        Assert.Contains("tool:video", refused.Message);
        Assert.Equal(0, arbiter.Snapshot()!.Waiting);
    }

    [Fact]
    public async Task ALingeringServiceIsStillReleasedWhenItIsQuiet()
    {
        await using var arbiter = Arbiter(24_000, backend: (9_000, "normal"), tools: new() { ["whisper"] = (2_000, "normal") }, releaseAfter: 0);
        var releases = new Releases();
        releases.Register(arbiter, "ollama");
        releases.Register(arbiter, "tool:whisper");

        var chat = await arbiter.AcquireAsync("ollama", CancellationToken.None);
        await Use(arbiter, "tool:whisper");

        for (var i = 0; i < 50 && releases.Log.IsEmpty; i++)
        {
            await Task.Delay(20);
        }

        Assert.Equal(["tool:whisper"], releases.Log);
        Assert.Equal(["ollama"], arbiter.Holders);
        await chat.DisposeAsync();
    }

    [Fact]
    public async Task WithNoBudgetTheSnapshotCarriesNoneOfTheNewFields()
    {
        await using var arbiter = Arbiter(0);
        await using var lease = await arbiter.AcquireAsync("ollama", CancellationToken.None);

        var state = arbiter.Snapshot()!;
        Assert.Equal("ollama", state.Holder);
        Assert.Null(state.Holders);
        Assert.Null(state.BudgetMiB);
        Assert.Null(state.HeldMiB);

        var json = System.Text.Json.JsonSerializer.Serialize(state);
        Assert.DoesNotContain("holders", json);
        Assert.DoesNotContain("MiB", json);
    }

    [Fact]
    public void TheToolsAreBoundByManifestIdFromEnvironmentStyleKeys()
    {
        var options = new NodeOptions();
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Node:OnDemand:Enabled"] = "true",
                ["Node:OnDemand:BudgetMiB"] = "24000",
                ["Node:OnDemand:Backend:VramMiB"] = "9000",
                ["Node:OnDemand:Backend:Class"] = "interactive",
                ["Node:OnDemand:Tools:diffusion:VramMiB"] = "18000",
                ["Node:OnDemand:Tools:diffusion:Class"] = "background"
            })
            .Build()
            .GetSection("Node")
            .Bind(options);

        Assert.Equal(24_000, options.OnDemand.BudgetMiB);
        Assert.Equal("interactive", options.OnDemand.Backend.Class);
        Assert.Equal(18_000, options.OnDemand.Tools["diffusion"].VramMiB);
        Assert.True(new NodeOptionsValidator().Validate(null, options).Succeeded);
    }

    [Theory]
    [InlineData(0, true, 9000, "normal", "BudgetMiB is 0")]
    [InlineData(8000, true, 9000, "normal", "is more than")]
    [InlineData(24000, true, 9000, "urgent", "not one of")]
    [InlineData(24000, false, 0, "normal", "Enabled is false")]
    [InlineData(-1, true, 0, "normal", "cannot be negative")]
    public void AFigureNothingWouldReadFailsStartup(int budget, bool enabled, int backendMiB, string backendClass, string expected)
    {
        var options = new NodeOptions
        {
            OnDemand = new OnDemandOptions
            {
                Enabled = enabled,
                BudgetMiB = budget,
                Backend = new OnDemandTenantOptions { VramMiB = backendMiB, Class = backendClass }
            }
        };

        var result = new NodeOptionsValidator().Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains(result.Failures!, failure => failure.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void TheDefaultsPass()
    {
        Assert.True(new NodeOptionsValidator().Validate(null, new NodeOptions()).Succeeded);
    }
}

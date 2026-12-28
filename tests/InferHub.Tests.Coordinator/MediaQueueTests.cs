using System.Collections.Concurrent;
using System.Threading.Channels;
using InferHub.Coordinator.Auth;
using InferHub.Coordinator.Endpoints;
using InferHub.Coordinator.Observability;
using InferHub.Coordinator.Services;
using InferHub.Shared.Contracts;
using InferHub.Shared.Images;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace InferHub.Tests;

/// <summary>
/// Phase 186 with the real <see cref="Router"/>: a job no free node can take does not stop the ones behind it, every free node
/// is considered, and with <c>Priority:Enabled</c> a higher class goes first — for a bounded time.
/// </summary>
public sealed class MediaQueueTests
{
    private static readonly ResolvedClient Client = new("team", null);

    [Fact]
    public async Task AJobWhoseNodeIsBusyDoesNotStopTheOnesBehindIt()
    {
        var fleet = new Fleet();
        fleet.Node("lips", CapabilityKinds.Video, "lipsync-model");
        fleet.Node("pictures", CapabilityKinds.Image, "sdxl");

        fleet.Submit("lipsync-model", CapabilityKinds.Video);
        await fleet.Started(1);
        var blocked = fleet.Submit("lipsync-model", CapabilityKinds.Video);
        fleet.Submit("sdxl");

        await fleet.Started(2);
        Assert.Equal(["lipsync-model@lips", "sdxl@pictures"], fleet.Tools.Dispatched);
        Assert.Equal(1, fleet.Jobs.QueuePosition(blocked));
    }

    [Fact]
    public async Task AFreedNodeGoesToTheFirstInLineThatItCanServe()
    {
        var fleet = new Fleet();
        fleet.Node("a", CapabilityKinds.Image, "sdxl", "sd15");

        fleet.Submit("sdxl");
        await fleet.Started(1);
        fleet.Submit("sd15");
        fleet.Submit("sdxl");

        fleet.Tools.FinishOne();
        await fleet.Started(2);
        fleet.Tools.FinishOne();
        await fleet.Started(3);

        // The second sdxl was warm on that node and still did not go ahead of the sd15 that asked first.
        Assert.Equal(["sdxl@a", "sd15@a", "sdxl@a"], fleet.Tools.Dispatched);
    }

    /// <summary>
    /// The router prefers a warm node, and the ones already rendering are the warm ones. With one exclusion the queue was offered
    /// the two busy ones in turn and gave up.
    /// </summary>
    [Fact]
    public async Task AThirdFreeNodeIsUsedWhenTheTwoTheRouterPrefersAreBusy()
    {
        var fleet = new Fleet();
        fleet.Node("a", CapabilityKinds.Image, "sdxl");
        fleet.Node("b", CapabilityKinds.Image, "sdxl");
        fleet.Node("c", CapabilityKinds.Image, "sdxl");

        // c also answers chats, so the router ranks it behind a and b, which have less in flight.
        for (var i = 0; i < 5; i++)
        {
            fleet.Registry.IncrementInFlight("conn-c");
        }

        fleet.Submit("sdxl");
        fleet.Submit("sdxl");
        fleet.Submit("sdxl");

        await fleet.Started(3);
        Assert.Equal(["sdxl@a", "sdxl@b", "sdxl@c"], fleet.Tools.Dispatched.Order());
    }

    [Fact]
    public async Task AJobWaitingForANodeThatComesBackIsStartedByTheSweep()
    {
        var fleet = new Fleet();
        fleet.Node("a", CapabilityKinds.Image, "sdxl");
        fleet.Submit("sdxl");
        await fleet.Started(1);
        fleet.Submit("sdxl");
        await Task.Delay(200);

        // Nobody tells the queue: a registration is not an event it hears.
        fleet.Node("b", CapabilityKinds.Image, "sdxl");
        await Task.Delay(100);
        Assert.Single(fleet.Tools.Dispatched);

        fleet.Jobs.Sweep();
        await fleet.Started(2);
        Assert.Equal("sdxl@b", fleet.Tools.Dispatched.Last());
    }

    /// <summary>A submission that lands while the line is being walked must not wait for an unrelated event (186 D2).</summary>
    [Fact]
    public async Task ManySubmissionsAtOnceAllStartOnAnIdleFleet()
    {
        for (var round = 0; round < 25; round++)
        {
            var fleet = new Fleet();

            for (var i = 0; i < 8; i++)
            {
                fleet.Node($"n{i}", CapabilityKinds.Image, "sdxl");
            }

            await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => fleet.Submit("sdxl"))));
            await fleet.Started(8);
        }
    }

    [Fact]
    public async Task WithPrioritiesOffTheClassIsIgnoredAndTheDocumentIsUnchanged()
    {
        var fleet = new Fleet();
        fleet.Node("a", CapabilityKinds.Image, "sdxl");
        fleet.Submit("sdxl");
        await fleet.Started(1);

        var first = fleet.Submit("sdxl", priority: PriorityClasses.Background);
        var second = fleet.Submit("sdxl", priority: PriorityClasses.Essential);

        Assert.Equal(1, fleet.Jobs.QueuePosition(first));
        Assert.Equal(2, fleet.Jobs.QueuePosition(second));
        Assert.DoesNotContain("priority", ImageJobView.Render(fleet.Jobs.Store.Peek(second)!, 2));
        Assert.Null(fleet.Gate.Snapshot());
    }

    [Fact]
    public async Task AHigherClassGoesFirstAndTheRunningJobIsLeftAlone()
    {
        var fleet = new Fleet(new PriorityOptions { Enabled = true });
        fleet.Node("a", CapabilityKinds.Image, "sdxl", "one", "two", "three");
        var running = fleet.Submit("sdxl", priority: PriorityClasses.Background);
        await fleet.Started(1);

        fleet.Submit("one", priority: PriorityClasses.Background);
        fleet.Submit("two");
        var essential = fleet.Submit("three", priority: PriorityClasses.Essential);

        Assert.Equal(ImageJobStates.Running, fleet.Jobs.Store.Peek(running)!.State);
        Assert.Equal(1, fleet.Jobs.QueuePosition(essential));
        Assert.Contains("\"priority\":\"essential\"", ImageJobView.Render(fleet.Jobs.Store.Peek(essential)!, 1));
        await WaitForAsync(() => fleet.Waiting(PriorityClasses.Background) == 1 && fleet.Waiting(PriorityClasses.Essential) == 1);

        for (var i = 2; i <= 4; i++)
        {
            fleet.Tools.FinishOne();
            await fleet.Started(i);
        }

        Assert.Equal(["sdxl@a", "three@a", "two@a", "one@a"], fleet.Tools.Dispatched);
        await WaitForAsync(() => PriorityClasses.All.All(name => fleet.Waiting(name) == 0));
        Assert.Equal(1, fleet.Gate.Snapshot()!.Classes.Single(c => c.Class == PriorityClasses.Essential).Released);
    }

    [Fact]
    public async Task ACancelledJobIsNoLongerCountedAsWaiting()
    {
        var fleet = new Fleet(new PriorityOptions { Enabled = true });
        fleet.Node("a", CapabilityKinds.Image, "sdxl");
        fleet.Submit("sdxl");
        await fleet.Started(1);
        var queued = fleet.Submit("sdxl", priority: PriorityClasses.Background);
        await WaitForAsync(() => fleet.Waiting(PriorityClasses.Background) == 1);

        Assert.True(fleet.Jobs.Cancel(queued, Client.Id));
        await WaitForAsync(() => fleet.Waiting(PriorityClasses.Background) == 0);
    }

    [Fact]
    public void AMistypedOvertakenLimitFailsStartup()
    {
        var result = new PriorityOptionsValidator().Validate(null, new PriorityOptions { Enabled = true, MediaMaxOvertakenSeconds = 0 });

        Assert.Contains("Priority:MediaMaxOvertakenSeconds", result.FailureMessage);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition());
    }

    private sealed class Fleet
    {
        public Fleet(PriorityOptions? priority = null)
        {
            var routerOptions = Options.Create(new RouterOptions());
            Gate = new PriorityGate(Registry, Options.Create(priority ?? new PriorityOptions()), NullLogger<PriorityGate>.Instance);
            Jobs = new ImageJobRegistry(
                Options.Create(new ImageEdgeOptions()),
                new Router(Registry, new ConversationAffinity(routerOptions), new ThroughputTracker(), routerOptions),
                Registry,
                Tools,
                TestUsage.Meter(),
                new Metrics(),
                new NoImageJobArchive(),
                NullLogger<ImageJobRegistry>.Instance,
                priority: Gate);
        }

        public NodeRegistry Registry { get; } = new();

        public HeldTools Tools { get; } = new();

        public PriorityGate Gate { get; }

        public ImageJobRegistry Jobs { get; }

        public void Node(string name, string capability, params string[] models) => Registry.Upsert(
            "conn-" + name,
            new NodeRegistration(name, name, "http://localhost:11434/", "3.147.0", Capabilities: [new NodeCapability(capability, models)]),
            DateTimeOffset.UtcNow);

        public Guid Submit(string model, string capability = CapabilityKinds.Image, string? priority = null)
        {
            var record = Jobs.TrySubmit(Client, new Picture(model, capability), null, priority);
            Assert.NotNull(record);
            return record.Id;
        }

        public Task Started(int count) => WaitForAsync(() => Tools.Dispatched.Count >= count);

        public int Waiting(string priority) => Gate.Snapshot()!.Classes.Single(c => c.Class == priority).Waiting;
    }

    private sealed class Picture(string model, string capability) : IImageRequest
    {
        public string Model => model;

        public string Capability => capability;

        public int Count => 1;

        public ImageSize? Size => null;

        public int? Steps => null;

        public string ToToolPayload() => """{"prompt":"x"}""";

        public IReadOnlyList<ToolAttachment> Attachments => [];
    }

    /// <summary>Records <c>model@node</c> and holds the job until the test finishes it.</summary>
    private sealed class HeldTools : IToolDispatcher
    {
        private readonly ConcurrentQueue<TaskCompletionSource<ToolResult>> held = new();

        public ConcurrentQueue<string> Dispatched { get; } = new();

        public void FinishOne()
        {
            Assert.True(held.TryDequeue(out var job));
            job.SetException(new InvalidOperationException("finished by the test"));
        }

        public Task<ToolResult> DispatchToolAsync(RoutableNode node, ToolJob job, CancellationToken cancellationToken)
            => DispatchToolAsync(node, job, null, cancellationToken);

        public Task<ToolResult> DispatchToolAsync(RoutableNode node, ToolJob job, IProgress<ToolChunk>? progress, CancellationToken cancellationToken)
        {
            var source = new TaskCompletionSource<ToolResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            held.Enqueue(source);
            Dispatched.Enqueue($"{job.Model}@{node.NodeId}");
            return source.Task;
        }

        public Task<ChannelReader<ToolChunk>> DispatchToolStreamAsync(RoutableNode node, ToolJob job, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public bool CompleteTool(ToolResult result) => false;

        public bool WriteToolChunk(ToolChunk chunk) => false;

        public IDisposable RegisterUpload(Guid jobId, StreamedUpload upload) => throw new NotSupportedException();

        public IAsyncEnumerable<AttachmentChunk> ReadUploadAsync(Guid jobId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public void RequestCancel(RoutableNode node, Guid jobId)
        {
        }
    }
}

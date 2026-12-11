using System.Text.Json;
using System.Threading.Channels;
using InferHub.Coordinator.Endpoints;
using InferHub.Coordinator.Observability;
using InferHub.Coordinator.Services;
using InferHub.Shared.Contracts;
using InferHub.Shared.Fit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace InferHub.Tests;

/// <summary>
/// Phase 172 (D1–D7): one more copy of a busy model's weights, on a node whose owner agrees, and the copies the scaler
/// placed removed once idle. A real <see cref="NodeRegistry"/>, a real <see cref="ModelCommandCoordinator"/> over a
/// recording hub context, and a node's install answer stubbed at the tool-dispatch seam — the one 120's endpoint uses.
/// </summary>
public class ModelReplicatorTests
{
    private const string Model = "qwen2.5:0.5b";
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static readonly ManagementTerms Yes = new(AllowFromHub: true, MaxModelGiB: null, KeepFreeGiB: 0);
    private static readonly ManagementTerms No = new(AllowFromHub: false, MaxModelGiB: null, KeepFreeGiB: 0);

    [Theory]
    [InlineData("qwen2.5:0.5b", "qwen2.5:0.5b", true)]
    [InlineData("QWEN2.5:0.5B", "qwen2.5:0.5b", true)]
    [InlineData("llama3.1", "llama3.1:latest", true)]
    [InlineData("qwen2.5:*", "qwen2.5:7b", true)]
    [InlineData("qwen2.5:0.5b", "qwen2.5:7b", false)]
    [InlineData("qwen*", "llama3.1:8b", false)]
    public void AModelIsCopiedOnlyWhenTheOperatorListedIt(string listed, string model, bool expected) =>
        Assert.Equal(expected, ModelReplicator.IsListed([listed], model));

    [Fact]
    public void AnEmptyListCopiesNothing() => Assert.False(ModelReplicator.IsListed([], Model));

    [Fact]
    public void TheNodesThatMayBeAskedAreTheOnesWhoseOwnersAgreedLeastBusyFirst()
    {
        var registry = new NodeRegistry();
        Add(registry, "holder", Yes, holds: true);
        Add(registry, "busy", Yes);
        Add(registry, "idle", Yes);
        Add(registry, "refuses", No);
        Add(registry, "old", null);
        Add(registry, "cannot", Yes, manages: false);
        Add(registry, "paused", Yes);
        registry.RecordSharing("c-paused", new NodeSharingState("paused", "paused", true, "paused by its owner", Now, 0, 0));
        registry.IncrementInFlight("c-busy");
        registry.IncrementInFlight("c-busy");

        var (candidates, skipped) = ModelReplicator.ChooseNodes(Model, registry.Snapshot(Now), registry.ModelInventory(), [], _ => false);

        Assert.Equal(["idle", "busy"], candidates.Select(node => node.NodeId));
        Assert.Contains(skipped, why => why.StartsWith("refuses:") && why.Contains("AllowFromHub"));
        Assert.Contains(skipped, why => why.StartsWith("old:") && why.Contains("3.81"));
        Assert.Contains(skipped, why => why.StartsWith("cannot:") && why.Contains("cannot pull"));
        Assert.Contains(skipped, why => why.StartsWith("paused:") && why.Contains("paused"));
        Assert.DoesNotContain(skipped, why => why.StartsWith("holder:"));
    }

    [Fact]
    public async Task ABusyListedModelIsInstalledOnANodeThatAgreesAndBecomesACopyWhenThePullEnds()
    {
        var rig = new Rig(models: [Model]);
        Add(rig.Registry, "holder", Yes, holds: true);
        Add(rig.Registry, "spare", Yes);

        Assert.True(await rig.Replicator.TryPlaceAsync(Model, 7, dryRun: false, TimeSpan.FromMinutes(15), Now, CancellationToken.None));

        var asked = Assert.Single(rig.Tools.Asked);
        Assert.Equal(("spare", ManagementJob.Install), (asked.NodeId, asked.Job.Model));
        var request = JsonSerializer.Deserialize<ManagementRequest>(asked.Job.Payload, JsonSerializerOptions.Web)!;
        Assert.Equal((Model, "ollama", false), (request.Link, request.Engine, request.Force));

        var sent = Assert.Single(rig.Hub.Sends);
        Assert.Equal(("c-spare", "ExecuteModelCommand"), (sent.ConnectionId, sent.Method));
        var command = Assert.IsType<ModelCommand>(sent.Args[0]);
        Assert.Equal((ModelCommand.KindPull, Model), (command.Kind, command.ModelName));
        Assert.Equal($"model.replicate:{Model}", rig.Audit.Get("spare")!.Action);
        Assert.Single(rig.Replicator.Pulls);

        rig.Commands.ReportProgress(new ModelCommandProgress(command.CommandId, "spare", ModelCommand.KindPull, Model, "success", 100, Done: true, Error: null));

        Assert.Empty(rig.Replicator.Pulls);
        Assert.Equal("spare", Assert.Single(rig.Replicator.Copies).NodeId);
        Assert.NotNull(rig.Replicator.PlacedUtc("spare", Model));
        Assert.Equal("installed", rig.Replicator.Decisions[0].Action);
    }

    [Fact]
    public async Task AModelNobodyListedIsNeverPulled()
    {
        var rig = new Rig(models: ["llama3.1:8b"]);
        Add(rig.Registry, "holder", Yes, holds: true);
        Add(rig.Registry, "spare", Yes);

        Assert.False(await rig.Replicator.TryPlaceAsync(Model, 50, dryRun: false, TimeSpan.FromMinutes(15), Now, CancellationToken.None));

        Assert.Empty(rig.Tools.Asked);
        Assert.Empty(rig.Hub.Sends);
        Assert.Equal("not-listed", rig.Replicator.Decisions[0].Action);
    }

    [Fact]
    public async Task ADryRunAsksNobodyAndSaysWhoItWouldHaveAsked()
    {
        var rig = new Rig(models: [Model]);
        Add(rig.Registry, "holder", Yes, holds: true);
        Add(rig.Registry, "spare", Yes);

        Assert.True(await rig.Replicator.TryPlaceAsync(Model, 7, dryRun: true, TimeSpan.FromMinutes(15), Now, CancellationToken.None));

        Assert.Empty(rig.Tools.Asked);
        Assert.Empty(rig.Hub.Sends);
        Assert.Equal(("would-install", "spare"), (rig.Replicator.Decisions[0].Action, rig.Replicator.Decisions[0].NodeId));
    }

    [Fact]
    public async Task ANodeThatRefusesIsLeftAloneForTheCooldownAndTheNextIsAsked()
    {
        var rig = new Rig(models: [Model]);
        Add(rig.Registry, "holder", Yes, holds: true);
        Add(rig.Registry, "a-full", Yes);
        Add(rig.Registry, "b-room", Yes);
        rig.Tools.Refuse["a-full"] = "would leave 3 GiB of 40 GiB free; this node keeps 20 GiB free (Node:Management:KeepFreeGiB)";

        Assert.True(await rig.Replicator.TryPlaceAsync(Model, 7, dryRun: false, TimeSpan.FromMinutes(15), Now, CancellationToken.None));

        Assert.Equal(["a-full", "b-room"], rig.Tools.Asked.Select(asked => asked.NodeId));
        Assert.Equal("c-b-room", Assert.Single(rig.Hub.Sends).ConnectionId);
        Assert.Contains(rig.Replicator.Decisions, d => d.Action == "refused" && d.NodeId == "a-full" && d.Why.Contains("KeepFreeGiB"));

        // The pull ends; the next tick does not ask the node that said no again inside its cooldown.
        var command = (ModelCommand)rig.Hub.Sends[0].Args[0]!;
        rig.Commands.ReportProgress(new ModelCommandProgress(command.CommandId, "b-room", ModelCommand.KindPull, Model, "success", 100, Done: true, Error: null));
        rig.Registry.ReportModels("c-b-room", new NodeModels("b-room", [new ModelInfo(Model, "d", 400_000_000)], Now), Now);

        Assert.False(await rig.Replicator.TryPlaceAsync(Model, 7, dryRun: false, TimeSpan.FromMinutes(15), Now.AddMinutes(1), CancellationToken.None));
        Assert.Equal(2, rig.Tools.Asked.Count);
        Assert.Contains("recently", rig.Replicator.Decisions[0].Why);
    }

    [Fact]
    public async Task AnInstallUnderAnotherNameIsNotACopy()
    {
        var rig = new Rig(models: ["qwen2.5:*"]);
        Add(rig.Registry, "holder", Yes, holds: true);
        Add(rig.Registry, "spare", Yes);
        rig.Tools.InstallAs = "qwen2.5:7b";

        Assert.False(await rig.Replicator.TryPlaceAsync(Model, 7, dryRun: false, TimeSpan.FromMinutes(15), Now, CancellationToken.None));

        Assert.Empty(rig.Hub.Sends);
        Assert.Contains("another name", rig.Replicator.Decisions[0].Why);
    }

    [Fact]
    public async Task ThePlacesAreBoundedByMaxReplicasAndByPullsAtOnce()
    {
        var rig = new Rig(models: [Model], maxReplicas: 2);
        Add(rig.Registry, "holder", Yes, holds: true);
        Add(rig.Registry, "spare-1", Yes);
        Add(rig.Registry, "spare-2", Yes);

        Assert.True(await rig.Replicator.TryPlaceAsync(Model, 7, dryRun: false, TimeSpan.FromMinutes(15), Now, CancellationToken.None));
        Assert.False(await rig.Replicator.TryPlaceAsync(Model, 7, dryRun: false, TimeSpan.FromMinutes(15), Now, CancellationToken.None));
        Assert.Equal("at-max", rig.Replicator.Decisions[0].Action);

        var other = new Rig(models: ["*"], maxReplicas: 5);
        Add(other.Registry, "holder", Yes, holds: true, model: "llama3.1:8b");
        Add(other.Registry, "holder-2", Yes, holds: true);
        Add(other.Registry, "spare", Yes);
        Add(other.Registry, "spare-2", Yes);

        Assert.True(await other.Replicator.TryPlaceAsync(Model, 7, dryRun: false, TimeSpan.FromMinutes(15), Now, CancellationToken.None));
        Assert.False(await other.Replicator.TryPlaceAsync("llama3.1:8b", 7, dryRun: false, TimeSpan.FromMinutes(15), Now, CancellationToken.None));
        Assert.Equal("waiting", other.Replicator.Decisions[0].Action);
    }

    [Fact]
    public async Task APullWhoseNodeLeftStopsHoldingItsPlace()
    {
        var rig = new Rig(models: ["*"]);
        Add(rig.Registry, "holder", Yes, holds: true);
        Add(rig.Registry, "holder-2", Yes, holds: true, model: "llama3.1:8b");
        Add(rig.Registry, "a-spare", Yes);

        Assert.True(await rig.Replicator.TryPlaceAsync(Model, 7, dryRun: false, TimeSpan.FromMinutes(15), Now, CancellationToken.None));
        Assert.Equal("c-a-spare", Assert.Single(rig.Hub.Sends).ConnectionId);
        rig.Registry.Remove("c-a-spare");
        Add(rig.Registry, "spare-2", Yes);

        Assert.True(await rig.Replicator.TryPlaceAsync("llama3.1:8b", 7, dryRun: false, TimeSpan.FromMinutes(15), Now, CancellationToken.None));
        Assert.Contains(rig.Replicator.Decisions, d => d.Action == "abandoned" && d.NodeId == "a-spare");
    }

    [Fact]
    public async Task AnIdleCopyTheScalerPlacedIsDeletedButNeverTheLastOneServingAndNeverAnotherNodesOwn()
    {
        var rig = new Rig(models: [Model], removeIdleCopies: true);
        Add(rig.Registry, "holder", Yes, holds: true);
        Add(rig.Registry, "spare", Yes);
        await PlaceOn(rig, "spare");
        var idle = TimeSpan.FromMinutes(60);

        // Not idle long enough yet: counted from when the copy arrived, not from the hub's start (D7).
        await rig.Replicator.TickRemovalAsync(false, idle, TimeSpan.FromMinutes(15), DateTimeOffset.UtcNow.AddMinutes(30), CancellationToken.None);
        Assert.Single(rig.Hub.Sends);

        // The holder goes away: the copy is now the only one serving, so it stays however idle.
        rig.Registry.Cordon("holder");
        await rig.Replicator.TickRemovalAsync(false, idle, TimeSpan.FromMinutes(15), DateTimeOffset.UtcNow.AddHours(3), CancellationToken.None);
        Assert.Single(rig.Hub.Sends);

        rig.Registry.Uncordon("holder");
        await rig.Replicator.TickRemovalAsync(false, idle, TimeSpan.FromMinutes(15), DateTimeOffset.UtcNow.AddHours(3), CancellationToken.None);

        var delete = Assert.IsType<ModelCommand>(rig.Hub.Sends[^1].Args[0]);
        Assert.Equal((ModelCommand.KindDelete, Model, "c-spare"), (delete.Kind, delete.ModelName, rig.Hub.Sends[^1].ConnectionId));
        Assert.Empty(rig.Replicator.Copies);
        Assert.Equal($"model.remove-copy:{Model}", rig.Audit.Get("spare")!.Action);

        // The holder's own copy was never the scaler's: nothing else is ever deleted.
        await rig.Replicator.TickRemovalAsync(false, idle, TimeSpan.FromMinutes(15), DateTimeOffset.UtcNow.AddDays(3), CancellationToken.None);
        Assert.Equal(2, rig.Hub.Sends.Count);
    }

    [Fact]
    public async Task WithoutRemoveIdleCopiesAPlacedCopyStays()
    {
        var rig = new Rig(models: [Model]);
        Add(rig.Registry, "holder", Yes, holds: true);
        Add(rig.Registry, "spare", Yes);
        await PlaceOn(rig, "spare");

        await rig.Replicator.TickRemovalAsync(false, TimeSpan.FromMinutes(60), TimeSpan.FromMinutes(15), DateTimeOffset.UtcNow.AddDays(3), CancellationToken.None);

        Assert.Single(rig.Hub.Sends);
    }

    [Fact]
    public void SaturationIsReadAsTheDemandSinceTheLastTick()
    {
        var rig = new Rig(models: [Model]);

        for (var i = 0; i < 6; i++)
        {
            rig.Metrics.RecordModelSaturated(Model);
        }

        rig.Metrics.RecordModelSaturated("other");

        Assert.Equal([(Model, 6L)], rig.Replicator.Saturated(5));
        Assert.Empty(rig.Replicator.Saturated(5));

        for (var i = 0; i < 4; i++)
        {
            rig.Metrics.RecordModelSaturated(Model);
        }

        Assert.Empty(rig.Replicator.Saturated(5));
    }

    private static async Task PlaceOn(Rig rig, string nodeId)
    {
        Assert.True(await rig.Replicator.TryPlaceAsync(Model, 7, dryRun: false, TimeSpan.FromMinutes(15), Now, CancellationToken.None));
        var command = (ModelCommand)rig.Hub.Sends[^1].Args[0]!;
        rig.Commands.ReportProgress(new ModelCommandProgress(command.CommandId, nodeId, ModelCommand.KindPull, Model, "success", 100, Done: true, Error: null));
        rig.Registry.ReportModels($"c-{nodeId}", new NodeModels(nodeId, [new ModelInfo(Model, "d", 400_000_000)], Now), Now);
    }

    private static void Add(NodeRegistry registry, string nodeId, ManagementTerms? terms, bool holds = false, bool manages = true, string model = Model)
    {
        registry.Upsert($"c-{nodeId}", new NodeRegistration(nodeId, nodeId, "http://localhost:11434/", "3.133.0", SupportsModelManagement: manages, Management: terms), Now);
        registry.ReportModels($"c-{nodeId}", new NodeModels(nodeId, holds ? [new ModelInfo(model, "d", 400_000_000)] : [], Now), Now);
    }

    private sealed class Rig
    {
        public Rig(string[] models, int maxReplicas = 3, bool removeIdleCopies = false)
        {
            var settings = new Dictionary<string, string?>
            {
                ["AutoScaling:Replicate:Enabled"] = "true",
                ["AutoScaling:Replicate:MaxReplicas"] = maxReplicas.ToString(),
                ["AutoScaling:Replicate:RemoveIdleCopies"] = removeIdleCopies ? "true" : "false"
            };

            for (var i = 0; i < models.Length; i++)
            {
                settings[$"AutoScaling:Replicate:Models:{i}"] = models[i];
            }

            var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            Commands = new ModelCommandCoordinator(Hub, Registry, NullLogger<ModelCommandCoordinator>.Instance);
            Replicator = new ModelReplicator(
                Registry,
                Metrics,
                Commands,
                new NodeManagementControl(Registry, Tools, NullLogger<NodeManagementControl>.Instance),
                Audit,
                configuration,
                NullLogger<ModelReplicator>.Instance);
        }

        public NodeRegistry Registry { get; } = new();
        public Metrics Metrics { get; } = new();
        public RecordingHubContext Hub { get; } = new();
        public InstallingTools Tools { get; } = new();
        public AuditLog Audit { get; } = new();
        public ModelCommandCoordinator Commands { get; }
        public ModelReplicator Replicator { get; }
    }

    /// <summary>A node's answer to 120's install: the pull it agrees to, or its owner's refusal.</summary>
    private sealed class InstallingTools : IToolDispatcher
    {
        public List<(string NodeId, ToolJob Job)> Asked { get; } = [];

        public Dictionary<string, string> Refuse { get; } = [];

        public string? InstallAs { get; set; }

        public Task<ToolResult> DispatchToolAsync(RoutableNode node, ToolJob job, CancellationToken cancellationToken)
        {
            Asked.Add((node.NodeId, job));

            if (Refuse.TryGetValue(node.NodeId, out var why))
            {
                return Task.FromResult(new ToolResult(job.JobId, false, null, why, ErrorCode: ManagementJob.OverQuota));
            }

            var request = JsonSerializer.Deserialize<ManagementRequest>(job.Payload, JsonSerializerOptions.Web)!;
            var name = InstallAs ?? request.Link!;
            var install = new ManagementInstall("ollama", name.Split(':')[^1], 380, new ModelCommand(Guid.NewGuid(), ModelCommand.KindPull, name));
            return Task.FromResult(ToolResult.Succeeded(job.JobId, JsonSerializer.Serialize(install, JsonSerializerOptions.Web)));
        }

        public Task<ToolResult> DispatchToolAsync(RoutableNode node, ToolJob job, IProgress<ToolChunk>? progress, CancellationToken cancellationToken)
            => DispatchToolAsync(node, job, cancellationToken);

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

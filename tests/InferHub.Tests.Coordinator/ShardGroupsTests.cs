using System.Net;
using System.Security.Cryptography;
using InferHub.Coordinator.Auth;
using InferHub.Coordinator.Services;
using InferHub.Shared.Contracts;
using InferHub.Shared.Fit;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace InferHub.Tests;

/// <summary>
/// Phase 136 D1 on the hub: a group the admin defined is sent to its head only when every member is ready — connected, worker
/// running, tunnel open, one of the head's peers, one RPC protocol — and each worker's share is its offer. Otherwise nothing is
/// sent, and the reason is the first thing missing.
/// </summary>
public sealed class ShardGroupsTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "inferhub-shard-groups-" + Guid.NewGuid().ToString("N"));
    private readonly NodeRegistry registry = new();
    private readonly NodeShardRegistry shards = new();
    private readonly NodeCertificateAuthority authority;
    private readonly ShardGroupsOptions options = new();

    public ShardGroupsTests()
    {
        authority = new NodeCertificateAuthority(
            Options.Create(new NodeIdentityOptions { Enabled = true, DataDirectory = directory }),
            TimeProvider.System,
            NullLogger<NodeCertificateAuthority>.Instance);
        options.Groups["llama-8b-split"] = new ShardGroupDefinition { Head = "shard-a", Members = ["shard-b", "shard-c"], Model = "llama31-8b.gguf", Context = 4096 };
    }

    private ShardPeerPublisher Publisher() =>
        new(registry, shards, null!, NullLogger<ShardPeerPublisher>.Instance, authority, Options.Create(options));

    private (IReadOnlyDictionary<string, ShardGroupList> Lists, IReadOnlyList<ShardGroupStatus> Status) Compute()
    {
        var publisher = Publisher();
        return publisher.ComputeGroups(publisher.Compute());
    }

    private void Node(string id, long ramMiB = 3072, string protocol = "8.0.1", string? organisation = null, bool enroll = true, string state = NodeShardState.Running, IReadOnlyList<ShardSeedState>? seeds = null,
        IReadOnlyList<ShardPeerState>? peers = null, IReadOnlyList<ShardModelFile>? models = null, bool? mayHead = null, string version = "3.96.0")
    {
        if (enroll)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var (token, _) = authority.CreateToken(id, "admin:test", organisation);
            authority.Enroll(new NodeEnrollRequest(token, id, id, Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())));
        }

        registry.Upsert("conn-" + id, new NodeRegistration(id, "shard-" + id, "http://x", version), DateTimeOffset.UtcNow);
        shards.Report(new NodeShardState(id, state, ramMiB, 0, "127.0.0.1:50052", protocol, [], null, DateTimeOffset.UtcNow,
            new ShardTunnelState(50053, $"shard-{id}:50053", null, null), peers, Seeds: seeds, Models: models, MayHead: mayHead), IPAddress.Loopback);
    }

    // Phase 144: the auto group's lab — shard-a holds the 8B and may head; b, c and d offer memory at different round trips.
    private static readonly ShardModelFile Eight = new("llama31-8b.gguf", 4685, 32, 131072);

    private static ShardPeerState Trip(string id, double? rtt) => new(id, "shard-" + id, $"shard-{id}:50053", "127.0.0.1:1", rtt, null, DateTimeOffset.UtcNow);

    private void AutoLab(double toB = 0.4, double toC = 0.3, double toD = 12)
    {
        options.Groups.Clear();
        options.Groups["llama-8b-auto"] = new ShardGroupDefinition { Mode = "auto", Model = "llama31-8b.gguf", Context = 4096, SettleSeconds = 0 };
        Node("a", 3072, peers: [Trip("b", toB), Trip("c", toC), Trip("d", toD)], models: [Eight], mayHead: true, seeds: null);
        Node("b", 3072, peers: [], models: [], mayHead: false);
        Node("c", 3072, peers: [], models: [], mayHead: false);
        Node("d", 8192, peers: [], models: [], mayHead: false);
    }

    [Fact]
    public void AnAutoGroupIsPlacedByTheHubOnTheHeadThatHoldsTheFileAndItsNearestPeersAndSentLikeAnyOther()
    {
        AutoLab();
        var publisher = Publisher();

        var (lists, status, _) = publisher.ComputeAll(publisher.Compute());

        var group = Assert.Single(status);
        Assert.True(group.Ready, group.Why);
        Assert.Equal(("auto", "shard-a"), (group.Mode, group.Head));
        Assert.Equal(["shard-c", "shard-b"], group.Members);
        Assert.StartsWith("head shard-a: holds llama31-8b.gguf", group.Placement[0]);
        Assert.Contains("left out: shard-d: 12 ms from shard-a, not needed", group.Placement);
        var spec = Assert.Single(lists["conn-a"].Groups);
        Assert.Equal(["c", "b"], spec.Members.Select(m => m.NodeId));
    }

    [Fact]
    public void APlacementIsKeptWhenTheMatrixMovesAndMadeAgainWhenAMemberCannotTakePart()
    {
        AutoLab();
        var publisher = Publisher();
        Assert.Equal(["shard-c", "shard-b"], Assert.Single(publisher.GroupStatus()).Members);

        // d becomes the nearest: no reload for a better number — the group keeps running as placed (D3).
        Node("a", 3072, enroll: false, peers: [Trip("b", 0.4), Trip("c", 0.3), Trip("d", 0.1)], models: [Eight], mayHead: true);
        Assert.Equal(["shard-c", "shard-b"], Assert.Single(publisher.GroupStatus()).Members);

        // c is cordoned: placed again on the matrix of now, and the notes say why.
        registry.Cordon("c");
        var again = Assert.Single(publisher.GroupStatus());
        Assert.True(again.Ready, again.Why);
        Assert.Equal(["shard-d"], again.Members);
        Assert.Equal("placed again: shard-c is cordoned", again.Placement[0]);
    }

    [Fact]
    public void ReplaceForgetsAPlacementSoTheNextLookUsesTheMatrixOfNow()
    {
        AutoLab();
        var publisher = Publisher();
        Assert.Equal(["shard-c", "shard-b"], Assert.Single(publisher.GroupStatus()).Members);
        Node("a", 3072, enroll: false, peers: [Trip("b", 0.4), Trip("c", 0.3), Trip("d", 0.1)], models: [Eight], mayHead: true);

        Assert.True(publisher.Replace("llama-8b-auto"));

        var again = Assert.Single(publisher.GroupStatus());
        Assert.Equal(["shard-d"], again.Members);
        Assert.StartsWith("placed again: an admin asked", again.Placement[0]);
        Assert.False(publisher.Replace("llama-8b-split"));
    }

    [Fact]
    public void TheReasonAGroupWasPlacedAgainOutlivesTheSettlingInBetween()
    {
        // Found in the lab: shard-d stopped, the group settled for 30 s, and the new placement no longer said why it moved.
        AutoLab(toD: 0.1);
        var publisher = Publisher();
        Assert.Equal(["shard-d"], Assert.Single(publisher.GroupStatus()).Members);

        options.Groups["llama-8b-auto"].SettleSeconds = 30;
        registry.Cordon("d");
        Assert.StartsWith("settling:", Assert.Single(publisher.GroupStatus()).Why);
        Assert.Equal(["placed again: shard-d is cordoned"], Assert.Single(publisher.GroupStatus()).Placement);

        options.Groups["llama-8b-auto"].SettleSeconds = 0;
        var placed = Assert.Single(publisher.GroupStatus());
        Assert.Equal(["shard-c", "shard-b"], placed.Members);
        Assert.Equal("placed again: shard-d is cordoned", placed.Placement[0]);
    }

    [Fact]
    public void AnAutoGroupWaitsForTheMatrixAndForAHeadAndSaysWhich()
    {
        AutoLab();
        Node("a", 3072, enroll: false, peers: [Trip("b", 0.4), Trip("c", null), Trip("d", 12)], models: [Eight], mayHead: true);
        Assert.Equal("waiting for the latency matrix: shard-a has not measured its round trip to shard-c yet", Assert.Single(Compute().Status).Why);

        Node("a", 3072, enroll: false, peers: [Trip("b", 0.4), Trip("c", 0.3), Trip("d", 12)], models: [Eight], mayHead: false);
        var status = Assert.Single(Compute().Status);
        Assert.False(status.Ready);
        Assert.Null(status.Head);
        Assert.Equal("shard-a holds llama31-8b.gguf, and its owner has not set Node:Shards:AllowHead", status.Why);
    }

    [Fact]
    public void AnAutoGroupsPoolIsItsMembersWhenTheAdminNamesThem()
    {
        AutoLab();
        options.Groups["llama-8b-auto"].Members = ["shard-a", "shard-d"];

        var group = Assert.Single(Compute().Status);

        Assert.True(group.Ready, group.Why);
        Assert.Equal(["shard-d"], group.Members);
    }

    [Fact]
    public void AFleetStillConnectingIsNotPlacedOnItsFirstTwoNodes()
    {
        // Found in the lab: shard-a and shard-b connected first, the group was placed on them (20 ms apart) and kept, before
        // shard-d — 0.1 ms away — had even enrolled. Now the fleet must hold still for SettleSeconds first.
        AutoLab();
        options.Groups["llama-8b-auto"].SettleSeconds = 30;

        var group = Assert.Single(Compute().Status);

        Assert.False(group.Ready);
        Assert.StartsWith("settling: the nodes it could use changed 0 s ago; it is placed after 30 s without a change", group.Why);
        Assert.Empty(group.Members);
    }

    private (IReadOnlyDictionary<string, ShardGroupList> Lists, IReadOnlyList<ShardGroupStatus> Status, IReadOnlyDictionary<string, ShardSeedList> Seeds) ComputeAll()
    {
        var publisher = Publisher();
        return publisher.ComputeAll(publisher.Compute());
    }

    private const string KeyB = "llama-8b-split|llama31-8b.gguf|1|3072,3072,6144";
    private const string KeyC = "llama-8b-split|llama31-8b.gguf|2|3072,3072,6144";

    private static ShardSeedState Seed(string key, string state, long done = 0, long total = 0, string? error = null) =>
        new(key, "llama-8b-split", "llama31-8b.gguf", state, done, total, error);

    [Fact]
    public void AMemberThatCanFillItsCacheIsToldItsPlaceAndHoldsTheGroupBackUntilItHasSaid()
    {
        // Phase 143 D1: shard-b reports seeds (it can fill a cache) and has not answered this assignment yet.
        Node("a", 3072);
        Node("b", 3072, seeds: []);
        Node("c", 6144);

        var (lists, status, seeds) = ComputeAll();

        Assert.Empty(lists["conn-a"].Groups);
        var group = Assert.Single(status);
        Assert.Equal("waiting for shard-b to say whether it holds llama31-8b.gguf", group.Why);
        var spec = Assert.Single(seeds["conn-b"].Seeds);
        Assert.Equal((KeyB, "llama31-8b.gguf", 1), (spec.Key, spec.Model, spec.Index));
        Assert.Equal([3072L, 3072L, 6144L], spec.Weights);
        Assert.Empty(seeds["conn-c"].Seeds);
        Assert.Contains("shard-c: over the network (its worker keeps no cache, or it is older than 3.108)", group.Loads);
    }

    [Fact]
    public void AMemberFillingItsCacheHoldsTheGroupBackWithItsProgressThenTheHeadLoads()
    {
        Node("a", 3072);
        Node("b", 3072, seeds: [Seed(KeyB, ShardSeedState.Seeding, 512, 1039)]);
        Node("c", 6144, seeds: [Seed(KeyC, ShardSeedState.Ready, 1355, 1355)]);

        var (lists, status, _) = ComputeAll();

        Assert.Empty(lists["conn-a"].Groups);
        Assert.Equal("shard-b is filling its cache from its own copy of llama31-8b.gguf (512 of 1039 MiB)", Assert.Single(status).Why);

        Node("b", 3072, enroll: false, seeds: [Seed(KeyB, ShardSeedState.Ready, 1039, 1039)]);
        (lists, status, _) = ComputeAll();

        Assert.Single(lists["conn-a"].Groups);
        Assert.Equal(["shard-b: from its own disk (1039 MiB in its cache)", "shard-c: from its own disk (1355 MiB in its cache)"], Assert.Single(status).Loads);
    }

    [Fact]
    public void AMemberWithoutTheFileDoesNotHoldTheGroupBackItsLayersGoOverTheNetwork()
    {
        Node("a", 3072);
        Node("b", 3072, seeds: [Seed(KeyB, ShardSeedState.Absent, error: "'llama31-8b.gguf' is not in /models")]);
        Node("c", 6144, seeds: [Seed(KeyC, ShardSeedState.Failed, error: "no disk")]);

        var (lists, status, _) = ComputeAll();

        Assert.Single(lists["conn-a"].Groups);
        Assert.Equal(["shard-b: over the network ('llama31-8b.gguf' is not in /models)", "shard-c: over the network (no disk)"], Assert.Single(status).Loads);
    }

    [Fact]
    public void AnAnswerForAnotherSplitIsNotAnAnswerForThisOne()
    {
        // A substitution or a new offer changes the weights, so the member is asked again under the new key.
        Node("a", 3072);
        Node("b", 3072, seeds: [Seed("llama-8b-split|llama31-8b.gguf|1|3072,3072,3072", ShardSeedState.Ready)]);
        Node("c", 6144);

        var (lists, status, _) = ComputeAll();

        Assert.Empty(lists["conn-a"].Groups);
        Assert.StartsWith("waiting for shard-b", Assert.Single(status).Why);
    }

    [Fact]
    public void AReadyGroupIsSentToItsHeadWithEachWorkersShareByItsOffer()
    {
        Node("a", 3072);
        Node("b", 3072);
        Node("c", 6144);

        var (lists, status) = Compute();

        var spec = Assert.Single(lists["conn-a"].Groups);
        Assert.Equal(("llama-8b-split", "llama31-8b.gguf", 4096, 3072L), (spec.Name, spec.Model, spec.Context, spec.HeadWeight));
        Assert.Equal([("b", 3072L), ("c", 6144L)], spec.Members.Select(m => (m.NodeId, m.Weight)));
        Assert.Empty(lists["conn-b"].Groups);
        Assert.True(Assert.Single(status).Ready);
    }

    [Fact]
    public void AGroupsDraftTravelsToItsHeadAndAGroupWithoutOneSendsNothingNew()
    {
        Node("a", 3072);
        Node("b", 3072);
        Node("c", 6144);

        var plain = Assert.Single(Compute().Lists["conn-a"].Groups);
        Assert.Null(plain.Draft);
        Assert.DoesNotContain("draft", System.Text.Json.JsonSerializer.Serialize(plain), StringComparison.Ordinal);

        options.Groups["llama-8b-split"].Draft = " llama32-1b.gguf ";
        options.Groups["llama-8b-split"].DraftTokens = 4;
        var drafted = Assert.Single(Compute().Lists["conn-a"].Groups);
        Assert.Equal(("llama32-1b.gguf", 4), (drafted.Draft, drafted.DraftTokens));
    }

    [Fact]
    public void AGroupsSlotsTravelToItsHeadAndAGroupWithoutThemSendsNothingNew()
    {
        Node("a", 3072);
        Node("b", 3072);
        Node("c", 6144);

        var plain = Assert.Single(Compute().Lists["conn-a"].Groups);
        Assert.Equal(0, plain.Slots);
        Assert.DoesNotContain("slots", System.Text.Json.JsonSerializer.Serialize(plain), StringComparison.Ordinal);

        options.Groups["llama-8b-split"].Slots = 8;
        Assert.Equal(8, Assert.Single(Compute().Lists["conn-a"].Groups).Slots);

        options.Groups["llama-8b-split"].Slots = -3;
        Assert.Equal(0, Assert.Single(Compute().Lists["conn-a"].Groups).Slots);
    }

    [Fact]
    public void AMemberThatIsNotConnectedHoldsTheGroupBack()
    {
        Node("a");
        Node("b");

        var (lists, status) = Compute();

        Assert.Empty(lists["conn-a"].Groups);
        Assert.Contains("member 'shard-c' is not connected", Assert.Single(status).Why);
    }

    [Fact]
    public void AMemberWhoseWorkerIsNotRunningOrThatIsNotAPeerHoldsTheGroupBack()
    {
        Node("a");
        Node("b", state: NodeShardState.Failed);
        Node("c");
        Assert.Contains("shard-b's worker is not running", Assert.Single(Compute().Status).Why);

        // In another organisation, so not one of the head's peers (135).
        Node("b", organisation: "other");
        Node("a", organisation: "mine", enroll: true);
        Assert.Contains("is not one of shard-a's peers", Assert.Single(Compute().Status).Why);
    }

    [Fact]
    public void MembersOnDifferentRpcProtocolsAreNotAGroup()
    {
        Node("a");
        Node("b", protocol: "5.0.0");
        Node("c");

        Assert.Equal("shard-b runs llama.cpp RPC v5.0.0, the head v8.0.1", Assert.Single(Compute().Status).Why);
    }

    [Fact]
    public void NoGroupsConfiguredSendsNothingAndAGroupWithoutAModelSaysSo()
    {
        Node("a");
        Node("b");
        Node("c");
        options.Groups["llama-8b-split"].Model = null;
        Assert.Contains("no Model", Assert.Single(Compute().Status).Why);

        options.Groups.Clear();
        var (lists, status) = Compute();
        Assert.Empty(status);
        Assert.All(lists.Values, l => Assert.Empty(l.Groups));
    }

    [Fact]
    public void AStoppedGroupLeavesTheCatalogueEvenWhenTheHeadsOwnEngineIsDownAndItsModelsAreHeld()
    {
        // Found on the published 3.96.0 image: the head's Ollama is down, so its empty report is held (69) — and the group it
        // had just stopped stayed in /v1/models. The engine's models are held; a group is not.
        var now = DateTimeOffset.UtcNow;
        registry.Upsert("conn-a", new NodeRegistration("a", "shard-a", "http://x", "3.96.0"), now);
        registry.ReportModels("conn-a", new NodeModels("a",
            [new ModelInfo("qwen2.5:0.5b", "sha256:abc", 1), new ModelInfo("llama-8b-split", ShardGroupState.Digest, null)], now), now);
        registry.Touch("conn-a", new Heartbeat("a", now, InFlight: 0, Backend: BackendHealth.Unreachable), now);

        registry.ReportModels("conn-a", new NodeModels("a", [], now.AddSeconds(5)), now.AddSeconds(5));

        Assert.Equal(["qwen2.5:0.5b"], registry.FindNodesWithModel("qwen2.5:0.5b", includeUnserviceable: true).Select(_ => "qwen2.5:0.5b"));
        Assert.Empty(registry.FindNodesWithModel("llama-8b-split", includeUnserviceable: true));
    }

    [Fact]
    public void ASpareStandsInForAMemberThatLeftAndTheStatusNamesIt()
    {
        options.Groups["llama-8b-split"].Spares = ["shard-d"];
        Node("a");
        Node("b");
        Node("d", 4096);  // shard-c never came

        var (lists, status) = Compute();

        var spec = Assert.Single(lists["conn-a"].Groups);
        Assert.Equal([("b", 3072L), ("d", 4096L)], spec.Members.Select(m => (m.NodeId, m.Weight)));
        var group = Assert.Single(status);
        Assert.True(group.Ready);
        Assert.Equal(["shard-b", "shard-d"], group.Members);
        Assert.Contains("shard-d stands in for shard-c (member 'shard-c' is not connected)", Assert.Single(group.Substitutions));
    }

    [Fact]
    public void AMemberThatReturnsTakesItsSlotBackFromItsSpareOnlyOnceItHasHeldStill()
    {
        // Phase 145 D3. Read from source for 145: 3.109 gave the slot back at the first look the member could take part — a member
        // that drops and returns cost two reloads.
        options.Groups["llama-8b-split"].Spares = ["shard-d"];
        options.Groups["llama-8b-split"].SettleSeconds = 30;
        Node("a");
        Node("b");
        Node("c");
        Node("d");
        registry.Cordon("c");
        var publisher = Publisher();
        Assert.Equal(["b", "d"], Assert.Single(publisher.ComputeGroups(publisher.Compute()).Lists["conn-a"].Groups).Members.Select(m => m.NodeId));

        // c is back: d keeps the slot, and the status says when c takes it back.
        registry.Uncordon("c");
        var (lists, status) = publisher.ComputeGroups(publisher.Compute());
        Assert.Equal(["b", "d"], Assert.Single(lists["conn-a"].Groups).Members.Select(m => m.NodeId));
        Assert.Matches(@"^shard-d stands in for shard-c, which is back: it takes its place back in \d+ s$", Assert.Single(Assert.Single(status).Substitutions));

        // With nothing to wait for, it takes it back at the next look.
        options.Groups["llama-8b-split"].SettleSeconds = 0;
        var back = Assert.Single(publisher.ComputeGroups(publisher.Compute()).Lists["conn-a"].Groups);
        Assert.Equal(["b", "c"], back.Members.Select(m => m.NodeId));
        Assert.Empty(Assert.Single(publisher.GroupStatus()).Substitutions);
    }

    [Fact]
    public void AMemberReturningToAGroupThatWasNotSentTakesItsSlotAtOnce()
    {
        // The spare was never sent (the head had not come): there is no load to save, so no wait.
        options.Groups["llama-8b-split"].Spares = ["shard-d"];
        options.Groups["llama-8b-split"].SettleSeconds = 30;
        Node("b");
        Node("c");
        Node("d");
        registry.Cordon("c");
        var publisher = Publisher();
        Assert.False(Assert.Single(publisher.GroupStatus()).Ready);

        registry.Uncordon("c");
        Node("a");

        Assert.Equal(["b", "c"], Assert.Single(publisher.ComputeGroups(publisher.Compute()).Lists["conn-a"].Groups).Members.Select(m => m.NodeId));
    }

    [Fact]
    public void ASpareThatStandsInKeepsTheSlotWhenAnEarlierSpareComesBack()
    {
        // Two spares; the first was away when c left, so the second stood in. The first returning is no reason for a reload.
        options.Groups["llama-8b-split"].Spares = ["shard-d", "shard-e"];
        Node("a");
        Node("b");
        Node("c");
        Node("d");
        Node("e");
        registry.Cordon("c");
        registry.Cordon("d");
        var publisher = Publisher();
        Assert.Equal(["b", "e"], Assert.Single(publisher.ComputeGroups(publisher.Compute()).Lists["conn-a"].Groups).Members.Select(m => m.NodeId));

        registry.Uncordon("d");

        Assert.Equal(["b", "e"], Assert.Single(publisher.ComputeGroups(publisher.Compute()).Lists["conn-a"].Groups).Members.Select(m => m.NodeId));
    }

    [Fact]
    public void AGroupThatStopsServingCountsAnInterruptionAndSaysItsWait()
    {
        options.Groups["llama-8b-split"].RetrySeconds = 120;
        Node("a");
        Node("b");
        Node("c");
        var publisher = Publisher();
        shards.Report(shards.Of("a")! with { Groups = [new ShardGroupState("llama-8b-split", "llama31-8b.gguf", ShardGroupState.Running, ["shard-b", "shard-c"], "127.0.0.1:1", null)] }, IPAddress.Loopback);
        Assert.Null(publisher.WhyGroupIsNotServing("llama-8b-split"));
        Assert.Equal(0, publisher.Interruptions("llama-8b-split"));

        registry.Cordon("c");
        Assert.NotNull(publisher.WhyGroupIsNotServing("llama-8b-split"));
        Assert.NotNull(publisher.WhyGroupIsNotServing("llama-8b-split"));

        Assert.Equal(1, publisher.Interruptions("llama-8b-split"));
        Assert.Equal(TimeSpan.FromSeconds(120), publisher.RetryWindow("llama-8b-split"));
        Assert.Null(publisher.RetryWindow("qwen2.5:0.5b"));
        options.Groups["llama-8b-split"].RetrySeconds = 0;
        Assert.Null(publisher.RetryWindow("llama-8b-split"));
    }

    [Fact]
    public void WithFailBackAnAutoGroupIsPlacedAgainWhenANodeItLostIsBackAndWithoutItStaysWhereItIs()
    {
        AutoLab();
        var publisher = Publisher();
        Assert.Equal(["shard-c", "shard-b"], Assert.Single(publisher.GroupStatus()).Members);
        registry.Cordon("c");
        Assert.Equal(["shard-d"], Assert.Single(publisher.GroupStatus()).Members);

        // 144 D3: c back, no FailBack — the group stays on d.
        registry.Uncordon("c");
        Assert.Equal(["shard-d"], Assert.Single(publisher.GroupStatus()).Members);

        // FailBack: c is back and settled (SettleSeconds 0 in this lab) — placed again, and the note says why.
        options.Groups["llama-8b-auto"].FailBack = true;
        var again = Assert.Single(publisher.GroupStatus());
        Assert.Equal(["shard-c", "shard-b"], again.Members);
        Assert.Equal("placed again: shard-c is back", again.Placement[0]);

        // Each return is a reason once.
        Assert.Equal("placed again: shard-c is back", Assert.Single(publisher.GroupStatus()).Placement[0]);
        Assert.Equal(["shard-c", "shard-b"], Assert.Single(publisher.GroupStatus()).Members);
    }

    [Fact]
    public void AMemberPausedByItsOwnerOrCordonedIsNotReadyAndASpareTakesItsPlace()
    {
        options.Groups["llama-8b-split"].Spares = ["shard-d"];
        Node("a");
        Node("b");
        Node("c");
        Node("d");
        registry.RecordSharing("conn-b", new NodeSharingState("b", "paused", true, "outside sharing hours", DateTimeOffset.UtcNow, 0, 0));

        var group = Assert.Single(Compute().Status);
        Assert.True(group.Ready);
        Assert.Contains("shard-d stands in for shard-b (shard-b is paused by its owner (outside sharing hours))", Assert.Single(group.Substitutions));

        // shard-c cordoned too, and the only spare is taken: not ready, with both reasons' first.
        registry.Cordon("c");
        var stuck = Assert.Single(Compute().Status);
        Assert.False(stuck.Ready);
        Assert.Equal("shard-c is cordoned, and no spare can stand in", stuck.Why);
    }

    [Fact]
    public void AConfiguredGroupThatAnswersNobodyIsAReasonNotAMissingModel()
    {
        Node("a");
        Node("b");
        var publisher = Publisher();

        Assert.Equal("group 'llama-8b-split' is not running: member 'shard-c' is not connected", publisher.WhyGroupIsNotServing("llama-8b-split"));
        Assert.Null(publisher.WhyGroupIsNotServing("qwen2.5:0.5b"));

        // Ready and sent, the head not answering yet: starting.
        Node("c");
        Assert.StartsWith("group 'llama-8b-split' is starting on shard-a", publisher.WhyGroupIsNotServing("llama-8b-split"));

        // The head reports it running: nothing to explain — the router finds it.
        shards.Report(shards.Of("a")! with { Groups = [new ShardGroupState("llama-8b-split", "llama31-8b.gguf", ShardGroupState.Running, ["shard-b", "shard-c"], "127.0.0.1:1", null)] }, IPAddress.Loopback);
        Assert.Null(publisher.WhyGroupIsNotServing("llama-8b-split"));
    }

    private void Community(string id, long ramMiB = 3072, string? organisation = null, bool sealedNode = false)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (token, _) = authority.CreateToken(id, "admin:test", organisation);
        authority.Enroll(new NodeEnrollRequest(token, id, id, Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())));
        registry.Upsert("conn-" + id, new NodeRegistration(id, "shard-" + id, "http://x", "3.98.0", Sealed: sealedNode ? true : null), DateTimeOffset.UtcNow);
        shards.Report(new NodeShardState(id, NodeShardState.Running, ramMiB, 0, "127.0.0.1:50052", "8.0.1", [], null, DateTimeOffset.UtcNow,
            new ShardTunnelState(50053, $"shard-{id}:50053", null, null), Community: true), IPAddress.Loopback);
    }

    [Fact]
    public void ACommunityGroupPicksTheLargestCommunityOffersAcrossOrganisationsAndNeverAPrivateOrSealedNode()
    {
        options.Groups.Clear();
        options.Groups["llama-8b-community"] = new ShardGroupDefinition { Mode = "community", Head = "shard-a", Workers = 2, Model = "llama31-8b.gguf" };
        Community("a", organisation: "alice");
        Community("b", 4096, organisation: "bob");
        Community("c", 2048, organisation: "carol");
        Community("d", 8192, organisation: "dave", sealedNode: true);   // sealed: never
        Node("p", 16384, organisation: "alice");                        // private, the largest offer: never

        var (lists, status) = Compute();

        var spec = Assert.Single(lists["conn-a"].Groups);
        Assert.True(spec.Community);
        Assert.Equal(["b", "c"], spec.Members.Select(m => m.NodeId));
        Assert.True(Assert.Single(status).Ready);
        Assert.True(Publisher().IsCommunityGroup("llama-8b-community"));
        Assert.False(Publisher().IsCommunityGroup("qwen2.5:0.5b"));
    }

    [Fact]
    public void ACommunityGroupNeedsACommunityHeadAndEnoughCommunityNodes()
    {
        options.Groups.Clear();
        options.Groups["llama-8b-community"] = new ShardGroupDefinition { Mode = "community", Head = "shard-a", Workers = 3, Model = "llama31-8b.gguf" };
        Node("a");
        Community("b");
        Assert.Contains("shard-a has not joined community groups", Assert.Single(Compute().Status).Why);

        Community("a");
        Community("c");
        Assert.Equal("only 2 community node(s) can take part now; the group wants 3", Assert.Single(Compute().Status).Why);
    }

    [Fact]
    public void WithHomeLayersTheOperatorsOwnNodeHeadsAndTheCommunityHoldsOnlyTheMiddle()
    {
        // Phase 181 D1: the head is the operator's own node, named; the members are picked from the community as in 138.
        options.Groups.Clear();
        options.Groups["llama-8b-home"] = new ShardGroupDefinition { Mode = "community", Head = "shard-h", Workers = 2, Model = "llama31-8b.gguf", HomeLayers = 2 };
        Node("h", version: "3.142.0");
        Community("b", 4096, organisation: "bob");
        Community("c", 2048, organisation: "carol");

        var (lists, status) = Compute();

        var spec = Assert.Single(lists["conn-h"].Groups);
        Assert.Equal(2, spec.HomeLayers);
        Assert.True(spec.Community);
        Assert.Equal(["b", "c"], spec.Members.Select(m => m.NodeId));
        var group = Assert.Single(status);
        Assert.True(group.Ready, group.Why);
        Assert.Equal(2, group.HomeLayers);
        // 143's cache is filled by 143's split, which these members do not hold.
        Assert.All(group.Loads, l => Assert.Contains("over the network (the ends stay home", l));
        Assert.Empty(lists["conn-b"].Groups);
    }

    [Fact]
    public void TheEndsStayHomeOnlyOnAnOwnNodeThatKnowsHowAndOnlyInACommunityGroup()
    {
        options.Groups.Clear();
        options.Groups["llama-8b-home"] = new ShardGroupDefinition { Mode = "community", Head = "shard-h", Workers = 1, Model = "llama31-8b.gguf", HomeLayers = 2 };
        Community("b");

        // A stranger's machine is not home.
        Community("h");
        Assert.Contains("is not the operator's own node", Assert.Single(Compute().Status).Why);

        // An own node that would ignore the field would run 136's layout and send the last layers and the output out.
        shards.Forget("h");
        Node("h", version: "3.141.0");
        Assert.Equal("shard-h runs 3.141.0; a head keeps the ends home from 3.142", Assert.Single(Compute().Status).Why);

        Node("h", version: "3.142.0-rc.1");
        Assert.True(Assert.Single(Compute().Status).Ready);

        options.Groups["llama-8b-home"].Mode = "private";
        options.Groups["llama-8b-home"].Members = ["shard-b"];
        Assert.Contains("this group is not Mode: community", Assert.Single(Compute().Status).Why);
    }

    [Fact]
    public void AHomeHeadDialsTheCommunityAndNoneOfThemMayReachItsWorker()
    {
        // Phase 181 D3: the head and the community nodes peer across organisations; on the head's list each one is noWorker.
        options.Groups.Clear();
        options.Groups["llama-8b-home"] = new ShardGroupDefinition { Mode = "community", Head = "shard-h", Workers = 1, Model = "llama31-8b.gguf", HomeLayers = 1 };
        Node("h", organisation: "operator", version: "3.142.0");
        Node("o", organisation: "operator");
        Community("b", organisation: "bob");

        var lists = Publisher().Compute();

        var head = lists["conn-h"].Peers.ToDictionary(p => p.NodeId);
        Assert.True(head["b"].NoWorker);
        Assert.False(head["o"].NoWorker);
        var stranger = Assert.Single(lists["conn-b"].Peers);
        Assert.Equal("h", stranger.NodeId);
        Assert.False(stranger.NoWorker);
        // The operator's other node is not the head: no stranger on its list.
        Assert.Equal(["h"], lists["conn-o"].Peers.Select(p => p.NodeId));

        // Without the group, 135's rule again.
        options.Groups.Clear();
        Assert.Empty(Publisher().Compute()["conn-b"].Peers);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

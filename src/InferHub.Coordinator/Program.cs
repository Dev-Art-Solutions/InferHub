using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Reflection;
using InferHub.Coordinator.Auth;
using InferHub.Coordinator.Cluster;
using InferHub.Coordinator.Endpoints;
using InferHub.Coordinator.Hubs;
using InferHub.Coordinator.Observability;
using InferHub.Coordinator.OpenAi;
using InferHub.Coordinator.Services;
using InferHub.Coordinator.Vector;
using InferHub.Shared.Contracts;
using InferHub.Shared.Ollama;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOptions<ApiKeyOptions>()
    .Bind(builder.Configuration.GetSection(ApiKeyOptions.SectionName))
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<ApiKeyOptions>, ApiKeyOptionsValidator>();
builder.Services.AddSingleton<IClientRegistry, ClientRegistry>();
// The message cap is derived from Tools:MaxAttachmentBytes, not left at SignalR's 32 KB default —
// see NodeHubLimits. Exceeding that default does not fail a message, it kills the connection, and
// a synthesised sentence is ~300 KB.
builder.Services.AddSignalR(options =>
    options.MaximumReceiveMessageSize = NodeHubLimits.ReceiveSizeFor(
        builder.Configuration
            .GetSection(ToolEdgeOptions.SectionName)
            .GetValue("MaxAttachmentBytes", ToolAttachmentLimits.DefaultMaxBytes)))
    // Phase 176 D1: what a community node that came with its own secret may call.
    .AddHubOptions<NodeHub>(options => options.AddFilter<InferHub.Coordinator.Community.CommunityDoorFilter>());
builder.Services.AddSingleton<InferHub.Coordinator.Community.CommunityDoorFilter>();
builder.Services.AddSingleton<InferHub.Coordinator.Community.CommunityDoor>();
builder.Services.AddSingleton<NodeAuthFilter>();
// Phase 89: Dispatcher:Deadlines — one deadline per capability, empty by default (89 D1).
builder.Services.AddOptions<DispatcherOptions>()
    .Bind(builder.Configuration.GetSection(DispatcherOptions.SectionName))
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<DispatcherOptions>, DispatcherOptionsValidator>();
builder.Services.Configure<RouterOptions>(builder.Configuration.GetSection("Router"));
builder.Services.AddSingleton<Metrics>();
builder.Services.Configure<MetricsOptions>(builder.Configuration.GetSection(MetricsOptions.SectionName));

// Phase 81: OTLP metrics push, off by default (Observability:Otlp:Enabled read at tick time,
// the same shape AutoScalerService/CorpusFailoverService already use).
builder.Services.AddHttpClient(OtlpMetricsExporterService.HttpClientName);
builder.Services.Configure<OtlpExporterOptions>(builder.Configuration.GetSection(OtlpExporterOptions.SectionName));
builder.Services.AddHostedService<OtlpMetricsExporterService>();
builder.Services.AddSingleton<INodeRegistry, NodeRegistry>();
builder.Services.AddSingleton<IAuditLog, AuditLog>();

// Conversation affinity (phase 30). Keyed on the stable node id so a node reconnecting keeps its
// warm conversations. Persistence is opt-in and off by default: `none` keeps the map in-memory
// (byte-identical to v2.11), `file` writes a derived cache of routing hints to disk.
builder.Services.Configure<AffinityOptions>(builder.Configuration.GetSection(AffinityOptions.SectionName));
var affinityPersistence = builder.Configuration
    .GetSection(AffinityOptions.SectionName)
    .GetValue<string>(nameof(AffinityOptions.Persistence)) ?? AffinityOptions.PersistenceNone;

if (string.Equals(affinityPersistence.Trim(), AffinityOptions.PersistenceFile, StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddSingleton<IAffinityStore, FileAffinityStore>();
}
else
{
    builder.Services.AddSingleton<IAffinityStore, NoAffinityStore>();
}

builder.Services.AddSingleton<IConversationAffinity>(sp => new ConversationAffinity(
    sp.GetRequiredService<IOptions<RouterOptions>>(),
    sp.GetRequiredService<IAffinityStore>(),
    TimeProvider.System));
builder.Services.AddSingleton<InferHub.Coordinator.Services.IRouter, Router>();
builder.Services.Configure<InferHub.Coordinator.Endpoints.ToolEdgeOptions>(
    builder.Configuration.GetSection(InferHub.Coordinator.Endpoints.ToolEdgeOptions.SectionName));
builder.Services.AddOptions<InferHub.Shared.Images.ImageEdgeOptions>()
    .Bind(builder.Configuration.GetSection(InferHub.Shared.Images.ImageEdgeOptions.SectionName))
    .ValidateOnStart();
builder.Services.AddSingleton<
    IValidateOptions<InferHub.Shared.Images.ImageEdgeOptions>,
    InferHub.Coordinator.Services.ImageEdgeOptionsValidator>();
// Phase 190: one long clip on several nodes. Off unless set.
builder.Services.AddOptions<VideoSegmentOptions>()
    .Bind(builder.Configuration.GetSection(VideoSegmentOptions.SectionName))
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<VideoSegmentOptions>, VideoSegmentOptionsValidator>();
builder.Services.AddSingleton<Dispatcher>();
builder.Services.AddSingleton<IDispatcher>(sp => sp.GetRequiredService<Dispatcher>());
// Phase 41: the same instance, a second capability. One job registry, one failover path.
builder.Services.AddSingleton<IToolDispatcher>(sp => sp.GetRequiredService<Dispatcher>());
builder.Services.AddSingleton<INodeConnectionTracker, NodeConnectionTracker>();
builder.Services.AddSingleton<IEmbeddingDispatcher, EmbeddingDispatcher>();
builder.Services.AddSingleton<ModelCommandCoordinator>();

// Node profiles (phase 43). The registry is always present so nothing branches on the feature
// existing; with no profile written it matches nothing and every node runs its own configuration,
// which is byte-identical to v3.10. Persistence is the opt-in half — see ProfileOptions for why a
// profile is rule 4's third recorded exception.
builder.Services.AddOptions<FleetOptions>()
    .Bind(builder.Configuration.GetSection(FleetOptions.SectionName))
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<FleetOptions>, FleetOptionsValidator>();

var profilePersistence = (builder.Configuration
    .GetSection(FleetOptions.SectionName)
    .GetSection(nameof(FleetOptions.Profiles))
    .GetValue<string>(nameof(ProfileOptions.Persistence)) ?? ProfileOptions.PersistenceNone).Trim();

if (string.Equals(profilePersistence, ProfileOptions.PersistenceFile, StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddSingleton<IProfileStore, FileProfileStore>();
}
else if (string.Equals(profilePersistence, ProfileOptions.PersistencePostgres, StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddSingleton<IProfileStore, PostgresProfileStore>();
}
else
{
    builder.Services.AddSingleton<IProfileStore, NoProfileStore>();
}

builder.Services.AddSingleton<IProfileRegistry, ProfileRegistry>();
builder.Services.AddSingleton<NodeProfileCoordinator>();

// Phase 152. Node groups the admin keeps, and the last hour of traffic the fleet page draws.
builder.Services.AddSingleton<NodeGroupRegistry>();
builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.AddSingleton<TrafficHistory>();
builder.Services.AddHostedService(services => services.GetRequiredService<TrafficHistory>());

// Phase 44. Who is the authority for a collection name (D1), what each node says about the corpus it
// hosts (D6), and how work for a node-owned collection reaches its owner (D5). All three are
// registered unconditionally and are inert for a fleet that assigns no corpus: ownership is empty, so
// every name is the hub's and every code path is the one v3.11 took.
builder.Services.AddSingleton<CollectionOwnership>();
builder.Services.AddSingleton<NodeCorpusRegistry>();
builder.Services.AddSingleton<NodeCorpusDispatcher>();

// Phase 45. The same mailbox for what a node's tool runtime is doing. Empty and harmless on a fleet
// with Tools:Enabled=false, which is the default and therefore almost every deployment.
builder.Services.AddSingleton<NodeToolRegistry>();
// Phase 95: what each multi-engine node last said about its engines. Empty on a fleet without one.
builder.Services.AddSingleton<NodeBackendRegistry>();
// Phase 97: what each colibri catalogue last said it holds. Empty on a fleet without one.
builder.Services.AddSingleton<NodeColibriRegistry>();
builder.Services.AddSingleton<NodeStrataRegistry>();
// Phase 101: what each node said about its version, and the one command that acts on it.
builder.Services.AddSingleton<NodeUpdateRegistry>();
builder.Services.AddSingleton<NodeUpdateControl>();
builder.Services.AddSingleton<NodeLimitsRegistry>();
builder.Services.AddSingleton<NodeShardRegistry>();
// Phase 148: which node gave how much memory and how many tokens to groups — in memory, shown, never enforced.
builder.Services.AddSingleton<ShardContribution>();
builder.Services.AddHostedService(services => services.GetRequiredService<ShardContribution>());
// Phase 136: groups the admin defined (ShardGroups:<name>); none by default.
builder.Services.Configure<ShardGroupsOptions>(options => builder.Configuration.GetSection(ShardGroupsOptions.SectionName).Bind(options.Groups));
// Phase 139: the relay two nodes with no direct path meet at; off by default (ShardRelay:Enabled).
builder.Services.Configure<ShardRelayOptions>(builder.Configuration.GetSection(ShardRelayOptions.SectionName));
builder.Services.AddSingleton<ShardRelay>();
builder.Services.AddHostedService(services => services.GetRequiredService<ShardRelay>());
builder.Services.AddSingleton<ShardPeerPublisher>();
builder.Services.AddSingleton<NodeEgressRegistry>(); // phase 128
builder.Services.AddSingleton<NodeLimitsControl>();
// Phase 120: the catalogue, the estimate and an install, asked of one node on its owner's terms.
builder.Services.AddSingleton<NodeManagementControl>();

// Phase 47. The async image-job surface. Registered unconditionally and inert on a fleet with no
// image capability: the store holds nothing, the pump reads an empty queue, and the sweeper ticks
// every five seconds over zero jobs.
//
// Phase 56 made durability an option and rule 4's fourth recorded exception: with
// Images:Jobs:Persistence=none (the default) nothing is created, opened or listed and a restart
// forgets in-flight AND completed jobs exactly as v3.23 did; with `file` a finished job survives for
// its retention window and not one second longer, and one that was in flight comes back `failed`
// with `hub_restarted` rather than as a 404 that reads like a bug.
builder.Services.AddSingleton<InferHub.Shared.Images.IImageJobArchive>(sp =>
    InferHub.Shared.Images.ImageJobArchives.Create(
        sp.GetRequiredService<IOptions<InferHub.Shared.Images.ImageEdgeOptions>>().Value.Jobs,
        (message, ex) => sp.GetRequiredService<ILoggerFactory>()
            .CreateLogger("InferHub.Images.Archive")
            .LogWarning(ex, "{Message}", message)));
builder.Services.AddSingleton<ImageJobRegistry>();
builder.Services.AddHostedService<ImageJobSweeper>();

// Phase 150: text jobs — a chat or a generate followed by id. In memory, unless (157) Jobs:Persistence=file keeps the
// record and a succeeded job's answer for the retention window — rule 4's twelfth exception; never the request.
builder.Services.AddOptions<InferHub.Shared.Jobs.JobsOptions>().Bind(builder.Configuration.GetSection(InferHub.Shared.Jobs.JobsOptions.SectionName)).ValidateOnStart();
builder.Services.AddSingleton<Microsoft.Extensions.Options.IValidateOptions<InferHub.Shared.Jobs.JobsOptions>, JobsOptionsValidator>();
// Phase 160: Jobs:Persistence=postgres keeps them in the cluster's own Postgres, readable from every member (the validator
// refuses it without Cluster:Enabled).
builder.Services.AddSingleton<InferHub.Shared.Jobs.ITextJobArchive>(sp =>
    InferHub.Shared.Jobs.TextJobPersistence.Normalise(sp.GetRequiredService<IOptions<InferHub.Shared.Jobs.JobsOptions>>().Value.Persistence)
        == InferHub.Shared.Jobs.TextJobPersistence.Postgres
        ? new PostgresTextJobArchive(
            sp.GetRequiredService<IOptions<ClusterOptions>>().Value,
            sp.GetRequiredService<IClusterMembership>().InstanceId,
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("InferHub.Jobs.Archive"))
        : InferHub.Shared.Jobs.TextJobArchives.Create(
            sp.GetRequiredService<IOptions<InferHub.Shared.Jobs.JobsOptions>>().Value,
            (message, ex) => sp.GetRequiredService<ILoggerFactory>()
                .CreateLogger("InferHub.Jobs.Archive")
                .LogWarning(ex, "{Message}", message)));
builder.Services.AddSingleton<TextJobRegistry>(sp => ActivatorUtilities.CreateInstance<TextJobRegistry>(sp, sp.GetRequiredService<ShardPeerPublisher>()));
builder.Services.AddHostedService<TextJobSweeper>();

// Phase 161: OpenAI's Batch API — /v1/files and /v1/batches, in memory and bounded (Batches:MaxStoredBytes). Phase 162:
// Batches:Persistence=file|postgres keeps a batch's record, its answers and its output files — never the input file.
builder.Services.AddOptions<BatchesOptions>().Bind(builder.Configuration.GetSection(BatchesOptions.SectionName)).ValidateOnStart();
builder.Services.AddSingleton<Microsoft.Extensions.Options.IValidateOptions<BatchesOptions>, BatchesOptionsValidator>();
builder.Services.AddSingleton<IBatchArchive>(sp =>
{
    var settings = sp.GetRequiredService<IOptions<BatchesOptions>>().Value;
    var archiveLogger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("InferHub.Batches.Archive");

    return BatchPersistence.Normalise(settings.Persistence) switch
    {
        BatchPersistence.Postgres => new PostgresBatchArchive(
            sp.GetRequiredService<IOptions<ClusterOptions>>().Value, sp.GetRequiredService<IClusterMembership>().InstanceId, archiveLogger),
        BatchPersistence.File => new FileBatchArchive(settings.DataDirectory, (message, ex) => archiveLogger.LogWarning(ex, "{Message}", message)),
        _ => NoBatchArchive.Instance
    };
});
builder.Services.AddSingleton<BatchRegistry>();
builder.Services.AddHostedService<BatchSweeper>();
builder.Services.AddSingleton<ThroughputTracker>();
builder.Services.AddHostedService<NodeReaper>();

// Clients, quotas & usage (phase 25). All of it is inert for a config without Auth:Clients:
// every key resolves anonymous-unlimited, admission is a dictionary miss, and the ledger
// records what the responses already carried.
builder.Services.AddHttpContextAccessor();
builder.Services.AddOptions<QueueOptions>()
    .Bind(builder.Configuration.GetSection(QueueOptions.SectionName));
builder.Services.AddOptions<UsageOptions>()
    .Bind(builder.Configuration.GetSection(UsageOptions.SectionName))
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<UsageOptions>, UsageOptionsValidator>();
builder.Services.AddSingleton<AdmissionControl>();
builder.Services.AddSingleton<UsageMeter>();
// Phase 175. Points for the machines that answer for others — off by default. Consent (the middleware below) does not depend on it.
builder.Services.AddOptions<InferHub.Coordinator.Community.CommunityOptions>()
    .Bind(builder.Configuration.GetSection(InferHub.Coordinator.Community.CommunityOptions.SectionName))
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<InferHub.Coordinator.Community.CommunityOptions>, InferHub.Coordinator.Community.CommunityOptionsValidator>();
builder.Services.AddSingleton(sp => ActivatorUtilities.CreateInstance<InferHub.Coordinator.Community.PointsBook>(sp, sp.GetService<TimeProvider>() ?? TimeProvider.System));
builder.Services.AddHostedService(sp => sp.GetRequiredService<InferHub.Coordinator.Community.PointsBook>());
builder.Services.AddSingleton<InferHub.Coordinator.Community.CommunityMeter>();
builder.Services.AddSingleton<InferHub.Coordinator.Community.NameKeeper>(); // phase 180
builder.Services.AddSingleton(sp => ActivatorUtilities.CreateInstance<InferHub.Coordinator.Community.CommunityChecks>(sp, sp.GetService<TimeProvider>() ?? TimeProvider.System));
builder.Services.AddHostedService(sp => sp.GetRequiredService<InferHub.Coordinator.Community.CommunityChecks>());

// Phase 130. Organisations and the grants between them — off by default: every client reaches every node, as before.
builder.Services.AddOptions<OrganisationOptions>()
    .Bind(builder.Configuration.GetSection(OrganisationOptions.SectionName))
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<OrganisationOptions>, OrganisationOptionsValidator>();
builder.Services.AddSingleton<OrganisationPolicy>();

// Phase 154. Users with roles, and the hub as an MCP server — both off by default; off, neither adds a route or a file.
builder.Services.AddOptions<InferHub.Coordinator.Users.UserOptions>()
    .Bind(builder.Configuration.GetSection(InferHub.Coordinator.Users.UserOptions.SectionName))
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<InferHub.Coordinator.Users.UserOptions>, InferHub.Coordinator.Users.UserOptionsValidator>();
builder.Services.Configure<InferHub.Coordinator.Mcp.McpOptions>(builder.Configuration.GetSection(InferHub.Coordinator.Mcp.McpOptions.SectionName));
var usersEnabled = builder.Configuration.GetValue<bool>("Users:Enabled");
var mcpEnabled = builder.Configuration.GetValue<bool>("Mcp:Enabled");
if (usersEnabled)
{
    builder.Services.AddSingleton<InferHub.Coordinator.Users.UserDirectory>();
}

if (usersEnabled || mcpEnabled)
{
    builder.Services.AddSingleton<InferHub.Coordinator.Mcp.OAuthStore>();
}

if (mcpEnabled)
{
    builder.Services.AddSingleton<InferHub.Shared.Mcp.McpSessions>().AddSingleton<InferHub.Shared.Mcp.McpCalls>();
    builder.Services.AddSingleton<InferHub.Coordinator.Mcp.McpTools>();
}

// Phase 126. Priority classes — off by default; when off every request is normal and the queue behaves as before.
builder.Services.AddOptions<PriorityOptions>()
    .Bind(builder.Configuration.GetSection(PriorityOptions.SectionName))
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<PriorityOptions>, PriorityOptionsValidator>();
builder.Services.AddSingleton<PriorityGate>();
builder.Services.AddSingleton<IRequestQueue, RequestQueue>();

var usagePersistence = builder.Configuration
    .GetSection(UsageOptions.SectionName)
    .GetValue<string>(nameof(UsageOptions.Persistence)) ?? UsageOptions.PersistenceNone;

if (string.Equals(usagePersistence.Trim(), UsageOptions.PersistencePostgres, StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddSingleton<IUsageLedger, PostgresUsageLedger>();
}
else
{
    builder.Services.AddSingleton<IUsageLedger, InMemoryUsageLedger>();
}

// Phase 76. Reacts to fallback pressure in the usage ledger above by enabling a model on a node
// that already holds it but has it disabled (phase 74) — the same VRAM-precheck path an admin hits
// through the console. Off by default (AutoScaling:Enabled) and dry-run by default
// (AutoScaling:DryRun) even when on, so turning it on the first time only produces log lines.
builder.Services.AddSingleton<NodeModelToggle>();
builder.Services.AddSingleton<NodeBackendToggle>();
builder.Services.AddSingleton<NodeColibriToggle>();
builder.Services.AddSingleton<NodeStrataToggle>();
// Phase 172: AutoScaling:Replicate — one more copy of a busy model's weights, on a node whose owner agrees.
builder.Services.AddSingleton<ModelReplicator>();
builder.Services.AddHostedService<AutoScalerService>();

// Phase 77. A standby for a node-owned collection, so it survives its owning node's permanent loss.
// Off by default (CorpusFailover:Enabled) — with no standby ever assigned through the admin endpoint,
// NodeCorpusReplicator's relay methods have nothing to relay and CorpusFailoverService's tick finds
// nothing to watch.
builder.Services.AddSingleton<NodeCorpusReplicator>();
builder.Services.AddHostedService<CorpusFailoverService>();

// Cloud providers (phase 61). Registered always and inert unless something is configured: with no
// `Providers:` section and no `Fallback:Enabled`, ProviderRegistry.Resolve is a null for every model
// and Decide is a single `No` for every request — byte-for-byte the pre-v3.29 behaviour.
builder.Services.Configure<FallbackOptions>(builder.Configuration.GetSection(FallbackOptions.SectionName));
builder.Services.AddOptions<ProviderOptions>()
    .Configure<IConfiguration>((options, configuration) =>
        configuration.GetSection(ProviderOptions.SectionName).Bind(options.Entries))
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<ProviderOptions>, ProviderOptionsValidator>();
builder.Services.AddSingleton<IProviderRegistry, ProviderRegistry>();
// Phase 171: names a client may ask for that are not a model, and the models that answer them. Empty by default, and then
// every name is itself.
builder.Services.AddOptions<InferHub.Shared.Models.ModelAliasOptions>()
    .Bind(builder.Configuration.GetSection(InferHub.Shared.Models.ModelAliasOptions.SectionName))
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<InferHub.Shared.Models.ModelAliasOptions>, ModelAliasOptionsValidator>();
builder.Services.AddSingleton<ModelNames>();
// Phase 106. Every provider response passes the quota handler, which reads the vendor's limit headers
// and nothing else; the refresh asks for spend and a ChatGPT plan's windows on its own loop.
builder.Services.Configure<InferHub.Shared.Quota.QuotaOptions>(builder.Configuration.GetSection(InferHub.Shared.Quota.QuotaOptions.SectionName));
builder.Services.AddSingleton(_ => new InferHub.Shared.Quota.QuotaTracker());
builder.Services.AddHttpClient(ProviderDispatcher.HttpClientName)
    .AddHttpMessageHandler(services => new InferHub.Shared.Quota.QuotaObservingHandler(services.GetRequiredService<InferHub.Shared.Quota.QuotaTracker>()));
builder.Services.AddSingleton<IProviderDispatcher, ProviderDispatcher>();
// No loggers: an admin key travels in its headers.
builder.Services.AddHttpClient(CoordinatorQuotaService.HttpClientName, http => http.Timeout = TimeSpan.FromSeconds(30)).RemoveAllLoggers();
builder.Services.AddSingleton<NodeQuotaRegistry>();
builder.Services.AddSingleton<CoordinatorQuotaService>();
builder.Services.AddHostedService(services => services.GetRequiredService<CoordinatorQuotaService>());

// Cloud pictures, voices and transcripts (phase 104). Inert with no provider `Media` map. No loggers
// on its HttpClient: a request URL is harmless, but a body logged at Trace would be a prompt (rule 7).
// 105 D5: no automatic redirects, so a clip's download is followed by hand and the key never leaves the vendor's host.
builder.Services.AddHttpClient(MediaProviders.HttpClientName).RemoveAllLoggers()
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
    .AddHttpMessageHandler(services => new InferHub.Shared.Quota.QuotaObservingHandler(services.GetRequiredService<InferHub.Shared.Quota.QuotaTracker>()));
builder.Services.AddSingleton<MediaProviders>();

// ChatGPT sign-in (phase 103). Registered always and inert unless a `Type: chatgpt` provider exists:
// nothing is created on disk until its console panel is opened or somebody signs one in.
builder.Services.Configure<InferHub.Coordinator.ChatGpt.ChatGptOptions>(
    builder.Configuration.GetSection(InferHub.Coordinator.ChatGpt.ChatGptOptions.SectionName));
builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.AddHttpClient(InferHub.Coordinator.ChatGpt.ChatGptAccounts.HttpClientName)
    .RemoveAllLoggers();
builder.Services.AddSingleton<InferHub.Coordinator.ChatGpt.ChatGptAccounts>();

// Phase 122. The relay a sealed node fetches through — off by default; inert and 403 until Relay:Enabled.
// Phase 123: its cache (Relay:Cache, off by default) holds the blobs it relayed, by sha256.
// Phase 124: its supply (Relay:Supply, off by default) holds models fetched or imported once, answered without the upstream.
builder.Services.Configure<RelayOptions>(builder.Configuration.GetSection(RelayOptions.SectionName));
builder.Services.AddNodeRelay();

// Phase 127. A certificate per node — off by default; when off the shared enrollment secret works exactly as before.
builder.Services.AddOptions<InferHub.Coordinator.Auth.NodeIdentityOptions>()
    .Bind(builder.Configuration.GetSection(InferHub.Coordinator.Auth.NodeIdentityOptions.SectionName))
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<InferHub.Coordinator.Auth.NodeIdentityOptions>, InferHub.Coordinator.Auth.NodeIdentityOptionsValidator>();
// Phase 131: in a cluster the CA and its record live in the cluster's Postgres, so a promoted standby verifies what the
// old active issued; otherwise in Identity:DataDirectory, as in 3.87.
builder.Services.AddSingleton<InferHub.Coordinator.Auth.INodeIdentityStore>(services =>
    services.GetRequiredService<IOptions<ClusterOptions>>().Value.Enabled
        ? new InferHub.Coordinator.Auth.PostgresNodeIdentityStore(
            services.GetRequiredService<IOptions<ClusterOptions>>(),
            new InferHub.Coordinator.Auth.FileNodeIdentityStore(services.GetRequiredService<IOptions<InferHub.Coordinator.Auth.NodeIdentityOptions>>().Value.DataDirectory),
            services.GetRequiredService<ILoggerFactory>().CreateLogger<InferHub.Coordinator.Auth.PostgresNodeIdentityStore>())
        : new InferHub.Coordinator.Auth.FileNodeIdentityStore(services.GetRequiredService<IOptions<InferHub.Coordinator.Auth.NodeIdentityOptions>>().Value.DataDirectory));
builder.Services.AddSingleton<InferHub.Coordinator.Auth.NodeCertificateAuthority>();

// Phase 125. The audit trail — off by default; when off the middleware passes straight through and nothing is created.
builder.Services.AddOptions<AuditTrailOptions>()
    .Bind(builder.Configuration.GetSection(AuditTrailOptions.SectionName))
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<AuditTrailOptions>, AuditTrailOptionsValidator>();
builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.AddSingleton<AuditTrail>();
builder.Services.AddHostedService(services => services.GetRequiredService<AuditTrail>());

// High availability (phase 32). Off by default and inert when off: no lease, no Postgres
// connection, and SingleCoordinatorMembership reports Enabled=false so the role header, the
// standby 503 and the status block never appear — byte-identical to v2.13.
builder.Services.AddOptions<ClusterOptions>()
    .Bind(builder.Configuration.GetSection(ClusterOptions.SectionName))
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<ClusterOptions>, ClusterOptionsValidator>();

var clusterEnabled = builder.Configuration
    .GetSection(ClusterOptions.SectionName)
    .GetValue<bool>(nameof(ClusterOptions.Enabled));

if (clusterEnabled)
{
    var instanceId = builder.Configuration
        .GetSection(ClusterOptions.SectionName)
        .GetValue<string>(nameof(ClusterOptions.InstanceId)) ?? Environment.MachineName;

    // Phase 132: active-active — every member serves, and passes on what its own nodes cannot.
    var activeActive = new ClusterOptions { Mode = builder.Configuration.GetSection(ClusterOptions.SectionName).GetValue<string>(nameof(ClusterOptions.Mode)) ?? ClusterOptions.StandbyMode }.ActiveActive;

    if (activeActive && builder.Configuration.GetValue("CorpusFailover:Enabled", false))
    {
        // 132 D6: corpus failover promotes a standby when the owning node is gone from THIS coordinator. In active-active the
        // owner may simply be connected to another member, and a promotion there is a second owner nobody asked for.
        throw new InvalidOperationException(
            "CorpusFailover:Enabled cannot be used with Cluster:Mode=active-active: a node connected to another member looks gone " +
            "from this one, and corpus failover would promote its standby while it is still serving. Turn one of them off.");
    }

    builder.Services.AddSingleton(new ClusterMembership(instanceId, activeActive));
    builder.Services.AddSingleton<IClusterMembership>(sp => sp.GetRequiredService<ClusterMembership>());
    builder.Services.AddSingleton<IClusterLease, PostgresClusterLease>();
    builder.Services.AddSingleton(TimeProvider.System);
    builder.Services.AddSingleton<ClusterPeers>();
    builder.Services.AddHostedService<ClusterLeaseService>();

    // No timeout of its own: a passed-on request lasts as long as the client's, streams included, and ends when it does.
    builder.Services.AddHttpClient(ClusterForwardingMiddleware.ClientName, http => http.Timeout = Timeout.InfiniteTimeSpan)
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
        .RemoveAllLoggers();

    if (activeActive && builder.Configuration.GetValue("Identity:Enabled", false))
    {
        builder.Services.AddHostedService<ClusterRevocationSweep>();
    }
}
else
{
    builder.Services.AddSingleton<IClusterMembership, SingleCoordinatorMembership>();
}

builder.Services.AddInferHubVectorStore(builder.Configuration);
var vectorSection = builder.Configuration.GetSection(VectorStoreOptions.SectionName);
var vectorStoreEnabled = vectorSection.GetValue<bool>(nameof(VectorStoreOptions.Enabled));
var vectorProvider = vectorSection.GetValue<string>(nameof(VectorStoreOptions.Provider)) ?? VectorStoreProviderExtensions.Local;
// Replication / self-healing / node-served reads only exist under the local provider; an external
// provider (postgres, qdrant) owns its own durability, so the rebuild endpoint is not applicable there.
var vectorSupportsReplication = vectorStoreEnabled && !VectorStoreProviderExtensions.IsExternal(vectorProvider);

var app = builder.Build();

// Phase 136: a group a head reports running is served by its llama-server, whatever the head's own engine says.
if (app.Services.GetRequiredService<INodeRegistry>() is NodeRegistry nodeRegistry)
{
    var shardStates = app.Services.GetRequiredService<NodeShardRegistry>();
    // Phase 178 D4: an account benched by a failed check is not a candidate for community work.
    var communityBook = app.Services.GetRequiredService<InferHub.Coordinator.Community.PointsBook>();
    nodeRegistry.Benched = account => communityBook.Checking && communityBook.BenchOf(InferHub.Shared.Community.AccountId.Normalize(account)) is not null;
    nodeRegistry.ServesOnItsOwn = (nodeId, model) => shardStates.Of(nodeId)?.Groups?.Any(group =>
        group.State == InferHub.Shared.Fit.ShardGroupState.Running && string.Equals(group.Name, model, StringComparison.OrdinalIgnoreCase)) == true;

    // Phase 137: a configured group that answers nobody is a 503 with its reason, and a pause or a cordon is noticed.
    var groupPublisher = app.Services.GetRequiredService<ShardPeerPublisher>();
    nodeRegistry.WhyGroupIsNotServing = groupPublisher.WhyGroupIsNotServing;
    nodeRegistry.IsCommunityGroup = groupPublisher.IsCommunityGroup;
    // Phase 145: a group request waits for its group, and one that died before its first token is sent again.
    nodeRegistry.GroupRetryWindow = groupPublisher.RetryWindow;
    nodeRegistry.GroupInterruptions = groupPublisher.Interruptions;
    groupPublisher.Watch();
}

var version = typeof(Program).Assembly
    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
    .InformationalVersion ?? typeof(Program).Assembly.GetName().Version?.ToString() ?? "unknown";

// Phase 125. Before the guards, so a request they turn away is on the trail too.
app.UseMiddleware<AuditMiddleware>();
app.UseMiddleware<AdminApiKeyMiddleware>();
app.UseMiddleware<BearerApiKeyMiddleware>();

// Phase 130. After the key guards: a client's request runs in its organisation, and sees only the nodes it may use.
app.UseMiddleware<OrganisationMiddleware>();

// Phase 175 D1: whether this request may go to machines of other owners — its own word, or no.
app.UseMiddleware<InferHub.Coordinator.Community.CommunityConsentMiddleware>();

// After the two auth guards, before anything routes: a standby refuses work but still answers
// health, status and /metrics, so an operator can see what the standby thinks it is.
app.UseMiddleware<ClusterRoleMiddleware>();

// Phase 132: in active-active, a request this member's nodes cannot serve goes to a member whose nodes can. After the role
// check (a member that stopped serving passes nothing on) and the organisation scope (it decides what "can serve" means).
if (clusterEnabled)
{
    app.UseMiddleware<ClusterForwardingMiddleware>();
}

// Status page is read-only; serve it from wwwroot/ and surface /status as an alias.
var defaultFiles = new DefaultFilesOptions();
defaultFiles.DefaultFileNames.Clear();
defaultFiles.DefaultFileNames.Add("status.html");
app.UseDefaultFiles(defaultFiles);
app.UseStaticFiles();

app.MapGet("/status", () => Results.Redirect("/status.html"));
app.MapGet("/console", () => Results.Redirect("/console.html"));

// Intentionally open, and intentionally still 200 on a standby: a standby *is* healthy, it just
// is not leading. A load balancer drains it on the role field (or on the 503 the inference routes
// return); reporting a standby as unhealthy would have an orchestrator restart-loop the very
// instance that is supposed to be waiting quietly.
app.MapGet("/health", (IClusterMembership membership, ILogger<Program> logger) =>
{
    logger.LogInformation("Health check requested");

    return membership.Enabled
        ? Results.Ok(new
        {
            status = "ok",
            version,
            role = membership.IsActive ? ClusterRoleMiddleware.ActiveRole : ClusterRoleMiddleware.StandbyRole,
            instance = membership.InstanceId
        })
        : Results.Ok(new { status = "ok", version });
});

app.MapGet("/api/nodes", (INodeRegistry registry) =>
{
    return Results.Ok(registry.Snapshot(DateTimeOffset.UtcNow));
});

app.MapStatusEndpoint(version);
app.MapMetricsEndpoint(version);
app.MapInferenceEndpoints();
InferHub.Coordinator.Community.CommunityEndpoints.MapCommunityClient(app); // phase 177
app.MapJobEndpoints();
app.MapOpenAiEndpoints();
app.MapMessagesEndpoints();
app.MapResponsesEndpoints();
app.MapGeminiEndpoints();
app.MapBatchEndpoints();
app.MapToolEndpoints();

// Phase 42. Beside /api/tools/{capability} rather than replacing it: an operator who writes their
// own tool needs a call InferHub did not have to know about in advance, and a client with an OpenAI
// SDK needs the route that SDK already calls.
app.MapAudioEndpoints();

// Phase 94. colibri's Brio, on the route its own clients already call; /api/tools/score works too.
app.MapBrioEndpoints();
app.MapLlamaCppEndpoints();

// Phase 46. The same reasoning one modality over: /api/tools/image works and is generic, and a
// client holding an OpenAI SDK calls /v1/images/generations.
app.MapImageEndpoints();

// Phase 47. The async surface, beside the synchronous one rather than instead of it: OpenAI has no
// asynchronous Images API to adopt, so work with no existing shape travels as its own contract
// under /api (D1). /v1/images/generations is unchanged for anyone who never reads this.
app.MapImageJobEndpoints();

// Phase 57. OpenAI's Videos API, which unlike its Images API is asynchronous by construction — so
// this is an adoption rather than an invention (57 D1), over phase 47's job model unchanged.
app.MapVideoEndpoints();

// Phase 59. The one route that dialect refuses and a console cannot be built without (59 D4).
app.MapVideoJobEndpoints();
app.MapAdminEndpoints();
InferHub.Coordinator.ChatGpt.ChatGptEndpoints.MapChatGptEndpoints(app);
app.MapQuotaEndpoints();
app.MapModelAliasEndpoints();

if (vectorStoreEnabled)
{
    app.MapVectorEndpoints(vectorSupportsReplication);
    app.MapIngestionEndpoints();
    app.MapSearchEndpoints();

    // Phase 75. Beside /search rather than instead of it: fan-out to several collections is a caller
    // of the single-collection path, not a second one (75 D1).
    app.MapFederatedRetrievalEndpoints();
}

app.MapNodeRelay();
app.MapRelaySupply();
app.MapAuditEndpoints();
app.MapNodeIdentity();
app.MapSiteEndpoints(); // phase 129
app.MapFleetEndpoints(); // phase 152

// Phase 154.
if (usersEnabled)
{
    InferHub.Coordinator.Users.UserEndpoints.MapUserEndpoints(app);
}

if (mcpEnabled)
{
    InferHub.Coordinator.Mcp.McpEndpoints.MapMcpEndpoints(app);
    if (usersEnabled && app.Services.GetRequiredService<IOptions<InferHub.Coordinator.Mcp.McpOptions>>().Value.OAuth.Enabled)
    {
        InferHub.Coordinator.Mcp.OAuthEndpoints.MapOAuthEndpoints(app);
    }
}
app.MapHub<NodeHub>("/hubs/node");

app.Run();

public partial class Program;

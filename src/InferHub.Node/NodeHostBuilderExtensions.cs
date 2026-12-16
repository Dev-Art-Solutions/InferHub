using InferHub.Node.Backends;
using InferHub.Node.Backends.Colibri;
using InferHub.Node.Backends.Supervision;
using InferHub.Node.Configuration;
using InferHub.Node.LocalApi;
using InferHub.Node.Retrieval;
using InferHub.Node.Tools;
using InferHub.Node.Vector;
using InferHub.Shared.Ingestion;
using InferHub.Shared.Vector;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using OllamaClient;
using OllamaClient.Extensions;

namespace InferHub.Node;

/// <summary>
/// Shared composition root for the node. Both the cross-platform console host
/// (<c>InferHub.Node</c>) and the Windows-service host (<c>InferHub.Node.WindowsService</c>)
/// wire their services through this one extension, so the two can never drift.
/// </summary>
public static class NodeHostBuilderExtensions
{
    public static IHostApplicationBuilder AddInferHubNode(this IHostApplicationBuilder builder)
    {
        // Phase 82, D7. Optional, reload-on-change, and merged in AFTER appsettings.json so it wins —
        // the local admin page (/api/admin/resource-limits) writes here, never into the hand-authored
        // appsettings.json, so a live edit reaches IOptionsMonitor<NodeOptions> with no restart and
        // never fights an operator's own file.
        //
        // Pinned to AppContext.BaseDirectory rather than left relative: the host's content root is
        // the working directory (the project folder under `dotnet run`), while the admin endpoint —
        // and appsettings.json's own published/service deployment — resolve against the assembly's
        // own directory. Left relative, the two would watch different files and a save would never
        // appear to take effect.
        // Phase 112: Node:LocalSettingsFile may move it (the desktop app's own node keeps it in app data).
        var localSettings = NodeLocalSettings.Resolve(builder.Configuration);
        builder.Configuration.AddJsonFile(localSettings, optional: true, reloadOnChange: true);
        builder.Services.AddSingleton(new LocalSettingsFile(localSettings));

        builder.Services
            .AddOptions<CoordinatorOptions>()
            .Bind(builder.Configuration.GetSection(CoordinatorOptions.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<CoordinatorOptions>, CoordinatorOptionsValidator>();

        builder.Services
            .AddOptions<NodeOptions>()
            .Bind(builder.Configuration.GetSection(NodeOptions.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<NodeOptions>, NodeOptionsValidator>();
        builder.Services.AddSingleton<IValidateOptions<NodeOptions>, SealedModeValidator>();
        AddSealing(builder);
        builder.Services.AddSingleton<Community.CommunityAccount>();
        builder.Services.AddSingleton<Community.CommunityReceipts>();

        builder.Services
            .AddOptions<OllamaOptions>()
            .Bind(builder.Configuration.GetSection(OllamaOptions.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<OllamaOptions>, OllamaOptionsValidator>();

        builder.Services
            .AddOptions<OllamaSupervisorOptions>()
            .Bind(builder.Configuration.GetSection(OllamaSupervisorOptions.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<OllamaSupervisorOptions>, OllamaSupervisorOptionsValidator>();

        builder.Services
            .AddOptions<LocalApiOptions>()
            .Bind(builder.Configuration.GetSection(LocalApiOptions.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<LocalApiOptions>, LocalApiOptionsValidator>();

        builder.Services
            .AddOptions<LocalRetrievalOptions>()
            .Bind(builder.Configuration.GetSection(LocalRetrievalOptions.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<LocalRetrievalOptions>>(
            _ => new LocalRetrievalOptionsValidator(builder.Configuration));

        builder.Services
            .AddOptions<ToolOptions>()
            .Bind(builder.Configuration.GetSection(ToolOptions.SectionName))
            .PostConfigure<IOptions<NodeOptions>, IHostEnvironment>((tools, node, environment) =>
            {
                // Phase 121: derived recipes go beside the node's other state unless the owner names a place
                // (blank too: appsettings.json's null may bind as an empty string).
                if (string.IsNullOrWhiteSpace(tools.Image.AddedRecipeDirectory))
                {
                    tools.Image.AddedRecipeDirectory = Path.Combine(
                        node.Value.DataDirectory is { Length: > 0 } data ? data : environment.ContentRootPath, "recipes");
                }
            })
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<ToolOptions>, ToolOptionsValidator>();

        // Phase 104. This node's own cloud pictures, voices and transcripts. Empty by default, and an
        // empty section declares nothing. No loggers on the HttpClient: a body at Trace is a prompt.
        builder.Services
            .AddOptions<CloudMediaOptions>()
            .Bind(builder.Configuration.GetSection(CloudMediaOptions.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<CloudMediaOptions>, CloudMediaOptionsValidator>();
        // 105 D5: redirects off, so a clip's download is followed by hand and the key stays on the vendor's host.
        builder.Services.AddHttpClient(CloudMediaRuntime.HttpClientName).RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        builder.Services.AddSingleton<CloudMediaRuntime>();

        // Phase 46. The same section name and the same class the coordinator binds
        // (InferHub.Shared.Images.ImageEdgeOptions), so a request refused on a hub is refused
        // identically here — the parity is by construction rather than by a suite catching it later.
        builder.Services
            .AddOptions<InferHub.Shared.Images.ImageEdgeOptions>()
            .Bind(builder.Configuration.GetSection(InferHub.Shared.Images.ImageEdgeOptions.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<
            IValidateOptions<InferHub.Shared.Images.ImageEdgeOptions>,
            Configuration.ImageEdgeOptionsValidator>();

        // Phase 56. Durability is the same key, the same class and the same window on both hosts —
        // 41 D8's pattern for the fifth time, and what keeps "does a solo node keep an image longer
        // than a hub does" a question that cannot have two answers.
        builder.Services.AddSingleton<InferHub.Shared.Images.IImageJobArchive>(sp =>
            InferHub.Shared.Images.ImageJobArchives.Create(
                sp.GetRequiredService<IOptions<InferHub.Shared.Images.ImageEdgeOptions>>().Value.Jobs,
                (message, ex) => sp.GetRequiredService<ILoggerFactory>()
                    .CreateLogger("InferHub.Images.Archive")
                    .LogWarning(ex, "{Message}", message)));

        // Phase 95 gave this section a validator: Backend:Engines is refused at startup rather than
        // discovered in front of a user. A single-backend node is success without reading anything.
        builder.Services
            .AddOptions<BackendOptions>()
            .Bind(builder.Configuration.GetSection(BackendOptions.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<BackendOptions>>(
            _ => new BackendOptionsValidator(builder.Configuration));

        // Phase 67, D3. Two sections, one options object, `Upstream:` layered second so it wins a
        // key both of them set — and a *disagreement* between them is a startup failure naming both
        // (UpstreamBackendOptionsValidator), because binder order is not how a prompt's destination
        // gets decided. The legacy bind is what keeps every node written since v2.4 byte-identical.
        builder.Services
            .AddOptions<UpstreamBackendOptions>()
            .Bind(builder.Configuration.GetSection(UpstreamBackendOptions.LegacySectionName))
            .Bind(builder.Configuration.GetSection(UpstreamBackendOptions.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<UpstreamBackendOptions>, UpstreamBackendOptionsValidator>();

        AddColibri(builder);
        AddStrata(builder);

        builder.Services
            .AddOptions<VectorReplicaOptions>()
            .Bind(builder.Configuration.GetSection(VectorReplicaOptions.SectionName));
        builder.Services.AddSingleton<ReplicaStore>();

        var ollamaOptions = builder.Configuration
            .GetSection(OllamaOptions.SectionName)
            .Get<OllamaOptions>() ?? new OllamaOptions();

        builder.Services.AddOllamaClient(cfg =>
        {
            cfg.OllamaEndpoint = ollamaOptions.Endpoint;
        });

        // OllamaClient resolves a *named* HttpClient, so its timeout is ours to set — and it
        // has to be, or inference inherits HttpClient's 100s default and a cold large model
        // gets cancelled long before the coordinator's 300s dispatcher timeout would fire.
        builder.Services.AddHttpClient(nameof(OllamaHttpClient), http =>
        {
            http.Timeout = ollamaOptions.RequestTimeout;
        });
        // The upstream client's timeout and auth are per-request (they come from options, which
        // can reload); the factory is here only to own the pooled handler.
        // Phase 106: every upstream response passes the quota handler, which reads the vendor's limit
        // headers when a backend said whose they are, and does nothing otherwise.
        builder.Services.Configure<InferHub.Shared.Quota.QuotaOptions>(builder.Configuration.GetSection(InferHub.Shared.Quota.QuotaOptions.SectionName));
        builder.Services.AddSingleton(_ => new InferHub.Shared.Quota.QuotaTracker());
        builder.Services.AddHttpClient(UpstreamBackend.HttpClientName)
            .AddHttpMessageHandler(services => new InferHub.Shared.Quota.QuotaObservingHandler(services.GetRequiredService<InferHub.Shared.Quota.QuotaTracker>()));
        // No loggers: an admin key travels in its headers.
        builder.Services.AddHttpClient(Quota.NodeQuotaService.HttpClientName, http => http.Timeout = TimeSpan.FromSeconds(30)).RemoveAllLoggers();
        builder.Services.AddSingleton<Quota.NodeQuotaService>();
        builder.Services.AddHostedService(services => services.GetRequiredService<Quota.NodeQuotaService>());

        builder.Services.AddSingleton<INodeIdentity, FileNodeIdentity>();
        builder.Services.AddSingleton<IInferenceBackend>(services =>
        {
            var own = OwnBackend(services);

            // Phase 136 D4: only on a node whose owner lets it head a group — every other node keeps exactly its backend.
            return services.GetRequiredService<IOptions<NodeOptions>>().Value.Shards is { Enabled: true, AllowHead: true }
                ? new Backends.Shards.ShardGroupBackend(own, services.GetRequiredService<Backends.Shards.ShardGroupHost>())
                : own;
        });

        static IInferenceBackend OwnBackend(IServiceProvider services)
        {
            var options = services.GetRequiredService<IOptions<BackendOptions>>().Value;

            // Phase 67. Four of the five types are one class over one seam (D2) — the dialect is
            // chosen inside it, from the same options, so adding a vendor never adds a branch here.
            // Phase 95. Several engines behind one backend; everything downstream holds one shape.
            if (options.IsMulti)
            {
                return services.GetRequiredService<MultiBackend>();
            }

            return options.Normalized() switch
            {
                // Phase 97. A catalogue owns its processes and routes by model; one Serve:Model does not.
                BackendOptions.Colibri when services.GetService<ColibriCatalog>() is { } catalog => catalog,
                // Phase 99. So does a Strata install: its configs are the catalogue.
                BackendOptions.Strata when services.GetService<Backends.Strata.StrataCatalog>() is { } strata => strata,
                // Phase 85. Only a local Ollama holds this box's VRAM; an upstream is somebody
                // else's GPU and has nothing to release.
                BackendOptions.Ollama when services.GetRequiredService<Resources.GpuArbiter>().Enabled =>
                    new OnDemandBackend(
                        services.GetRequiredService<OllamaBackend>(),
                        services.GetRequiredService<Resources.GpuArbiter>(),
                        services.GetRequiredService<OllamaBackend>().UnloadAsync),
                BackendOptions.Ollama => services.GetRequiredService<OllamaBackend>(),
                // Phase 103. Its own class, beside UpstreamBackend rather than inside it.
                BackendOptions.ChatGpt => services.GetRequiredService<Backends.ChatGpt.ChatGptBackend>(),
                _ when options.IsUpstream() => services.GetRequiredService<UpstreamBackend>(),
                var type => throw new InvalidOperationException($"Unsupported inference backend '{type}'.")
            };
        }

        builder.Services.AddSingleton<OllamaBackend>();
        builder.Services.AddSingleton<UpstreamBackend>();

        // Phase 103. Registered always and inert: nothing reads ChatGpt: or touches its directory
        // unless a chatgpt backend or engine is configured and somebody signs in.
        builder.Services.Configure<Backends.ChatGpt.ChatGptNodeOptions>(
            builder.Configuration.GetSection(Backends.ChatGpt.ChatGptNodeOptions.SectionName));
        builder.Services.AddHttpClient(Backends.ChatGpt.NodeChatGpt.HttpClientName).RemoveAllLoggers();
        builder.Services.AddHttpClient(Backends.ChatGpt.ChatGptBackend.HttpClientName)
            .AddHttpMessageHandler(services => new InferHub.Shared.Quota.QuotaObservingHandler(services.GetRequiredService<InferHub.Shared.Quota.QuotaTracker>()));
        builder.Services.AddSingleton<Backends.ChatGpt.NodeChatGpt>();
        builder.Services.AddSingleton<Backends.ChatGpt.ChatGptBackend>();
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<Resources.GpuArbiter>();
        AddNodeControl(builder);
        builder.Services.AddSingleton<InferenceExecutor>();
        builder.Services.AddSingleton<ModelCommandExecutor>();
        // Phase 43. Always registered, and inert without a profile: its effective state starts as
        // the node's own configuration, so a fleet that defines no profile behaves exactly as v3.10.
        builder.Services.AddSingleton<Profiles.NodeProfileApplier>();
        // Phase 127. Inert without a certificate on disk and without Coordinator:EnrollmentToken.
        builder.Services.AddSingleton<Identity.NodeCredential>();
        builder.Services.AddSingleton<CoordinatorConnection>();
        builder.Services.AddHostedService<Worker>();

        // Always registered, and it logs one line either way (phase 39, D6). A node that cannot
        // see a GPU is a supported deployment; a node that cannot *tell you* is the bug.
        builder.Services.AddHostedService<GpuReport>();

        // Before the engines' host, so the store's directories exist before a llama.cpp router checks its own.
        AddHuggingFace(builder);
        AddStrataInstaller(builder);
        AddFit(builder);

        // Phase 134: the slice offered to groups. Registered always (the probe and the connection ask it); launches
        // nothing and reports nothing unless Node:Shards:Enabled.
        // Phase 135: the tunnel first, so the worker reports its state with it; it listens only with an offer and a certificate.
        builder.Services.AddSingleton<Backends.Shards.ShardTunnel>();
        builder.Services.AddHostedService(services => services.GetRequiredService<Backends.Shards.ShardTunnel>());
        builder.Services.AddSingleton<Backends.Shards.ShardWorker>();
        builder.Services.AddHostedService(services => services.GetRequiredService<Backends.Shards.ShardWorker>());
        // Phase 136: the groups this node heads — inert unless Node:Shards:AllowHead.
        builder.Services.AddSingleton<Backends.Shards.ShardGroupHost>();
        builder.Services.AddHostedService(services => services.GetRequiredService<Backends.Shards.ShardGroupHost>());
        // Phase 143: a member fills its worker's cache from its own copy of a group's file — inert without the worker's cache.
        builder.Services.AddSingleton<Backends.Shards.ShardSeeder>();
        builder.Services.AddHostedService(services => services.GetRequiredService<Backends.Shards.ShardSeeder>());
        AddUpdates(builder);
        AddEngines(builder);
        AddOllamaSupervision(builder, ollamaOptions);
        AddToolRuntime(builder);
        AddRetrieval(builder);
        AddResourceGovernance(builder);
        AddLocalApi(builder);

        return builder;
    }

    /// <summary>
    /// Phase 82. Registered either way, the same <c>NoBackendSupervisor</c> shape phase 36 uses: a
    /// node with no <c>Node:ResourceLimits</c> cap gets <see cref="Resources.NoResourceGovernor"/>,
    /// which is never throttled and costs nothing — <c>CoordinatorConnection</c> and the local API
    /// hold one shape rather than a nullable service.
    /// </summary>
    private static void AddResourceGovernance(IHostApplicationBuilder builder)
    {
        // Phase 102. Always registered: a coordinator may limit a runtime the box did not, so the
        // limiter has to be holding every launched process from the first one. Installed for the
        // launch sites when it is built — before any hosted service starts an engine.
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(sp =>
        {
            var limiter = ActivatorUtilities.CreateInstance<Resources.Limits.EngineLimiter>(sp);
            Resources.Limits.EngineLimiter.Install(limiter);

            // Phase 111: the runtimes that size themselves from what they see are told their limits too.
            Resources.Limits.EngineLimiter.RegisterTeller(InferHub.Shared.Contracts.EngineLimitGroups.Colibri, new Backends.Colibri.ColibriLimitTeller());
            Resources.Limits.EngineLimiter.RegisterTeller(InferHub.Shared.Contracts.EngineLimitGroups.Strata, new Backends.Strata.StrataLimitTeller(new Resources.Limits.NvmlGpuCards()));
            return limiter;
        });
        builder.Services.AddSingleton<Resources.Limits.IEngineLimiter>(sp => sp.GetRequiredService<Resources.Limits.EngineLimiter>());
        builder.Services.AddHostedService(sp => sp.GetRequiredService<Resources.Limits.EngineLimiter>());

        var resourceLimits = (builder.Configuration
            .GetSection(NodeOptions.SectionName)
            .Get<NodeOptions>() ?? new NodeOptions()).ResourceLimits;

        // The hard cap (D6) is independent of the soft one, so the gate covers both: a deployment
        // that sets only HardCpuCapPercent still needs the monitor's StartAsync to configure it.
        if (!resourceLimits.IsConfigured && resourceLimits.HardCpuCapPercent is null)
        {
            builder.Services.AddSingleton<Resources.IResourceGovernor>(Resources.NoResourceGovernor.Instance);
            return;
        }

        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<Resources.ResourceMonitor>();
        builder.Services.AddSingleton<Resources.IResourceGovernor>(sp => sp.GetRequiredService<Resources.ResourceMonitor>());
        builder.Services.AddHostedService(sp => sp.GetRequiredService<Resources.ResourceMonitor>());
    }

    /// <summary>
    /// Phase 44. The retrieval stack, registered on every node and constructing nothing until a
    /// corpus is actually started.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the shape phase 38 could not have: back then the only way to have a corpus was to boot
    /// with one, so DI built it. From v3.12 a coordinator can assign a corpus to a <em>running</em>
    /// node, so the store lives behind <see cref="RetrievalHost"/> and DI holds only the seams around
    /// it — which cost nothing on a node that never gets one.
    /// </para>
    /// <para>
    /// The three absences of phase-38 D5/D6 are unchanged and each is still a decision: no
    /// <c>IPdfTextExtractor</c> (rule 5 scopes <c>PdfPig</c> to the coordinator by name, so a PDF is a
    /// 415), no replication or healing (a node-owned corpus is never a replication target — phase-44
    /// D1), and no <c>postgres</c> (D2, refused by name).
    /// </para>
    /// </remarks>
    private static void AddRetrieval(IHostApplicationBuilder builder)
    {
        // Nothing to route a vector query to: node replicas are a fleet feature, and a node-owned
        // corpus has no replicas by construction.
        builder.Services.AddSingleton<IVectorQueryRouter, NullVectorQueryRouter>();
        builder.Services.AddSingleton<IEmbeddingDispatcher, LocalEmbeddingDispatcher>();

        // Mirrors the hub's selection in VectorStoreServiceCollectionExtensions (phase 80): the
        // same LocalApi:Retrieval:Retrieval:Rerank key picks the same reranker, so a node's config
        // means the same thing whichever host it is wired into.
        var rerankMode = builder.Configuration[$"{LocalRetrievalOptions.SectionName}:Retrieval:Rerank"] ?? "none";
        if (string.Equals(rerankMode, "cross-encoder", StringComparison.OrdinalIgnoreCase))
        {
            builder.Services.AddSingleton<IReranker, LocalCrossEncoderReranker>();
        }
        else
        {
            builder.Services.AddSingleton<IReranker, LocalReranker>();
        }

        // No /metrics on a node (phase-37 D5), so the pipelines' counters go nowhere. The numbers an
        // operator can act on are reported to the hub (D6) and read off /api/status.
        builder.Services.AddSingleton<IRetrievalMetrics>(NullRetrievalMetrics.Instance);

        // No IPdfTextExtractor argument: the seam refuses PDF when none is registered (phase-38 D5).
        builder.Services.AddSingleton(_ => new TextExtractor());

        builder.Services.AddSingleton<RetrievalHost>();
        builder.Services.AddSingleton<IHostedService>(services => services.GetRequiredService<RetrievalHost>());
    }

    /// <summary>
    /// Phase 41. The node's second kind of engine: supervised subprocess workers.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Off by default, and the seam is registered either way</b> — <c>NoToolRuntime</c> when
    /// <c>Tools:Enabled</c> is false, so nothing downstream branches on the feature existing
    /// (phase-36 D8's <c>IBackendSupervisor</c> shape). A node that changes no config on upgrading
    /// to v3.9 registers that stand-in, spawns no process, reads no manifest directory and declares
    /// no tool capability.
    /// </para>
    /// <para>
    /// <c>Tools:Allowed</c> is applied inside the runtime rather than here, on purpose: a manifest
    /// that is present but not allowed has to be <em>loaded and logged</em> so "I put the file there
    /// and nothing happened" is answerable, and a composition root that filtered it out would have
    /// nothing to report.
    /// </para>
    /// </remarks>
    private static void AddToolRuntime(IHostApplicationBuilder builder)
    {
        var tools = builder.Configuration
            .GetSection(ToolOptions.SectionName)
            .Get<ToolOptions>() ?? new ToolOptions();

        // Registered either way, so CoordinatorConnection and LocalApi hold one shape rather than a
        // nullable. Over NoToolRuntime it answers every job with "this node does not provide it".
        builder.Services.AddSingleton<ToolExecutor>();

        // Phase 47. The solo job surface, registered either way for the same reason: the routes are
        // mapped unconditionally and answer a 503 naming the capability when nothing serves images,
        // rather than a 404 that reads as "wrong URL" on a node that could serve them if configured.
        builder.Services.AddSingleton<LocalApi.LocalImageJobRunner>();
        builder.Services.AddHostedService<LocalApi.LocalImageJobSweeper>();

        if (!tools.Enabled)
        {
            builder.Services.TryAddSingleton<IToolRuntime, NoToolRuntime>();
            return;
        }

        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<ProcessToolRuntime>();
        builder.Services.AddSingleton<IToolRuntime>(services => services.GetRequiredService<ProcessToolRuntime>());
        builder.Services.AddSingleton<IHostedService>(services => services.GetRequiredService<ProcessToolRuntime>());
    }

    /// <summary>
    /// Phase 37. Registers only what solo mode needs, and only when it is on — a node with the
    /// feature off must be the v3.4 worker exactly: no Kestrel, no listening socket, no middleware.
    /// The host <em>shape</em> is chosen by <see cref="NodeHostFactory"/>; this is the services half.
    /// </summary>
    /// <summary>
    /// Phase 112/113: what the node is doing, its log, its sharing state and its restart — always registered, because
    /// the mesh connection reports sharing whether or not a local API serves the control routes (they map only there).
    /// </summary>
    private static void AddNodeControl(IHostApplicationBuilder builder)
    {
        builder.Services
            .AddOptions<Control.ControlOptions>()
            .Bind(builder.Configuration.GetSection(Control.ControlOptions.SectionName));

        builder.Services.AddSingleton(services => new Control.NodeActivity(services.GetService<TimeProvider>()));
        builder.Services.AddSingleton(services => new Control.NodeJobBoard(services.GetService<TimeProvider>()));
        var lines = builder.Configuration.GetValue<int?>($"{Control.ControlOptions.SectionName}:LogLines") ?? 2000;
        var ring = new Control.NodeLogRing(lines);
        builder.Services.AddSingleton(ring);
        builder.Logging.AddProvider(new Control.NodeLogRingProvider(ring));

        // 116 D4: the day's network allowance is kept beside the control token, so a restart does not reset it.
        builder.Services.AddSingleton(services => new Control.NodeSharing(
            services.GetRequiredService<IOptionsMonitor<NodeOptions>>(),
            services.GetRequiredService<Control.NodeActivity>(),
            services.GetRequiredService<ILogger<Control.NodeSharing>>(),
            services.GetService<TimeProvider>(),
            Path.Combine(
                services.GetRequiredService<IOptions<NodeOptions>>().Value.DataDirectory is { Length: > 0 } data ? data : services.GetRequiredService<IHostEnvironment>().ContentRootPath,
                Control.NodeSharing.UsageFileName)));
        builder.Services.AddHostedService(services => services.GetRequiredService<Control.NodeSharing>());

        // 118 D4: the context chosen for an Ollama model at install, beside the control token too.
        builder.Services.AddSingleton(services => new Fit.ModelContexts(Path.Combine(
            services.GetRequiredService<IOptions<NodeOptions>>().Value.DataDirectory is { Length: > 0 } data ? data : services.GetRequiredService<IHostEnvironment>().ContentRootPath,
            Fit.ModelContexts.FileName)));
        builder.Services.TryAddSingleton<Control.INodeRestarter, Control.NodeRestarter>();
        builder.Services.AddSingleton<Control.ControlToken>();
    }

    private static void AddLocalApi(IHostApplicationBuilder builder)
    {
        var localApi = builder.Configuration
            .GetSection(LocalApiOptions.SectionName)
            .Get<LocalApiOptions>() ?? new LocalApiOptions();

        if (!localApi.Enabled)
        {
            return;
        }

        // Phase 159: text jobs on a solo node — the hub's Jobs: section, its validator's check, its archive, its book.
        builder.Services.AddOptions<InferHub.Shared.Jobs.JobsOptions>()
            .Bind(builder.Configuration.GetSection(InferHub.Shared.Jobs.JobsOptions.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<InferHub.Shared.Jobs.JobsOptions>, LocalApi.LocalJobsOptionsValidator>();
        builder.Services.AddSingleton<InferHub.Shared.Jobs.ITextJobArchive>(sp =>
            InferHub.Shared.Jobs.TextJobArchives.Create(
                sp.GetRequiredService<IOptions<InferHub.Shared.Jobs.JobsOptions>>().Value,
                (message, ex) => sp.GetRequiredService<ILoggerFactory>()
                    .CreateLogger("InferHub.Jobs.Archive")
                    .LogWarning(ex, "{Message}", message)));
        // Phase 171: the hub's Models:Aliases, for this node's own API.
        builder.Services.AddOptions<InferHub.Shared.Models.ModelAliasOptions>()
            .Bind(builder.Configuration.GetSection(InferHub.Shared.Models.ModelAliasOptions.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<InferHub.Shared.Models.ModelAliasOptions>, LocalApi.LocalModelAliasOptionsValidator>();
        builder.Services.AddSingleton<LocalApi.LocalModelNames>();

        builder.Services.AddSingleton<LocalApi.LocalTextJobRunner>();
        builder.Services.AddHostedService<LocalApi.LocalTextJobSweeper>();

        // Phase 173: batches on a solo node — the hub's Batches: section, its check (no postgres here), its archive, its book.
        builder.Services.AddOptions<InferHub.Shared.Batches.BatchesOptions>()
            .Bind(builder.Configuration.GetSection(InferHub.Shared.Batches.BatchesOptions.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<InferHub.Shared.Batches.BatchesOptions>, LocalApi.LocalBatchesOptionsValidator>();
        builder.Services.AddSingleton<InferHub.Shared.Batches.IBatchArchive>(sp =>
        {
            var batches = sp.GetRequiredService<IOptions<InferHub.Shared.Batches.BatchesOptions>>().Value;

            return InferHub.Shared.Batches.BatchPersistence.Normalise(batches.Persistence) == InferHub.Shared.Batches.BatchPersistence.File
                ? new InferHub.Shared.Batches.FileBatchArchive(batches.DataDirectory, (message, ex) => sp.GetRequiredService<ILoggerFactory>()
                    .CreateLogger("InferHub.Batches.Archive")
                    .LogWarning(ex, "{Message}", message))
                : InferHub.Shared.Batches.NoBatchArchive.Instance;
        });
        builder.Services.AddSingleton<LocalApi.LocalBatchRunner>();
        builder.Services.AddHostedService<LocalApi.LocalBatchSweeper>();

        var node = builder.Configuration
            .GetSection(NodeOptions.SectionName)
            .Get<NodeOptions>() ?? new NodeOptions();

        // Unbounded means no gate object at all rather than a gate nobody can exhaust: a semaphore
        // with an infinite count is still a lock every request takes (phase-37 D9). A colibri node
        // always has a number — its KV slots (93 D3) — so it always has the gate.
        if (node.MaxConcurrency is not null || IsColibri(builder.Configuration))
        {
            builder.Services.AddSingleton<LocalConcurrencyGate>();
        }

        // Phase 82, D4. Same "absent means no gate object at all" rule, one config key over.
        if (node.ResourceLimits.IsConfigured)
        {
            builder.Services.AddSingleton<ResourceAdmissionGate>();
        }
    }


    /// <summary>
    /// Phase 36. The supervisor is registered only when all three of these hold, and each
    /// rejection is a deliberate one:
    /// <list type="bullet">
    /// <item><c>Ollama:Supervisor:Enabled</c> — restarting a process is a side effect an operator
    /// opts into, not one they discover.</item>
    /// <item><c>Backend:Type=ollama</c> — a vLLM, a hosted server or a cloud vendor is not ours to
    /// restart, and since phase 67 there are four of those.</item>
    /// <item><c>Ollama:Endpoint</c> is loopback — a shared Ollama serving four nodes, bounced
    /// because <em>one</em> node's link hiccuped past the probe timeout, is a four-node outage
    /// caused by the node with the worst network. A process may only be restarted by something on
    /// the same machine that can see it actually wedged. (Amended in phase 39: the bundled image
    /// runs Ollama <em>inside</em> the container on <c>127.0.0.1</c>, which satisfies this gate
    /// naturally — that address is inside the network namespace, so it cannot be anyone else's
    /// server. Before phase 39 the container case was covered for free by having no local Ollama
    /// to reach at all.)</item>
    /// </list>
    /// </summary>
    private static void AddOllamaSupervision(IHostApplicationBuilder builder, OllamaOptions ollamaOptions)
    {
        var supervisorOptions = builder.Configuration
            .GetSection(OllamaSupervisorOptions.SectionName)
            .Get<OllamaSupervisorOptions>() ?? new OllamaSupervisorOptions();

        var backendOptions = builder.Configuration
            .GetSection(BackendOptions.SectionName)
            .Get<BackendOptions>() ?? new BackendOptions();
        var backendType = backendOptions.Normalized();

        // Phase 95 D6. A node running several engines declares no single backend health: phase 69
        // routes a whole node on that verdict, and one engine down must not unroute the others. Each
        // engine's state rides its own report instead, and a dead one withdraws only its models.
        if (backendOptions.IsMulti)
        {
            NoSupervision(builder);
            return;
        }

        // Phase 69 D4 splits this in two. Restarting keeps every gate phase 36 gave it — consent,
        // an Ollama backend, and loopback. Watching needs only an Ollama backend: probing a remote
        // one is a cheap GET to a server this node already sends inference to, while a vendor-typed
        // upstream has no free liveness endpoint we may assume and would be a billed request.
        var isOllama = backendType == BackendOptions.Ollama;

        // Phase 93 D4: colibri watches its own /health and restarts nothing; AddColibri owns it.
        if (backendType == BackendOptions.Colibri)
        {
            return;
        }

        var reason = !isOllama
            ? $"{BackendOptions.SectionName}:{nameof(BackendOptions.Type)} is '{backendType}', and an OpenAI-compatible upstream is somebody else's server to restart"
            : !IsLoopback(ollamaOptions.Endpoint)
                ? $"{OllamaOptions.SectionName}:{nameof(OllamaOptions.Endpoint)} '{ollamaOptions.Endpoint}' is not loopback, and a remote or shared Ollama is not this node's to restart"
                : null;

        var mayRestart = supervisorOptions.Enabled && reason is null;
        var watches = isOllama && supervisorOptions.Watch;

        if (supervisorOptions.Enabled && reason is not null)
        {
            builder.Services.AddSingleton<IHostedService>(services =>
                new OllamaSupervisorDisabledNotice(
                    reason,
                    watches,
                    services.GetRequiredService<ILogger<OllamaSupervisorDisabledNotice>>()));
        }

        if (!mayRestart && !watches)
        {
            NoSupervision(builder);
            return;
        }

        builder.Services.AddSingleton(new BackendSupervisionMode(mayRestart));
        builder.Services.TryAddSingleton(TimeProvider.System);

        // The probe's own client. It is NOT redundant with the inference client: that one waits
        // five minutes for a cold 70B load, and probing over it would mean a wedged Ollama takes
        // a quarter of an hour to cross a three-probe threshold.
        builder.Services.AddHttpClient(OllamaProbe.HttpClientName, http =>
        {
            http.BaseAddress = new Uri(ollamaOptions.Endpoint);
            http.Timeout = supervisorOptions.ProbeTimeout;
        })
        .ConfigurePrimaryHttpMessageHandler(() => OllamaProbe.CreateHandler(supervisorOptions.ProbeTimeout));

        builder.Services.AddHttpClient(OllamaInstaller.HttpClientName, http =>
        {
            http.Timeout = TimeSpan.FromMinutes(10);
        });

        builder.Services.AddSingleton<IOllamaProbe, OllamaProbe>();
        builder.Services.AddSingleton<IOllamaProcessControl, OllamaProcessControl>();
        builder.Services.AddSingleton<IOllamaInstaller, OllamaInstaller>();
        builder.Services.AddSingleton<OllamaSupervisor>();
        builder.Services.AddSingleton<IBackendSupervisor>(services => services.GetRequiredService<OllamaSupervisor>());
        builder.Services.AddSingleton<IHostedService>(services => services.GetRequiredService<OllamaSupervisor>());
    }

    /// <summary>
    /// Phase 93. Everything a <c>Backend:Type=colibri</c> node adds, and nothing on any other type
    /// beyond binding an options section nobody reads.
    /// </summary>
    private static void AddColibri(IHostApplicationBuilder builder)
    {
        builder.Services
            .AddOptions<ColibriOptions>()
            .Bind(builder.Configuration.GetSection(ColibriOptions.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<ColibriOptions>, ColibriOptionsValidator>();

        // D2. The pooled upstream client plus the handler that pins a conversation to its slot.
        builder.Services
            .AddHttpClient(UpstreamBackend.ColibriHttpClientName)
            .AddHttpMessageHandler(services =>
                new ColibriRequestHandler(services.GetRequiredService<IOptions<ColibriOptions>>().Value.KvSlots));

        var colibri = builder.Configuration
            .GetSection(ColibriOptions.SectionName)
            .Get<ColibriOptions>() ?? new ColibriOptions();

        var backend = builder.Configuration
            .GetSection(BackendOptions.SectionName)
            .Get<BackendOptions>() ?? new BackendOptions();

        var colibriEngine = backend.IsMulti
            ? backend.Engines.Values.FirstOrDefault(e => e.NormalizedType() == BackendOptions.Colibri)
            : null;

        // Phase 97. A catalogue, as the single backend or as a Backend:Engines colibri engine: the same
        // instance either way, so the profile applier and the connection reach it through one seam.
        var catalog = colibri.Serve.IsCatalog && (IsColibri(builder.Configuration) || colibriEngine is not null);

        if (catalog)
        {
            var upstreamTimeout = builder.Configuration
                .GetSection(UpstreamBackendOptions.SectionName)
                .Get<UpstreamBackendOptions>()?.TimeoutSeconds ?? new UpstreamBackendOptions().TimeoutSeconds;

            builder.Services.AddHttpClient(ColibriCatalogComposition.ProbeClientName, http => http.Timeout = colibri.ProbeTimeout)
                .ConfigurePrimaryHttpMessageHandler(() => OllamaProbe.CreateHandler(colibri.ProbeTimeout))
                .RemoveAllLoggers();
            builder.Services.TryAddSingleton(TimeProvider.System);
            builder.Services.AddSingleton(services =>
                ColibriCatalogComposition.Create(services, colibriEngine?.TimeoutSeconds ?? upstreamTimeout));
            builder.Services.AddSingleton<IColibriControl>(services => services.GetRequiredService<ColibriCatalog>());
        }

        if (!IsColibri(builder.Configuration))
        {
            return;
        }

        if (catalog)
        {
            builder.Services.AddHostedService(services => new Backends.Catalog.ModelCatalogHost(
                services.GetRequiredService<ColibriCatalog>(),
                services.GetRequiredService<IOptions<CoordinatorOptions>>(),
                services.GetRequiredService<ILogger<Backends.Catalog.ModelCatalogHost>>()));
            builder.Services.AddSingleton<IClosedSetScorer>(services => services.GetRequiredService<ColibriCatalog>());
            builder.Services.PostConfigure<NodeOptions>(options => options.MaxConcurrency ??= colibri.KvSlots);

            // Each model is its own process and its own readiness wait; one node-wide health verdict
            // (69) would unroute every model because the one nobody asked for is not running.
            NoSupervision(builder);
            return;
        }

        // D5. A launched engine is where prompts go; the validator has already refused a BaseUrl
        // written beside it, so this only ever fills a blank.
        if (colibri.Serve.IsEnabled)
        {
            builder.Services.PostConfigure<UpstreamBackendOptions>(options =>
            {
                if (string.IsNullOrWhiteSpace(options.BaseUrl))
                {
                    options.BaseUrl = colibri.LaunchedBaseUrl();
                }
            });

            builder.Services.TryAddSingleton(TimeProvider.System);
            builder.Services.AddHostedService<ColibriServe>();
        }

        // Phase 94 D1. Brio: a `score` job goes to the engine's /v1/brio. Registered here and
        // nowhere else, so every other node has no scorer rather than one that refuses.
        builder.Services.AddSingleton<IClosedSetScorer>(services => services.GetRequiredService<UpstreamBackend>());

        // D3. The engine admits one generation per KV slot and 429s past its own queue; the hub's
        // queue only needs the number. Node:MaxConcurrency wins whenever it is written.
        builder.Services.PostConfigure<NodeOptions>(options =>
        {
            options.MaxConcurrency ??= colibri.KvSlots;
        });

        if (!colibri.Watch)
        {
            NoSupervision(builder);
            return;
        }

        // The probe's own short-deadline client over the handler that tells unreachable from
        // wedged — 36's reason for a second client, and 69's classification, reused.
        // RemoveAllLoggers: the factory's own handlers log every probe at Information, and every
        // refused connect with a stack trace — four lines every fifteen seconds while an engine
        // loads. The watcher logs transitions, which is what an operator reads.
        builder.Services.AddHttpClient(ColibriWatcher.HttpClientName, http => http.Timeout = colibri.ProbeTimeout)
            .ConfigurePrimaryHttpMessageHandler(() => OllamaProbe.CreateHandler(colibri.ProbeTimeout))
            .RemoveAllLoggers();

        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<ColibriWatcher>();
        builder.Services.AddSingleton<IBackendSupervisor>(services => services.GetRequiredService<ColibriWatcher>());
        builder.Services.AddSingleton<IHostedService>(services => services.GetRequiredService<ColibriWatcher>());
    }

    /// <summary>
    /// Phase 99. <c>Strata:</c> — a Strata install served as a catalogue, as the single backend or as a
    /// <c>Backend:Engines</c> strata engine (the same instance either way, 97's reason). Without
    /// <c>Strata:Root</c> a <c>strata</c> backend is a plain upstream and nothing here is registered.
    /// </summary>
    private static void AddStrata(IHostApplicationBuilder builder)
    {
        builder.Services
            .AddOptions<Backends.Strata.StrataOptions>()
            .Bind(builder.Configuration.GetSection(Backends.Strata.StrataOptions.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<Backends.Strata.StrataOptions>, Backends.Strata.StrataOptionsValidator>();

        if (!Backends.Strata.StrataComposition.HasCatalog(builder.Configuration, out var engine))
        {
            return;
        }

        var strata = builder.Configuration
            .GetSection(Backends.Strata.StrataOptions.SectionName)
            .Get<Backends.Strata.StrataOptions>() ?? new Backends.Strata.StrataOptions();

        var upstreamTimeout = builder.Configuration
            .GetSection(UpstreamBackendOptions.SectionName)
            .Get<UpstreamBackendOptions>()?.TimeoutSeconds ?? new UpstreamBackendOptions().TimeoutSeconds;

        builder.Services.AddHttpClient(Backends.Strata.StrataComposition.ProbeClientName, http => http.Timeout = strata.ProbeTimeout)
            .ConfigurePrimaryHttpMessageHandler(() => OllamaProbe.CreateHandler(strata.ProbeTimeout))
            .RemoveAllLoggers();
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(services =>
            Backends.Strata.StrataComposition.Create(services, engine?.TimeoutSeconds ?? upstreamTimeout));
        builder.Services.AddSingleton<Backends.Strata.IStrataControl>(services => services.GetRequiredService<Backends.Strata.StrataCatalog>());

        if (engine is null)
        {
            builder.Services.AddHostedService(services => new Backends.Catalog.ModelCatalogHost(
                services.GetRequiredService<Backends.Strata.StrataCatalog>(),
                services.GetRequiredService<IOptions<CoordinatorOptions>>(),
                services.GetRequiredService<ILogger<Backends.Catalog.ModelCatalogHost>>()));

            // 97's reason: an unloaded model is not a down engine, so no node-wide health verdict.
            NoSupervision(builder);
        }
    }

    /// <summary>
    /// Phase 95. <c>Backend:Engines</c>: the composite backend, its start/stop seam and its host.
    /// Nothing at all on a single-backend node.
    /// </summary>
    private static void AddEngines(IHostApplicationBuilder builder)
    {
        var backend = builder.Configuration
            .GetSection(BackendOptions.SectionName)
            .Get<BackendOptions>() ?? new BackendOptions();

        if (!backend.IsMulti)
        {
            return;
        }

        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(MultiBackendComposition.Create);
        builder.Services.AddSingleton<IEngineControl>(services => services.GetRequiredService<MultiBackend>());
        builder.Services.AddHostedService<MultiBackendHost>();

        // Brio (94 D1) is colibri's route, so a node only has a scorer when one of its engines is colibri.
        if (backend.Engines.Values.Any(e => e.NormalizedType() == BackendOptions.Colibri))
        {
            builder.Services.AddSingleton<IClosedSetScorer>(services => services.GetRequiredService<MultiBackend>());
        }

        // 96 D4/D5: llama.cpp's native routes and its reranker, answered by the engine that holds the model.
        if (backend.Engines.Values.Any(e => e.NormalizedType() == BackendOptions.LlamaCpp))
        {
            builder.Services.AddSingleton<IBackendToolJobs>(services => services.GetRequiredService<MultiBackend>());
        }
    }

    /// <summary>
    /// Phase 122. <c>Node:Sealed</c>: the boot check is the validator above; this is the rest — every factory client
    /// passes <see cref="SealedEgressHandler"/>, and the Ollama and Python children this node starts inherit the
    /// switches that keep them home (122 D4, D5).
    /// </summary>
    private static void AddSealing(IHostApplicationBuilder builder)
    {
        if (!SealedMode.IsOn(builder.Configuration))
        {
            return;
        }

        builder.Services.AddSingleton(new SealedEgress(builder.Configuration));

        // Phase 128: and a check below InferHub's own code that the operating system lets nothing else out either.
        builder.Services.AddSingleton<EgressCheck>();
        builder.Services.AddHostedService(services => services.GetRequiredService<EgressCheck>());
        builder.Services.AddSingleton<Backends.SealedOllama>();
        builder.Services.AddHttpClient(Backends.SealedOllama.RegistryClientName, http => http.Timeout = Timeout.InfiniteTimeSpan).RemoveAllLoggers();

        // Phase 163: tool workers' weights through the relay, when Tools:AllowModelDownload says they may fetch at all.
        builder.Services.AddSingleton<Tools.SealedHuggingFace>();
        builder.Services
            .AddHttpClient(Tools.SealedHuggingFace.ClientName, http => http.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
            .RemoveAllLoggers();
        builder.Services.ConfigureHttpClientDefaults(http =>
            http.AddHttpMessageHandler(services => new SealedEgressHandler(services.GetRequiredService<SealedEgress>(), services.GetService<Identity.NodeCredential>())));

        // Inherited by `ollama serve` when the supervisor or the image starts it, and by every tool worker: Ollama's
        // cloud models and web search off, and Hugging Face's libraries reading only what is on disk.
        Environment.SetEnvironmentVariable("OLLAMA_NO_CLOUD", "1");
        Environment.SetEnvironmentVariable("HF_HUB_OFFLINE", "1");
        Environment.SetEnvironmentVariable("TRANSFORMERS_OFFLINE", "1");
    }

    /// <summary>A sealed node asks the relay for what it would have fetched; a mirror on its own network it asks itself.</summary>
    internal static Uri RelayedOr(IServiceProvider services, string configured, string upstream)
    {
        var direct = new Uri(configured.TrimEnd('/') + "/");

        return services.GetService<SealedEgress>() is { } egress && !SealedMode.IsLocalHost(direct.Host)
            ? egress.RelayBase(upstream) ?? direct
            : direct;
    }

    /// <summary>
    /// Phase 101. <c>Update:</c> — always registered, so every node reports its version; it looks for releases
    /// only with <c>Update:Check</c>. The applier is the host's: the Windows service registers one before
    /// calling <see cref="AddInferHubNode"/>, every other host gets the one that says why not (D5).
    /// </summary>
    private static void AddUpdates(IHostApplicationBuilder builder)
    {
        builder.Services
            .AddOptions<Update.UpdateOptions>()
            .Bind(builder.Configuration.GetSection(Update.UpdateOptions.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<Update.UpdateOptions>>(services =>
            new Update.UpdateOptionsValidator(services.GetService<SealedEgress>() is { CanRelay: true }));
        builder.Services.TryAddSingleton<Update.IUpdateApplier, Update.NoUpdateApplier>();

        // A setup is ~70 MB: no overall timeout on the download client, a short one on the feed's.
        builder.Services.AddHttpClient(Update.GitHubReleaseFeed.HttpClientName, http => http.Timeout = TimeSpan.FromSeconds(30));
        builder.Services.AddHttpClient(Update.GitHubReleaseFeed.HttpClientName + ".Download", http => http.Timeout = Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers();

        builder.Services.TryAddSingleton<Update.IReleaseFeed>(services =>
        {
            var http = services.GetRequiredService<IHttpClientFactory>().CreateClient(Update.GitHubReleaseFeed.HttpClientName);
            var options = services.GetRequiredService<IOptions<Update.UpdateOptions>>().Value;

            // Phase 151: the hub's supplied releases, through the relay of whichever hub this node is connected to.
            // The sealed handler on the client adds the secret and the certificate's proof, as for a model.
            if (options.FromCoordinator)
            {
                var egress = services.GetService<SealedEgress>();
                return new Update.GitHubReleaseFeed(http, () =>
                {
                    var relay = egress?.RelayBase(InferHub.Shared.Contracts.NodeRelay.Releases)
                        ?? throw new Update.UpdateException("Update:Source=coordinator needs a sealed node with a coordinator to ask");
                    return new Uri(relay.AbsoluteUri.TrimEnd('/'));
                });
            }

            return new Update.GitHubReleaseFeed(http, new Uri(options.Source));
        });
        builder.Services.AddSingleton(services => new Update.UpdateDownloader(
            services.GetRequiredService<IHttpClientFactory>().CreateClient(Update.GitHubReleaseFeed.HttpClientName + ".Download")));

        builder.Services.AddSingleton(services =>
        {
            var node = services.GetRequiredService<IOptions<NodeOptions>>().Value;
            var dataDirectory = string.IsNullOrWhiteSpace(node.DataDirectory)
                ? services.GetRequiredService<IHostEnvironment>().ContentRootPath
                : node.DataDirectory;

            // Resolved per call, not here: the connection takes the manager, so taking the connection back
            // at construction would be a cycle. Both counts, because a solo node's clients are jobs too.
            int InFlight() =>
                services.GetRequiredService<CoordinatorConnection>().InFlight
                + (services.GetService<LocalConcurrencyGate>()?.InFlight ?? 0);

            return new Update.UpdateManager(
                services.GetRequiredService<IOptions<Update.UpdateOptions>>(),
                services.GetRequiredService<Update.IReleaseFeed>(),
                services.GetRequiredService<Update.UpdateDownloader>(),
                services.GetRequiredService<Update.IUpdateApplier>(),
                dataDirectory,
                InFlight,
                services.GetRequiredService<TimeProvider>(),
                services.GetRequiredService<ILogger<Update.UpdateManager>>());
        });
        builder.Services.AddHostedService(services => services.GetRequiredService<Update.UpdateManager>());
    }

    /// <summary>
    /// Phase 98. <c>HuggingFace:</c> — the node downloads what the hub links to. The options and the
    /// validator are bound on every node (an engine named <c>huggingface</c> is refused either way);
    /// the store exists only when <c>Enabled</c>.
    /// </summary>
    private static void AddHuggingFace(IHostApplicationBuilder builder)
    {
        builder.Services
            .AddOptions<Backends.HuggingFace.HuggingFaceOptions>()
            .Bind(builder.Configuration.GetSection(Backends.HuggingFace.HuggingFaceOptions.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<Backends.HuggingFace.HuggingFaceOptions>, Backends.HuggingFace.HuggingFaceOptionsValidator>();

        var options = builder.Configuration
            .GetSection(Backends.HuggingFace.HuggingFaceOptions.SectionName)
            .Get<Backends.HuggingFace.HuggingFaceOptions>() ?? new Backends.HuggingFace.HuggingFaceOptions();

        if (!options.Enabled)
        {
            return;
        }

        // No overall timeout: a 40 GB file is one request. The API calls carry their own deadline.
        // RemoveAllLoggers: found live — the factory logged every request, and a resolve redirects to a
        // CDN URL carrying a signature. The store logs what it downloaded, which is what an operator reads.
        builder.Services.AddHttpClient(Backends.HuggingFace.HuggingFaceStore.HttpClientName, http => http.Timeout = Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers();

        // Resolved by a hosted service at startup, so the target directories exist before an engine
        // checks for them (the store creates them) — not at the first command.
        builder.Services.AddHostedService(services => new Backends.HuggingFace.HuggingFaceStartup(
            services.GetRequiredService<Backends.HuggingFace.HuggingFaceStore>()));

        builder.Services.AddSingleton(services =>
        {
            var hf = services.GetRequiredService<IOptions<Backends.HuggingFace.HuggingFaceOptions>>().Value;
            var backend = services.GetRequiredService<IOptions<BackendOptions>>().Value;
            var colibri = services.GetRequiredService<IOptions<ColibriOptions>>().Value;
            var strata = services.GetService<Backends.Strata.StrataCatalog>();
            var targets = Backends.HuggingFace.HuggingFaceTargets.Resolve(hf, backend, colibri, strata is not null, out _);
            var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("InferHub.Node.HuggingFace");
            var factory = services.GetRequiredService<IHttpClientFactory>();
            var engines = services.GetService<MultiBackend>();
            var endpoint = RelayedOr(services, hf.Endpoint, InferHub.Shared.Contracts.NodeRelay.HuggingFace);

            return new Backends.HuggingFace.HuggingFaceStore(
                hf,
                targets,
                () => new Backends.HuggingFace.HuggingFaceClient(factory.CreateClient(Backends.HuggingFace.HuggingFaceStore.HttpClientName), endpoint, hf.Token),
                targets.ColibriDirectory is { } dir
                    ? new Backends.HuggingFace.ColibriProcessConverter(colibri, hf, Path.Combine(dir, ".hf-cache"), logger)
                    : null,
                engines is null ? null : engines.RestartAsync,
                services.GetService<IColibriControl>(),
                logger);
        });
    }

    /// <summary>
    /// Phase 99. A node with a Strata catalogue and <c>HuggingFace:Enabled</c> installs Strata's sizes from
    /// a link: the consent is the same switch, because the box reaches Hugging Face either way.
    /// </summary>
    private static void AddStrataInstaller(IHostApplicationBuilder builder)
    {
        var hf = builder.Configuration
            .GetSection(Backends.HuggingFace.HuggingFaceOptions.SectionName)
            .Get<Backends.HuggingFace.HuggingFaceOptions>() ?? new Backends.HuggingFace.HuggingFaceOptions();

        if (!hf.Enabled || !Backends.Strata.StrataComposition.HasCatalog(builder.Configuration, out _))
        {
            return;
        }

        builder.Services.AddSingleton(services =>
        {
            var catalog = services.GetRequiredService<Backends.Strata.StrataCatalog>();
            var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("InferHub.Node.Strata");

            return new Backends.Strata.StrataInstaller(
                services.GetRequiredService<IOptions<Backends.Strata.StrataOptions>>().Value,
                services.GetRequiredService<IOptions<Backends.HuggingFace.HuggingFaceOptions>>().Value,
                catalog,
                new Backends.Strata.StrataSetupRunner(logger),
                logger);
        });
    }

    /// <summary>
    /// Phase 118. Will a model fit here, and on which engine — the control API's <c>/fit</c>. Composed on every node and
    /// inert until asked; it reaches Hugging Face only through the store's own consent (D5).
    /// </summary>
    private static void AddFit(IHostApplicationBuilder builder)
    {
        // RemoveAllLoggers: a registry blob redirects to a signed CDN URL, as a Hugging Face resolve does (98).
        builder.Services.AddHttpClient(Fit.ModelFactsReader.RegistryClientName, http => http.Timeout = TimeSpan.FromMinutes(2))
            .RemoveAllLoggers();

        builder.Services.AddSingleton(services =>
        {
            var hf = services.GetRequiredService<IOptions<Backends.HuggingFace.HuggingFaceOptions>>().Value;
            var factory = services.GetRequiredService<IHttpClientFactory>();
            Func<Backends.HuggingFace.HuggingFaceClient>? client = hf.Enabled
                ? () => new Backends.HuggingFace.HuggingFaceClient(factory.CreateClient(Backends.HuggingFace.HuggingFaceStore.HttpClientName), RelayedOr(services, hf.Endpoint, InferHub.Shared.Contracts.NodeRelay.HuggingFace), hf.Token)
                : null;

            var reader = new Fit.ModelFactsReader(client, factory.CreateClient(Fit.ModelFactsReader.RegistryClientName), RelayedOr(services, Fit.ModelFactsReader.DefaultRegistry.ToString(), InferHub.Shared.Contracts.NodeRelay.OllamaRegistry));
            var backend = services.GetRequiredService<IOptions<BackendOptions>>().Value;
            var probe = new Fit.MachineProbe(
                new Resources.Limits.NvmlGpuCards(),
                backend,
                services.GetRequiredService<IOptionsMonitor<NodeOptions>>().CurrentValue,
                hf,
                services.GetService<Backends.HuggingFace.HuggingFaceStore>()?.Targets,
                services.GetRequiredService<IOptions<ColibriOptions>>().Value,
                services.GetRequiredService<IOptions<Backends.Strata.StrataOptions>>().Value,
                services.GetService<Backends.Strata.StrataInstaller>() is not null,
                () => services.GetRequiredService<IInferenceBackend>().SupportsModelManagement,
                () => services.GetRequiredService<Backends.Shards.ShardWorker>().Offer());

            // 118 D6: the engines that plan their own placement are asked — Strata with its install, colibri with its catalogue.
            var planners = new List<Fit.IEnginePlanner>();
            var strata = services.GetRequiredService<IOptions<Backends.Strata.StrataOptions>>().Value;
            var colibri = services.GetRequiredService<IOptions<ColibriOptions>>().Value;

            if (Backends.Strata.StrataComposition.HasCatalog(strata, backend))
            {
                planners.Add(new Fit.StrataPlanner(strata));
            }

            if (!string.IsNullOrWhiteSpace(colibri.Serve.ModelsDir) || colibri.Serve.Models.Count > 0)
            {
                planners.Add(new Fit.ColibriPlanner(colibri));
            }

            // Phase 121: a picture or video model from a link is answered by the recipes.
            var recipes = new Fit.RecipeFit(
                services.GetService<IToolRuntime>() ?? new NoToolRuntime(),
                services.GetRequiredService<IOptionsMonitor<ToolOptions>>(),
                services.GetRequiredService<IOptionsMonitor<NodeOptions>>(),
                client,
                services.GetRequiredService<ILoggerFactory>().CreateLogger<Fit.RecipeFit>(),
                services.GetService<TimeProvider>());

            return new Fit.FitService(reader, probe.Read, services.GetService<TimeProvider>(), planners, recipes);
        });

        // Phase 119: the catalogue — Hugging Face under the same consent, Ollama's library where an Ollama pulls (D4).
        builder.Services.AddHttpClient(Fit.CatalogService.LibraryClientName, http => http.Timeout = TimeSpan.FromMinutes(1))
            .RemoveAllLoggers();

        builder.Services.AddSingleton(services =>
        {
            var hf = services.GetRequiredService<IOptions<Backends.HuggingFace.HuggingFaceOptions>>().Value;
            var factory = services.GetRequiredService<IHttpClientFactory>();
            Func<Backends.HuggingFace.HuggingFaceClient>? client = hf.Enabled
                ? () => new Backends.HuggingFace.HuggingFaceClient(factory.CreateClient(Backends.HuggingFace.HuggingFaceStore.HttpClientName), RelayedOr(services, hf.Endpoint, InferHub.Shared.Contracts.NodeRelay.HuggingFace), hf.Token)
                : null;
            var probe = services.GetRequiredService<Fit.FitService>();

            return new Fit.CatalogService(client, factory.CreateClient(Fit.CatalogService.LibraryClientName), RelayedOr(services, Fit.CatalogService.DefaultLibrary.ToString(), InferHub.Shared.Contracts.NodeRelay.OllamaLibrary), probe.Machine, services.GetService<TimeProvider>());
        });

        // Phase 120: the same three questions from the coordinator, under Node:Management — composed always, refusing until allowed.
        builder.Services.AddSingleton<Fit.HubManagement>();
    }

    private static bool IsColibri(IConfiguration configuration)
        => (configuration.GetSection(BackendOptions.SectionName).Get<BackendOptions>() ?? new BackendOptions())
            .Normalized() == BackendOptions.Colibri;

    /// <summary>The always-present stand-in, so nothing downstream has to know the feature exists.</summary>
    private static void NoSupervision(IHostApplicationBuilder builder)
        => builder.Services.TryAddSingleton<IBackendSupervisor, NoBackendSupervisor>();

    private static bool IsLoopback(string endpoint)
        => Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.IsLoopback;
}

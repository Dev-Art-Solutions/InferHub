using System.Threading.Channels;
using InferHub.Coordinator.Auth;
using InferHub.Coordinator.Observability;
using InferHub.Coordinator.Services;
using InferHub.Shared.Contracts;
using InferHub.Shared.Models;

namespace InferHub.Coordinator.Endpoints;

/// <summary>
/// Admission control + routing + queueing + pre-stream failover + metering, shared by both
/// client-facing dialects. The outcome is deliberately format-neutral: <see cref="InferenceEndpoints"/>
/// renders it as Ollama NDJSON and <see cref="OpenAi.OpenAiEndpoints"/> renders it as OpenAI SSE.
///
/// Two copies of failover logic is how failover quietly rots — there is exactly one here. The
/// same goes for the phase-25 admission check: it runs here, once, because the decision needs
/// the model name, which middleware does not have.
/// </summary>
internal static class InferenceCore
{
    /// <summary>Values of the <c>X-InferHub-Served-By</c> response header.</summary>
    public const string ServedByNode = "node";

    /// <summary>
    /// The legacy value, still emitted for a deployment configured through the <c>Fallback:</c>
    /// section (61 D4). A named provider answers <c>provider:&lt;id&gt;</c>, which the dispatcher
    /// hands back rather than this file deciding.
    /// </summary>
    public const string ServedByFallback = "fallback";

    public const string ServedByHeader = "X-InferHub-Served-By";

    /// <summary>
    /// <c>Retry-After</c> on the phase-40 D5 "nobody provides this capability" 503. A hint, not a
    /// promise — a node that can do the work may connect at any time, or never. Thirty seconds is
    /// the same order as the queue's bound, so a client's backoff behaves the same against either
    /// 503 rather than needing to know which kind it got.
    /// </summary>
    private const int CapabilityRetryAfterSeconds = 30;

    /// <summary>Phase 137 D2: a group reassembles in seconds to a minute (a head restarts over its members).</summary>
    private const int ShardGroupRetryAfterSeconds = 15;

    /// <summary>Phase 138 D4: the header a client sends to accept a community group's risk, per request.</summary>
    public const string CommunityHeader = "X-InferHub-Community";

    internal readonly record struct DispatchOutcome(
        ChannelReader<InferenceChunk>? Stream,
        string? ResponseJson,
        int? ErrorStatus,
        string? ErrorMessage,
        string ServedBy = ServedByNode,
        int? RetryAfterSeconds = null,
        string? Model = null)
    {
        public static DispatchOutcome Streaming(ChannelReader<InferenceChunk> stream)
            => new(stream, null, null, null);

        public static DispatchOutcome Blocking(string responseJson)
            => new(null, responseJson, null, null);

        public static DispatchOutcome Failure(int status, string message, int? retryAfterSeconds = null)
            => new(null, null, status, message, RetryAfterSeconds: retryAfterSeconds);

        public static DispatchOutcome Provider(ProviderResult result)
            => new(result.Stream, result.ResponseJson, null, null, result.ServedBy);

        public bool IsError => ErrorStatus is not null;
    }

    /// <summary>
    /// Who answered, on the response: the fleet or a provider (22 D5), and — phase 171, only when it is not the name the
    /// caller used — the model that did.
    /// </summary>
    internal static void Announce(HttpContext httpContext, DispatchOutcome outcome)
    {
        httpContext.Response.Headers[ServedByHeader] = outcome.ServedBy;
        AnnounceModel(httpContext, outcome.Model);
    }

    /// <summary>A model name is the operator's text, and a header is ASCII: anything else is percent-encoded.</summary>
    internal static void AnnounceModel(HttpContext httpContext, string? model)
    {
        if (model is not null && !httpContext.Response.HasStarted)
        {
            httpContext.Response.Headers[ModelNameJson.Header] = Uri.EscapeDataString(model).Replace("%3A", ":").Replace("%2F", "/");
        }
    }

    /// <summary>
    /// The innermost human sentence in a node's error, for the client-facing envelope.
    /// </summary>
    /// <remarks>
    /// The implementation moved to <see cref="NodeErrorText"/> in phase 37, because a solo node has
    /// to unwrap its own backend's errors too — and solo is the deployment most likely to surface a
    /// raw one, with no hub between the user and Ollama. This stays as the coordinator's name for
    /// it: one dispatch path, so both client dialects still get the same unwrapping (phase-29 D6).
    /// </remarks>
    internal static string ReadableNodeError(string? error) => NodeErrorText.Readable(error);

    /// <summary>
    /// Phase 116: why every holder of a model is unserviceable, in the words of the cause. All of them unhealthy
    /// keeps 69's sentence exactly; all of them paused by their owners names each owner's reason, and the
    /// Retry-After is when the first of them says it resumes (an hour at most — a client should look again).
    /// </summary>
    internal static (string Message, int RetryAfterSeconds) WhyNoHolderServes(
        string model, IReadOnlyCollection<Services.RoutableNode> holders, Services.INodeRegistry registry)
    {
        var now = DateTimeOffset.UtcNow;
        var ids = holders.Select(h => h.ConnectionId).ToHashSet(StringComparer.Ordinal);
        var snapshots = registry.Snapshot(now).Where(s => ids.Contains(s.ConnectionId)).ToList();

        static bool Unhealthy(Services.NodeSnapshot s) => s.BackendHealth is not (null or BackendHealth.Healthy);

        if (snapshots.Count == 0 || snapshots.All(Unhealthy))
        {
            return ($"every node holding model '{model}' reports an unhealthy inference backend", CapabilityRetryAfterSeconds);
        }

        if (snapshots.All(s => s.Sharing is { Paused: true }))
        {
            var reasons = string.Join("; ", snapshots.Select(s => $"{s.Name}: {s.Sharing!.Reason ?? "paused"}"));
            var resumes = snapshots.Select(s => s.Sharing!.ResumesAtUtc).Where(r => r is not null).Select(r => r!.Value).DefaultIfEmpty().Min();
            var retry = resumes == default ? CapabilityRetryAfterSeconds : (int)Math.Clamp(Math.Ceiling((resumes - now).TotalSeconds), 1, 3600);
            return ($"every node holding model '{model}' is not sharing now ({reasons})", retry);
        }

        var causes = new List<string>();

        if (snapshots.Any(Unhealthy))
        {
            causes.Add("an unhealthy inference backend");
        }

        if (snapshots.Any(s => s.ResourceThrottled is true))
        {
            causes.Add("over its own resource cap");
        }

        if (snapshots.Any(s => s.Sharing is { Paused: true }))
        {
            causes.Add("not sharing now");
        }

        // Phase 175: the operator's own are down or paused, and the others are waiting for the sender's word.
        if (!Community.CommunityConsent.Accepted && snapshots.Any(s => s.Community is not null))
        {
            causes.Add($"on community nodes, which need {CommunityHeader}: accept");
        }

        // Phase 179 D1: up, agreed to, and each with its share of this work.
        if (Community.CommunityScatter.Current is not null && Community.CommunityConsent.Accepted && snapshots.Any(s => s.Community is not null))
        {
            causes.Add("already sent their share of this scattered work");
        }

        return ($"every node holding model '{model}' cannot take it now ({string.Join(", ", causes)})", CapabilityRetryAfterSeconds);
    }

    /// <summary>The per-request services phase 25 added, bundled so the endpoint signatures stay sane.</summary>
    internal readonly record struct ClientContext(
        ResolvedClient Client,
        AdmissionControl Admission,
        UsageMeter Usage,
        IRequestQueue Queue,
        PriorityGate? Priority = null,
        string PriorityClass = PriorityClasses.Normal,
        bool CommunityAccepted = false,
        ModelNames? Names = null,
        Community.CommunityConsent.Word? CommunityWord = null)
    {
        public static ClientContext From(HttpContext httpContext)
        {
            var services = httpContext.RequestServices;
            var client = BearerApiKeyMiddleware.ClientOf(httpContext);
            var gate = services.GetService<PriorityGate>() is { Enabled: true } enabled ? enabled : null;

            return new ClientContext(
                client,
                services.GetRequiredService<AdmissionControl>(),
                services.GetRequiredService<UsageMeter>(),
                services.GetRequiredService<IRequestQueue>(),
                gate,
                gate?.ClassOf(client, httpContext.Request.Headers[PriorityGate.Header].ToString()) ?? PriorityClasses.Normal,
                // Phase 138 D4: the person sending this prompt accepted that a community group's machines see it — and, since 177,
                // paid for it where the coordinator charges.
                Community.CommunityConsent.Of(httpContext).Accepted,
                services.GetService<ModelNames>(),
                Community.CommunityConsent.Of(httpContext));
        }
    }

    /// <summary>
    /// Phase 171 D2: the name the caller used becomes the model that answers it here, once, before anything else looks at it —
    /// and the answer is given back under the name the caller used.
    /// </summary>
    public static async Task<DispatchOutcome> DispatchAsync(
        string kind,
        string rawJson,
        string? model,
        bool? stream,
        string? conversationKey,
        ClientContext context,
        Services.IRouter router,
        Services.INodeRegistry registry,
        IDispatcher dispatcher,
        IProviderDispatcher providers,
        Metrics metrics,
        ILogger logger,
        CancellationToken cancellationToken,
        ProviderSteer steer = default)
    {
        var served = string.IsNullOrWhiteSpace(model) || context.Names is null
            ? model
            : context.Names.Resolve(model, CapabilityKinds.ForJobKind(kind), context.Client, steer.NodeOnly);

        if (string.Equals(served, model, StringComparison.Ordinal))
        {
            return await DispatchModelAsync(kind, rawJson, model, stream, conversationKey, context, router, registry, dispatcher, providers, metrics, logger, cancellationToken, steer);
        }

        var outcome = await DispatchModelAsync(
            kind, ModelNameJson.Set(rawJson, served!), served, stream, conversationKey, context, router, registry, dispatcher, providers, metrics, logger, cancellationToken, steer);

        return outcome with
        {
            Model = served,
            Stream = outcome.Stream is { } chunks ? new RenamedReader(chunks, model!) : null,
            ResponseJson = outcome.ResponseJson is { } json ? ModelNameJson.SetIfPresent(json, model!) : null
        };
    }

    private static async Task<DispatchOutcome> DispatchModelAsync(
        string kind,
        string rawJson,
        string? model,
        bool? stream,
        string? conversationKey,
        ClientContext context,
        Services.IRouter router,
        Services.INodeRegistry registry,
        IDispatcher dispatcher,
        IProviderDispatcher providers,
        Metrics metrics,
        ILogger logger,
        CancellationToken cancellationToken,
        ProviderSteer steer)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return DispatchOutcome.Failure(StatusCodes.Status400BadRequest, "model is required");
        }

        // Phase 138 D4: a community group runs on machines of other owners, who can see what passes through them. The
        // request that carries the prompt says it accepts that, or it is not sent.
        if (!context.CommunityAccepted && (registry as Services.NodeRegistry)?.IsCommunityGroup?.Invoke(model) == true)
        {
            // Phase 177: the sender said yes, and this coordinator charges for community work.
            if (context.CommunityWord?.Unpaid == true)
            {
                return DispatchOutcome.Failure(
                    StatusCodes.Status402PaymentRequired,
                    $"model '{model}' is a community group, and this coordinator charges points for its work: add the header "
                    + $"{Community.CommunityConsent.PointsHeader} with a token made with your account's key");
            }

            return DispatchOutcome.Failure(
                StatusCodes.Status403Forbidden,
                $"model '{model}' is a community group: it runs on machines of other owners, and they can see this prompt and the "
                + $"answer as they pass through. To send it anyway, add the header {CommunityHeader}: accept");
        }

        // What kind of work this surface is asking for (phase 40). Derived from the job kind
        // rather than passed in, so the two client dialects cannot disagree about it.
        var capability = CapabilityKinds.ForJobKind(kind);

        // Phase 125: the model as asked, so a request a provider answered — or nobody did — names it on the trail too.
        AuditScope.Asked(model, capability);

        // Phase 126: the class this request runs at, on the trail too while priority is on.
        if (context.Priority is not null)
        {
            AuditScope.Prioritised(context.PriorityClass);
        }

        // Admission first: a client over its limits must not consume routing, queue capacity
        // or an upstream call. Everything after this point holds the client's concurrency
        // lease and must release it on every path out.
        var admission = context.Admission.TryAdmit(context.Client, model);

        if (!admission.Allowed)
        {
            logger.LogInformation(
                "Rejected {Kind} for client {ClientId}: {Status} {Message}",
                kind,
                context.Client.Id,
                admission.Status,
                admission.Message);
            return DispatchOutcome.Failure(admission.Status, admission.Message!, admission.RetryAfterSeconds);
        }

        var lease = admission.Lease;
        var leaseHandedOff = false;

        try
        {
            // Phase 180 D3: the finder reads this request at home, once, before a machine of another owner can be chosen for it.
            IReadOnlyList<Community.FoundName>? found;

            try
            {
                found = await FindNamesAsync(kind, rawJson, model, capability, registry, dispatcher, cancellationToken);
            }
            catch (Community.NamesNotKeptException ex)
            {
                return DispatchOutcome.Failure(ex.Status, ex.Message, ex.Status == StatusCodes.Status503ServiceUnavailable ? CapabilityRetryAfterSeconds : null);
            }

            // Entered here, not in the method that found them: an AsyncLocal set inside an awaited method does not come back out of it.
            using var foundScope = found is null ? null : Community.CommunityNames.Enter(Community.CommunityNames.Current! with { Found = found });
            var node = router.Route(model, conversationKey, capability: capability);

            // Where a provider gets a say (phase 65). Off by default, and when off this is a single
            // `No` — the 404 below is byte-for-byte what every release since 1.0 has returned. With
            // Policy=no-node-or-saturated a saturated fleet overflows to the upstream INSTEAD of
            // queueing (the upstream answers in seconds, the queue in tens of seconds); with
            // `prefer` or `only` the provider is asked before the fleet is consulted at all, and
            // with an X-InferHub-Provider header the caller has named one of the two directions.
            var decision = providers.Decide(model, hasCapableNode: node is not null, steer);

            if (decision.IsRefusal)
            {
                // A steer nobody can honour. Refused here, before anything leaves the hub, rather
                // than quietly served by whoever the config happened to pick.
                logger.LogInformation("Refused {Kind} for {Model}: {Message}", kind, model, decision.ErrorMessage);
                return DispatchOutcome.Failure(decision.ErrorStatus!.Value, decision.ErrorMessage!);
            }

            if (decision.Serve)
            {
                try
                {
                    var result = await providers.DispatchAsync(
                        kind,
                        rawJson,
                        model,
                        stream is not false,
                        cancellationToken);

                    if (result.Stream is { } providerStream)
                    {
                        leaseHandedOff = true;
                        return DispatchOutcome.Provider(result) with
                        {
                            Stream = context.Usage.WrapStream(providerStream, context.Client, kind, model, fallback: true, lease)
                        };
                    }

                    context.Usage.RecordResponse(context.Client, kind, model, result.ResponseJson ?? "{}", fallback: true);
                    return DispatchOutcome.Provider(result);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Provider dispatch failed for model {Model}", model);

                    if (node is null)
                    {
                        return DispatchOutcome.Failure(
                            ProviderFailureStatus(ex),
                            $"no node holds model '{model}' and the fallback upstream failed: {ex.Message}");
                    }

                    // A node exists, and whether it may catch this is the policy's answer, not the
                    // error's (65 D3). `prefer` and a saturation burst say yes — falling back to a
                    // local node is not a second disclosure. `only` and a steered request say no:
                    // answering from different weights than the caller asked for, silently, is the
                    // one failure that looks like a success.
                    if (!decision.NodeIsBackstop)
                    {
                        return DispatchOutcome.Failure(
                            ProviderFailureStatus(ex),
                            $"the provider serving model '{model}' failed and no other route was "
                            + $"permitted for this request: {ex.Message}");
                    }
                }
            }

            if (node is null)
            {
                // Phase-40 D5. "This model exists on the fleet but nobody will do *this* with it"
                // is a fleet-state answer, the same category as saturation, so it is a 503 with
                // Retry-After rather than the 404 that means "no such model". Authorization has
                // already run (admission, above), so this can never be used to probe for a model
                // a client is not allowed to see: it only ever reflects models it already reaches.
                // Phase 69 D3. Three questions in the order the fixes go in: does anybody hold this
                // name at all, can the ones that do actually answer, and is it the capability that
                // is missing. A 404 for a fleet whose only holder has a dead inference server is
                // the expensive lie — it sends an operator to pull a model already on the box.
                var holderNodes = registry.FindNodesWithModel(model, includeUnserviceable: true);
                var holders = holderNodes.Count;

                if (holders > 0 && registry.FindNodesWithModel(model).Count == 0)
                {
                    // Phase 175 D1: nobody is down — the sender has not said it may leave the operator's machines.
                    if (!context.CommunityAccepted && (registry as Services.NodeRegistry)?.HeldOnlyByCommunity(model) == true)
                    {
                        return DispatchOutcome.Failure(Community.CommunityConsent.RefusalStatus, Community.CommunityConsent.Refusal(model));
                    }

                    // Phase 116: "unserviceable" is three different answers — an unhealthy backend
                    // (69), a box over its own cap (82), and a node its owner paused (113/116: idle,
                    // paused, outside its sharing hours, its day's allowance used). Naming only the
                    // first sent an owner's "not tonight" to the operator as a dead inference server.
                    var (message, retryAfter) = WhyNoHolderServes(model, holderNodes, registry);
                    logger.LogWarning("Model {Model} is held only by nodes that cannot take it now: {Why}", model, message);

                    return DispatchOutcome.Failure(StatusCodes.Status503ServiceUnavailable, message, retryAfter);
                }

                if (capability is not null && holders > 0)
                {
                    logger.LogInformation(
                        "No node provides capability {Capability} for model {Model}",
                        capability,
                        model);

                    // Phase 76: the fleet holds this model (raw inventory says so — `holders > 0`)
                    // but nobody currently declares the capability for it, almost always because an
                    // admin (or the auto-scaler itself) disabled it somewhere (phase 74). Cloud
                    // burst's own trigger is blind to this (FleetSaturation reads raw inventory too),
                    // so this is the one place the signal becomes visible.
                    metrics.RecordCapabilityUnavailable(model);

                    return DispatchOutcome.Failure(
                        StatusCodes.Status503ServiceUnavailable,
                        $"no node currently provides '{capability}' for model '{model}'",
                        CapabilityRetryAfterSeconds);
                }

                // Phase 137 D2: a shard group the admin configured that answers nobody right now — a member left, a spare
                // is taking over, the head is starting — is a fleet-state moment, not "no such model".
                var groupWhy = (registry as Services.NodeRegistry)?.WhyGroupIsNotServing?.Invoke(model);

                // Phase 145 D2: with RetrySeconds the request waits here for the group instead — it holds its admission lease
                // meanwhile, because it is in flight — and gets the 503 only if the group still serves nobody after it.
                if (groupWhy is not null && GroupRetryWindow(registry, model) is { } window)
                {
                    logger.LogInformation("Shard group {Model} answers nobody now ({Why}); the request waits up to {Seconds} s for it", model, groupWhy, window.TotalSeconds);
                    node = await WaitForGroupAsync(model, conversationKey, capability, registry, router, DateTimeOffset.UtcNow + window, null, cancellationToken);
                    groupWhy = node is null ? (registry as Services.NodeRegistry)?.WhyGroupIsNotServing?.Invoke(model) ?? groupWhy : null;
                }

                if (node is null)
                {
                    if (groupWhy is not null)
                    {
                        logger.LogInformation("Shard group {Model} answers nobody now: {Why}", model, groupWhy);
                        return DispatchOutcome.Failure(StatusCodes.Status503ServiceUnavailable, groupWhy, ShardGroupRetryAfterSeconds);
                    }

                    return DispatchOutcome.Failure(StatusCodes.Status404NotFound, $"model '{model}' not found");
                }
            }

            // Phase 126 D3: background work does not take a model's last free places. It waits — paused, not refused —
            // and goes once there is room beyond the reserve, or after Priority:BackgroundMaxWaitSeconds as a 503.
            if (context.Priority is { } gate)
            {
                gate.Counted(context.PriorityClass);

                if (context.PriorityClass == PriorityClasses.Background
                    && (await gate.HoldBackgroundAsync(model, capability, cancellationToken)) is PriorityOutcome.TimedOut)
                {
                    return DispatchOutcome.Failure(
                        StatusCodes.Status503ServiceUnavailable,
                        $"background work for '{model}' waited {gate.Options.BackgroundMaxWaitSeconds}s and every free place stayed within the "
                        + $"{gate.Options.ReserveSlots} kept for essential and normal work (Priority:ReserveSlots)",
                        Math.Max(1, Math.Min(gate.Options.BackgroundMaxWaitSeconds, 60)));
                }

                node = router.Route(model, conversationKey, capability: capability) ?? node;
            }

            // Phase 172 D1: demand one more copy of the weights would have met — every node serving the model is busy.
            if (context.Queue.IsSaturated(model) || FleetSaturation.HasNoFreeSlot(registry, model, capability))
            {
                metrics.RecordModelSaturated(model);
            }

            // Every capable node is at its declared cap: wait for a slot, briefly, then say so
            // (phase 25, D5). Nodes that declared no cap are never saturated and never queue.
            // Phase 126 D4: while it waits, it does not go ahead of a higher class waiting for the same model.
            if (context.Queue.IsSaturated(model))
            {
                var queueOutcome = await context.Queue.WaitForCapacityAsync(model, context.PriorityClass, cancellationToken);

                if (queueOutcome is not QueueOutcome.Admitted)
                {
                    var reason = queueOutcome == QueueOutcome.QueueFull
                        ? "the request queue is full"
                        : $"every node serving '{model}' stayed at capacity for {context.Queue.MaxWaitSeconds}s";
                    return DispatchOutcome.Failure(
                        StatusCodes.Status503ServiceUnavailable,
                        reason,
                        Math.Max(1, context.Queue.MaxWaitSeconds));
                }

                // A slot freed somewhere — route again so the request lands on the node that has it.
                node = router.Route(model, conversationKey, capability: capability) ?? node;
            }

            // Phase 110: every holder runs all the jobs it has slots for. With Queue:SlotWaitSeconds
            // set, wait here for the first one to free rather than queueing inside one engine now; the
            // wait never refuses (D2). The ticket holds the model's line until the dispatch below has
            // counted this job (D3).
            // Phase 126 D5: essential work is not held at the hub for a free slot — it goes to the engine's own queue now,
            // ahead of everything the hub is still holding.
            using var slotTicket = context.Priority is not null && context.PriorityClass == PriorityClasses.Essential
                ? SlotTicket.None
                : await context.Queue.WaitForFreeSlotAsync(model, capability, cancellationToken);

            if (!ReferenceEquals(slotTicket, SlotTicket.None))
            {
                node = router.Route(model, conversationKey, capability: capability) ?? node;
            }

            if (conversationKey is not null)
            {
                logger.LogInformation(
                    "Routing {Kind} for conversation {ConversationKey} to node {NodeId} ({NodeName})",
                    kind,
                    conversationKey,
                    node.NodeId,
                    node.Name);
            }

            // Phase 150: a job somebody follows asks its node to report while it runs.
            var job = new InferenceJob(Guid.NewGuid(), kind, rawJson, Services.JobWatch.Current?.JobId);

            try
            {
                var dispatching = DispatchWithGroupRetryAsync(
                    kind,
                    model,
                    capability,
                    stream,
                    conversationKey,
                    node,
                    job,
                    router,
                    registry,
                    dispatcher,
                    metrics,
                    logger,
                    cancellationToken);

                // The Dispatcher counts the job against its node before its first await, so by the time
                // the task is in hand the next waiter sees this slot taken (110 D3).
                slotTicket.Dispose();
                var outcome = await dispatching;

                if (outcome.Stream is { } chunks)
                {
                    leaseHandedOff = true;
                    return outcome with
                    {
                        Stream = context.Usage.WrapStream(chunks, context.Client, kind, model, fallback: false, lease)
                    };
                }

                if (!outcome.IsError)
                {
                    context.Usage.RecordResponse(context.Client, kind, model, outcome.ResponseJson ?? "{}", fallback: false);
                }

                return outcome;
            }
            catch (Community.PointsShortException ex)
            {
                // Phase 177 D2: refused before it was sent — nothing was held, nothing ran.
                return DispatchOutcome.Failure(StatusCodes.Status402PaymentRequired, ex.Message);
            }
            catch (Community.NamesNotKeptException ex)
            {
                // Phase 180: refused before the text left; nothing was sent with its names in it.
                return DispatchOutcome.Failure(ex.Status, ex.Message, ex.Status == StatusCodes.Status503ServiceUnavailable ? CapabilityRetryAfterSeconds : null);
            }
            catch (Community.ScatterFullException ex)
            {
                // Phase 179 D1: another part took this account's last place between the choice and the sending.
                return DispatchOutcome.Failure(StatusCodes.Status503ServiceUnavailable, ex.Message, 1);
            }
            catch (TimeoutException)
            {
                logger.LogWarning("Job {JobId} for model {Model} timed out", job.JobId, model);
                return DispatchOutcome.Failure(StatusCodes.Status504GatewayTimeout, "inference request timed out");
            }
            catch (NodeDisconnectedException ex)
            {
                // We're here only if failover also failed (or was impossible). Surface a clean
                // 502 — the caller hasn't received any content yet for either path because the
                // streaming dispatcher only returns its reader after the first chunk arrives.
                logger.LogWarning(ex, "Job {JobId} for model {Model} could not be dispatched", job.JobId, model);
                return DispatchOutcome.Failure(StatusCodes.Status502BadGateway, "no node was able to handle the request");
            }
        }
        finally
        {
            // Streams carry the lease with them; every other exit releases it here.
            if (!leaseHandedOff)
            {
                lease?.Dispose();
            }
        }
    }

    /// <summary>
    /// Phase 180 D3: where a request asked to keep its names, said yes to community work and a community node holds the model, the operator's
    /// finder lists the names in it first, and the ask that the dispatcher reads carries them. Null where there is nothing to find.
    /// </summary>
    private static async Task<IReadOnlyList<Community.FoundName>?> FindNamesAsync(
        string kind, string rawJson, string model, string? capability, Services.INodeRegistry registry, IDispatcher dispatcher, CancellationToken cancellationToken)
    {
        if (Community.CommunityNames.Current is not { Keeper.FinderModel: not null, Found: null } ask
            || !Community.CommunityConsent.Accepted
            || kind is not ("chat" or "generate"))
        {
            return null;
        }

        var community = registry.Snapshot(DateTimeOffset.UtcNow).Where(s => s.Community is not null).Select(s => s.ConnectionId).ToHashSet(StringComparer.Ordinal);

        if (community.Count == 0 || !registry.FindNodesWithModel(model, capability).Any(n => community.Contains(n.ConnectionId)))
        {
            return null;
        }

        return await ask.Keeper.FindAsync(Community.NameText.Of(kind, rawJson), registry, dispatcher, cancellationToken);
    }

    /// <summary>Phase 145: the shard group's wait, or null — not a group, or one that does not wait (<c>RetrySeconds</c> 0).</summary>
    private static TimeSpan? GroupRetryWindow(Services.INodeRegistry registry, string model) =>
        (registry as Services.NodeRegistry)?.GroupRetryWindow?.Invoke(model);

    /// <summary>
    /// Phase 145 D1: a request on a shard group that fails before its first token — the engine's error (a member vanished and
    /// llama.cpp took the head down), a head that dropped — waits for the group to run again and is sent again, as often as
    /// that happens before its <c>RetrySeconds</c> run out. A refusal (4xx) is the request's and is returned as it is; a stream
    /// that has sent a token is never retried. Anything that is not such a group goes straight to <see cref="DispatchWithFailoverAsync"/>.
    /// </summary>
    private static async Task<DispatchOutcome> DispatchWithGroupRetryAsync(
        string kind,
        string model,
        string? capability,
        bool? stream,
        string? conversationKey,
        RoutableNode node,
        InferenceJob job,
        Services.IRouter router,
        Services.INodeRegistry registry,
        IDispatcher dispatcher,
        Metrics metrics,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (GroupRetryWindow(registry, model) is not { } window)
        {
            return await DispatchWithFailoverAsync(kind, model, capability, stream, conversationKey, node, job, router, dispatcher, metrics, logger, cancellationToken);
        }

        var deadline = DateTimeOffset.UtcNow + window;
        var attempt = job;
        var target = node;

        while (true)
        {
            var interruptions = (registry as Services.NodeRegistry)?.GroupInterruptions?.Invoke(model) ?? 0;
            DispatchOutcome failed;
            string why;

            try
            {
                var outcome = await DispatchWithFailoverAsync(kind, model, capability, stream, conversationKey, target, attempt, router, dispatcher, metrics, logger, cancellationToken);

                if (outcome.Stream is { } chunks)
                {
                    // The dispatcher hands a stream over at its first chunk; that chunk being the node's error is a death before the
                    // first token. Anything else goes to the caller with the chunk put back in front.
                    if (!await chunks.WaitToReadAsync(cancellationToken) || !chunks.TryRead(out var first))
                    {
                        return outcome;
                    }

                    var reader = new PrependedReader(first, chunks);

                    if (EarlyError(first) is not { } error)
                    {
                        return outcome with { Stream = reader };
                    }

                    failed = outcome with { Stream = reader };
                    why = error;
                }
                else if (!outcome.IsError || outcome.ErrorStatus is >= 400 and < 500)
                {
                    return outcome;
                }
                else
                {
                    failed = outcome;
                    why = outcome.ErrorMessage ?? "the node failed";
                }
            }
            catch (NodeDisconnectedException ex)
            {
                failed = DispatchOutcome.Failure(StatusCodes.Status502BadGateway, "no node was able to handle the request");
                why = ex.Message;
            }

            var failedAt = DateTimeOffset.UtcNow;

            if (failedAt >= deadline)
            {
                return failed;
            }

            logger.LogInformation(
                "Job {JobId} on shard group {Model} failed before the caller received anything ({Why}); it waits up to {Seconds:0} s for the group to run again",
                attempt.JobId,
                model,
                why,
                (deadline - failedAt).TotalSeconds);

            var next = await WaitForGroupAsync(model, conversationKey, capability, registry, router, deadline, (interruptions, failedAt), cancellationToken);

            if (next is null)
            {
                logger.LogInformation("Shard group {Model} did not run again in time; job {JobId} fails with its error", model, attempt.JobId);
                return failed;
            }

            attempt = attempt with { JobId = Guid.NewGuid() };
            target = next;
            metrics.RecordModelServed(target.NodeId, model);
            logger.LogInformation("Sending job {JobId} on shard group {Model} again, to {NodeName}", attempt.JobId, model, target.Name);
        }
    }

    /// <summary>
    /// Phase 145: wait, until <paramref name="deadline"/>, for a shard group to serve again and return the node to send to. After
    /// a failure (<paramref name="after"/>) it also waits until the hub has seen the group stop serving since — or five seconds
    /// have passed — so a retry does not race the hub hearing that a member left. Null: it did not run again in time.
    /// </summary>
    private static async Task<RoutableNode?> WaitForGroupAsync(
        string model,
        string? conversationKey,
        string? capability,
        Services.INodeRegistry registry,
        Services.IRouter router,
        DateTimeOffset deadline,
        (long Interruptions, DateTimeOffset At)? after,
        CancellationToken cancellationToken)
    {
        var nodes = registry as Services.NodeRegistry;

        while (DateTimeOffset.UtcNow < deadline)
        {
            var settled = after is not { } failure
                || (nodes?.GroupInterruptions?.Invoke(model) ?? 0) > failure.Interruptions
                || DateTimeOffset.UtcNow - failure.At >= TimeSpan.FromSeconds(5);

            if (settled && nodes?.WhyGroupIsNotServing?.Invoke(model) is null && router.Route(model, conversationKey, capability: capability) is { } node)
            {
                return node;
            }

            var left = deadline - DateTimeOffset.UtcNow;

            if (left > TimeSpan.Zero)
            {
                await Task.Delay(left < TimeSpan.FromMilliseconds(500) ? left : TimeSpan.FromMilliseconds(500), cancellationToken);
            }
        }

        return null;
    }

    /// <summary>The node's error, when a chunk is one (<c>{"error": …}</c>) that is not a refusal (a 4xx) — or null.</summary>
    private static string? EarlyError(InferenceChunk chunk)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(chunk.ResponseJson);
            var root = document.RootElement;

            if (root.ValueKind != System.Text.Json.JsonValueKind.Object
                || !root.TryGetProperty("error", out var error)
                || error.ValueKind != System.Text.Json.JsonValueKind.String)
            {
                return null;
            }

            return root.TryGetProperty("status", out var status) && status.TryGetInt32(out var code) && code is >= 400 and < 500
                ? null
                : error.GetString() ?? "the node failed";
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>A stream with one chunk already read put back in front of the rest.</summary>
    private sealed class PrependedReader(InferenceChunk first, ChannelReader<InferenceChunk> rest) : ChannelReader<InferenceChunk>
    {
        private InferenceChunk? pending = first;

        public override Task Completion => rest.Completion;

        public override bool TryRead([System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out InferenceChunk item)
        {
            if (Interlocked.Exchange(ref pending, null) is { } head)
            {
                item = head;
                return true;
            }

            return rest.TryRead(out item);
        }

        public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default) =>
            Volatile.Read(ref pending) is not null ? ValueTask.FromResult(true) : rest.WaitToReadAsync(cancellationToken);
    }

    private static async Task<DispatchOutcome> DispatchWithFailoverAsync(
        string kind,
        string model,
        string? capability,
        bool? stream,
        string? conversationKey,
        RoutableNode node,
        InferenceJob job,
        Services.IRouter router,
        IDispatcher dispatcher,
        Metrics metrics,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        // Phase 78: the node-attributed "actually served" signal the scale-in tick reads — recorded
        // here rather than in RecordRequestStart, which has no model dimension.
        metrics.RecordModelServed(node.NodeId, model);

        try
        {
            if (stream is not false)
            {
                var chunks = await dispatcher.DispatchStreamAsync(node, job, cancellationToken);
                return DispatchOutcome.Streaming(chunks);
            }

            var result = await dispatcher.DispatchAsync(node, job, cancellationToken);

            if (!result.Success)
            {
                return DispatchOutcome.Failure(
                    InferenceResult.HttpStatusOf(result.Status),
                    ReadableNodeError(result.Error));
            }

            return DispatchOutcome.Blocking(result.ResponseJson ?? "{}");
        }
        catch (NodeDisconnectedException ex)
        {
            metrics.RecordFailoverAttempted();
            logger.LogWarning(
                "Node {NodeId} dropped before the job started — attempting failover",
                node.NodeId);

            var retryNode = router.Route(model, conversationKey, excludeConnectionId: ex.ConnectionId, capability: capability);

            if (retryNode is null)
            {
                logger.LogWarning(
                    "No alternate node available for failover of job {JobId} (model {Model})",
                    job.JobId,
                    model);
                throw;
            }

            metrics.RecordModelServed(retryNode.NodeId, model);

            // Issue a fresh job id so the dispatcher's pending tables stay coherent.
            var retryJob = job with { JobId = Guid.NewGuid() };

            logger.LogInformation(
                "Failing over {Kind} job {JobId} -> {NewJobId} to node {NodeId} ({NodeName})",
                kind,
                job.JobId,
                retryJob.JobId,
                retryNode.NodeId,
                retryNode.Name);

            if (stream is not false)
            {
                var chunks = await dispatcher.DispatchStreamAsync(retryNode, retryJob, cancellationToken);
                metrics.RecordFailoverSucceeded();
                return DispatchOutcome.Streaming(chunks);
            }

            var result = await dispatcher.DispatchAsync(retryNode, retryJob, cancellationToken);

            if (!result.Success)
            {
                metrics.RecordFailoverSucceeded();
                return DispatchOutcome.Failure(
                    InferenceResult.HttpStatusOf(result.Status),
                    ReadableNodeError(result.Error));
            }

            metrics.RecordFailoverSucceeded();
            return DispatchOutcome.Blocking(result.ResponseJson ?? "{}");
        }
    }

    /// <summary>
    /// 502 for every provider failure, as since phase 22 — <b>except a ChatGPT provider's</b> (phase
    /// 103), whose status is the recovery: 429 is the plan's usage limit, 403 a permission or region,
    /// 401 a session to sign in again. Flattening those to 502 sends an operator to the wrong fix. The
    /// other four types keep their 502, so nothing that worked yesterday answers differently.
    /// </summary>
    private static int ProviderFailureStatus(Exception ex)
        => ex is InferHub.Shared.ChatGpt.ChatGptUpstreamException { StatusCode: >= 400 and < 600 } upstream
            ? upstream.StatusCode
            : ex is InferHub.Shared.ChatGpt.ChatGptUnavailableException unavailable
                ? unavailable.StatusCode
                : StatusCodes.Status502BadGateway;
}

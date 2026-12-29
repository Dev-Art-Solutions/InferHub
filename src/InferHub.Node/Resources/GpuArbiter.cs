using InferHub.Node.Configuration;
using InferHub.Shared.Contracts;
using Microsoft.Extensions.Options;

namespace InferHub.Node.Resources;

/// <summary>
/// <c>Node:OnDemand</c> (phase 85): the card is taken when a request for a service arrives, and is
/// given back — weights unloaded, worker processes gone — once that service has been quiet for
/// <see cref="OnDemandOptions.ReleaseAfterSeconds"/>. Phase 187: with
/// <see cref="OnDemandOptions.BudgetMiB"/> set, several services hold it at once while their declared
/// figures fit, and when they do not, the idle service with the lowest class and the oldest use goes.
/// </summary>
/// <remarks>
/// <para>
/// <b>A "tenant" is a thing that holds VRAM between requests</b>: the inference backend (Ollama keeps
/// a model resident after answering) and each tool pool (a warm Whisper, Piper or diffusion worker).
/// Requests for a tenant on the card share it freely — two chats run side by side, bounded by the
/// concurrency limits that already exist. A tenant that does not fit beside the ones on the card waits
/// until enough of them are idle, those are released, and only then is it admitted. Nothing in flight
/// is ever evicted: a release happens between jobs, never inside one.
/// </para>
/// <para>
/// <b>First come, first served across tenants.</b> Once somebody is waiting for the card, a new
/// request — for a tenant on the card or one that would fit — queues behind them rather than starting:
/// otherwise a steady trickle of chat would keep the card busy, or a stream of small services would
/// keep it full, and an image job would starve forever (187 D2). Waiters for the same tenant are
/// granted together.
/// </para>
/// <para>
/// <b>Budget 0 is v3.147.</b> With no budget every tenant needs the whole card, so exactly one holds
/// it — the same algorithm, not a second one kept beside it (187 D1). With
/// <see cref="OnDemandOptions.Enabled"/> false every acquire returns at once and nothing is ever
/// released by this class.
/// </para>
/// </remarks>
public sealed class GpuArbiter : IAsyncDisposable
{
    private readonly OnDemandOptions options;
    private readonly TimeProvider time;
    private readonly ILogger<GpuArbiter> logger;

    private readonly object gate = new();
    private readonly Dictionary<string, Func<CancellationToken, Task>> releasers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Func<IReadOnlyList<string>>> serves = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Holding> holders = new(StringComparer.Ordinal);
    private readonly LinkedList<Waiter> waiters = new();
    private readonly List<Task> pending = new();
    private readonly CancellationTokenSource lifetime = new();

    // "Oldest use" is an order, not a time: a counter cannot tie and needs no clock in a test.
    private long uses;

    public GpuArbiter(IOptions<NodeOptions> nodeOptions, TimeProvider time, ILogger<GpuArbiter> logger)
    {
        options = nodeOptions.Value.OnDemand;
        this.time = time;
        this.logger = logger;
    }

    public bool Enabled => options.Enabled;

    private bool Budgeted => options.BudgetMiB > 0;

    /// <summary>
    /// The tenant on the card used most recently, or null when nothing is (a tenant being released
    /// no longer counts). For status and tests; <see cref="Holders"/> has them all.
    /// </summary>
    public string? Owner
    {
        get
        {
            lock (gate)
            {
                return Live().FirstOrDefault();
            }
        }
    }

    /// <summary>Every tenant on the card and not being released, most recently used first.</summary>
    public IReadOnlyList<string> Holders
    {
        get
        {
            lock (gate)
            {
                return Live().ToArray();
            }
        }
    }

    /// <summary>
    /// Raised when a tenant takes the card or a release begins or ends (phase 86 D4), so the node can
    /// tell the hub at once instead of a heartbeat interval later. Never raised on the caller's stack —
    /// every transition happens under <c>gate</c> — so a handler may read <see cref="Snapshot"/> freely.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// How a tenant gives the card back: unload its weights, stop its processes. Called with no
    /// request of that tenant in flight, and awaited before a tenant needing its room is admitted, so
    /// the peak is never both at once.
    /// </summary>
    /// <param name="servedKinds">
    /// The capability kinds this tenant serves (phase 86 D2), read each time a snapshot is taken —
    /// a tool's declaration can narrow after its worker says hello.
    /// </param>
    public void RegisterReleaser(
        string tenant,
        Func<CancellationToken, Task> release,
        Func<IReadOnlyList<string>>? servedKinds = null)
    {
        lock (gate)
        {
            releasers[tenant] = release;

            if (servedKinds is not null)
            {
                serves[tenant] = servedKinds;
            }
        }
    }

    /// <summary>
    /// What the hub is told (phase 86): null when this node does not run on demand, which the hub
    /// reads as "route exactly as before". With a budget (187) it also names every tenant on the card
    /// and the figures, and is warm for what any of them serves.
    /// </summary>
    public OnDemandState? Snapshot()
    {
        if (!options.Enabled)
        {
            return null;
        }

        string[] live;
        bool isSwitching;
        int waiting;
        long held;
        var kinds = new List<(string Tenant, Func<IReadOnlyList<string>> Kinds)>();

        lock (gate)
        {
            live = Live().ToArray();

            // Mid-release with nobody else on the card, the card is held by nobody useful.
            isSwitching = live.Length == 0 && holders.Count > 0;
            waiting = waiters.Count;
            held = holders.Keys.Sum(tenant => (long)Need(tenant));

            foreach (var tenant in live)
            {
                if (serves.TryGetValue(tenant, out var read))
                {
                    kinds.Add((tenant, read));
                }
            }
        }

        var warmFor = new List<string>();

        foreach (var (tenant, read) in kinds)
        {
            try
            {
                warmFor.AddRange(read());
            }
            catch (Exception ex)
            {
                // A preference, never a correctness boundary: an unreadable declaration makes the
                // tenant look cold, which routes the way v3.50 did.
                logger.LogDebug(ex, "On-demand: could not read what '{Tenant}' serves.", tenant);
            }
        }

        return new OnDemandState(
            live.FirstOrDefault(),
            warmFor.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            isSwitching,
            waiting,
            Budgeted ? live : null,
            Budgeted ? options.BudgetMiB : null,
            Budgeted ? (int)Math.Min(held, int.MaxValue) : null);
    }

    /// <summary>
    /// Takes the card for <paramref name="tenant"/>, waiting up to
    /// <see cref="OnDemandOptions.SwitchWaitSeconds"/> for room. Disposing the lease is the only way
    /// to give it back.
    /// </summary>
    /// <exception cref="GpuBusyException">The card had no room for the tenant for the whole wait.</exception>
    public async Task<IAsyncDisposable> AcquireAsync(string tenant, CancellationToken cancellationToken)
    {
        if (!options.Enabled)
        {
            return NoLease.Instance;
        }

        Waiter waiter;

        lock (gate)
        {
            if (waiters.Count == 0)
            {
                if (holders.TryGetValue(tenant, out var holding) && !holding.Releasing)
                {
                    Join(holding, 1);
                    return new Lease(this, tenant);
                }

                if (!holders.ContainsKey(tenant) && Fits(tenant, holders.Keys))
                {
                    Take(tenant, 1);
                    return new Lease(this, tenant);
                }
            }

            waiter = new Waiter(tenant);
            waiters.AddLast(waiter);

            // Idle tenants with nothing in flight: nobody else is going to start their release.
            Pump();
        }

        logger.LogInformation(
            "On-demand: '{Tenant}' is waiting for the GPU, which '{Holders}' holds.",
            tenant,
            Describe());

        try
        {
            await waiter.Granted.Task.WaitAsync(TimeSpan.FromSeconds(Math.Max(0, options.SwitchWaitSeconds)), time, cancellationToken);
            return new Lease(this, tenant);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            bool granted;

            lock (gate)
            {
                granted = !waiters.Remove(waiter);

                // It may have been the head that everybody behind it was waiting on.
                if (!granted)
                {
                    Pump();
                }
            }

            if (granted)
            {
                // Granted in the same instant it gave up: the count was already taken for it.
                Release(tenant);
            }

            if (ex is OperationCanceledException)
            {
                throw;
            }

            throw new GpuBusyException(Budgeted
                ? $"this node runs its GPU on demand (Node:OnDemand) and '{Describe()}' held the room '{tenant}' needs ({Need(tenant)} of {options.BudgetMiB} MiB) for the whole {options.SwitchWaitSeconds}s wait; '{tenant}' was not started"
                : $"this node runs its GPU on demand (Node:OnDemand) and '{Describe()}' held it for the whole {options.SwitchWaitSeconds}s wait; '{tenant}' was not started");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync();

        Task[] last;

        lock (gate)
        {
            foreach (var holding in holders.Values)
            {
                CancelLinger(holding);
            }

            last = pending.ToArray();
        }

        try
        {
            await Task.WhenAll(last).WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "On-demand release did not finish during shutdown");
        }

        lifetime.Dispose();
    }

    private void Release(string tenant)
    {
        lock (gate)
        {
            if (!holders.TryGetValue(tenant, out var holding))
            {
                return;
            }

            holding.Active--;

            if (holding.Active > 0)
            {
                return;
            }

            // Its use ends now: a tenant busy for an hour was not "used" an hour ago.
            holding.LastUse = ++uses;

            if (waiters.Count > 0)
            {
                Pump();
            }

            if (holding.Releasing || holding.Active > 0)
            {
                return;
            }

            var delay = TimeSpan.FromSeconds(Math.Max(0, options.ReleaseAfterSeconds));

            if (delay == TimeSpan.Zero)
            {
                BeginRelease(tenant, holding);
                return;
            }

            CancelLinger(holding);
            var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            holding.Linger = cts;
            _ = LingerAsync(tenant, holding, delay, cts);
        }
    }

    private async Task LingerAsync(string tenant, Holding holding, TimeSpan delay, CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(delay, time, cts.Token);

            lock (gate)
            {
                if (ReferenceEquals(holding.Linger, cts)
                    && holding.Active == 0
                    && !holding.Releasing
                    && holders.TryGetValue(tenant, out var current)
                    && ReferenceEquals(current, holding))
                {
                    holding.Linger = null;
                    BeginRelease(tenant, holding);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(holding.Linger, cts))
                {
                    holding.Linger = null;
                }
            }

            cts.Dispose();
        }
    }

    /// <summary>
    /// Caller holds <see cref="gate"/>. Admits waiters from the head of the line while they fit, and
    /// when the head does not, releases just enough idle tenants to make room for it. The head is
    /// never stepped over (187 D2): a smaller tenant admitted behind it takes the room it waits for.
    /// </summary>
    private void Pump()
    {
        while (waiters.First is { } head)
        {
            var tenant = head.Value.Tenant;

            if (holders.TryGetValue(tenant, out var holding))
            {
                if (holding.Releasing)
                {
                    // It comes back once its release ends, which pumps again.
                    return;
                }

                Join(holding, GrantAll(tenant));
                continue;
            }

            if (Fits(tenant, holders.Keys))
            {
                Take(tenant, GrantAll(tenant));
                continue;
            }

            // Room already on its way back is counted before anything more is released for it.
            var staying = holders.Where(pair => !pair.Value.Releasing).ToList();

            if (Fits(tenant, staying.Select(pair => pair.Key)))
            {
                return;
            }

            var victims = new List<(string Tenant, Holding Holding)>();

            foreach (var (candidate, idle) in staying
                         .Where(pair => pair.Value.Active == 0)
                         .OrderBy(pair => Rank(pair.Key))
                         .ThenBy(pair => pair.Value.LastUse)
                         .Select(pair => (pair.Key, pair.Value)))
            {
                victims.Add((candidate, idle));

                if (Fits(tenant, Remaining(staying, victims)))
                {
                    // The first ones taken may have been too small to matter once a larger one had
                    // to go too: each is kept if the head still fits without freeing it, the
                    // worth-keeping ones (taken last) asked first.
                    for (var i = victims.Count - 1; i >= 0; i--)
                    {
                        var without = victims.Where((_, index) => index != i).ToList();

                        if (Fits(tenant, Remaining(staying, without)))
                        {
                            victims = without;
                        }
                    }

                    foreach (var (name, victim) in victims)
                    {
                        BeginRelease(name, victim);
                    }

                    return;
                }
            }

            // Not enough of it is idle. Releasing what is would cost those tenants their warmth and
            // still not admit the head; the next lease to end pumps again.
            return;
        }
    }

    private static IEnumerable<string> Remaining(
        List<KeyValuePair<string, Holding>> staying,
        List<(string Tenant, Holding Holding)> victims) =>
        staying.Select(pair => pair.Key).Except(victims.Select(victim => victim.Tenant), StringComparer.Ordinal);

    /// <summary>Caller holds <see cref="gate"/>. Removes every waiter for <paramref name="tenant"/>, granted together.</summary>
    private int GrantAll(string tenant)
    {
        var granted = 0;
        var node = waiters.First;

        while (node is not null)
        {
            var following = node.Next;

            if (node.Value.Tenant == tenant)
            {
                waiters.Remove(node);
                node.Value.Granted.TrySetResult();
                granted++;
            }

            node = following;
        }

        return granted;
    }

    private void Join(Holding holding, int count)
    {
        holding.Active += count;
        holding.LastUse = ++uses;
        CancelLinger(holding);
    }

    private void Take(string tenant, int count)
    {
        var beside = Live().ToArray();
        holders[tenant] = new Holding { Active = count, LastUse = ++uses };

        if (beside.Length == 0)
        {
            logger.LogInformation("On-demand: '{Tenant}' takes the GPU.", tenant);
        }
        else
        {
            logger.LogInformation("On-demand: '{Tenant}' takes the GPU beside '{Beside}'.", tenant, string.Join("', '", beside));
        }

        RaiseChanged();
    }

    /// <summary>Caller holds <see cref="gate"/>, and nothing of <paramref name="tenant"/>'s is in flight.</summary>
    private void BeginRelease(string tenant, Holding holding)
    {
        CancelLinger(holding);
        holding.Releasing = true;
        pending.RemoveAll(task => task.IsCompleted);
        pending.Add(ReleaseAsync(tenant));
        RaiseChanged();
    }

    private async Task ReleaseAsync(string tenant)
    {
        // Off the caller's stack: a release is an HTTP call to Ollama or a process exit, and the
        // lease that triggered it is being disposed inside somebody's request.
        await Task.Yield();

        Func<CancellationToken, Task>? release;

        lock (gate)
        {
            releasers.TryGetValue(tenant, out release);
        }

        if (release is not null)
        {
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(60));
                await release(deadline.Token);
                logger.LogInformation("On-demand: '{Tenant}' released the GPU.", tenant);
            }
            catch (Exception ex)
            {
                // Logged and moved past: a release that failed must not wedge the card for
                // every other service. The next tenant may meet an OOM, which names itself.
                logger.LogWarning(ex, "On-demand: '{Tenant}' did not release the GPU cleanly.", tenant);
            }
        }

        lock (gate)
        {
            holders.Remove(tenant);
            RaiseChanged();
            Pump();
        }
    }

    /// <summary>Caller holds <see cref="gate"/>. Tenants on the card and not being released, most recently used first.</summary>
    private IEnumerable<string> Live() => holders
        .Where(pair => !pair.Value.Releasing)
        .OrderByDescending(pair => pair.Value.LastUse)
        .Select(pair => pair.Key);

    private string Describe()
    {
        lock (gate)
        {
            var names = holders.Keys.ToArray();
            return names.Length == 0 ? "nothing" : string.Join("', '", names);
        }
    }

    /// <summary>
    /// Whether <paramref name="tenant"/> fits beside <paramref name="present"/>. With no budget every
    /// tenant needs the whole card, so it fits only on an empty one — v3.147's single owner.
    /// </summary>
    private bool Fits(string tenant, IEnumerable<string> present)
    {
        if (!Budgeted)
        {
            return !present.Any();
        }

        var used = present.Sum(other => (long)Need(other));
        return used + Need(tenant) <= options.BudgetMiB;
    }

    /// <summary>The tenant's declared figure; none, or no budget, is the whole card (187 D3).</summary>
    private int Need(string tenant)
    {
        if (!Budgeted)
        {
            return 0;
        }

        var figure = Share(tenant)?.VramMiB ?? 0;
        return figure > 0 ? Math.Min(figure, options.BudgetMiB) : options.BudgetMiB;
    }

    private int Rank(string tenant) => Math.Max(0, OnDemandClasses.RankOf(Share(tenant)?.Class));

    private OnDemandTenantOptions? Share(string tenant)
    {
        if (tenant == Backends.OnDemandBackend.Tenant)
        {
            return options.Backend;
        }

        const string tool = "tool:";

        return tenant.StartsWith(tool, StringComparison.Ordinal)
            && options.Tools is { } tools
            && tools.TryGetValue(tenant[tool.Length..], out var share)
                ? share
                : null;
    }

    /// <summary>
    /// Off the caller's stack by construction: every transition is decided under <see cref="gate"/>,
    /// and a handler that sends a heartbeat must not run inside it.
    /// </summary>
    private void RaiseChanged()
    {
        if (Changed is { } handler)
        {
            ThreadPool.QueueUserWorkItem(static state => ((Action)state!).Invoke(), handler);
        }
    }

    private static void CancelLinger(Holding holding)
    {
        if (holding.Linger is null)
        {
            return;
        }

        holding.Linger.Cancel();
        holding.Linger = null;
    }

    private sealed class Holding
    {
        public int Active { get; set; }

        public long LastUse { get; set; }

        public bool Releasing { get; set; }

        public CancellationTokenSource? Linger { get; set; }
    }

    private sealed class Waiter(string tenant)
    {
        public string Tenant { get; } = tenant;

        public TaskCompletionSource Granted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Lease(GpuArbiter arbiter, string tenant) : IAsyncDisposable
    {
        private int disposed;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                arbiter.Release(tenant);
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class NoLease : IAsyncDisposable
    {
        public static readonly NoLease Instance = new();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>
/// Another service held the card for the whole on-demand wait. Rendered as the same <c>503</c> +
/// <c>Retry-After</c> as every other saturation refusal on this node.
/// </summary>
public sealed class GpuBusyException(string message) : InvalidOperationException(message);

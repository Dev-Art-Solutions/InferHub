using InferHub.Shared.Contracts;
using InferHub.Shared.Ingestion;
using InferHub.Shared.Vector;
using InferHub.Shared.Vector.Storage;
using InferHub.Node.Backends;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace InferHub.Node.Configuration;

/// <remarks>
/// The configuration is optional so the validator can be unit-tested on its own; absent, nothing
/// has turned solo mode on, which is exactly what the both-off check below wants to know.
/// </remarks>
public sealed class CoordinatorOptionsValidator(IConfiguration? configuration = null)
    : IValidateOptions<CoordinatorOptions>
{
    public ValidateOptionsResult Validate(string? name, CoordinatorOptions options)
    {
        var failures = new List<string>();

        if (!options.Enabled)
        {
            // A node that neither joins a mesh nor serves its own clients does nothing at all, and
            // nothing is never what was meant. Read straight from configuration rather than through
            // IOptions<LocalApiOptions>: an options validator resolving another options monitor
            // during ValidateOnStart is how you get a cycle that only shows up at boot.
            var solo = configuration?
                .GetSection(LocalApiOptions.SectionName)
                .GetValue<bool>(nameof(LocalApiOptions.Enabled)) ?? false;

            if (!solo)
            {
                failures.Add(
                    $"{CoordinatorOptions.SectionName}:{nameof(CoordinatorOptions.Enabled)} and {LocalApiOptions.SectionName}:{nameof(LocalApiOptions.Enabled)} are both false, so this node would neither join a mesh nor serve anyone. Turn one of them on.");
            }

            // Everything below is about reaching a coordinator. There isn't one.
            return failures.Count == 0
                ? ValidateOptionsResult.Success
                : ValidateOptionsResult.Fail(failures);
        }

        // Endpoints falls back to Url, so validating the resolved list covers both shapes and
        // cannot let a typo in an HA list boot a node that then silently only ever reaches one hub.
        var endpoints = options.Endpoints.Count > 0
            ? nameof(CoordinatorOptions.Endpoints)
            : nameof(CoordinatorOptions.Url);

        if (options.ResolvedEndpoints().Count == 0 || options.ResolvedEndpoints().Any(string.IsNullOrWhiteSpace))
        {
            failures.Add($"{CoordinatorOptions.SectionName}:{endpoints} must be set.");
        }

        foreach (var endpoint in options.ResolvedEndpoints().Where(e => !string.IsNullOrWhiteSpace(e)))
        {
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                failures.Add(
                    $"{CoordinatorOptions.SectionName}:{endpoints} must be absolute http(s) URLs (got '{endpoint}').");
            }
        }

        if (options.HeartbeatInterval <= TimeSpan.Zero)
        {
            failures.Add(
                $"{CoordinatorOptions.SectionName}:{nameof(CoordinatorOptions.HeartbeatInterval)} must be positive (got {options.HeartbeatInterval}).");
        }

        if (options.ModelRefreshInterval <= TimeSpan.Zero)
        {
            failures.Add(
                $"{CoordinatorOptions.SectionName}:{nameof(CoordinatorOptions.ModelRefreshInterval)} must be positive (got {options.ModelRefreshInterval}).");
        }

        if (options.RetryDelay <= TimeSpan.Zero)
        {
            failures.Add(
                $"{CoordinatorOptions.SectionName}:{nameof(CoordinatorOptions.RetryDelay)} must be positive (got {options.RetryDelay}).");
        }

        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }
}

public sealed class NodeOptionsValidator : IValidateOptions<NodeOptions>
{
    public ValidateOptionsResult Validate(string? name, NodeOptions options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.Name))
        {
            failures.Add($"{NodeOptions.SectionName}:{nameof(NodeOptions.Name)} must be set.");
        }

        if (options.MaxConcurrency is { } cap && cap < 1)
        {
            failures.Add(
                $"{NodeOptions.SectionName}:{nameof(NodeOptions.MaxConcurrency)} must be >= 1 when set (got {cap}).");
        }

        if (options.ModelSlots is { } slots && slots < 1)
        {
            failures.Add(
                $"{NodeOptions.SectionName}:{nameof(NodeOptions.ModelSlots)} must be >= 1 when set (got {slots}).");
        }

        // Phase 175 D3: a mistyped account would earn for nobody, and look as if it worked.
        if (options.Community.Enabled && !string.IsNullOrWhiteSpace(options.Community.Account)
            && InferHub.Shared.Community.AccountId.Normalize(options.Community.Account) is null)
        {
            failures.Add(
                $"{NodeOptions.SectionName}:Community:Account '{options.Community.Account}' is not a community account (ih1…, 42 characters; its last ones are a check). Copy it again, or leave it empty for one made here.");
        }

        // Phase 113: a mode nothing understands would be a node that shares while its owner thinks it does not.
        if (!SharingOptions.Modes.Contains(options.Sharing.Mode?.Trim().ToLowerInvariant()))
        {
            failures.Add(
                $"{NodeOptions.SectionName}:Sharing:Mode must be one of {string.Join(", ", SharingOptions.Modes)} (got '{options.Sharing.Mode}').");
        }

        if (options.Sharing.IdleSeconds < 0)
        {
            failures.Add($"{NodeOptions.SectionName}:Sharing:IdleSeconds must be >= 0 (got {options.Sharing.IdleSeconds}).");
        }

        // Phase 120: a cap below one would refuse every install while looking like a setting that allows them.
        if (options.Management.MaxModelGiB is { } maxModel && maxModel < 1)
        {
            failures.Add($"{NodeOptions.SectionName}:Management:MaxModelGiB must be >= 1 when set (got {maxModel}).");
        }

        if (options.Management.KeepFreeGiB < 0)
        {
            failures.Add($"{NodeOptions.SectionName}:Management:KeepFreeGiB must be >= 0 (got {options.Management.KeepFreeGiB}).");
        }

        // Phase 116: hours that do not parse would be a node sharing at hours its owner did not write.
        Control.SharingHours.Parse(options.Sharing.Hours, options.Sharing.TimeZone, out var hoursError);

        if (hoursError is not null)
        {
            failures.Add($"{NodeOptions.SectionName}:Sharing:Hours/TimeZone: {hoursError}");
        }

        if (options.Sharing.DailyNetworkMinutes is < 0 or > 1440 * 64)
        {
            failures.Add($"{NodeOptions.SectionName}:Sharing:DailyNetworkMinutes must be 0 (no allowance) or a number of minutes (got {options.Sharing.DailyNetworkMinutes}).");
        }

        // Phase 117: a name in both lists is an owner who said two things; Exclude would win, silently.
        var both = options.Sharing.Models.Include
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .Intersect(options.Sharing.Models.Exclude.Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => name.Trim()), StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (both.Length > 0)
        {
            failures.Add($"{NodeOptions.SectionName}:Sharing:Models: {string.Join(", ", both)} is both in Include and in Exclude; name a model in one of them.");
        }

        // A typo here is silent by construction — capability kinds are open strings on the wire
        // (phase-40 D1), so "chatt" disables nothing and the box quietly keeps taking the traffic
        // the operator meant to move off it. Names are checked; the wire is still not.
        foreach (var disabled in options.Capabilities.Disabled)
        {
            if (!CapabilityKinds.IsWellKnown(disabled?.Trim()))
            {
                failures.Add(
                    $"{NodeOptions.SectionName}:Capabilities:Disabled contains '{disabled}', which is not a capability this release knows. Expected one of: {CapabilityKinds.Chat}, {CapabilityKinds.Embed}, {CapabilityKinds.Transcribe}, {CapabilityKinds.Speak}, {CapabilityKinds.Image}, {CapabilityKinds.ImageEdit}, {CapabilityKinds.Video}, {CapabilityKinds.VideoEdit}, {CapabilityKinds.LipSync}, {CapabilityKinds.Rerank}.");
            }
        }

        // Disabling both of the backend's kinds leaves a node that can be routed for nothing —
        // the phase-37 D10 shape. Note this is not the same as a node with no models (a
        // vector-store-only node, phase-39 D10): that one declares nothing because it holds
        // nothing, which is honest. This one holds models and refuses every use of them.
        if (options.Capabilities.IsDisabled(CapabilityKinds.Chat)
            && options.Capabilities.IsDisabled(CapabilityKinds.Embed))
        {
            failures.Add(
                $"{NodeOptions.SectionName}:Capabilities:Disabled turns off both '{CapabilityKinds.Chat}' and '{CapabilityKinds.Embed}', which is every kind of work this node's backend can do. Leave one on.");
        }

        // Phase 48. A reserve at or above the budget is not a strict configuration, it is one that
        // can never admit anything — every model refused, at startup, with arithmetic nobody typed
        // on purpose. Refusing the config is the only place this is cheap to notice.
        if (options.Vram.BudgetMiB > 0 && options.Vram.ReserveMiB >= options.Vram.BudgetMiB)
        {
            failures.Add(
                $"{NodeOptions.SectionName}:Vram:{nameof(VramOptions.ReserveMiB)} is {options.Vram.ReserveMiB} and {NodeOptions.SectionName}:Vram:{nameof(VramOptions.BudgetMiB)} is {options.Vram.BudgetMiB}, which leaves nothing for a model. The reserve is what is held back for the inference backend and the display; it must be less than the budget.");
        }

        if (options.Vram.BudgetMiB < 0 || options.Vram.ReserveMiB < 0)
        {
            failures.Add(
                $"{NodeOptions.SectionName}:Vram figures are in MiB and cannot be negative (budget {options.Vram.BudgetMiB}, reserve {options.Vram.ReserveMiB}).");
        }

        ValidateResourceLimits(options.ResourceLimits, failures);

        if (options.OnDemand.ReleaseAfterSeconds < 0 || options.OnDemand.SwitchWaitSeconds < 0)
        {
            failures.Add(
                $"{NodeOptions.SectionName}:OnDemand:{nameof(OnDemandOptions.ReleaseAfterSeconds)} and {nameof(OnDemandOptions.SwitchWaitSeconds)} are seconds and cannot be negative (got {options.OnDemand.ReleaseAfterSeconds} and {options.OnDemand.SwitchWaitSeconds}).");
        }

        ValidateOnDemandBudget(options.OnDemand, failures);

        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }

    /// <summary>
    /// Phase 187. Every figure here is a number its owner reads back to decide what the card does, so
    /// one that would be ignored fails startup rather than being ignored: a share with no budget, a
    /// budget with on-demand off, a share larger than the card, a class word nobody defined.
    /// </summary>
    private static void ValidateOnDemandBudget(OnDemandOptions options, List<string> failures)
    {
        var prefix = $"{NodeOptions.SectionName}:OnDemand";

        if (options.BudgetMiB < 0)
        {
            failures.Add($"{prefix}:BudgetMiB is the card's size in MiB and cannot be negative (got {options.BudgetMiB}).");
            return;
        }

        var shares = new List<(string Key, OnDemandTenantOptions Share)> { ($"{prefix}:Backend", options.Backend ?? new()) };
        shares.AddRange((options.Tools ?? new()).Select(pair => ($"{prefix}:Tools:{pair.Key}", pair.Value ?? new OnDemandTenantOptions())));

        if (options.BudgetMiB > 0 && !options.Enabled)
        {
            failures.Add($"{prefix}:BudgetMiB is {options.BudgetMiB} but {prefix}:Enabled is false, so nothing reads it. Turn on-demand on, or remove the budget.");
        }

        foreach (var (key, share) in shares)
        {
            if (share.VramMiB < 0)
            {
                failures.Add($"{key}:VramMiB cannot be negative (got {share.VramMiB}).");
            }
            else if (share.VramMiB > 0 && options.BudgetMiB == 0)
            {
                failures.Add($"{key}:VramMiB is {share.VramMiB} but {prefix}:BudgetMiB is 0, so every service still takes the whole card. Set BudgetMiB to the card's size, or remove the figure.");
            }
            else if (options.BudgetMiB > 0 && share.VramMiB > options.BudgetMiB)
            {
                failures.Add($"{key}:VramMiB ({share.VramMiB}) is more than {prefix}:BudgetMiB ({options.BudgetMiB}); a service that cannot fit on the card can never start.");
            }

            if (OnDemandClasses.RankOf(share.Class) < 0)
            {
                failures.Add($"{key}:Class '{share.Class}' is not one of interactive, normal, background.");
            }
        }
    }

    /// <summary>Phase 82. Percentages are checked; the platform gap (GPU on Windows, hard cap
    /// elsewhere) is a logged warning at startup, not a refusal — an operator who deploys the same
    /// config across a mixed-OS fleet must not have it rejected on the boxes where a sub-feature
    /// happens not to apply.</summary>
    private static void ValidateResourceLimits(ResourceLimitOptions options, List<string> failures)
    {
        const string prefix = NodeOptions.SectionName + ":ResourceLimits:";

        if (options.MaxCpuPercent is { } cpu && (cpu < 1 || cpu > 100))
        {
            failures.Add($"{prefix}{nameof(ResourceLimitOptions.MaxCpuPercent)} must be between 1 and 100 when set (got {cpu}).");
        }

        if (options.MaxGpuPercent is { } gpu && (gpu < 1 || gpu > 100))
        {
            failures.Add($"{prefix}{nameof(ResourceLimitOptions.MaxGpuPercent)} must be between 1 and 100 when set (got {gpu}).");
        }

        if (options.HardCpuCapPercent is { } hard && (hard < 1 || hard > 100))
        {
            failures.Add($"{prefix}{nameof(ResourceLimitOptions.HardCpuCapPercent)} must be between 1 and 100 when set (got {hard}).");
        }

        if (options.PollInterval <= TimeSpan.Zero)
        {
            failures.Add($"{prefix}{nameof(ResourceLimitOptions.PollInterval)} must be positive (got {options.PollInterval}).");
        }

        if (options.SustainedPolls < 1)
        {
            failures.Add($"{prefix}{nameof(ResourceLimitOptions.SustainedPolls)} must be >= 1 (got {options.SustainedPolls}).");
        }

        if (options.RecoverPolls < 1)
        {
            failures.Add($"{prefix}{nameof(ResourceLimitOptions.RecoverPolls)} must be >= 1 (got {options.RecoverPolls}).");
        }

        // Phase 102. A runtime name nobody runs is a typo, and a limit written against a typo is a
        // limit that silently does not exist — the one failure a ceiling must not have.
        foreach (var (name, engine) in options.Engines)
        {
            var key = $"{prefix}Engines:{name}:";

            if (EngineLimitGroups.Normalize(name) is null)
            {
                failures.Add($"{prefix}Engines:{name} names no runtime; use one of {string.Join(", ", EngineLimitGroups.All)}.");
                continue;
            }

            if (engine.CpuPercent is { } cpuLimit && (cpuLimit < 1 || cpuLimit > 100))
            {
                failures.Add($"{key}{nameof(EngineLimitOptions.CpuPercent)} must be between 1 and 100 when set (got {cpuLimit}).");
            }

            foreach (var (field, value) in new[] { (nameof(EngineLimitOptions.Cores), engine.Cores), (nameof(EngineLimitOptions.MemoryMiB), engine.MemoryMiB), (nameof(EngineLimitOptions.VramMiB), engine.VramMiB) })
            {
                if (value is < 1)
                {
                    failures.Add($"{key}{field} must be at least 1 when set (got {value}).");
                }
            }

            if (!EngineLimitOptions.TryParseGpus(engine.Gpus, out _))
            {
                failures.Add($"{key}{nameof(EngineLimitOptions.Gpus)} must be GPU indexes separated by commas (\"0,1\") or \"none\" (got '{engine.Gpus}').");
            }
        }
    }
}

/// <summary>
/// Guards the tool runtime's keys (phase 41). Everything here is inert while
/// <c>Tools:Enabled</c> is false, which is the default and therefore almost every deployment.
/// </summary>
public sealed class ToolOptionsValidator : IValidateOptions<ToolOptions>
{
    public ValidateOptionsResult Validate(string? name, ToolOptions options)
    {
        var failures = new List<string>();

        if (options.MaxAttachmentBytes < 1)
        {
            failures.Add(
                $"{ToolOptions.SectionName}:{nameof(ToolOptions.MaxAttachmentBytes)} must be positive (got {options.MaxAttachmentBytes}).");
        }

        if (options.QueueMaxWaitSeconds < 0)
        {
            failures.Add(
                $"{ToolOptions.SectionName}:{nameof(ToolOptions.QueueMaxWaitSeconds)} must be zero or more (got {options.QueueMaxWaitSeconds}).");
        }

        // Phase 53. Zero is off. Anything else must be at least the buffered ceiling: a streamed
        // ceiling *below* it is a configuration whose only possible effect is to confuse — the
        // request would be too large to stream and small enough to buffer at the same time.
        if (options.MaxStreamedBytes < 0)
        {
            failures.Add(
                $"{ToolOptions.SectionName}:{nameof(ToolOptions.MaxStreamedBytes)} must be zero (off) or positive (got {options.MaxStreamedBytes}).");
        }
        else if (options.MaxStreamedBytes > 0 && options.MaxStreamedBytes < options.MaxAttachmentBytes)
        {
            failures.Add(
                $"{ToolOptions.SectionName}:{nameof(ToolOptions.MaxStreamedBytes)} ({options.MaxStreamedBytes}) is below " +
                $"{ToolOptions.SectionName}:{nameof(ToolOptions.MaxAttachmentBytes)} ({options.MaxAttachmentBytes}); " +
                "the streamed ceiling is the higher of the two, and one below it can only ever refuse a request the buffered path would have taken.");
        }

        if (options.MaxStartAttempts < 1)
        {
            failures.Add(
                $"{ToolOptions.SectionName}:{nameof(ToolOptions.MaxStartAttempts)} must be >= 1 (got {options.MaxStartAttempts}).");
        }

        if (options.Image.ResidentRecipes < 1)
        {
            failures.Add(
                $"{ToolOptions.SectionName}:Image:{nameof(ImageToolOptions.ResidentRecipes)} must be >= 1 (got {options.Image.ResidentRecipes}); a worker that may hold no model can serve nothing.");
        }

        if (!(options.Image.LipSync.Sharpen is >= 0 and <= 1))
        {
            // Refused rather than clamped: 7 meant 0.7 or it meant "a lot", and either guess is ours, not the owner's.
            failures.Add(
                $"{ToolOptions.SectionName}:Image:LipSync:{nameof(LipSyncToolOptions.Sharpen)} must be between 0 (off, the default) " +
                $"and 1 (got {options.Image.LipSync.Sharpen.ToString(System.Globalization.CultureInfo.InvariantCulture)}).");
        }

        if (!InferHub.Shared.Images.SeamRepairModes.IsCeiling(options.Image.SeamRepair))
        {
            // Refused rather than read as `off`, because the two mistakes it catches are opposite:
            // "blends" is a typo for a permission somebody meant to grant, and a value nobody
            // recognises silently granting nothing is how an operator concludes the feature is
            // broken. The valid set is four words; naming them costs a line.
            failures.Add(
                $"{ToolOptions.SectionName}:Image:{nameof(ImageToolOptions.SeamRepair)} is " +
                $"'{options.Image.SeamRepair}'; it must be 'off' (the default), 'blend', 'diffuse' or 'any'.");
        }

        foreach (var voice in options.Speech.RequestedVoices().Where(voice => !SpeechToolOptions.IsVoiceId(voice)))
        {
            // Refused at boot rather than skipped in the worker's log: the id becomes a file name,
            // and '../x' is either a typo or somebody testing whether it does.
            failures.Add(
                $"{ToolOptions.SectionName}:Speech:{nameof(SpeechToolOptions.Voices)} contains '{voice}'; a voice id is " +
                "letters, digits, '_' and '-' only (e.g. bg_BG-dimitar-medium).");
        }

        foreach (var (key, value) in new[]
                 {
                     (nameof(ToolOptions.RestartWindow), options.RestartWindow),
                     (nameof(ToolOptions.RestartBackoff), options.RestartBackoff),
                     (nameof(ToolOptions.RecoveryProbeInterval), options.RecoveryProbeInterval),
                     (nameof(ToolOptions.MaintenanceInterval), options.MaintenanceInterval)
                 })
        {
            if (value <= TimeSpan.Zero)
            {
                failures.Add($"{ToolOptions.SectionName}:{key} must be positive (got {value}).");
            }
        }

        // Blank entries are counted out everywhere below, and that is a decision (phase 42).
        //
        // A list that arrives from an image's environment cannot have an element *removed* — the
        // only thing an operator can do to `Tools__Allowed__1` is set it to "". Counting a blank as
        // a named tool made the `:tools` image impossible to run with tools off, or with only one
        // of the two: `-e Tools__Enabled=false` failed startup with "Allowed names 2 tool(s)",
        // and there was no second command that would have helped. Found by trying to use the
        // published image as an ordinary chat node.
        //
        // Nothing is hidden by accepting it: a manifest that is not in the list is still loaded and
        // still logged by name as "not started", which is the signal the strict check was standing
        // in for.
        var named = options.Allowed.Count(id => !string.IsNullOrWhiteSpace(id));

        if (!options.Enabled)
        {
            // Allowing tools without enabling them is a common half-configuration, and it is
            // silent: the operator reads their own Allowed list back and concludes it is on.
            if (named > 0)
            {
                failures.Add(
                    $"{ToolOptions.SectionName}:{nameof(ToolOptions.Allowed)} names {named} tool(s) but {ToolOptions.SectionName}:{nameof(ToolOptions.Enabled)} is false, so none of them can run. Turn it on, or clear the list (an entry set to \"\" is ignored, which is how you clear one that came from an image).");
            }

            return Result(failures);
        }

        if (string.IsNullOrWhiteSpace(options.ManifestDirectory))
        {
            failures.Add($"{ToolOptions.SectionName}:{nameof(ToolOptions.ManifestDirectory)} must be set.");
        }

        if (string.IsNullOrWhiteSpace(options.ScratchDirectory))
        {
            failures.Add($"{ToolOptions.SectionName}:{nameof(ToolOptions.ScratchDirectory)} must be set.");
        }

        // `Enabled` with nothing named stays legal: it is a documented way to stage a rollout, and
        // the runtime says so at boot. The blank-entry refusal that used to live here is gone for
        // the reason above — it was the only way to drop a tool an image had named.

        // Deliberately NOT a failure: an enabled runtime with an empty Allowed list runs nothing,
        // and that is a legitimate way to stage a rollout — the runtime is registered, the
        // manifests on disk are read and reported, and the operator turns tools on one id at a
        // time. ProcessToolRuntime says so at startup rather than the host refusing to boot.
        return Result(failures);
    }

    private static ValidateOptionsResult Result(List<string> failures) =>
        failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
}

/// <summary>
/// Only bites when <c>Backend:Type</c> is one of the four upstream types — an Ollama node has no
/// upstream to configure. A node that boots and then 500s on every job it is handed is worse than a
/// node that refuses to boot and says which key is missing.
/// </summary>
/// <remarks>
/// <para>
/// Phase 67 gave it two more jobs. <b>The projection conflict</b> (67 D3): <c>Upstream:</c> and the
/// pre-67 <c>OpenAi:</c> both bind onto one options object with <c>Upstream:</c> layered second, so
/// a key written in both with different values would be resolved by binder order — which upstream
/// receives a prompt is not that kind of decision, so it is a startup failure naming both paths
/// (65 D1's rule, one host over).
/// </para>
/// <para>
/// <b>The vendor allowlist</b> (67 D5): OpenRouter lists 419 model ids and Gemini around fifty,
/// embed-only and image ones among them. A node that reported the catalogue would be telling the hub
/// it can chat with an image model, so <c>openrouter</c>, <c>anthropic</c> and <c>gemini</c> require
/// one. <c>openai</c> deliberately does not — it is usually one vLLM serving one model, and every
/// such deployment since v2.4 has an empty allowlist.
/// </para>
/// </remarks>
public sealed class UpstreamBackendOptionsValidator(
    IOptions<BackendOptions> backend,
    IOptions<NodeOptions> node,
    IConfiguration configuration)
    : IValidateOptions<UpstreamBackendOptions>
{
    public ValidateOptionsResult Validate(string? name, UpstreamBackendOptions options)
    {
        var type = backend.Value.Normalized();

        // Phase 103: a chatgpt node reads ChatGpt:, not Upstream: — there is nothing here for it.
        if (type is BackendOptions.Ollama or BackendOptions.ChatGpt)
        {
            return ValidateOptionsResult.Success;
        }

        var failures = new List<string>();

        if (!backend.Value.IsUpstream())
        {
            failures.Add(
                $"{BackendOptions.SectionName}:{nameof(BackendOptions.Type)} is '{type}', which is not a backend this "
                + $"release knows. Supported: {BackendOptions.Ollama}, {string.Join(", ", BackendOptions.UpstreamTypes)}, {BackendOptions.ChatGpt}.");

            return ValidateOptionsResult.Fail(failures);
        }

        foreach (var key in ConflictingKeys())
        {
            failures.Add(
                $"{UpstreamBackendOptions.LegacySectionName}:{key} and {UpstreamBackendOptions.SectionName}:{key} "
                + "are both set and disagree. Keep one — the pre-v3.35 section still binds, and "
                + "which upstream receives a prompt is not decided by which of two sections was written last.");
        }

        var baseUrl = options.ResolvedBaseUrl(type);

        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            failures.Add(
                $"{UpstreamBackendOptions.SectionName}:{nameof(UpstreamBackendOptions.BaseUrl)} must be set when "
                + $"{BackendOptions.SectionName}:{nameof(BackendOptions.Type)}={type}.");
        }
        else if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            failures.Add(
                $"{UpstreamBackendOptions.SectionName}:{nameof(UpstreamBackendOptions.BaseUrl)} must be an absolute http(s) URL (got '{baseUrl}').");
        }

        if (options.TimeoutSeconds <= 0)
        {
            failures.Add(
                $"{UpstreamBackendOptions.SectionName}:{nameof(UpstreamBackendOptions.TimeoutSeconds)} must be greater than zero (got {options.TimeoutSeconds}).");
        }

        if (options.MaxTokens <= 0)
        {
            failures.Add(
                $"{UpstreamBackendOptions.SectionName}:{nameof(UpstreamBackendOptions.MaxTokens)} must be greater than zero (got {options.MaxTokens}).");
        }

        // Either section is the operator's sentence: Node:Models is the fleet-wide filter this node
        // has had since phase 9, and naming the models there is just as explicit as naming them here.
        if (backend.Value.IsVendor()
            && Named(options.Models) == 0
            && Named(node.Value.Models) == 0)
        {
            failures.Add(
                $"{UpstreamBackendOptions.SectionName}:{nameof(UpstreamBackendOptions.Models)}:Include (or "
                + $"{NodeOptions.SectionName}:{nameof(NodeOptions.Models)}:Include) must name at least one model when "
                + $"{BackendOptions.SectionName}:{nameof(BackendOptions.Type)}={type}. A cloud vendor's catalogue is "
                + "tens or hundreds of models this node cannot serve, and reporting all of them tells the "
                + "coordinator to route anything here.");
        }

        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }

    private static int Named(ModelFilterOptions filter)
        => filter.Include.Count(entry => !string.IsNullOrWhiteSpace(entry));

    /// <summary>
    /// Keys present in both sections with different literal values. Read from configuration rather
    /// than from the bound object, because by the time it is bound the loser is gone.
    /// </summary>
    private IEnumerable<string> ConflictingKeys()
    {
        var legacy = configuration.GetSection(UpstreamBackendOptions.LegacySectionName);
        var current = configuration.GetSection(UpstreamBackendOptions.SectionName);

        foreach (var (key, value) in legacy.AsEnumerable(makePathsRelative: true))
        {
            if (value is null)
            {
                continue;
            }

            var other = current[key];

            if (other is not null && !string.Equals(other, value, StringComparison.Ordinal))
            {
                yield return key;
            }
        }
    }
}

public sealed class OllamaOptionsValidator : IValidateOptions<OllamaOptions>
{
    public ValidateOptionsResult Validate(string? name, OllamaOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.Endpoint))
        {
            return ValidateOptionsResult.Fail(
                $"{OllamaOptions.SectionName}:{nameof(OllamaOptions.Endpoint)} must be set.");
        }

        if (!Uri.TryCreate(options.Endpoint, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return ValidateOptionsResult.Fail(
                $"{OllamaOptions.SectionName}:{nameof(OllamaOptions.Endpoint)} must be an absolute http(s) URL (got '{options.Endpoint}').");
        }

        if (options.RequestTimeout <= TimeSpan.Zero)
        {
            return ValidateOptionsResult.Fail(
                $"{OllamaOptions.SectionName}:{nameof(OllamaOptions.RequestTimeout)} must be greater than zero (got '{options.RequestTimeout}').");
        }

        return ValidateOptionsResult.Success;
    }
}

/// <summary>
/// Only bites when solo mode is switched on, for the same reason the supervisor's validator does.
/// </summary>
public sealed class LocalApiOptionsValidator : IValidateOptions<LocalApiOptions>
{
    public ValidateOptionsResult Validate(string? name, LocalApiOptions options)
    {
        if (!options.Enabled)
        {
            return ValidateOptionsResult.Success;
        }

        var failures = new List<string>();
        var addresses = options.SplitUrls();

        if (addresses.Count == 0)
        {
            failures.Add(
                $"{LocalApiOptions.SectionName}:{nameof(LocalApiOptions.Urls)} must be set when solo mode is on.");
        }

        foreach (var address in addresses)
        {
            // Through LocalApiOptions.TryParse, NOT Uri.TryCreate: Kestrel accepts `http://+:8080`
            // and `http://*:8080` and Uri does not. Validating with Uri alone refused to start the
            // shipped container, where exactly that form is the default — see the remarks on
            // TryParse. This check must stay Kestrel's idea of an address, not System.Uri's.
            if (!LocalApiOptions.TryParse(address, out _, out _))
            {
                failures.Add(
                    $"{LocalApiOptions.SectionName}:{nameof(LocalApiOptions.Urls)} must be absolute http(s) URLs (got '{address}').");
            }
        }

        // The one that matters. A keyless inference API reachable from a LAN hands arbitrary
        // compute on somebody's GPU to anyone who can reach the port, and the first sign of it is a
        // bill or a melted card. Deliberately stricter than phase-35 D4's warn-don't-refuse: there
        // the alternative was overruling an operator about their own network and the exposure was
        // data they had already chosen to store; here the default is safe and the dangerous
        // configuration has to be asked for by name.
        if (addresses.Count > 0
            && !options.BindsLoopbackOnly()
            && options.ApiKeys.Count(key => !string.IsNullOrWhiteSpace(key)) == 0
            && !options.AllowAnonymous)
        {
            failures.Add(
                $"{LocalApiOptions.SectionName}:{nameof(LocalApiOptions.Urls)} is not loopback ('{options.Urls}'), so the local API would serve inference to anything that can reach it. Set {LocalApiOptions.SectionName}:{nameof(LocalApiOptions.ApiKeys)}, or set {LocalApiOptions.SectionName}:{nameof(LocalApiOptions.AllowAnonymous)}=true if that network is genuinely trusted.");
        }

        if (options.MaxWaitSeconds <= 0)
        {
            failures.Add(
                $"{LocalApiOptions.SectionName}:{nameof(LocalApiOptions.MaxWaitSeconds)} must be greater than zero (got {options.MaxWaitSeconds}).");
        }

        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }
}

/// <summary>
/// Only bites when solo retrieval is switched on (phase 38), and the first thing it checks is the
/// one that is not about a value at all.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Retrieval in solo mode requires that there is no coordinator.</strong> Design rule 4:
/// <em>one source of truth per deployment, and node replicas are only ever derived from it — never
/// a second authority.</em> A meshed node already holds derived copies of the hub's collections
/// (phase-15 replicas, on disk, maintained by the hub pushing down). Give that same process an
/// <em>authoritative</em> store of its own and there are two vector authorities inside one node: a
/// locally ingested document is invisible to the fleet, a collection name that exists in both
/// places has two different sets of chunks under it, and the hub's replication will overwrite a
/// collection the operator believes they own.
/// </para>
/// <para>
/// It refuses rather than quietly disabling, which is the opposite of what phase-36 D1 does for the
/// supervisor — and deliberately so. A disabled supervisor costs an operational nicety; retrieval
/// silently switched off is <em>grounding</em> silently switched off, and the node then answers
/// confidently, fluently and ungrounded with no signal at all. That is the exact failure phase-31
/// D4 and phase-37 D8 exist to prevent.
/// </para>
/// </remarks>
public sealed class LocalRetrievalOptionsValidator(IConfiguration? configuration = null)
    : IValidateOptions<LocalRetrievalOptions>
{
    public ValidateOptionsResult Validate(string? name, LocalRetrievalOptions options)
    {
        if (!options.Enabled)
        {
            return ValidateOptionsResult.Success;
        }

        var failures = new List<string>();

        // Read straight from configuration rather than through IOptions<CoordinatorOptions>, for the
        // reason CoordinatorOptionsValidator already documents: an options validator resolving
        // another options monitor during ValidateOnStart is a cycle that only shows up at boot.
        // Absent configuration means the default, and Coordinator:Enabled defaults to true.
        var meshed = configuration?
            .GetSection(CoordinatorOptions.SectionName)
            .GetValue<bool?>(nameof(CoordinatorOptions.Enabled)) ?? true;

        // Phase 114, D1/D2: a private corpus is a third store, its own directory, reachable only locally — allowed
        // meshed, because nothing the hub writes reaches it. Without the opt-in, 38 D1 stands exactly as written.
        if (meshed && options.Private)
        {
            var replicas = configuration?.GetSection(VectorReplicaOptions.SectionName)
                .GetValue<string>(nameof(VectorReplicaOptions.ReplicaDirectory)) ?? new VectorReplicaOptions().ReplicaDirectory;

            if (!string.IsNullOrWhiteSpace(options.DataDirectory) && Overlaps(options.DataDirectory, replicas))
            {
                failures.Add(
                    $"{LocalRetrievalOptions.SectionName}:{nameof(LocalRetrievalOptions.DataDirectory)} ('{options.DataDirectory}') is, or is inside, {VectorReplicaOptions.SectionName}:{nameof(VectorReplicaOptions.ReplicaDirectory)} ('{replicas}'). A private corpus needs a directory of its own: the coordinator's replicas are written there.");
            }
        }
        else if (meshed)
        {
            failures.Add(
                $"{LocalRetrievalOptions.SectionName}:{nameof(LocalRetrievalOptions.Enabled)} is true while {CoordinatorOptions.SectionName}:{nameof(CoordinatorOptions.Enabled)} is also true. A meshed node already holds vector replicas derived from its coordinator, and a second, authoritative store in the same process would be a second source of truth for the same collection names. Set {CoordinatorOptions.SectionName}:{nameof(CoordinatorOptions.Enabled)}=false to run this node standalone with its own corpus, or set {LocalRetrievalOptions.SectionName}:{nameof(LocalRetrievalOptions.Enabled)}=false and ingest into the coordinator instead.");
        }

        var solo = configuration?
            .GetSection(LocalApiOptions.SectionName)
            .GetValue<bool>(nameof(LocalApiOptions.Enabled)) ?? false;

        if (!solo)
        {
            failures.Add(
                $"{LocalRetrievalOptions.SectionName}:{nameof(LocalRetrievalOptions.Enabled)} is true but {LocalApiOptions.SectionName}:{nameof(LocalApiOptions.Enabled)} is false, so nothing would ever reach it — retrieval is served over the local API. Turn solo mode on.");
        }

        if (string.IsNullOrWhiteSpace(options.DataDirectory))
        {
            failures.Add(
                $"{LocalRetrievalOptions.SectionName}:{nameof(LocalRetrievalOptions.DataDirectory)} must be set.");
        }

        if (!DistanceMetricExtensions.TryParse(options.Distance, out _))
        {
            failures.Add(
                $"{LocalRetrievalOptions.SectionName}:{nameof(LocalRetrievalOptions.Distance)} must be one of 'cosine', 'dot', 'l2' (got '{options.Distance}').");
        }

        if (options.SnapshotEveryOps < 1)
        {
            failures.Add(
                $"{LocalRetrievalOptions.SectionName}:{nameof(LocalRetrievalOptions.SnapshotEveryOps)} must be >= 1 (got {options.SnapshotEveryOps}).");
        }

        if (string.IsNullOrWhiteSpace(options.DefaultEmbeddingModel))
        {
            failures.Add(
                $"{LocalRetrievalOptions.SectionName}:{nameof(LocalRetrievalOptions.DefaultEmbeddingModel)} must be set.");
        }

        ValidateProvider(options, failures);
        ValidateRetrieval(options.Retrieval, failures);
        ValidateIngestion(options.Ingestion, failures);

        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }

    /// <summary>Whether one directory is the other or inside it, both resolved against the binaries' directory.</summary>
    private static bool Overlaps(string candidate, string other)
    {
        static string Full(string path) =>
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim(), AppContext.BaseDirectory)) + Path.DirectorySeparatorChar;

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return Full(candidate).StartsWith(Full(other), comparison);
    }

    /// <summary>
    /// Phase-44 D2 let a node run <c>local</c> or <c>qdrant</c>. Phase 71 adds <c>postgres</c>: the
    /// reason it was refused before — <c>Npgsql</c> is a package a plain class library cannot carry
    /// — no longer applies, because <c>PostgresVectorStore</c> now lives in the sibling
    /// <c>InferHub.Shared.Postgres</c> project the node references directly. An unrecognised value
    /// still gets a spelling complaint, not silence.
    /// </summary>
    private static void ValidateProvider(LocalRetrievalOptions options, List<string> failures)
    {
        var prefix = $"{LocalRetrievalOptions.SectionName}:{nameof(LocalRetrievalOptions.Provider)}";

        var isPostgres = VectorStoreProviderExtensions.IsPostgres(options.Provider);
        var isQdrant = VectorStoreProviderExtensions.IsQdrant(options.Provider);
        var isLocal = string.Equals(options.Provider?.Trim(), VectorStoreProviderExtensions.Local, StringComparison.OrdinalIgnoreCase);

        if (!isPostgres && !isQdrant && !isLocal)
        {
            failures.Add($"{prefix} must be 'local', 'qdrant' or 'postgres' (got '{options.Provider}').");
            return;
        }

        if (isPostgres)
        {
            if (string.IsNullOrWhiteSpace(options.Postgres.ConnectionString))
            {
                failures.Add(
                    $"{LocalRetrievalOptions.SectionName}:{nameof(LocalRetrievalOptions.Postgres)}:{nameof(PostgresStoreOptions.ConnectionString)} must be set when {prefix} is 'postgres'.");
            }

            // No CredentialRef path for postgres — see LocalRetrievalOptions.Url's remarks: a
            // connection string already carries its own password, and there is nowhere clean to
            // graft a hub-resolved secret onto one written in this node's own configuration.
            if (!string.IsNullOrWhiteSpace(options.CredentialRef))
            {
                failures.Add(
                    $"{LocalRetrievalOptions.SectionName}:{nameof(LocalRetrievalOptions.CredentialRef)} is set but {prefix} is 'postgres', which has no credential-ref path — put the password in {LocalRetrievalOptions.SectionName}:{nameof(LocalRetrievalOptions.Postgres)}:{nameof(PostgresStoreOptions.ConnectionString)} directly.");
            }

            return;
        }

        if (!isQdrant)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(options.Url) && string.IsNullOrWhiteSpace(options.Qdrant.Url))
        {
            failures.Add(
                $"{LocalRetrievalOptions.SectionName}:{nameof(LocalRetrievalOptions.Url)} must be set when {prefix} is 'qdrant'.");
        }

        // A ref that names nothing is a failure here for the same reason it is a refusal when a hub
        // sends one (phase-44 D4): the alternative is a corpus that comes up unauthenticated against
        // somebody's shared Qdrant and says nothing about it.
        if (!string.IsNullOrWhiteSpace(options.CredentialRef)
            && !options.TryResolveCredential(options.CredentialRef, out _))
        {
            failures.Add(
                $"{LocalRetrievalOptions.SectionName}:{nameof(LocalRetrievalOptions.CredentialRef)} names '{options.CredentialRef}', and {LocalRetrievalOptions.SectionName}:{nameof(LocalRetrievalOptions.Credentials)} on this node has no such entry.");
        }
    }

    // The same rules and the same wording as the coordinator's VectorStoreOptionsValidator, against
    // the same options class — only the key prefix differs. A value that is invalid on the hub must
    // not be quietly accepted here.
    private static void ValidateRetrieval(RetrievalOptions retrieval, List<string> failures)
    {
        const string prefix = LocalRetrievalOptions.SectionName + ":Retrieval:";

        if (retrieval.DefaultK < 1)
        {
            failures.Add($"{prefix}{nameof(RetrievalOptions.DefaultK)} must be >= 1 (got {retrieval.DefaultK}).");
        }

        if (retrieval.MaxRecords < retrieval.DefaultK)
        {
            failures.Add($"{prefix}{nameof(RetrievalOptions.MaxRecords)} must be >= DefaultK ({retrieval.DefaultK}, got {retrieval.MaxRecords}).");
        }

        if (retrieval.OnMissing is not "error" and not "passthrough")
        {
            failures.Add($"{prefix}{nameof(RetrievalOptions.OnMissing)} must be 'error' or 'passthrough' (got '{retrieval.OnMissing}').");
        }

        if (string.IsNullOrWhiteSpace(retrieval.Template))
        {
            failures.Add($"{prefix}{nameof(RetrievalOptions.Template)} must be set.");
        }
        else if (!retrieval.Template.Contains("{context}", StringComparison.Ordinal))
        {
            failures.Add($"{prefix}{nameof(RetrievalOptions.Template)} must contain the literal '{{context}}' placeholder.");
        }

        if (!RetrievalModes.TryParse(retrieval.Mode, out _))
        {
            failures.Add($"{prefix}{nameof(RetrievalOptions.Mode)} must be 'vector', 'keyword' or 'hybrid' (got '{retrieval.Mode}').");
        }

        if (retrieval.CandidatesPerBranch < 1)
        {
            failures.Add($"{prefix}{nameof(RetrievalOptions.CandidatesPerBranch)} must be >= 1 (got {retrieval.CandidatesPerBranch}).");
        }

        if (retrieval.Rerank is not "none" and not "llm" and not "cross-encoder")
        {
            failures.Add($"{prefix}{nameof(RetrievalOptions.Rerank)} must be 'none', 'llm' or 'cross-encoder' (got '{retrieval.Rerank}').");
        }

        if (retrieval.RerankCandidates < 1)
        {
            failures.Add($"{prefix}{nameof(RetrievalOptions.RerankCandidates)} must be >= 1 (got {retrieval.RerankCandidates}).");
        }

        if (retrieval.RerankTimeoutSeconds < 1)
        {
            failures.Add($"{prefix}{nameof(RetrievalOptions.RerankTimeoutSeconds)} must be >= 1 (got {retrieval.RerankTimeoutSeconds}).");
        }
    }

    private static void ValidateIngestion(IngestionOptions ingestion, List<string> failures)
    {
        const string prefix = LocalRetrievalOptions.SectionName + ":Ingestion:";

        if (ingestion.MaxChars < 64)
        {
            failures.Add($"{prefix}{nameof(IngestionOptions.MaxChars)} must be >= 64 (got {ingestion.MaxChars}).");
        }

        // Overlap at or above the chunk size means chunk N+1 starts at or before chunk N did: the
        // chunker would never advance and a 1 MB document would spin forever.
        if (ingestion.OverlapChars < 0 || ingestion.OverlapChars >= ingestion.MaxChars)
        {
            failures.Add($"{prefix}{nameof(IngestionOptions.OverlapChars)} must be >= 0 and < MaxChars ({ingestion.MaxChars}, got {ingestion.OverlapChars}).");
        }

        if (ingestion.MaxDocumentBytes < 1)
        {
            failures.Add($"{prefix}{nameof(IngestionOptions.MaxDocumentBytes)} must be >= 1 (got {ingestion.MaxDocumentBytes}).");
        }

        if (ingestion.EmbeddingBatchSize < 1)
        {
            failures.Add($"{prefix}{nameof(IngestionOptions.EmbeddingBatchSize)} must be >= 1 (got {ingestion.EmbeddingBatchSize}).");
        }

        if (ingestion.MaxRetriesPerBatch < 1)
        {
            failures.Add($"{prefix}{nameof(IngestionOptions.MaxRetriesPerBatch)} must be >= 1 (got {ingestion.MaxRetriesPerBatch}).");
        }
    }
}

/// <summary>
/// Only bites when the supervisor is switched on. A node that leaves it off must boot exactly
/// as it did before the feature existed, including past a section somebody half-edited.
/// </summary>
public sealed class OllamaSupervisorOptionsValidator : IValidateOptions<OllamaSupervisorOptions>
{
    public ValidateOptionsResult Validate(string? name, OllamaSupervisorOptions options)
    {
        if (!options.Enabled)
        {
            return ValidateOptionsResult.Success;
        }

        var failures = new List<string>();

        Positive(options.ProbeInterval, nameof(OllamaSupervisorOptions.ProbeInterval));
        Positive(options.ProbeTimeout, nameof(OllamaSupervisorOptions.ProbeTimeout));
        Positive(options.ReadyTimeout, nameof(OllamaSupervisorOptions.ReadyTimeout));
        Positive(options.RestartWindow, nameof(OllamaSupervisorOptions.RestartWindow));
        Positive(options.RestartBackoff, nameof(OllamaSupervisorOptions.RestartBackoff));

        // A probe that outlives its own tick makes the consecutive-failure threshold meaningless:
        // the ticks would overlap and "three in a row" would stop meaning three intervals.
        if (options.ProbeTimeout >= options.ProbeInterval)
        {
            failures.Add(
                $"{OllamaSupervisorOptions.SectionName}:{nameof(OllamaSupervisorOptions.ProbeTimeout)} must be shorter than {nameof(OllamaSupervisorOptions.ProbeInterval)} (got {options.ProbeTimeout} >= {options.ProbeInterval}).");
        }

        if (options.ReadyTimeout <= options.ProbeTimeout)
        {
            failures.Add(
                $"{OllamaSupervisorOptions.SectionName}:{nameof(OllamaSupervisorOptions.ReadyTimeout)} must be longer than {nameof(OllamaSupervisorOptions.ProbeTimeout)} (got {options.ReadyTimeout} <= {options.ProbeTimeout}).");
        }

        if (options.UnhealthyThreshold < 1)
        {
            failures.Add(
                $"{OllamaSupervisorOptions.SectionName}:{nameof(OllamaSupervisorOptions.UnhealthyThreshold)} must be >= 1 (got {options.UnhealthyThreshold}).");
        }

        if (options.MaxRestartAttempts < 1)
        {
            failures.Add(
                $"{OllamaSupervisorOptions.SectionName}:{nameof(OllamaSupervisorOptions.MaxRestartAttempts)} must be >= 1 (got {options.MaxRestartAttempts}).");
        }

        if (!string.IsNullOrWhiteSpace(options.InstallUrl)
            && (!Uri.TryCreate(options.InstallUrl, UriKind.Absolute, out var installUri)
                || (installUri.Scheme != Uri.UriSchemeHttp && installUri.Scheme != Uri.UriSchemeHttps)))
        {
            failures.Add(
                $"{OllamaSupervisorOptions.SectionName}:{nameof(OllamaSupervisorOptions.InstallUrl)} must be an absolute http(s) URL when set (got '{options.InstallUrl}').");
        }

        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);

        void Positive(TimeSpan value, string key)
        {
            if (value <= TimeSpan.Zero)
            {
                failures.Add(
                    $"{OllamaSupervisorOptions.SectionName}:{key} must be greater than zero (got {value}).");
            }
        }
    }
}

/// <summary>
/// Validates <c>Images:*</c> on a node (phase 56), through the same pure check the coordinator's
/// validator runs.
/// </summary>
/// <remarks>
/// Two validators over one shared check, rather than one shared validator: a plain options class in
/// <c>InferHub.Shared</c> cannot see <c>IValidateOptions&lt;T&gt;</c> without a package (rule 2,
/// 38 D3), and what must not diverge is <em>which values are legal</em> — which is the part that
/// lives in <see cref="InferHub.Shared.Images.ImageJobOptions.TryValidate"/>.
/// </remarks>
public sealed class ImageEdgeOptionsValidator : IValidateOptions<InferHub.Shared.Images.ImageEdgeOptions>
{
    public ValidateOptionsResult Validate(string? name, InferHub.Shared.Images.ImageEdgeOptions options) =>
        options.Jobs.TryValidate(out var error)
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(error);
}

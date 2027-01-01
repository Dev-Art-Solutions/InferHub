using System.Globalization;
using InferHub.Shared.Contracts;
using InferHub.Shared.Images;

namespace InferHub.Node.Configuration;

/// <summary>
/// The node's tool runtime (phase 41): child processes the node spawns, supervises, talks to over
/// a line protocol, and restarts when they die.
/// </summary>
/// <remarks>
/// <para>
/// <b>Opt in twice, and the second key is a list rather than a boolean</b> (D2).
/// <see cref="Enabled"/> consents to the feature existing; <see cref="Allowed"/> names the
/// manifests that may actually start. A manifest on disk that is not in the list is loaded, logged
/// and never run — nothing is discovered-and-executed.
/// </para>
/// <para>
/// The two keys are not redundant, and phase 43 is why: a coordinator will be able to turn a
/// node's capabilities on and off, and <see cref="Allowed"/> is <b>the ceiling it can never
/// raise</b>. One boolean would collapse "the operator enabled tools" and "the hub may run any tool
/// present on this box" into a single consent, which is a coordinator compromise away from
/// fleet-wide RCE. Same shape as <c>Ollama:Supervisor:Enabled</c> vs <c>AutoInstall</c>
/// (phase-36 D6), <c>Auth:Clients[].Collections</c> (phase-31 D1) and <c>Fallback:ModelMap</c>
/// (phase-22 D5): the list <em>is</em> the grant.
/// </para>
/// </remarks>
public sealed class ToolOptions
{
    public const string SectionName = "Tools";

    /// <summary>
    /// Default <c>false</c>. With it off the node registers <c>NoToolRuntime</c>, spawns nothing,
    /// declares no tool capability, and is byte-identical in behaviour to v3.8.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The manifest ids this node may run. Empty means none — which, with
    /// <see cref="Enabled"/> on, is a configuration that does nothing and says so at startup.
    /// </summary>
    public List<string> Allowed { get; set; } = new();

    /// <summary>Where manifests are read from. Relative paths resolve against the working directory.</summary>
    public string ManifestDirectory { get; set; } = "tools";

    /// <summary>
    /// Where per-request scratch directories are created (D5). The node writes attachments here and
    /// deletes the directory in a <c>finally</c>, always.
    /// </summary>
    /// <remarks>
    /// <b>The fifth instance of the container permissions trap</b> (phase-21 D7, phase-30 D3,
    /// phase-38 D4, phase-39 D7): under <c>USER app</c> a default of <c>./data/...</c> resolves to
    /// <c>/app/data</c>, which that user cannot write. The default stays relative so a bare-metal
    /// or Windows node works out of the box, and the images set
    /// <c>Tools__ScratchDirectory=/data/tools/scratch</c> explicitly under the existing
    /// <c>chown app:app /data</c>.
    /// </remarks>
    public string ScratchDirectory { get; set; } = Path.Combine("data", "tools", "scratch");

    /// <summary>The attachment ceiling; over it is a 413 at the edge (phase-40 D4).</summary>
    public long MaxAttachmentBytes { get; set; } = ToolAttachmentLimits.DefaultMaxBytes;

    /// <summary>
    /// The ceiling for an attachment that arrives as a pulled stream instead of as bytes on the job
    /// (phase 53). <b>Zero is off, and off is the default</b> — a node that changes no config
    /// declares nothing new, is routed exactly as v3.20 was, and refuses exactly what it did.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Setting it is what makes this node declare <c>SupportsStreamedAttachments</c>, which is what
    /// a hub filters on before sending it a streamed job (phase-53 D5). One key, so an operator
    /// cannot end up with a node that advertises a capability it will then refuse to exercise.
    /// </para>
    /// <para>
    /// It is enforced <em>here</em> as well as at the hub's edge, for phase-41 D2's reason: the box
    /// that accepts an upload is not the box that has to write it to disk, and each is entitled to
    /// its own answer about what fits. Over it, the job fails naming this key — the node does not
    /// half-write a file and hope.
    /// </para>
    /// </remarks>
    public long MaxStreamedBytes { get; set; }

    /// <summary>Whether this node can take a streamed attachment at all — one key, one answer.</summary>
    public bool SupportsStreamedAttachments => MaxStreamedBytes > 0;

    /// <summary>
    /// Whether a worker may fetch model weights it does not have (phase 42, D4). Default
    /// <c>false</c>; the <c>:tools</c> image sets it <c>true</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It is a <em>third</em> opt-in, and the third one is not redundant with the first two for the
    /// same reason the second was not redundant with the first (phase-41 D2, phase-36 D6):
    /// <c>Enabled</c> consents to running tools, <c>Allowed</c> consents to running <em>these</em>
    /// tools, and this consents to one of them reaching the internet from a box whose operator may
    /// have deliberately air-gapped it. Whisper auto-downloads its weights on first use, which is
    /// exactly the reach phase-39 D7 refused to do at boot.
    /// </para>
    /// <para>
    /// The <c>:tools</c> image sets it true because a tools image that cannot fetch a model is
    /// furniture, and choosing that image <em>is</em> the consent — the same reasoning by which the
    /// <c>:ollama</c> image sets <c>Ollama__Supervisor__Enabled=true</c> and a bare node does not.
    /// With it off, a worker that needs missing weights fails the <b>job</b> with a message naming
    /// this key and the exact pre-fetch command; the node keeps serving everything else.
    /// </para>
    /// </remarks>
    public bool AllowModelDownload { get; set; }

    /// <summary>Image generation (phase 46). Inert unless an image worker is loaded.</summary>
    public ImageToolOptions Image { get; set; } = new();

    /// <summary>Speech voices to fetch (phase 90). Inert unless the piper worker is loaded.</summary>
    public SpeechToolOptions Speech { get; set; } = new();

    /// <summary>
    /// What the node tells every worker about itself. Stated into the child's environment rather
    /// than inherited — the environment is cleared first (phase-41 D3), so this is the only way a
    /// consent flag reaches a worker, and a worker cannot pick one up by accident.
    /// </summary>
    /// <param name="modelBudgetMiB">
    /// What <c>Node:Vram:BudgetMiB</c> leaves for models once the reserve is taken off, or 0 when no
    /// budget was declared. Phase 60: without it the worker <em>prefetches weights the node has
    /// already refused</em> — an operator running the default catalogue on a 24 GB card was queued
    /// for a ~75 GB download of <c>wan-t2v-14b-720p</c>, a recipe the node had announced at startup
    /// it would never offer. The licence grant below has been defence in depth since phase 48; this
    /// is the same treatment for the other gate, and it is the fetch planner that needed it.
    /// </param>
    public IReadOnlyDictionary<string, string> WorkerEnvironment(int modelBudgetMiB = 0)
    {
        var environment = BaseWorkerEnvironment();

        // Absent rather than zero when nothing was declared (phase-28 D5): a worker reading "0"
        // would have to guess whether that means "no card" or "nobody said", and the two answers
        // are opposite. No variable means no gate, which is what a node with no budget does too.
        if (modelBudgetMiB > 0)
        {
            environment["INFERHUB_IMAGE_VRAM_BUDGET_MIB"] =
                modelBudgetMiB.ToString(CultureInfo.InvariantCulture);
        }

        // Only when it is set. An empty HF_TOKEN is not the same as no HF_TOKEN to
        // `huggingface_hub`: it sends the blank one and gets a 401 on a repo that would have been
        // readable anonymously, which reads as "the model is gone" rather than "your token is empty".
        if (!string.IsNullOrWhiteSpace(Image.HuggingFaceToken))
        {
            environment["HF_TOKEN"] = Image.HuggingFaceToken.Trim();
        }

        return environment;
    }

    private Dictionary<string, string> BaseWorkerEnvironment() => new(StringComparer.Ordinal)
    {
        ["INFERHUB_ALLOW_MODEL_DOWNLOAD"] = AllowModelDownload ? "1" : "0",

        // Phase 46. A diffusion worker decides for itself whether it may run on a CPU, and it can
        // only do that if the node tells it — the environment is cleared before spawn, so an
        // operator's key would otherwise never reach the process that has to honour it.
        ["INFERHUB_IMAGE_REQUIRE_GPU"] = Image.RequireGpu ? "1" : "0",
        ["INFERHUB_IMAGE_ALLOW_SLOW_CPU"] = Image.AllowSlowCpu ? "1" : "0",

        // Phase 191, D4. Stated either way, like the licence grant: the worker is the lock on the process that would
        // put words in somebody's mouth, and a consent that never reaches it is enforced nowhere that counts.
        ["INFERHUB_IMAGE_LIPSYNC"] = Image.LipSync.Enabled ? "1" : "0",
        ["INFERHUB_IMAGE_LIPSYNC_SHARPEN"] = Image.LipSync.Sharpen.ToString(CultureInfo.InvariantCulture),
        ["INFERHUB_IMAGE_RECIPES"] = Image.WorkerRecipePath(),

        // Phase 48. The licence grant reaches the worker the same way, and for the same reason: it
        // is DEFENCE IN DEPTH rather than a duplicate. The node refuses to declare an unaccepted
        // recipe so the hub never routes at one; the worker refuses to download or load it, which is
        // the lock on the process that would actually do those things. A solo caller naming the
        // recipe directly meets the second one.
        ["INFERHUB_IMAGE_ACCEPTED_LICENSES"] = string.Join(
            ",",
            Image.AcceptedLicenses.Where(entry => !string.IsNullOrWhiteSpace(entry)).Select(entry => entry.Trim())),

        ["INFERHUB_IMAGE_RESIDENT_RECIPES"] = Math.Max(1, Image.ResidentRecipes).ToString(CultureInfo.InvariantCulture),

        // Phase 49. Invariant culture, always: a decimal comma reaches the worker as a string it
        // parses to something else or not at all, and the failure would only appear on a Bulgarian
        // or German host — the same locale bug PrometheusFormatter and the guidance header already
        // guard against.
        ["INFERHUB_IMAGE_SEAM_WARN_THRESHOLD"] = Image.SeamWarnThreshold.ToString(CultureInfo.InvariantCulture),

        // Phase 55. The ceiling the request chooses within, stated into the environment for the same
        // reason the licence grant is: this is the process that would actually spend the steps, and
        // a consent that never reaches it is not enforced anywhere that counts.
        ["INFERHUB_IMAGE_SEAM_REPAIR"] = SeamRepairModes.Normalise(Image.SeamRepair),

        // Phase 90. Stated even when empty, like the licence grant: "nobody named a voice" is the
        // default, and a worker must not be able to tell it apart from a variable that got lost.
        ["INFERHUB_SPEECH_VOICES"] = string.Join(",", Speech.RequestedVoices())
    };

    /// <summary>
    /// How long a request waits for a free worker before it is refused. Past it: <c>503</c> +
    /// <c>Retry-After</c> — the same status and header as the hub's <c>RequestQueue</c>
    /// (phase-25 D5) and solo mode's concurrency gate (phase-37 D9), so a client's retry logic
    /// behaves identically whichever limit it hit.
    /// </summary>
    public int QueueMaxWaitSeconds { get; set; } = 30;

    /// <summary>
    /// How long a worker gets to honour a <c>cancel</c> frame before it is terminated and restarted
    /// (phase 47, D3). Default 20s.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Killing first would be simpler and is wrong.</b> A diffusion worker holds weights that took
    /// tens of seconds to load — SDXL today, and twelve to twenty gigabytes taking a minute or more
    /// once the catalogue grows. Killing it to abandon one job punishes the <em>next</em> caller for
    /// the first one's change of mind, and the punishment gets worse with every model added.
    /// </para>
    /// <para>
    /// Past this budget the worker is by definition not cooperating, and phase-41 deviation 6's
    /// instinct applies unchanged: terminate, release the slot only once the process is gone, and
    /// start a fresh one. The two are complementary cases rather than a contradiction.
    /// </para>
    /// </remarks>
    public int CancelGraceSeconds { get; set; } = 20;

    /// <summary>
    /// The restart budget, lifted from <c>Ollama:Supervisor</c> (phase-36 D4) rather than
    /// re-derived. Past the budget a pool stops starting workers, logs once at Error, withdraws its
    /// capabilities, and keeps probing — so a tool that recovers is noticed and one that does not
    /// cannot spin.
    /// </summary>
    public int MaxStartAttempts { get; set; } = 3;

    public TimeSpan RestartWindow { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Wait before the second and later attempts in a window; doubles each time.</summary>
    public TimeSpan RestartBackoff { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How often a pool that has given up tries one worker anyway. The probe deliberately does not
    /// consume the budget — it <em>is</em> the probe — and a success resets everything.
    /// </summary>
    public TimeSpan RecoveryProbeInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>How often idle workers are retired and pools are probed.</summary>
    public TimeSpan MaintenanceInterval { get; set; } = TimeSpan.FromSeconds(30);

    public bool IsAllowed(string toolId) =>
        Allowed.Any(allowed => string.Equals(allowed?.Trim(), toolId, StringComparison.OrdinalIgnoreCase));

    public string ResolvedManifestDirectory() => Path.GetFullPath(ManifestDirectory);

    public string ResolvedScratchDirectory() => Path.GetFullPath(ScratchDirectory);
}

/// <summary>
/// <c>Tools:Image</c> — the keys an image worker honours (phase 46). Every one of them is read by
/// the <em>worker</em>; the node's job is to state them into the child's environment, because the
/// environment is cleared before spawn (phase-41 D3) and nothing else would reach it.
/// </summary>
/// <remarks>
/// The node deliberately learns nothing about diffusion. Rule 1's shape one level out: the runtime
/// knows how to start a process, write a line and read a line, and which of those lines mean
/// "cuda" is the worker's business (phase-41 D1).
/// </remarks>
public sealed class ImageToolOptions
{
    /// <summary>
    /// Default <c>true</c>: an image worker refuses to start when no CUDA device is reachable, and
    /// says why and which key to unset.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is <b>phase-35 D4 vs phase-37 D4</b>, applied to a number. A tool that loads happily on
    /// a CPU and then serves four-minute requests is not a slow feature, it is a node the fleet will
    /// keep routing to: the hub sees a healthy capability and every caller pays for the discovery.
    /// A refusal at startup costs one log line and is read by the person who can fix it.
    /// </para>
    /// <para>
    /// Unset it and only recipes the worker marks <c>cpuViable</c> are declared — SD 1.5 and its 4-step
    /// LCM (v3.56) at 512², and not SDXL at 1024². <see cref="AllowSlowCpu"/> is the third step for an operator who has read
    /// both numbers and wants the slow one anyway: their hardware, their call, with a warning per
    /// job.
    /// </para>
    /// </remarks>
    public bool RequireGpu { get; set; } = true;

    /// <summary>Declare CPU-hostile recipes on a CPU-only box anyway. Off, and loud when on.</summary>
    public bool AllowSlowCpu { get; set; }

    /// <summary>
    /// <c>Tools:Image:LipSync</c> (phase 191, D4). Off: no lip-sync recipe is offered, fetched or run, whatever licence
    /// was accepted. A lip sync moves a real person's mouth, so the feature waits for the owner's yes, and every request
    /// must still state that the people in the clip agreed.
    /// </summary>
    public LipSyncToolOptions LipSync { get; set; } = new();

    /// <summary>
    /// Licence ids this operator has read and accepted (phase 48, D5). A recipe whose
    /// <c>license.permissive</c> is not <c>true</c> is <b>loaded, logged by name and not started</b>
    /// unless its licence id appears here.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is the fourth opt-in and it is not redundant with the other three.</b>
    /// <c>Tools:Enabled</c> consents to the feature, <c>Tools:Allowed</c> consents to <em>these
    /// tools</em>, <c>Tools:AllowModelDownload</c> consents to reaching the internet — and none of
    /// them says "and I accept the Stability AI Non-Commercial Research Community License". None of
    /// this is legal advice; it is a refusal to make a licence decision on the operator's behalf and
    /// silently, which is the only part of it that is ours to get right.
    /// </para>
    /// <para>
    /// <b>A list, not a boolean</b>, for phase-41 D2's reason exactly: <c>sd35-medium</c> is free for
    /// most people who will run it and <c>sdxl-turbo</c> is not usable commercially at all, so a
    /// single <c>AcceptNonPermissiveLicenses=true</c> would let somebody who read one licence enable
    /// both. Per item, or the grant means nothing.
    /// </para>
    /// <para>
    /// <b>It names licence ids rather than recipe ids.</b> What is being accepted is a licence — you
    /// read it once and it covers every model under it — and the key's name says so. The refusal
    /// prints the exact string to add and a link to the text.
    /// </para>
    /// </remarks>
    public List<string> AcceptedLicenses { get; set; } = new();

    /// <summary>
    /// How many recipes may be resident on the card at once (phase 48, D3). Default <b>1</b>.
    /// </summary>
    /// <remarks>
    /// A box with 48 GB genuinely can hold SDXL and FLUX together and should not thrash. The default
    /// is 1 for phase-41 D4's reason: the expensive default is the one nobody realises they chose,
    /// and two multi-gigabyte pipelines on one card is an out-of-memory error at the worst possible
    /// moment. Raising it is knowing.
    /// </remarks>
    public int ResidentRecipes { get; set; } = 1;

    /// <summary>
    /// A Hugging Face read token, for a <b>gated</b> repository (phase 48). Empty by default.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It has to be a key rather than an inherited variable, and that is phase-41 D3 rather than an
    /// oversight: the node <em>clears</em> the child's environment before spawn, so
    /// <c>docker run -e HF_TOKEN=…</c> reaches the node and stops there. Stating it here is the only
    /// way it reaches the process that needs it, and it is the same shape
    /// <c>INFERHUB_ALLOW_MODEL_DOWNLOAD</c> already has.
    /// </para>
    /// <para>
    /// It is a <em>separate thing</em> from <see cref="AcceptedLicenses"/>, and conflating them
    /// would be wrong in both directions: accepting a licence tells <b>this node</b> it may run a
    /// model, and a token is how <b>Hugging Face</b> decides whether to hand the weights over. Of
    /// what ships, only <c>sd35-medium</c> needs one.
    /// </para>
    /// </remarks>
    public string? HuggingFaceToken { get; set; }

    /// <summary>
    /// Above this, an equirectangular render carries a <c>seam</c> warning (phase 49, D5). Default
    /// <c>0.08</c>; <c>0</c> or less turns the warning off without turning the measurement off.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>It is a warning and never a failure</b>, which is phase-35 D4 against phase-37 D4 one more
    /// time: a slightly visible seam is the operator's own problem and their own aesthetic judgement,
    /// and failing a two-minute job over a metric threshold would be the tool overriding the person
    /// about a picture only they can see. And it is never <em>repaired</em> — a repair is a second
    /// generation pass the caller did not ask for, did not pay attention to, and would be billed for.
    /// </para>
    /// <para>
    /// The worker measures it either way, so the number is on every equirectangular result whatever
    /// this is set to. Only the warning is thresholded.
    /// </para>
    /// </remarks>
    public double SeamWarnThreshold { get; set; } = 0.08;

    /// <summary>
    /// Which seam repairs this node permits a caller to ask for (phase 55, D1). Default
    /// <c>off</c>: <c>off</c> | <c>blend</c> | <c>diffuse</c> | <c>any</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Two gates, and this is the ceiling.</b> The caller names a mechanism on
    /// <c>X-InferHub-Image-Seam-Repair</c> and this decides whether they may have it — phase-41 D2's
    /// shape one level down, where <c>Tools:Allowed</c> is a ceiling the hub can never raise. It is
    /// <c>off</c> by default, so a deployment that changes no configuration cannot be made to spend a
    /// single step by a header alone, and the refusal names this key.
    /// </para>
    /// <para>
    /// <b><c>diffuse</c> does not imply <c>blend</c></b>, and that is not an oversight — see
    /// <see cref="SeamRepairModes"/>. The values name mechanisms rather than tiers, because an
    /// operator who considers a feathered band worse than an honest seam needs to be able to permit
    /// only the real repair. <c>any</c> is how "both" is said.
    /// </para>
    /// <para>
    /// It is <b>not</b> a threshold and no threshold reaches it. <see cref="SeamWarnThreshold"/>
    /// decides whether a result is <em>warned</em> about; nothing anywhere decides on somebody's
    /// behalf that a picture is worth a second pass (phase-49 D5, the half of it that survives).
    /// </para>
    /// </remarks>
    public string SeamRepair { get; set; } = SeamRepairModes.Off;

    /// <summary>Whether a licence id has been accepted. A blank entry never counts.</summary>
    public bool AcceptsLicense(string licenseId) =>
        AcceptedLicenses.Any(entry => !string.IsNullOrWhiteSpace(entry)
            && string.Equals(entry.Trim(), licenseId, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Where model recipes are read from. Empty means the worker's own default, which in the
    /// <c>:diffusion</c> image is <c>/opt/inferhub/recipes</c>.
    /// </summary>
    /// <remarks>
    /// A recipe is a <em>model</em>; a manifest is a <em>tool</em>. They are two files on purpose
    /// (phase-46 D3): the manifest is the operator's ceiling and is what <c>Tools:Allowed</c> names,
    /// while recipes are a catalogue the tool reads. Collapsing them would make every new model a
    /// new entry in <c>Tools:Allowed</c>, and a phase-43 profile could then not enable a model
    /// without the operator having pre-named it — which is the wrong ceiling: the operator consented
    /// to running the diffusion tool, and which of its models are on is exactly what a profile is
    /// for.
    /// </remarks>
    public string? RecipeDirectory { get; set; }

    /// <summary>
    /// Phase 121: where the node writes a recipe it derived for a model the owner installed from a link — beside, never
    /// over, <see cref="RecipeDirectory"/>, which the image ships. Unset: <c>&lt;Node:DataDirectory&gt;/recipes</c> (the
    /// composition fills it in), so on the container it is on the <c>/data</c> volume and survives an update.
    /// </summary>
    public string? AddedRecipeDirectory { get; set; }

    /// <summary>The directories recipes are read from, shipped first: what the node's catalogue and the worker both read.</summary>
    public IReadOnlyList<string> RecipeDirectories() =>
        new[] { RecipeDirectory, AddedRecipeDirectory }.Where(d => !string.IsNullOrWhiteSpace(d)).Select(d => d!).ToArray();

    /// <summary>
    /// <c>INFERHUB_IMAGE_RECIPES</c>: the shipped directory, then the added one, joined with the platform's path separator.
    /// An empty first entry keeps the worker's own default (<c>/opt/inferhub/recipes</c>), as an unset key always did.
    /// </summary>
    public string WorkerRecipePath() =>
        string.IsNullOrWhiteSpace(AddedRecipeDirectory)
            ? RecipeDirectory ?? string.Empty
            : (RecipeDirectory ?? string.Empty) + Path.PathSeparator + AddedRecipeDirectory;
}

/// <summary>
/// <c>Tools:Speech</c> — the voices the piper worker fetches (phase 90). Read by the worker; the
/// node states them into the child's environment and validates their shape, nothing more.
/// </summary>
/// <summary><c>Tools:Image:LipSync</c> (phase 191). A section rather than a flag, so what follows it has somewhere to go.</summary>
public sealed class LipSyncToolOptions
{
    public bool Enabled { get; set; }

    /// <summary>
    /// v3.152.1. How much of GFPGAN's restored face to mix over the mouth MuseTalk drew, 0..1. <b>0, the default, is
    /// off</b>: the restorer is neither fetched nor loaded and the answer is byte-for-byte what v3.152 made. MuseTalk
    /// draws the face at 256x256 and the mouth comes out soft; 0.7 sharpens it and keeps some of its own texture.
    /// Costs a 350 MB download once, about 0.6 GB more on the card and about 40% more time per frame.
    /// </summary>
    public double Sharpen { get; set; }
}

public sealed class SpeechToolOptions
{
    /// <summary>
    /// Catalogue ids (<c>python/voices/*.json</c>) to fetch into the voice directory when they are
    /// missing. Empty by default, and that is the phase-42 decision kept: <b>no voice is fetched
    /// unless it is named</b>, because a default voice is a default language.
    /// </summary>
    /// <remarks>
    /// Naming a voice says <em>which</em>; <c>Tools:AllowModelDownload</c> still says whether this
    /// box may reach the internet at all, and with it off the worker logs the two URLs instead of
    /// fetching. Every file is checked against the sha256 its catalogue entry pins before it is
    /// renamed into place, so a truncated or substituted download never becomes a voice.
    /// </remarks>
    public List<string> Voices { get; set; } = new();

    /// <summary>Trimmed, blanks dropped (an image's list can only be cleared by setting "").</summary>
    public IEnumerable<string> RequestedVoices() =>
        Voices.Where(voice => !string.IsNullOrWhiteSpace(voice)).Select(voice => voice.Trim()).Distinct(StringComparer.Ordinal);

    /// <summary>
    /// A voice id becomes a file name on the volume, so it is held to the shape Piper's ids have.
    /// The worker checks the same thing; this is the refusal the operator sees at boot.
    /// </summary>
    public static bool IsVoiceId(string voice) =>
        voice.Length > 0 && voice.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
}

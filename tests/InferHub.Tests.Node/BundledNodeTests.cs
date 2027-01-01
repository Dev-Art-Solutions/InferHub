using InferHub.Shared.Contracts;
using InferHub.Node.Backends;
using InferHub.Node.Backends.Supervision;
using InferHub.Node.Configuration;
using InferHub.Shared.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace InferHub.Tests;

/// <summary>
/// Phase 39 — the bundled node image: a node and its Ollama in one container, with a GPU or
/// without one, or with no inference process at all.
/// </summary>
/// <remarks>
/// <para>
/// Two of these read the <c>Dockerfile.ollama</c> itself, which is unusual and deliberate. A
/// packaging phase's real acceptance criteria live in an artifact no unit test can reach, and this
/// repo has shipped four images that were dead on arrival while every test was green. The two
/// lines pinned here are the ones whose loss produces a *silently* wrong image — one that starts,
/// answers, and is fifty times slower than it should be — which is the failure nobody notices.
/// The same reasoning as <c>KestrelsWildcardAddressesAreValidAddresses</c> in phase 37.
/// </para>
/// </remarks>
public class BundledNodeTests
{
    // ---- the CUDA probe (D5) ----------------------------------------------------------------

    [Fact]
    public void TheProbeAnswersWithoutThrowingWhereThereIsNoDriver()
    {
        // Build agents have no NVIDIA driver, and neither do most developer machines. The
        // contract that matters is that asking is *always* safe: this runs on every node at
        // startup, and a probe that threw would turn a diagnostic into an outage.
        var devices = CudaDeviceProbe.Detect();

        if (!devices.Available)
        {
            Assert.Empty(devices.Names);
            Assert.Equal(0, devices.Count);
        }
        else
        {
            // A machine that does have one: the report must be self-consistent rather than
            // "available with nothing in it".
            Assert.NotEmpty(devices.Names);
            Assert.Equal(devices.Names.Count, devices.Count);
            Assert.All(devices.Names, name => Assert.False(string.IsNullOrWhiteSpace(name)));
        }
    }

    [Fact]
    public void TheProbeIsAnsweredOnceAndCached()
    {
        // Nothing hot-plugs a GPU into a running container, and /api/status must not dlopen the
        // driver per request.
        Assert.Equal(CudaDeviceProbe.Current.Available, CudaDeviceProbe.Current.Available);
        Assert.Same(CudaDeviceProbe.Current.Names, CudaDeviceProbe.Current.Names);
    }

    // ---- report vs refusal (D6) -------------------------------------------------------------

    [Fact]
    public async Task WithNoGpuAndNoRequirementTheNodeStartsAnyway()
    {
        // The heart of the phase. CPU is a supported mode — embedding models, small models and a
        // vector-store-only box all run on it — so an image that refused here would make two of
        // its three documented modes impossible.
        var report = new GpuReport(Options.Create(new OllamaOptions()), NullLogger<GpuReport>.Instance);

        await report.StartAsync(CancellationToken.None);
    }

    [Fact]
    public async Task RequireGpuWithNoGpuFailsStartupAndNamesTheFlagAndTheKey()
    {
        if (CudaDeviceProbe.Current.Available)
        {
            // On a machine with a card the refusal cannot fire, and asserting the opposite would
            // make this suite fail on exactly the hardware the phase targets.
            return;
        }

        var report = new GpuReport(
            Options.Create(new OllamaOptions { RequireGpu = true }),
            NullLogger<GpuReport>.Instance);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => report.StartAsync(CancellationToken.None));

        Assert.Contains("Ollama:RequireGpu", error.Message);
        Assert.Contains("--gpus all", error.Message);
    }

    [Fact]
    public void RequireGpuDefaultsToFalseSoNothingEverRefusesByAccident()
        => Assert.False(new OllamaOptions().RequireGpu);

    // ---- start at boot (D4) -----------------------------------------------------------------

    [Fact]
    public async Task StartAtBootStartsOllamaWhenNothingIsListening()
    {
        var (supervisor, probe, control) = Build(o => o.StartAtBoot = true);
        probe.Next = BackendHealth.Unreachable;

        await supervisor.StartAtBootAsync(CancellationToken.None);

        Assert.Contains("start", control.Calls);
    }

    [Fact]
    public async Task StartAtBootDoesNotTouchAWedgedOllama()
    {
        // UnhealthyThreshold exists to avoid misdiagnosing a process that is running-but-slow.
        // Something already answering the port at boot is exactly where guessing costs the most:
        // starting it fails on a bound port and the log then blames the wrong thing.
        var (supervisor, probe, control) = Build(o => o.StartAtBoot = true);
        probe.Next = BackendHealth.Wedged;

        await supervisor.StartAtBootAsync(CancellationToken.None);

        Assert.DoesNotContain("start", control.Calls);
        Assert.DoesNotContain("stop", control.Calls);
    }

    [Fact]
    public async Task StartAtBootLeavesAHealthyOllamaAlone()
    {
        var (supervisor, probe, control) = Build(o => o.StartAtBoot = true);
        probe.Next = BackendHealth.Healthy;

        await supervisor.StartAtBootAsync(CancellationToken.None);

        Assert.Empty(control.Calls);
        Assert.Equal(BackendHealth.Healthy, supervisor.Health);
    }

    // ---- stop on shutdown (D4) --------------------------------------------------------------

    [Fact]
    public async Task ShutdownStopsOnlyTheOllamaThisNodeSpawned()
    {
        var (supervisor, _, control) = Build(o => o.StopOnShutdown = true);

        await supervisor.StopAsync(CancellationToken.None);

        // StopSpawnedAsync, never StopAsync: the by-name sweep is for remedying a wedge, and on
        // the way out anything we did not start is somebody else's server.
        Assert.Contains("stop-spawned", control.Calls);
        Assert.DoesNotContain("stop", control.Calls);
    }

    [Fact]
    public async Task ShutdownLeavesOllamaRunningByDefault()
    {
        var (supervisor, _, control) = Build();

        await supervisor.StopAsync(CancellationToken.None);

        Assert.Empty(control.Calls);
    }

    [Fact]
    public void BothNewSupervisorKeysDefaultToTodaysBehaviour()
    {
        var options = new OllamaSupervisorOptions();

        Assert.False(options.StartAtBoot);
        Assert.False(options.StopOnShutdown);
    }

    // ---- the Dockerfile (D6, D9) ------------------------------------------------------------

    [Fact]
    public void TheBundledImageAsksForTheComputeDriverCapability()
    {
        // THE trap of this phase. The NVIDIA container runtime's default capability set is
        // `utility`, which injects nvidia-smi and NOT libcuda — an image where every diagnostic
        // looks right and inference silently runs on the CPU.
        var dockerfile = BundledDockerfile();

        Assert.Contains("NVIDIA_DRIVER_CAPABILITIES=compute", dockerfile);
        Assert.Contains("NVIDIA_VISIBLE_DEVICES=all", dockerfile);
    }

    [Fact]
    public void TheBundledImagePinsAndVerifiesItsOllama()
    {
        // A floating `latest` means two builds of the same InferHub tag contain different
        // inference engines, which makes "it worked in 3.7.0" unanswerable.
        var dockerfile = BundledDockerfile();

        Assert.Matches(@"ARG OLLAMA_VERSION=\d+\.\d+\.\d+", dockerfile);
        Assert.Matches(@"ARG OLLAMA_SHA256=[0-9a-f]{64}", dockerfile);
        Assert.Contains("sha256sum -c -", dockerfile);
    }

    [Fact]
    public void TheBundledImageDoesNotForceAGpuOrPublishOllamasPort()
    {
        // Comments are stripped: this file explains at length why it does *not* do these things,
        // and a substring match over the prose would fail on the explanation.
        var dockerfile = BundledInstructions();

        // Setting either of these would take away a documented mode: CPU inference, and the
        // guarantee that the container's only surface is the API that requires a key.
        Assert.DoesNotContain("Ollama__RequireGpu", dockerfile);
        Assert.DoesNotContain("EXPOSE", dockerfile);

        // Mode 3 (vector store only) is one key, and it only works because the supervisor is the
        // sole thing in the image that would ever start Ollama.
        Assert.Contains("ENV Ollama__Supervisor__Enabled=true", dockerfile);

        // The model store has to be on the volume, or every `docker run` re-downloads gigabytes.
        Assert.Contains("ENV OLLAMA_MODELS=/data/ollama", dockerfile);
    }

    [Fact]
    public void ThePlainNodeImageStaysFreeOfOllama()
    {
        // Rule 5 survives only because this is a *second artifact*. If the bundle ever leaks into
        // the plain image, every coordinator+node compose stack grows by 4 GB for nothing.
        var plain = File.ReadAllText(Path.Combine(RepoRoot(), "src", "InferHub.Node", "Dockerfile"));

        Assert.DoesNotContain("ollama.com/download", plain);
        Assert.DoesNotContain("NVIDIA", plain);
    }

    // ---- the tools image (phase 42, D3) ------------------------------------------------------

    [Fact]
    public void NeitherOfTheOlderImagesLearnedAboutPython()
    {
        // The third image is a third image for phase-39 D2's reason, restated: ~1.5 GB of Python
        // wheels are in a layer whether a flag is on or off, so a flag would grow every existing
        // deployment for a feature it does not use.
        foreach (var name in new[] { "Dockerfile", "Dockerfile.ollama" })
        {
            var text = File.ReadAllText(Path.Combine(RepoRoot(), "src", "InferHub.Node", name));

            Assert.DoesNotContain("python", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("requirements-tools", text);
            Assert.DoesNotContain("ffmpeg", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void TheToolsImageEnablesBothToolOptInsAndTheDownloadConsent()
    {
        var dockerfile = ToolsInstructions();

        // Opt in twice, then a third time for the reach onto the internet (phase-41 D2,
        // phase-42 D4). None of the three is redundant with the others, and this image is the one
        // place where all three are legitimately on.
        Assert.Contains("ENV Tools__Enabled=true", dockerfile);
        Assert.Contains("ENV Tools__Allowed__0=whisper", dockerfile);
        Assert.Contains("ENV Tools__Allowed__1=piper", dockerfile);
        Assert.Contains("ENV Tools__AllowModelDownload=true", dockerfile);

        // The permissions trap, for the sixth time. Every path this image writes to has to be
        // under /data, and /data has to exist in the image and be owned by app.
        Assert.Contains("ENV Tools__ScratchDirectory=/data/tools/scratch", dockerfile);
        Assert.Contains("/data/tools/hf", dockerfile);
        Assert.Contains("/data/tools/voices", dockerfile);
        Assert.Contains("chown -R app:app /data", dockerfile);
        Assert.Contains("USER app", dockerfile);
    }

    [Fact]
    public void TheToolsImagePinsTheSameOllamaAsTheBundledOne()
    {
        // Two images, one engine version. Bumping one and not the other means `:ollama` and
        // `:tools` of the same tag contain different Ollamas, which is phase-39 D9's question with
        // one more way to get it wrong.
        Assert.Equal(OllamaVersionOf(BundledDockerfile()), OllamaVersionOf(ToolsDockerfile()));
        Assert.Matches(@"ARG OLLAMA_SHA256=[0-9a-f]{64}", ToolsDockerfile());
    }

    // ---- the diffusion image (phase 46, D9) --------------------------------------------------

    [Fact]
    public void TheDiffusionImageDoesNotStackOnTheOtherThree()
    {
        var dockerfile = DiffusionInstructions();

        // D9, and it is the decision most likely to be argued with. The other three node images
        // stack — :ollama is the plain one plus an engine, :tools is :ollama plus two workers. This
        // one starts from the plain runtime again, because stacking reaches ~15 GB and because a
        // card running a diffusion pipeline has no room for a chat model beside it: bundling Ollama
        // would ship a combination the docs would then have to tell people not to use. Two
        // containers and capability routing is the answer, which is what phase 40 was built for.
        // Phase 87 amended D9 without touching this file: the stacked image is Dockerfile.all, which
        // exists only because Node:OnDemand makes the services take turns on one card.
        Assert.DoesNotContain("ollama", dockerfile, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("whisper", dockerfile, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("piper", dockerfile, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("requirements-tools", dockerfile);
    }

    [Fact]
    public void NoneOfTheOlderImagesLearnedAboutTorch()
    {
        // The same argument phase 42 made about Python, one image further out: several gigabytes of
        // CUDA wheels are in a layer whether a flag is on or off.
        foreach (var name in new[] { "Dockerfile", "Dockerfile.ollama", "Dockerfile.tools" })
        {
            var text = File.ReadAllText(Path.Combine(RepoRoot(), "src", "InferHub.Node", name));

            Assert.DoesNotContain("torch", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("diffusers", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("requirements-diffusion", text);
        }
    }

    // ---- the tts-bg image (bg-tts-v5) --------------------------------------------------------

    [Fact]
    public void TheTtsBgImageDoesNotStackOnTheOtherFour()
    {
        var dockerfile = TtsBgInstructions();

        // A sixth image, Dockerfile.diffusion's own D9 argument one dependency tree further:
        // nemo_toolkit pulls in pytorch-lightning, hydra and omegaconf on top of its own pinned
        // torch, and stacking it onto :diffusion would put two pinned CUDA builds next to each
        // other — the "two engines, whose pin wins" question phase-39 D9 exists to avoid asking.
        Assert.DoesNotContain("ollama", dockerfile, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("whisper", dockerfile, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("piper", dockerfile, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("diffusers", dockerfile, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("requirements-tools", dockerfile);
        Assert.DoesNotContain("requirements-diffusion", dockerfile);
    }

    [Fact]
    public void NoneOfTheOtherFiveImagesLearnedAboutNemo()
    {
        // The reverse of the assertion above: bg-tts-v5's several-GB NeMo dependency tree must not
        // leak into any image that did not ask for it.
        foreach (var name in new[] { "Dockerfile", "Dockerfile.ollama", "Dockerfile.tools", "Dockerfile.diffusion", "Dockerfile.all" })
        {
            var text = File.ReadAllText(Path.Combine(RepoRoot(), "src", "InferHub.Node", name));

            Assert.DoesNotContain("nemo", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("bg-tts", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("requirements-tts-bg", text);
        }
    }

    [Fact]
    public void TheTtsBgImageEnablesItsOptInsAndFetchesOnlyTheSmallCodec()
    {
        var dockerfile = TtsBgInstructions();

        Assert.Contains("ENV Tools__Enabled=true", dockerfile);
        Assert.Contains("ENV Tools__Allowed__0=bg-tts-v5", dockerfile);

        // True for an honest reason unrelated to what bg_tts_worker.py itself reads: this image
        // genuinely reaches the internet, for NVIDIA's NanoCodec (a few hundred MB). The 2.9 GB
        // checkpoint is placed by hand regardless of this flag, Piper's shape rather than
        // diffusion's — see the file header for why a caller cannot trigger that download.
        Assert.Contains("ENV Tools__AllowModelDownload=true", dockerfile);

        Assert.Contains("ENV Tools__ScratchDirectory=/data/tools/scratch", dockerfile);
        Assert.Contains("/data/tools/hf", dockerfile);
        Assert.Contains("/data/tools/bg-tts-v5", dockerfile);
        Assert.Contains("chown -R app:app /data", dockerfile);
        Assert.Contains("USER app", dockerfile);

        Assert.Contains("NVIDIA_DRIVER_CAPABILITIES=compute,utility", dockerfile);
    }

    /// <summary>
    /// The v3.10.0 bug, a sixth time: the interpreter that builds the venv must be the interpreter
    /// that runs it, or the first request dies on an import nothing before it would have caught.
    /// </summary>
    [Fact]
    public void TheTtsBgImageAssertsItsVenvImportsAtBuildTime()
    {
        var dockerfile = TtsBgInstructions();

        Assert.Contains("python3 -m venv /opt/inferhub/venv", dockerfile);
        Assert.Contains("import torch, torchaudio, nemo, inferhub_worker", dockerfile);
        Assert.Contains("bg_tts_v5.inference", dockerfile);
    }

    [Fact]
    public void TheDiffusionImageEnablesItsOptInsAndKeepsRequireGpuOn()
    {
        var dockerfile = DiffusionInstructions();

        Assert.Contains("ENV Tools__Enabled=true", dockerfile);
        Assert.Contains("ENV Tools__Allowed__0=diffusion", dockerfile);
        Assert.Contains("ENV Tools__AllowModelDownload=true", dockerfile);
        Assert.Contains("ENV Tools__Image__RecipeDirectory=/opt/inferhub/recipes", dockerfile);

        // The fourth opt-in is a REFUSAL rather than a grant, and it stays on in the image whose
        // whole purpose needs a card: a tool that loads happily on a CPU and then serves
        // four-minute requests is a node the fleet keeps routing to, and every caller pays for the
        // discovery (phase-46 D7).
        Assert.Contains("ENV Tools__Image__RequireGpu=true", dockerfile);

        // The permissions trap, for the seventh time.
        Assert.Contains("ENV Tools__ScratchDirectory=/data/tools/scratch", dockerfile);
        Assert.Contains("/data/tools/hf", dockerfile);
        Assert.Contains("chown -R app:app /data", dockerfile);
        Assert.Contains("USER app", dockerfile);

        // `compute`, not the runtime's default of `utility` — which gives a working nvidia-smi and
        // NO libcuda, so every diagnostic looks right and everything runs on the CPU.
        Assert.Contains("NVIDIA_DRIVER_CAPABILITIES=compute,utility", dockerfile);
    }

    /// <summary>
    /// The v3.10.0 bug, asserted as a build step rather than remembered: a venv built by one Python
    /// minor and run by another imports nothing, every manifest still loads, <c>/api/status</c> still
    /// answers, and the first generation dies on an import. The image now proves its own venv at
    /// build time, so that failure cannot be published again.
    /// </summary>
    [Fact]
    public void TheDiffusionImageAssertsItsVenvImportsAtBuildTime()
    {
        var dockerfile = DiffusionInstructions();

        Assert.Contains("python3 -m venv /opt/inferhub/venv", dockerfile);
        Assert.Contains("import torch, torchvision, diffusers, transformers, PIL, inferhub_worker", dockerfile);

        // v3.149: Kandinsky 6's text encoder loads Qwen2VLVideoProcessor, which raises without torchvision;
        // the recipe then never became offerable. Built at build time, and the picture pipeline class too.
        Assert.Contains("Qwen2VLVideoProcessor()", dockerfile);
        Assert.Contains("r.get('animatePipeline')", dockerfile);
    }

    /// <summary>
    /// Phase 60, measured. A manifest that declares <c>video</c> needs a request deadline sized for
    /// one, and <c>diffusion.json</c> carried the 900 s it was given when it only drew pictures: a
    /// five-second <c>wan-t2v-1.3b</c> clip on a 3090 Ti reached step 30 of 30 and was **killed in
    /// the VAE decode at exactly 900 s**, having spent nine minutes of card. The number is a floor
    /// rather than an equality — an operator may raise it further — and it is keyed on the manifest
    /// declaring video, so a tool that only generates images is not made to wait an hour on a wedge.
    /// </summary>
    [Fact]
    public void AManifestThatServesVideoAllowsAVideoLengthRequest()
    {
        using var manifest = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Combine(RepoRoot(), "python", "manifests", "diffusion.json")));

        var declaresVideo = manifest.RootElement
            .GetProperty("capabilities")
            .EnumerateArray()
            .Any(capability => capability.GetProperty("kind").GetString() == CapabilityKinds.Video);

        Assert.True(declaresVideo);

        Assert.True(
            manifest.RootElement.GetProperty("requestTimeoutSeconds").GetInt32() >= 1800,
            "the diffusion manifest declares 'video' and must allow a clip to finish; 900s killed a "
                + "five-second render at step 30 of 30, in the decode.");
    }

    /// <summary>
    /// Phase 60. <c>diffusers</c> uses two packages it does not declare, and both fail at
    /// <em>request</em> time rather than at import time — which is how three releases shipped
    /// without either: <c>WanPipeline.prompt_clean</c> calls <c>ftfy.fix_text</c> unconditionally
    /// behind an <c>if is_ftfy_available()</c> import, so every video request died with a
    /// <c>NameError</c> after the weights had loaded; and <c>load_lora_weights</c> is the PEFT
    /// backend, so <c>qwen-360</c> — the whole panorama recipe — never became offerable at all.
    /// Pinned, and asserted at build time beside torch for exactly the v3.10.0 reason.
    /// </summary>
    [Fact]
    public void TheDiffusionImagePinsAndAssertsTheBackendsDiffusersDoesNotDeclare()
    {
        var requirements = File.ReadAllText(
            Path.Combine(RepoRoot(), "python", "requirements-diffusion.txt"));

        Assert.Matches(@"(?m)^ftfy==\d", requirements);
        Assert.Matches(@"(?m)^peft==\d", requirements);

        var dockerfile = DiffusionInstructions();

        Assert.Contains("is_ftfy_available", dockerfile);
        Assert.Contains("is_peft_available", dockerfile);
    }

    /// <summary>
    /// Every shipped recipe pins a commit sha. Without it, "which weights were in 3.14.0" has no
    /// answer and two builds of the same tag can contain different models — phase-39 D9's question,
    /// asked of a Hugging Face repo instead of a tarball.
    /// </summary>
    [Fact]
    public void EveryShippedRecipePinsARevisionAndNamesItsLicence()
    {
        var recipes = Directory.GetFiles(Path.Combine(RepoRoot(), "python", "recipes"), "*.json");

        Assert.NotEmpty(recipes);

        foreach (var path in recipes)
        {
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            var name = Path.GetFileName(path);

            Assert.True(root.TryGetProperty("id", out _), $"{name} has no id");
            Assert.True(root.TryGetProperty("repo", out _), $"{name} has no repo");

            var revision = root.GetProperty("revision").GetString();
            Assert.Matches("^[0-9a-f]{40}$", revision);

            Assert.True(root.TryGetProperty("license", out var licence), $"{name} names no licence");
            Assert.False(string.IsNullOrWhiteSpace(licence.GetProperty("id").GetString()));

            // A list, not a range: SDXL was trained on fixed aspect buckets, and a size outside them
            // does not fail — it produces duplicated limbs, which reads as a bad model. A lip sync
            // (phase 191) has no sizes: its answer is the caller's clip, at the clip's own size.
            if (root.TryGetProperty("media", out var media) && media.GetString() == "lipsync")
            {
                Assert.False(root.TryGetProperty("sizes", out _), $"{name} is a lip sync and offers sizes it cannot keep");
                continue;
            }

            Assert.NotEmpty(root.GetProperty("sizes").EnumerateArray());
        }
    }

    /// <summary>
    /// The manifest is the ceiling, so a kind it does not name is a kind the node throws away —
    /// <c>ToolWorkerPool.Narrow</c> iterates the <em>manifest's</em> capabilities and drops anything
    /// a worker reports outside them. Phase 57 added the <c>video</c> kind, phase 58 catalogued
    /// three video recipes and phase 59 built a console for them, and <c>diffusion.json</c> was
    /// never told: the worker declared <c>video</c>, the node discarded it, and no clip could be
    /// generated through any published image for three releases.
    /// </summary>
    /// <remarks>
    /// Keyed on the shipped recipes rather than on a list in this test, so adding a fourth modality
    /// fails here on the day its first recipe lands rather than on somebody's verification day.
    /// </remarks>
    [Fact]
    public void TheDiffusionManifestDeclaresAKindForEveryMediaItsRecipesShip()
    {
        var required = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["image"] = [CapabilityKinds.Image, CapabilityKinds.ImageEdit],
            ["video"] = [CapabilityKinds.Video],
            ["lipsync"] = [CapabilityKinds.LipSync]
        };

        var media = Directory
            .GetFiles(Path.Combine(RepoRoot(), "python", "recipes"), "*.json")
            .Select(path => System.Text.Json.JsonDocument.Parse(File.ReadAllText(path)))
            .Select(document => document.RootElement.TryGetProperty("media", out var value)
                ? value.GetString() ?? "image"

                // Absent means image — 40 D1's null-is-today's-behaviour, and what every pre-57
                // recipe relies on.
                : "image")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        Assert.NotEmpty(media);

        using var manifest = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Combine(RepoRoot(), "python", "manifests", "diffusion.json")));

        var declared = manifest.RootElement
            .GetProperty("capabilities")
            .EnumerateArray()
            .Select(capability => capability.GetProperty("kind").GetString())
            .ToArray();

        foreach (var kind in media.SelectMany(value => required[value]))
        {
            Assert.Contains(kind, declared);
        }
    }

    // ---- the one-card image (phase 87) -------------------------------------------------------

    [Fact]
    public void TheAllImagePinsTheSameOllamaAsTheBundledOne()
    {
        // A hand-copy of Dockerfile.tools's Ollama stage. Bumping it in two files and not the third
        // means :tools and :all of the same tag carry different engines.
        var all = AllDockerfile();

        Assert.Equal(OllamaVersionOf(BundledDockerfile()), OllamaVersionOf(all));
        Assert.Equal(OllamaShaOf(BundledDockerfile()), OllamaShaOf(all));
        Assert.Contains("sha256sum -c -", all);
    }

    /// <summary>
    /// 87 D2. One venv resolves both requirement files together, so a pin on one side can move a
    /// package the other side imports. Every import either parent proves at build time must be
    /// proven here too, or the union is only checked for the half somebody remembered.
    /// </summary>
    [Fact]
    public void TheAllImageAssertsEveryImportBothParentsAssert()
    {
        var all = AllInstructions();

        Assert.Contains("-r /tmp/requirements-tools.txt -r /tmp/requirements-diffusion.txt", all);
        Assert.Contains("python3 -m venv /opt/inferhub/venv", all);

        var parents = BuildTimeImports(ToolsInstructions()).Concat(BuildTimeImports(DiffusionInstructions()));

        foreach (var import in parents.Distinct())
        {
            Assert.True(all.Contains(import), $"Dockerfile.all does not assert `{import}`, which a parent image does");
        }

        Assert.Contains("is_ftfy_available", all);
        Assert.Contains("is_peft_available", all);
    }

    /// <summary>
    /// 87 D1, the load-bearing one. With on-demand off, :all is the combination 46 D9 refused: a
    /// resident chat model and a diffusion pipeline fighting for one card. So the image turns it on,
    /// and nothing else does. The node's own default stays false, so a from-source node or any other
    /// image behaves exactly as before.
    /// </summary>
    [Fact]
    public void TheAllImageTurnsOnDemandOnAndTheOthersDoNot()
    {
        Assert.Contains("ENV Node__OnDemand__Enabled=true", AllInstructions());
        Assert.False(new OnDemandOptions().Enabled);

        foreach (var name in new[] { "Dockerfile", "Dockerfile.ollama", "Dockerfile.tools", "Dockerfile.diffusion", "Dockerfile.tts-bg" })
        {
            // Instructions only: Dockerfile.diffusion's header explains why :all exists, by name.
            var text = string.Join(
                '\n',
                File.ReadAllText(Path.Combine(RepoRoot(), "src", "InferHub.Node", name))
                    .Split('\n')
                    .Where(line => !line.TrimStart().StartsWith('#')));

            Assert.DoesNotContain("OnDemand", text);
        }
    }

    [Fact]
    public void TheAllImageAllowsEveryServiceBothParentsAllowAndKeepsTheirConsents()
    {
        var all = AllInstructions();

        foreach (var tool in new[] { "whisper", "piper", "rerank", "diffusion" })
        {
            Assert.Matches($@"ENV Tools__Allowed__\d+={tool}\n", all + "\n");
        }

        Assert.Contains("ENV Tools__Enabled=true", all);
        Assert.Contains("ENV Tools__AllowModelDownload=true", all);
        Assert.Contains("ENV Tools__Image__RecipeDirectory=/opt/inferhub/recipes", all);
        Assert.Contains("ENV Tools__Image__RequireGpu=true", all);
        Assert.Contains("ENV Ollama__Supervisor__Enabled=true", all);
        Assert.Contains("ENV OLLAMA_MODELS=/data/ollama", all);
        Assert.Contains("NVIDIA_DRIVER_CAPABILITIES=compute,utility", all);

        // The permissions trap: the union of both parents' directories.
        Assert.Contains("mkdir -p /data /data/ollama /data/tools/scratch /data/tools/hf /data/tools/voices", all);
        Assert.Contains("chown -R app:app /data", all);
        Assert.Contains("USER app", all);
        Assert.DoesNotContain("EXPOSE", all);
    }

    /// <summary>
    /// 87 D2's "no manifest changes" is only true while every manifest the image allows names an
    /// interpreter the image builds. A second venv added later would pass every import assertion
    /// and still start the wrong Python.
    /// </summary>
    [Fact]
    public void EveryManifestTheAllImageAllowsRunsTheVenvItBuilds()
    {
        foreach (var tool in new[] { "whisper", "piper", "rerank", "diffusion" })
        {
            using var manifest = System.Text.Json.JsonDocument.Parse(
                File.ReadAllText(Path.Combine(RepoRoot(), "python", "manifests", $"{tool}.json")));

            var command = manifest.RootElement.GetProperty("command").EnumerateArray().First().GetString();

            Assert.Equal("/opt/inferhub/venv/bin/python", command);
        }
    }

    /// <summary>
    /// Rule 5's own assertion for this phase: the Python is a subprocess, not a dependency. No
    /// project file may reference it, and <c>InferHub.Shared.csproj</c> must still be empty.
    /// </summary>
    [Fact]
    public void NoProjectReferencesPythonAndTheSharedProjectIsStillEmpty()
    {
        foreach (var project in Directory.EnumerateFiles(
                     Path.Combine(RepoRoot(), "src"), "*.csproj", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(project);

            Assert.DoesNotContain("Python", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("CSnakes", text, StringComparison.OrdinalIgnoreCase);
        }

        var shared = File.ReadAllText(
            Path.Combine(RepoRoot(), "src", "InferHub.Shared", "InferHub.Shared.csproj"));

        Assert.DoesNotContain("PackageReference", shared);
    }

    // ---- helpers ----------------------------------------------------------------------------

    private static string BundledDockerfile()
        => File.ReadAllText(Path.Combine(RepoRoot(), "src", "InferHub.Node", "Dockerfile.ollama"));

    private static string ToolsDockerfile()
        => File.ReadAllText(Path.Combine(RepoRoot(), "src", "InferHub.Node", "Dockerfile.tools"));

    private static string DiffusionDockerfile()
        => File.ReadAllText(Path.Combine(RepoRoot(), "src", "InferHub.Node", "Dockerfile.diffusion"));

    private static string TtsBgDockerfile()
        => File.ReadAllText(Path.Combine(RepoRoot(), "src", "InferHub.Node", "Dockerfile.tts-bg"));

    /// <summary>
    /// The Dockerfile with its comments stripped. Necessary here rather than cosmetic: the header of
    /// <c>Dockerfile.diffusion</c> explains at length why the image has no Ollama in it, so a naive
    /// substring search for "ollama" finds the explanation and fails the assertion it is explaining.
    /// </summary>
    private static string DiffusionInstructions()
        => string.Join(
            '\n',
            DiffusionDockerfile().Split('\n').Where(line => !line.TrimStart().StartsWith('#')));

    private static string ToolsInstructions()
        => string.Join(
            '\n',
            ToolsDockerfile().Split('\n').Where(line => !line.TrimStart().StartsWith('#')));

    private static string TtsBgInstructions()
        => string.Join(
            '\n',
            TtsBgDockerfile().Split('\n').Where(line => !line.TrimStart().StartsWith('#')));

    // ---- the colibri image (phase 93) ----------------------------------------------------------

    [Fact]
    public void TheColibriImagePinsAndVerifiesItsEngine()
    {
        // 39 D9's rule for a second engine: two builds of one InferHub tag carry the same colibri.
        var dockerfile = ColibriInstructions();

        Assert.Matches(@"ARG COLIBRI_VERSION=\d+\.\d+\.\d+", dockerfile);
        Assert.Matches(@"ARG COLIBRI_SHA256=[0-9a-f]{64}", dockerfile);
        Assert.Contains("sha256sum -c -", dockerfile);
        Assert.DoesNotContain("releases/latest", dockerfile);
    }

    [Fact]
    public void TheColibriImageCarriesWhatTheEngineLoadsAndNothingHeavier()
    {
        var dockerfile = ColibriInstructions();

        // Measured: without libgomp1 every engine binary fails to load on the aspnet base, and the
        // gateway reports it as a model that never became ready.
        Assert.Contains("libgomp1", dockerfile);
        Assert.Contains("python3", dockerfile);
        Assert.DoesNotContain("ollama", dockerfile, StringComparison.OrdinalIgnoreCase);
        // Phase 98 amends "nothing heavier": the image now carries colibri's converter (torch), and
        // only in the shape that keeps two builds of one tag identical and a broken venv out of a
        // release — CPU wheel, pinned, in colibri's own mio_env, imports asserted at build time.
        Assert.Contains("--index-url https://download.pytorch.org/whl/cpu \"torch==${TORCH_VERSION}+cpu\"", dockerfile);
        Assert.Matches(@"ARG TORCH_VERSION=\d+\.\d+\.\d+", dockerfile);
        Assert.Matches(@"""numpy==[\d.]+"" ""safetensors==[\d.]+"" ""huggingface_hub==[\d.]+""", dockerfile);
        Assert.Contains("python3 -m venv /opt/colibri/mio_env", dockerfile);
        Assert.Contains("import torch, numpy, safetensors, huggingface_hub", dockerfile);
        Assert.DoesNotContain("pip install torch", dockerfile);

        // The node launches the engine; the container's surface is InferHub's API (37 D4).
        Assert.Contains("ENV Backend__Type=colibri", dockerfile);
        Assert.Contains("ENV Colibri__Serve__Model=/models/colibri", dockerfile);
        Assert.DoesNotContain("EXPOSE", dockerfile);
    }

    [Fact]
    public void TheColibriImageIsPublishedUnderItsOwnSuffixAndNeverAsLatest()
    {
        var workflow = File.ReadAllText(Path.Combine(RepoRoot(), ".github", "workflows", "docker-publish.yml"));
        var entry = workflow[workflow.IndexOf("scope: node-colibri", StringComparison.Ordinal)..];
        entry = entry[..entry.IndexOf("reclaim-disk", StringComparison.Ordinal)];

        Assert.Contains("dockerfile: src/InferHub.Node/Dockerfile.colibri", entry);
        Assert.Contains("platforms: linux/amd64", entry);
        Assert.Contains("suffix=-colibri", entry);
        Assert.Contains("latest=false", entry);
    }

    private static string ColibriInstructions()
        => string.Join(
            '\n',
            File.ReadAllText(Path.Combine(RepoRoot(), "src", "InferHub.Node", "Dockerfile.colibri"))
                .Split('\n')
                .Where(line => !line.TrimStart().StartsWith('#')));

    private static string AllDockerfile()
        => File.ReadAllText(Path.Combine(RepoRoot(), "src", "InferHub.Node", "Dockerfile.all"));

    private static string AllInstructions()
        => string.Join(
            '\n',
            AllDockerfile().Split('\n').Where(line => !line.TrimStart().StartsWith('#')));

    /// <summary>Every <c>import …</c> / <c>from … import …</c> statement inside a build-time <c>python -c</c>.</summary>
    private static IEnumerable<string> BuildTimeImports(string instructions)
        => System.Text.RegularExpressions.Regex
            .Matches(instructions, @"(?:from [\w.]+ )?import [\w., ]+")
            .Select(match => match.Value.TrimEnd(' ', ','));

    private static string OllamaVersionOf(string dockerfile)
        => System.Text.RegularExpressions.Regex.Match(dockerfile, @"ARG OLLAMA_VERSION=(\S+)").Groups[1].Value;

    private static string OllamaShaOf(string dockerfile)
        => System.Text.RegularExpressions.Regex.Match(dockerfile, @"ARG OLLAMA_SHA256=(\S+)").Groups[1].Value;

    private static string BundledInstructions()
        => string.Join(
            '\n',
            BundledDockerfile()
                .Split('\n')
                .Where(line => !line.TrimStart().StartsWith('#')));

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "InferHub.sln")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory!.FullName;
    }

    private static (OllamaSupervisor Supervisor, FakeProbe Probe, FakeControl Control) Build(
        Action<OllamaSupervisorOptions>? configure = null)
    {
        var options = new OllamaSupervisorOptions
        {
            Enabled = true,
            ProbeInterval = TimeSpan.FromSeconds(1),
            ProbeTimeout = TimeSpan.FromMilliseconds(1),
            ReadyTimeout = TimeSpan.FromMilliseconds(50),
            RestartBackoff = TimeSpan.FromMilliseconds(1)
        };

        configure?.Invoke(options);

        var probe = new FakeProbe();
        var control = new FakeControl();

        var supervisor = new OllamaSupervisor(
            Options.Create(options),
            Options.Create(new OllamaOptions()),
            probe,
            control,
            new FakeInstaller(),
            TimeProvider.System,
            NullLogger<OllamaSupervisor>.Instance);

        return (supervisor, probe, control);
    }

    private sealed class FakeProbe : IOllamaProbe
    {
        public BackendHealth Next { get; set; } = BackendHealth.Healthy;

        public Task<BackendHealth> CheckAsync(CancellationToken cancellationToken)
            => Task.FromResult(Next);
    }

    private sealed class FakeControl : IOllamaProcessControl
    {
        public List<string> Calls { get; } = [];

        public Task<OllamaInstallation> DiscoverAsync(CancellationToken cancellationToken)
            => Task.FromResult(OllamaInstallation.Binary("/usr/local/bin/ollama"));

        public Task<ProcessControlResult> StartAsync(OllamaInstallation installation, CancellationToken cancellationToken)
        {
            Calls.Add("start");
            return Task.FromResult(ProcessControlResult.Ok);
        }

        public Task<ProcessControlResult> StopAsync(OllamaInstallation installation, CancellationToken cancellationToken)
        {
            Calls.Add("stop");
            return Task.FromResult(ProcessControlResult.Ok);
        }

        public Task<ProcessControlResult> StopSpawnedAsync(CancellationToken cancellationToken)
        {
            Calls.Add("stop-spawned");
            return Task.FromResult(ProcessControlResult.Ok);
        }

        public Task<bool> IsInstalledAsync(CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class FakeInstaller : IOllamaInstaller
    {
        public Task<ProcessControlResult> InstallAsync(CancellationToken cancellationToken)
            => Task.FromResult(ProcessControlResult.Ok);
    }
}

using System.Diagnostics;

namespace InferHub.Tests;

/// <summary>
/// Phase 188 in the shipped <c>diffusion_worker.py</c>: a clip that starts from a picture goes through the recipe's
/// <c>animate</c> pipeline, cropped to the clip's aspect rather than stretched; a recipe without the operation refuses it
/// before anything loads; a distilled recipe refuses any guidance but its own; a recipe with sound hands the waveform
/// to the encoder and fails the job when the pipeline made none. CI has no torch, so <c>generate_video</c> runs with a
/// stand-in <c>torch</c> and a fake pipeline, as <see cref="CpuImageEditTests"/> does; the mux itself is checked on the
/// published image, where ffmpeg is.
/// </summary>
public class VideoCatalogueTests
{
    private const string Prelude = """
        import importlib.util, json, os, sys, tempfile, types, wave

        os.environ["INFERHUB_IMAGE_RECIPES"] = sys.argv[2]
        spec = importlib.util.spec_from_file_location("diffusion_worker", sys.argv[1])
        dw = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(dw)

        from PIL import Image
        from inferhub_worker import File

        recipes = dw.load_recipes()
        kandinsky = recipes["kandinsky6-lite"]
        wan22 = recipes["wan2.2-ti2v-5b"]

        fake_torch = types.ModuleType("torch")
        class Generator:
            def __init__(self, device="cpu"): pass
            def manual_seed(self, seed): return self
        fake_torch.Generator = Generator
        fake_torch.seed = lambda: 1234
        sys.modules["torch"] = fake_torch

        class Pipe:
            audio_sample_rate = 44100
            def __init__(self, audio=None):
                self.calls, self.audio = [], audio
            def set_progress_bar_config(self, **kwargs): pass
            def __call__(self, **kwargs):
                self.calls.append(kwargs)
                callback = kwargs.get("callback_on_step_end")
                if callback: callback(self, 0, 999, {})
                frames = [Image.new("RGB", (kwargs["width"], kwargs["height"]))] * kwargs["num_frames"]
                return types.SimpleNamespace(frames=[frames], audio=self.audio)

        derived = []
        class Animate:
            pass

        def derive(cls, pipe):
            assert cls is Animate
            derived.append(type(pipe).__name__)
            return pipe

        dw.pipeline_class = lambda name: Animate
        real_derive = dw.derive_pipeline
        dw.derive_pipeline = derive
        exported = []
        dw.export_video = lambda frames, path, fps, waveform=None, rate=None: exported.append((len(frames), fps, waveform, rate))
        dw.log = lambda message: None
        dw.accepted_licenses = lambda: set()

        def request(model, payload, picture=None):
            scratch = tempfile.mkdtemp()
            files = []
            if picture is not None:
                path = os.path.join(scratch, "image.png")
                picture.save(path)
                files.append(File("image", "image/png", path))
            r = dw.Request(id="v1", capability="video", model=model, payload={"op": "video", **payload}, files=files, scratch=scratch)
            r.progress = lambda step, total_steps=None: None
            return r

        def refused(fn, *args):
            try:
                fn(*args)
            except dw.ToolError as error:
                return error
            raise AssertionError("expected a refusal")

        def must_not_load(recipe, accepted):
            raise AssertionError(f"'{recipe['id']}' was loaded for a request that should have been refused")

        """;

    [PythonNumpyFact]
    public void BothNewRecipesAreDeclaredAsVideoAndSayWhatTheyCanDo() => Run("""
        for recipe in (kandinsky, wan22):
            assert dw.operations_of(recipe) == ["generate", "animate"], dw.operations_of(recipe)
            assert dw.video_declaration_problem(recipe) is None, dw.video_declaration_problem(recipe)
            assert recipe["cpuOffload"] is True and recipe["fps"] == 24

        assert dw.has_audio(kandinsky) and not dw.has_audio(wan22) and not dw.has_audio(recipes["wan-t2v-1.3b"])
        assert dw.animate_pipeline("pipe", kandinsky) == "pipe", "Kandinsky takes image= on its own pipeline"
        assert dw.operations_of(recipes["wan-t2v-1.3b"]) == ["generate"], "the 2.1 recipes do not animate"

        dw.can_encode_video = lambda: True
        frames = {f["kind"]: f["models"] for f in dw.capability_frames(recipes, list(recipes))}
        assert "kandinsky6-lite" in frames["video"] and "wan2.2-ti2v-5b" in frames["video"], frames
        assert "kandinsky6-lite" not in frames["image"] and "kandinsky6-lite" not in frames["image-edit"], frames
        """);

    /// <summary>
    /// Found by running Wan 2.2: diffusers' from_pipe re-casts every module to one dtype (float32 by
    /// default) and put a bf16 5B transformer past the card. The derivation shares the modules untouched
    /// and carries the config values the new class takes.
    /// </summary>
    [PythonNumpyFact]
    public void ThePictureVariantSharesTheLoadedModulesAndIsNeverReCast() => Run("""
        derive_pipeline = real_derive

        class Module:
            def __init__(self, dtype): self.dtype, self.cast = dtype, False
            def to(self, *args, **kwargs): self.cast = True; return self

        class Text:
            def __init__(self, tokenizer, text_encoder, transformer, vae, scheduler, transformer_2=None, boundary_ratio=None, expand_timesteps=False):
                self.components = dict(tokenizer=tokenizer, text_encoder=text_encoder, transformer=transformer, vae=vae,
                                       scheduler=scheduler, transformer_2=transformer_2)
                self.config = {**{k: ("diffusers", "X") for k in self.components}, "boundary_ratio": boundary_ratio,
                               "expand_timesteps": expand_timesteps, "_name_or_path": "wan"}

        class Picture:
            def __init__(self, tokenizer, text_encoder, vae, scheduler, image_processor=None, image_encoder=None,
                         transformer=None, transformer_2=None, boundary_ratio=None, expand_timesteps=False):
                self.args = dict(tokenizer=tokenizer, text_encoder=text_encoder, vae=vae, scheduler=scheduler,
                                 image_processor=image_processor, image_encoder=image_encoder, transformer=transformer,
                                 expand_timesteps=expand_timesteps)

        transformer, vae = Module("bfloat16"), Module("float32")
        text = Text("tok", "enc", transformer, vae, "sched", expand_timesteps=True)
        made = derive_pipeline(Picture, text)

        assert made.args["transformer"] is transformer and made.args["vae"] is vae, "the same modules, not copies"
        assert not transformer.cast and not vae.cast and vae.dtype == "float32", "nothing is re-cast"
        assert made.args["expand_timesteps"] is True, "Wan 2.2's config value travels with it"
        assert made.args["image_encoder"] is None and made.args["image_processor"] is None

        class NeedsMore:
            def __init__(self, tokenizer, unet): pass
        try:
            derive_pipeline(NeedsMore, text)
        except ValueError as error:
            assert "unet" in str(error), error
        else:
            raise AssertionError("a class that needs a module the pipeline lacks must not be built")
        """);

    /// <summary>The load-bearing one: a portrait picture for a landscape clip is cropped, not stretched.</summary>
    [PythonNumpyFact]
    public void APictureGoesThroughTheAnimatePipelineCroppedToTheClipsAspect() => Run("""
        # 600x1200 portrait: red top quarter, green middle half, blue bottom quarter. A 1280x704 crop of the middle
        # keeps only green; a stretch would keep all three bands.
        picture = Image.new("RGB", (600, 1200), (0, 200, 0))
        picture.paste((200, 0, 0), (0, 0, 600, 300))
        picture.paste((0, 0, 200), (0, 900, 600, 1200))

        fake = Pipe()
        dw.load = lambda recipe, accepted: (fake, 0.0, [])
        payload, files = dw.generate_video(request("wan2.2-ti2v-5b", {"prompt": "the field moves in the wind", "has_image": True}, picture))

        sent = fake.calls[-1]["image"]
        assert sent.size == (1280, 704), sent.size
        assert {sent.getpixel((0, 0)), sent.getpixel((640, 352)), sent.getpixel((1279, 703))} == {(0, 200, 0)}, "stretched, not cropped"
        assert derived == ["Pipe"], derived
        assert payload["videos"][0]["fromImage"] is True and payload["videos"][0]["audio"] is False, payload
        assert exported[-1][0] == 121 and exported[-1][2] is None, exported

        # Without a picture the same recipe runs its own pipeline and nothing is derived; the payload is v3.148's.
        derived.clear()
        dw.generate_video(request("wan2.2-ti2v-5b", {"prompt": "the field moves in the wind"}))
        assert derived == [] and "image" not in fake.calls[-1] and "frame_rate" not in fake.calls[-1], fake.calls[-1].keys()
        """);

    [PythonNumpyFact]
    public void APictureForARecipeThatCannotAnimateIsRefusedBeforeAnythingLoads() => Run("""
        dw.load = must_not_load
        error = refused(dw.generate_video, request("wan-t2v-1.3b", {"prompt": "a boat", "has_image": True}, Image.new("RGB", (64, 64))))
        assert "does not do 'animate'" in str(error) and "generate" in str(error), error

        # has_image with no picture attached is the edge's bug, said as such rather than run as text-to-video.
        error = refused(dw.generate_video, request("wan2.2-ti2v-5b", {"prompt": "a boat", "has_image": True}))
        assert "no 'image' attachment" in str(error), error
        """);

    [PythonNumpyFact]
    public void ADistilledRecipeRefusesAnyOtherGuidanceBeforeItLoads() => Run("""
        dw.load = must_not_load
        error = refused(dw.generate_video, request("kandinsky6-lite", {"prompt": "a dragon", "guidance": 5.0}))
        assert "guidance 1" in str(error) and "X-InferHub-Video-Guidance" in str(error), error

        dw.require_guidance(kandinsky, 1.0)
        dw.require_guidance(wan22, 7.5)
        """);

    [PythonNumpyFact]
    public void ARecipeWithSoundHandsTheWaveformToTheEncoderAndFailsWithoutOne() => Run("""
        fake = Pipe(audio=[[0.0, 0.5, -0.5]])
        dw.load = lambda recipe, accepted: (fake, 0.0, [])
        payload, files = dw.generate_video(request("kandinsky6-lite", {"prompt": "rain on a tin roof"}))

        call = fake.calls[-1]
        assert call["frame_rate"] == 24 and call["guidance_scale"] == 1.0 and call["num_inference_steps"] == 10, call
        assert (call["width"], call["height"], call["num_frames"]) == (864, 480, 121), call
        assert exported[-1] == (121, 24.0, [0.0, 0.5, -0.5], 44100), exported[-1]
        assert payload["videos"][0]["audio"] is True and payload["videos"][0]["seconds"] == round(121 / 24, 4), payload

        silent = Pipe(audio=None)
        dw.load = lambda recipe, accepted: (silent, 0.0, [])
        error = refused(dw.generate_video, request("kandinsky6-lite", {"prompt": "rain on a tin roof"}))
        assert "returned no waveform" in str(error), error
        """);

    [PythonNumpyFact]
    public void TheWaveformIsWrittenAsSixteenBitMonoAndClippedNotScaled() => Run("""
        import numpy as np
        path = os.path.join(tempfile.mkdtemp(), "sound.wav")
        dw.write_wav(np.array([0.0, 0.5, -0.5, 2.0, -2.0], dtype=np.float32), path, 44100)

        with wave.open(path, "rb") as reader:
            assert (reader.getnchannels(), reader.getsampwidth(), reader.getframerate(), reader.getnframes()) == (1, 2, 44100, 5)
            samples = np.frombuffer(reader.readframes(5), dtype="<i2").tolist()

        assert samples == [0, 16383, -16383, 32767, -32767], samples
        """);

    private static void Run(string body)
    {
        var python = PythonNumpyTestGate.Interpreter!;
        var root = RepositoryRoot();
        var script = Path.Combine(Path.GetTempPath(), $"inferhub-video-catalogue-{Guid.NewGuid():N}.py");

        File.WriteAllText(script, Prelude + body + "\nprint(\"ok\")\n");

        try
        {
            var start = new ProcessStartInfo(python)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };

            start.ArgumentList.Add(script);
            start.ArgumentList.Add(Path.Combine(root, "python", "tools", "diffusion_worker.py"));
            start.ArgumentList.Add(Path.Combine(root, "python", "recipes"));
            start.Environment["PYTHONIOENCODING"] = "utf-8";
            start.Environment["PYTHONPATH"] = Path.Combine(root, "python");

            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();

            Assert.True(process.WaitForExit(120_000), "the worker's functions did not finish in two minutes");
            Assert.True(process.ExitCode == 0 && stdout.Result.Contains("ok"), $"exit {process.ExitCode}\n{stdout.Result}\n{stderr.Result}");
        }
        finally
        {
            File.Delete(script);
        }
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "InferHub.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}

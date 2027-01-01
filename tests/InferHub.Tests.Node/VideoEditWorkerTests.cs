using System.Diagnostics;

namespace InferHub.Tests;

/// <summary>
/// Phase 189 in the shipped <c>diffusion_worker.py</c>: what VACE is handed for each operation, which refusals come
/// before the load, and how an extension is stitched and metered. CI has no torch and no ffmpeg-in-a-test, so the
/// clip reader is replaced by frames made here and the pipeline by a fake that records its arguments, as
/// <see cref="VideoCatalogueTests"/> does; the decoder and the mux ran on the GPU rig and on the published image.
/// </summary>
public class VideoEditWorkerTests
{
    internal const string Prelude = """
        import importlib.util, os, sys, tempfile, types

        os.environ["INFERHUB_IMAGE_RECIPES"] = sys.argv[2]
        spec = importlib.util.spec_from_file_location("diffusion_worker", sys.argv[1])
        dw = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(dw)

        from PIL import Image
        from inferhub_worker import File

        recipes = dw.load_recipes()
        vace = recipes["wan-vace-1.3b"]

        fake_torch = types.ModuleType("torch")
        class Generator:
            def __init__(self, device="cpu"): pass
            def manual_seed(self, seed): return self
        fake_torch.Generator = Generator
        fake_torch.seed = lambda: 1234
        sys.modules["torch"] = fake_torch

        class Pipe:
            def __init__(self): self.calls = []
            def __call__(self, **kwargs):
                self.calls.append(kwargs)
                kwargs["callback_on_step_end"](self, 0, 999, {})
                frames = [Image.new("RGB", (kwargs["width"], kwargs["height"]), (10, 200, 10))] * kwargs["num_frames"]
                return types.SimpleNamespace(frames=[frames])

        pipe = Pipe()
        loaded = []
        def load(recipe, accepted):
            loaded.append(recipe["id"])
            return pipe, 1.0, []
        dw.load = load

        # The source: `seconds` of 16 fps frames, each a different shade so a test can tell which ones went where.
        clip = {"width": 1280, "height": 704, "fps": 24.0, "seconds": 5.04}
        def frames_of(count):
            return [Image.new("RGB", (832, 480), (i, i, i)) for i in range(count)]
        source = {"count": 81}
        dw.probe_clip = lambda path: dict(clip)
        dw.read_clip = lambda path, w, h, fps, limit=None: frames_of(min(source["count"], limit or source["count"]))

        exported, sounds = [], []
        dw.export_video = lambda frames, path, fps, waveform=None, rate=None: exported.append((frames, fps))
        dw.keep_sound = lambda ffmpeg, picture, src, path, shortest: sounds.append(shortest)
        dw.log = lambda message: None
        dw.accepted_licenses = lambda: set()

        imageio = types.ModuleType("imageio")
        imageio.plugins = types.SimpleNamespace(ffmpeg=types.SimpleNamespace(get_exe=lambda: "ffmpeg"))
        sys.modules["imageio"] = imageio

        def request(payload, mask=None):
            scratch = tempfile.mkdtemp()
            path = os.path.join(scratch, "video.mp4")
            open(path, "wb").write(b"not decoded here")
            files = [File("video", "video/mp4", path)]
            if mask is not None:
                mask_path = os.path.join(scratch, "mask.png")
                mask.save(mask_path)
                files.append(File("mask", "image/png", mask_path))
            r = dw.Request(id="e1", capability="video-edit", model="wan-vace-1.3b",
                           payload={"op": "video-edit", "prompt": "as a watercolour", **payload}, files=files, scratch=scratch)
            r.progress = lambda step, total_steps=None: None
            return r

        def refused(*args):
            try:
                dw.edit_video(request(*args))
            except dw.ToolError as error:
                assert not loaded, f"loaded {loaded} for a request that should have been refused first"
                return str(error)
            raise AssertionError("expected a refusal")

        def selection(width, height):
            # OpenAI's convention: transparent is the area to change. The left quarter of the picture.
            mask = Image.new("RGBA", (width, height), (0, 0, 0, 255))
            mask.paste((0, 0, 0, 0), (0, 0, width // 4, height))
            return mask

        """;

    [PythonNumpyFact]
    public void TheRecipeIsDeclaredUnderVideoEditAndNotAsAModelThatMakesClipsFromText() => Run("""
        assert dw.operations_of(vace) == ["restyle", "inpaint", "extend"], dw.operations_of(vace)
        assert dw.video_declaration_problem(vace) is None, dw.video_declaration_problem(vace)

        dw.can_encode_video = lambda: True
        frames = {f["kind"]: f["models"] for f in dw.capability_frames(recipes, list(recipes))}
        assert frames["video-edit"] == ["wan-vace-1.3b"], frames
        assert "wan-vace-1.3b" not in frames["video"], frames

        # A node that cannot encode declares neither video kind (57 D2).
        dw.can_encode_video = lambda: False
        frames = {f["kind"]: f["models"] for f in dw.capability_frames(recipes, list(recipes))}
        assert frames["video-edit"] == [] and frames["video"] == [], frames
        """);

    [PythonNumpyFact]
    public void AnExtendDeclarationOffTheFrameGridIsWithdrawnNamingTheField() => Run("""
        broken = dict(vace, extensions=[{"seconds": 4, "frames": 62, "context": 17}])
        problem = dw.video_declaration_problem(broken)
        assert problem and "4k+1" in problem and "79" in problem, problem
        """);

    [PythonNumpyFact]
    public void AnInpaintGreysTheSelectionInEveryFrameAndHandsTheSameMaskForEach() => Run("""
        payload, files = dw.edit_video(request({"operation": "inpaint"}, selection(1280, 704)))
        call = pipe.calls[-1]

        assert call["num_frames"] == 81 and (call["width"], call["height"]) == (832, 480), call
        mask = call["mask"][0]
        assert len(call["mask"]) == 81 and mask.size == (832, 480)

        # Cropped to the clip's aspect then scaled NEAREST: two colours, white on the left, black on the right.
        assert set(mask.getdata()) <= {0, 255}, set(mask.getdata())
        assert mask.getpixel((5, 240)) == 255 and mask.getpixel((800, 240)) == 0

        # Inside the selection the source is grey 128; outside it is the source frame untouched.
        assert call["video"][40].getpixel((5, 240)) == (128, 128, 128)
        assert call["video"][40].getpixel((800, 240)) == (40, 40, 40)

        video = payload["videos"][0]
        assert video["operation"] == "inpaint" and video["frames"] == 81 and "denoisedFrames" not in video
        assert sounds[-1] is True, "a restyle or inpaint keeps the sound only as long as the picture"
        """);

    [PythonNumpyFact]
    public void AMaskOfAnotherSizeOrConventionIsRefusedBeforeTheLoad() => Run("""
        error = refused({"operation": "inpaint"}, selection(640, 360))
        assert "a mask must be the clip's size" in error and "640x360" in error, error

        error = refused({"operation": "inpaint"}, Image.new("RGB", (1280, 704)))
        assert "alpha" in error, error
        """);

    [PythonNumpyFact]
    public void AnExtensionContinuesFromTheLastFramesAndReturnsTheWholeClip() => Run("""
        payload, files = dw.edit_video(request({"operation": "extend", "seconds": 4}))
        call = pipe.calls[-1]
        window = vace["extensions"][0]

        assert call["num_frames"] == window["context"] + window["frames"] == 81, call["num_frames"]

        # The last 17 source frames are kept (black mask); the 64 after them are grey and generated (white).
        assert [f.getpixel((0, 0))[0] for f in call["video"][:window["context"]]] == list(range(81 - 17, 81))
        assert call["video"][window["context"]].getpixel((0, 0)) == (128, 128, 128)
        assert call["mask"][0].getpixel((0, 0)) == 0 and call["mask"][-1].getpixel((0, 0)) == 255

        frames, fps = exported[-1]
        assert len(frames) == 81 + 64 and fps == 16, (len(frames), fps)

        video = payload["videos"][0]
        assert video["frames"] == 145 and video["denoisedFrames"] == 81, video
        assert abs(video["seconds"] - 145 / 16) < 1e-3, video
        assert sounds[-1] is False, "an extension's sound ends where the source's does, without cutting the picture"
        """);

    [PythonNumpyFact]
    public void AnExtensionRefusesAnUnofferedLengthAndASourceTooShortToContinueFrom() => Run("""
        error = refused({"operation": "extend", "seconds": 3})
        assert "It extends by: 4" in error, error

        source["count"] = 10
        error = refused({"operation": "extend", "seconds": 4})
        assert "needs at least" in error, error

        source["count"] = 81
        clip["seconds"] = 61.0
        error = refused({"operation": "extend", "seconds": 4})
        assert "at most 60" in error, error
        """);

    [PythonNumpyFact]
    public void ASourceLongerThanEveryOfferIsRefusedUnlessSecondsNamesHowMuchToEdit() => Run("""
        source["count"] = 200
        error = refused({"operation": "restyle"})
        assert "Name \"seconds\"" in error, error

        payload, _ = dw.edit_video(request({"operation": "restyle", "seconds": 3}))
        assert pipe.calls[-1]["num_frames"] == 49 and payload["videos"][0]["frames"] == 49

        source["count"] = 20
        loaded.clear()
        error = refused({"operation": "restyle"})
        assert "shorter than the shortest edit" in error, error
        """);

    internal static void Run(string body)
    {
        var python = PythonNumpyTestGate.Interpreter!;
        var root = RepositoryRoot();
        var script = Path.Combine(Path.GetTempPath(), $"inferhub-video-edit-{Guid.NewGuid():N}.py");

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

        return directory?.FullName ?? throw new InvalidOperationException("InferHub.sln not found above the test binaries");
    }
}

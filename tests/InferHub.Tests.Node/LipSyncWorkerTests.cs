using System.Diagnostics;
using InferHub.Node.Configuration;

namespace InferHub.Tests;

/// <summary>
/// Phase 191 in the shipped <c>diffusion_worker.py</c> and <c>lipsync.py</c>: the two opt-ins, consent, the refusals that
/// come before the load, the plan's segments and the loop over the source. CI has no torch, no ffmpeg-in-a-test and no
/// MuseTalk weights, so the probe, the decoder and the encoder are replaced by stand-ins that record what they were
/// asked, and the model by one that marks each frame it touched; the real model ran on the GPU rig (release notes).
/// </summary>
public class LipSyncWorkerTests
{
    private const string Prelude = """
        import importlib.util, os, sys, tempfile, types
        import numpy as np

        os.environ["INFERHUB_IMAGE_RECIPES"] = sys.argv[2]
        os.environ.pop("INFERHUB_IMAGE_LIPSYNC", None)
        os.environ.pop("INFERHUB_IMAGE_LIPSYNC_SHARPEN", None)
        spec = importlib.util.spec_from_file_location("diffusion_worker", sys.argv[1])
        dw = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(dw)
        ls = dw.lipsync

        from inferhub_worker import File, ToolError

        recipes = dw.load_recipes()
        muse = recipes["musetalk-1.5"]
        dw.log = lambda message: None
        ls.log = lambda message: None
        dw.accepted_licenses = lambda: {"musetalk"}

        clip = {"width": 64, "height": 48, "fps": 25.0}
        voice = {"seconds": 2.0}
        ls.probe = lambda path: dict(clip)
        ls.read_voice = lambda path: np.zeros(int(voice["seconds"] * ls.WHISPER_RATE), dtype=np.float32)
        source = {"count": 10}
        ls.read_frames = lambda path, limit: [np.full((48, 64, 3), i, dtype=np.uint8) for i in range(min(source["count"], limit))]

        written = []
        ls.encode = lambda frames, fps, path: (written.append(("encode", len(frames))), open(path, "wb").write(b"x"))
        ls.mux = lambda picture, v, path, model, seconds: (written.append(("mux", round(seconds, 3))), open(path, "wb").write(b"x"))
        ls.mark_only = lambda picture, path, model: (written.append(("mark", model)), open(path, "wb").write(b"x"))

        class Model:
            batch = 4
            faceless = set()
            def voice_windows(self, v, fps): return np.zeros((ls.timeline_frames(len(v) / ls.WHISPER_RATE, fps), 50, 384))
            def face_box(self, frame): return None if int(frame[0, 0, 0]) in self.faceless else (0, 0, 8, 8)
            def latents(self, frame, box): return int(frame[0, 0, 0])
            def mouths(self, refs, prompts): return list(refs)
            def paste(self, frame, mouth, box):
                out = frame.copy(); out[0, 0, 1] = 255; return out

        model = Model()
        loaded = []
        def load(recipe, accepted):
            loaded.append(recipe["id"])
            return model, 1.0, []
        dw.load = load

        class Request:
            def __init__(self, payload, files=True):
                self.scratch = tempfile.mkdtemp()
                self.payload = payload
                self.model = "musetalk-1.5"
                self.capability = "lipsync"
                self.files = []
                if files:
                    for name in ("video", "audio"):
                        path = os.path.join(self.scratch, name)
                        open(path, "wb").write(b"not decoded here")
                        self.files.append(File(name, "application/octet-stream", path))
                self.steps = []
            def progress(self, step, total_steps=None): self.steps.append((step, total_steps))
            def raise_if_cancelled(self): pass
            def output(self, name, media_type):
                return File(name, media_type, os.path.join(self.scratch, name))

        dw.recipe_for = lambda request: (muse, recipes)

        def refused(payload, code=None):
            before = len(loaded)
            try:
                dw.lip_sync(Request(payload))
            except ToolError as error:
                assert len(loaded) == before, "refused after the model loaded"
                if code is not None:
                    assert error.code == code, (error.code, str(error))
                return str(error)
            raise AssertionError("not refused")

        """;

    [PythonNumpyFact]
    public void TheRecipeIsOfferedOnlyWithTheFlagAndItsLicenceAndIsDeclaredUnderItsOwnKind() => Run("""
        assert ls.is_lipsync(muse) and dw.media_of(muse) == "lipsync"
        assert ls.declaration_problem(muse) is None, ls.declaration_problem(muse)

        # D4: off until the owner turns it on, whatever the licence says.
        assert "musetalk-1.5" not in dw.offered(recipes, "cuda", quiet=True)
        os.environ["INFERHUB_IMAGE_LIPSYNC"] = "true"
        assert "musetalk-1.5" in dw.offered(recipes, "cuda", quiet=True)

        # The licence is a second, separate grant.
        dw.accepted_licenses = lambda: set()
        assert "musetalk-1.5" not in dw.offered(recipes, "cuda", quiet=True)

        dw.can_encode_video = lambda: True
        frames = {f["kind"]: f["models"] for f in dw.capability_frames(recipes, list(recipes))}
        assert frames["lipsync"] == ["musetalk-1.5"], frames
        assert all("musetalk-1.5" not in frames[k] for k in ("image", "image-edit", "video", "video-edit")), frames

        # A node that cannot write an mp4 declares no lip sync either (57 D2).
        dw.can_encode_video = lambda: False
        frames = {f["kind"]: f["models"] for f in dw.capability_frames(recipes, list(recipes))}
        assert frames["lipsync"] == [], frames
        """);

    [PythonNumpyFact]
    public void TheFlagAndConsentAreCheckedByTheWorkerBeforeAnythingIsReadOrLoaded() => Run("""
        error = refused({"consent": True}, "model_unavailable")
        assert "Tools:Image:LipSync:Enabled" in error, error

        os.environ["INFERHUB_IMAGE_LIPSYNC"] = "true"
        for consent in (None, False, "true", 1):
            error = refused({} if consent is None else {"consent": consent}, "invalid_request")
            assert "consent must be true" in error, error
        """);

    [PythonNumpyFact]
    public void TheAnswerIsAsLongAsTheVoiceTheClipLoopsForwardsAndBackAndIsMarkedAndMetered() => Run("""
        os.environ["INFERHUB_IMAGE_LIPSYNC"] = "true"
        model.faceless = {3}
        request = Request({"consent": True})
        payload, files = dw.lip_sync(request)

        # Two seconds at 25 fps: 50 frames from a 10-frame clip.
        video = payload["videos"][0]
        assert video["frames"] == 50 and video["seconds"] == 2.0, video
        assert video["aiGenerated"] is True and video["operation"] == "lipsync" and video["steps"] == 1, video

        # Frame 3 of the source had no face: it comes back as the clip's own every time the loop passes it, and is not
        # metered (57 D4: one UNet pass per frame with a face).
        passes = sum(1 for i in range(50) if ls.cycle_index(i, 10) == 3)
        assert video["denoisedFrames"] == 50 - passes, video
        assert payload["warnings"] == [f"{passes} of 50 frames had no face and are the clip's own"], payload["warnings"]

        # A whole clip is muxed with the voice, cut to the answer's length.
        assert written == [("encode", 50), ("mux", 2.0)], written
        assert request.steps[-1] == (50, 50), request.steps

        # The loop never jumps: forwards, then backwards.
        assert [ls.cycle_index(i, 4) for i in range(10)] == [0, 1, 2, 3, 3, 2, 1, 0, 0, 1]
        """);

    [PythonNumpyFact]
    public void ThePlanCutsTheVoiceIntoSegmentsThatMeetEndToEndAndASegmentIsPictureOnly() => Run("""
        os.environ["INFERHUB_IMAGE_LIPSYNC"] = "true"
        voice["seconds"] = 24.0
        payload, files = dw.lip_sync(Request({"consent": True, "operation": "plan", "max_segments": 24}))
        plan = payload["plan"]

        # 600 frames in pieces of segmentFrames (250), no overlap (D6), the last one short rather than moved back.
        assert files == [] and loaded == [], loaded
        assert plan["overlap"] == 0 and not plan["whole"], plan
        assert [(s["start_frame"], s["frames"]) for s in plan["segments"]] == [(0, 250), (250, 250), (500, 100)], plan

        error = refused({"consent": True, "operation": "plan", "max_segments": 2})
        assert "allows 2 (Images:Video:Segments:MaxSegments)" in error, error

        voice["seconds"] = 4.0
        payload, _ = dw.lip_sync(Request({"consent": True, "operation": "plan"}))
        assert payload["plan"]["whole"] and payload["plan"]["segments"] == [], payload

        # A window off the timeline is refused before the load; a segment carries no voice, only the mark.
        error = refused({"consent": True, "start_frame": 90, "segment_frames": 20})
        assert "outside the 100 frames" in error, error

        written.clear()
        payload, _ = dw.lip_sync(Request({"consent": True, "start_frame": 50, "segment_frames": 50}))
        assert payload["videos"][0]["frames"] == 50
        assert written == [("encode", 50), ("mark", "musetalk-1.5")], written
        """);

    [PythonNumpyFact]
    public void AVoiceTooLongAFrameTooLargeAClipWithNoFaceAndAClipTooLongToHoldAreRefusedByName() => Run("""
        os.environ["INFERHUB_IMAGE_LIPSYNC"] = "true"

        voice["seconds"] = 121.0
        assert "at most 120 s" in refused({"consent": True})

        voice["seconds"] = 2.0
        clip.update(width=3840, height=2160)
        assert "at most 2073600 pixels" in refused({"consent": True})

        clip.update(width=64, height=48)
        voice["seconds"] = 0.01
        assert "shorter than one frame" in refused({"consent": True})

        # A clip with no face costs the load, and then says why.
        voice["seconds"] = 2.0
        model.faceless = set(range(10))
        try:
            dw.lip_sync(Request({"consent": True}))
            raise AssertionError("not refused")
        except ToolError as error:
            assert "no face was found" in str(error), str(error)
        model.faceless = set()

        # Only as many source frames as the budget holds; a clip longer than that is refused rather than cut.
        muse["maxSourceBytes"] = 64 * 48 * 3 * 5
        try:
            dw.lip_sync(Request({"consent": True}))
            raise AssertionError("not refused")
        except ToolError as error:
            assert "holds 5 source frames" in str(error), str(error)

        # A clip shorter than the budget and than the voice is looped, never refused.
        source["count"] = 4
        payload, _ = dw.lip_sync(Request({"consent": True}))
        assert payload["videos"][0]["frames"] == 50
        """);

    [PythonNumpyFact]
    public void SharpeningIsOffUntilTheOwnerSetsItAndOnlyThenIsTheRestorerFetchedPinnedAndProvedAgain() => Run("""
        # v3.152.1. Off by default: the restorer is not a component, so it is neither downloaded nor loaded.
        assert ls.sharpen_strength() == 0 and not ls.sharpens(muse)
        assert "sharpen" not in ls.components_of(muse), list(ls.components_of(muse))
        plain = dw.ready_marker(muse)

        # Anything that is not a number in (0, 1] is off, never a guess: a typo must not fetch 350 MB.
        for value in ("abc", "-1", "7", "0", "1.5", ""):
            os.environ["INFERHUB_IMAGE_LIPSYNC_SHARPEN"] = value
            assert ls.sharpen_strength() == 0, value
            assert "sharpen" not in ls.components_of(muse), value

        os.environ["INFERHUB_IMAGE_LIPSYNC_SHARPEN"] = "0.7"
        assert ls.sharpen_strength() == 0.7 and ls.sharpens(muse)
        part = ls.components_of(muse)["sharpen"]
        assert part["repo"] and len(part["revision"]) == 40, part

        # A mirror, so every file it fetches is pinned by digest and checked before it is used.
        assert all(part["sha256"].get(f) for f in part["files"]), part
        assert "huggingface-cli download " + part["repo"] in dw.prefetch_command(muse)

        # A recipe proved without the restorer is not ready once sharpening is on: the fetch runs again.
        assert dw.ready_marker(muse) != plain and dw.ready_marker(muse).endswith("-sharpen")

        # A recipe that names no restorer ignores the key rather than failing.
        bare = {k: v for k, v in muse.items() if k != "sharpen"}
        assert not ls.sharpens(bare) and "sharpen" not in ls.components_of(bare)

        # The mix: 0 keeps MuseTalk's crop, 1 is the restorer's, between is between; uint8 out, in range.
        original = np.full((2, 4, 4, 3), 100, dtype=np.uint8)
        restored = np.full((2, 4, 4, 3), 200.0, dtype=np.float32)
        assert all((f == 100).all() for f in ls.blend_restored(original, restored, 0.0))
        assert all((f == 200).all() for f in ls.blend_restored(original, restored, 1.0))
        mixed = ls.blend_restored(original, restored, 0.7)
        assert len(mixed) == 2 and mixed[0].dtype == np.uint8 and (mixed[0] == 170).all(), mixed[0][0, 0]
        assert (ls.blend_restored(original, restored + 400, 1.0)[0] == 255).all()
        """);

    [Theory]
    [InlineData(0.0, true)]
    [InlineData(0.7, true)]
    [InlineData(1.0, true)]
    [InlineData(7.0, false)]
    [InlineData(-0.1, false)]
    [InlineData(double.NaN, false)]
    public void TheSharpenKeyIsOffByDefaultStatedToTheWorkerAndHeldBetweenZeroAndOne(double sharpen, bool valid)
    {
        Assert.Equal("0", new ToolOptions().WorkerEnvironment()["INFERHUB_IMAGE_LIPSYNC_SHARPEN"]);

        var options = new ToolOptions { Image = { LipSync = { Sharpen = sharpen } } };
        var result = new ToolOptionsValidator().Validate(null, options);

        Assert.Equal(valid, result.Succeeded);

        if (valid)
        {
            // Invariant culture: a node whose locale writes 0,7 must not hand the worker a number it reads as off.
            Assert.Equal(sharpen.ToString(System.Globalization.CultureInfo.InvariantCulture),
                options.WorkerEnvironment()["INFERHUB_IMAGE_LIPSYNC_SHARPEN"]);
        }
        else
        {
            Assert.Contains("Tools:Image:LipSync:Sharpen", string.Join("\n", result.Failures!));
        }
    }

    private static void Run(string body)
    {
        var python = PythonNumpyTestGate.Interpreter!;
        var root = RepositoryRoot();
        var script = Path.Combine(Path.GetTempPath(), $"inferhub-lipsync-{Guid.NewGuid():N}.py");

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
            start.Environment.Remove("INFERHUB_IMAGE_LIPSYNC");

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

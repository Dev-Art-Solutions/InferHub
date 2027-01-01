namespace InferHub.Tests;

/// <summary>
/// Phase 190 in the shipped <c>diffusion_worker.py</c>: how a clip is cut, what a segment hands VACE, and how the join lays
/// the segments on one timeline. The same stand-ins as <see cref="VideoEditWorkerTests"/> — frames made here, a pipeline
/// that records its arguments, a writer that keeps the frames — because CI has no torch and no card. The real decoder,
/// encoder and seams ran on the GPU rig and the published image.
/// </summary>
public class VideoSegmentWorkerTests
{
    private static void Run(string body) => VideoEditWorkerTests.Run(body);

    [PythonNumpyFact]
    public void AClipIsCutIntoTheLongestOfferOverlappingAndTheLastSegmentEndsOnTheLastFrame() => Run("""
        def starts(available, limit=24):
            plan = dw.plan_segments(vace, available, limit)
            return None if plan["whole"] else [s["start_frame"] for s in plan["segments"]]

        # 81 frames is the longest offer; 189 took half a second more in one piece, so up to 89 is whole.
        assert starts(81) is None and starts(89) is None, (starts(81), starts(89))
        assert starts(90) == [0, 9], starts(90)
        assert starts(145) == [0, 64], starts(145)
        assert starts(209) == [0, 73, 128], starts(209)

        plan = dw.plan_segments(vace, 209, 24)
        assert plan["overlap"] == 8 and all(s["frames"] == 81 and s["seconds"] == 5 for s in plan["segments"]), plan

        # Every frame is covered and each segment starts inside the one before.
        for available in range(90, 700, 7):
            segments = dw.plan_segments(vace, available, 24)["segments"]
            assert segments[0]["start_frame"] == 0 and segments[-1]["start_frame"] + 81 == available, (available, segments)
            for a, b in zip(segments, segments[1:]):
                assert a["start_frame"] < b["start_frame"] <= a["start_frame"] + 81 - 8, (available, a, b)

        try:
            dw.plan_segments(vace, 209, 2)
        except dw.ToolError as error:
            assert "3 segments" in str(error) and "at most 2" in str(error) and "MaxSegments" in str(error), str(error)
        else:
            raise AssertionError("a clip past the hub's ceiling was planned")

        try:
            dw.plan_segments(dict(vace, segmentOverlap=81), 209, 24)
        except dw.ToolError as error:
            assert "segmentOverlap" in str(error), str(error)
        else:
            raise AssertionError("an overlap as long as a segment was planned")
        """);

    [PythonNumpyFact]
    public void ThePlanProbesTheClipLoadsNoModelAndRefusesABadMaskFirst() => Run("""
        clip.update({"seconds": 13.06})
        result, files = dw.edit_video(request({"operation": "plan", "edit_operation": "restyle", "max_segments": 24}))
        plan = result["plan"]
        assert files == [] and not loaded and not pipe.calls, (files, loaded)
        assert (plan["width"], plan["height"], plan["fps"], plan["frames"]) == (832, 480, 16.0, 209), plan
        assert [s["start_frame"] for s in plan["segments"]] == [0, 73, 128], plan

        # An inpaint's mask is read at the plan, so a wrong one fails before any segment is sent.
        message = refused({"operation": "plan", "edit_operation": "inpaint", "has_mask": True}, selection(512, 512))
        assert "a mask must be the clip's size" in message, message

        message = refused({"operation": "plan", "edit_operation": "extend"})
        assert "restyle or an inpaint" in message, message
        """);

    [PythonNumpyFact]
    public void ASegmentReadsItsWindowAndComesBackAsPictureOnlyWithTheSharedSeed() => Run("""
        reads = []
        def read_window(path, w, h, fps, limit=None, start=0):
            reads.append((start, limit))
            return [Image.new("RGB", (w, h), (start % 256, 0, 0))] * (limit or 81)
        dw.read_clip = read_window

        result, files = dw.edit_video(request({"operation": "restyle", "start_frame": 73, "segment_frames": 81,
                                               "seconds": 5, "seed": 4242, "width": 832, "height": 480}))

        assert reads == [(73, 81)], reads
        call = pipe.calls[-1]
        assert call["num_frames"] == 81 and len(call["video"]) == 81, call["num_frames"]
        assert result["videos"][0]["seed"] == 4242 and result["videos"][0]["frames"] == 81, result
        assert sounds == [], "a segment carries no sound; it is laid once, at the join"
        assert len(exported) == 1 and len(exported[0][0]) == 81
        """);

    [PythonNumpyFact]
    public void ASegmentTwoFramesShortIsPaddedAndOneFurtherShortIsRefusedBeforeTheLoad() => Run("""
        count = {"n": 79}
        dw.read_clip = lambda path, w, h, fps, limit=None, start=0: [Image.new("RGB", (w, h), (i, 0, 0)) for i in range(count["n"])]

        dw.edit_video(request({"operation": "restyle", "start_frame": 128, "segment_frames": 81, "seconds": 5}))
        video = pipe.calls[-1]["video"]
        assert len(video) == 81 and video[-1].getpixel((0, 0)) == video[78].getpixel((0, 0)) == (78, 0, 0)

        loaded.clear()
        count["n"] = 78
        message = refused({"operation": "restyle", "start_frame": 128, "segment_frames": 81, "seconds": 5})
        assert "needs 81 frames and the clip has 78" in message, message
        """);

    [PythonNumpyFact]
    public void TheCrossfadeMovesLinearlyAndNoSharedFrameIsEitherSegmentAlone() => Run("""
        import numpy as np
        a, b = np.zeros((2, 2, 3), np.uint8), np.full((2, 2, 3), 90, np.uint8)
        spans = [(0, 81), (73, 154)]
        # An 8-frame overlap from frame 73 to 80: the later segment's share is 1/9 … 8/9.
        values = [int(dw.crossfade([a, b], dw.blend_weights(spans, [0, 1], t))[0, 0, 0]) for t in range(73, 81)]
        assert values == [10, 20, 30, 40, 50, 60, 70, 80], values

        # A short clip: 33-frame segments at 0, 25 and 31 over 64 frames. Frames 31 and 32 are in all three; the middle
        # one is weighed too, and no frame's mix jumps by more than a fifth from the one before.
        spans = [(0, 33), (25, 58), (31, 64)]
        shares = []
        for t in range(64):
            covering = [i for i, (s, e) in enumerate(spans) if s <= t < e]
            w = dict(zip(covering, dw.blend_weights(spans, covering, t)))
            shares.append([w.get(i, 0.0) for i in range(3)])
        assert all(x > 0 for x in shares[31]) and all(x > 0 for x in shares[32]), shares[31:33]
        jumps = [max(abs(p - q) for p, q in zip(shares[t], shares[t - 1])) for t in range(1, 64)]
        assert max(jumps) <= 0.2, max(jumps)
        """);

    [PythonNumpyFact]
    public void TheColourMatchGivesTheLaterSegmentTheEarlierOnesMeanAndSpreadOverTheOverlap() => Run("""
        import numpy as np
        rng = np.random.default_rng(190)
        previous = [rng.integers(20, 200, (8, 8, 3)).astype(np.uint8) for _ in range(81)]
        # The same picture in another palette: contrast 0.8, brighter by 40.
        current = [np.clip(f.astype(np.float32) * 0.8 + 40, 0, 255).astype(np.uint8) for f in previous[73:]] + previous[:73]
        gain, bias = dw.match_colour(previous, current, (73, 0))
        assert np.allclose(gain, 1.25, atol=0.02) and np.allclose(bias, -50, atol=2), (gain, bias)

        # A flat overlap (a fade to black) keeps the gain at 1 and moves the level only.
        flat = [np.full((8, 8, 3), 60, np.uint8)] * 81
        gain, bias = dw.match_colour(previous, flat, (73, 0))
        assert np.allclose(gain, 1.0), gain
        """);

    [PythonNumpyFact]
    public void TheJoinLaysEverySegmentInTheFirstOnesColoursAndTheSourcesSoundOverTheWhole() => Run("""
        import numpy as np

        # One picture (a gradient) in every segment, each in another palette: segment i is contrast 1 - 0.1 i, plus 30 i.
        base = np.tile(np.linspace(20, 220, 64, dtype=np.float32)[None, :, None], (32, 1, 3))
        def segment_of(path, w, h, fps, limit=None, start=0):
            index = int(os.path.basename(path).split("-")[1].split(".")[0])
            frame = np.clip(base * (1 - 0.1 * index) + 30 * index, 0, 255).astype(np.uint8)
            return [Image.fromarray(frame)] * 81
        dw.read_clip = segment_of

        written = []
        class Writer:
            def __enter__(self): return self
            def __exit__(self, *a): return False
            def append_data(self, frame): written.append(np.asarray(frame).astype(np.int16))
        imageio.get_writer = lambda path, **kwargs: Writer()

        scratch = tempfile.mkdtemp()
        files = []
        for name in ["segment-0", "segment-1", "segment-2", "video"]:
            path = os.path.join(scratch, name + ".mp4")
            open(path, "wb").write(b"x")
            files.append(File(name, "video/mp4", path))
        r = dw.Request(id="j1", capability="video-edit", model="wan-vace-1.3b", files=files, scratch=scratch,
                       payload={"op": "video-edit", "operation": "join", "width": 64, "height": 32, "fps": 16, "frames": 209,
                                "segments": [{"start_frame": 0, "frames": 81}, {"start_frame": 73, "frames": 81},
                                             {"start_frame": 128, "frames": 81}]})
        r.raise_if_cancelled = lambda: None
        result, outputs = dw.edit_video(r)

        first = written[0]
        assert len(written) == 209, len(written)
        worst = max(int(np.abs(frame - first).max()) for frame in written)
        assert worst <= 2, f"a frame differs from the first segment's colours by {worst}"
        assert sounds == [True], "the source's sound over the joined picture, as long as the picture"
        assert result["videos"][0]["frames"] == 209 and result["videos"][0]["seconds"] == round(209 / 16, 4), result
        assert not loaded, "a join loads no model"

        r.files = [f for f in files if f.name != "segment-1"]
        try:
            dw.edit_video(r)
        except dw.ToolError as error:
            assert "segment-1" in str(error), str(error)
        else:
            raise AssertionError("a join with a segment missing went ahead")
        """);
}

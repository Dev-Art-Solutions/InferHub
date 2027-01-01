using System.Text.Json;
using InferHub.Shared.Contracts;
using InferHub.Shared.Images;

namespace InferHub.Tests;

/// <summary>
/// Phase 190: the node's plan as the hub reads it, and the three payloads the hub writes around it — plan, segment, join.
/// </summary>
public class VideoSegmentContractTests
{
    private static readonly ToolAttachment Clip = new("my-long-walk.mp4", "video/mp4", [0, 0, 0, 24, 102, 116, 121, 112]);

    private static VideoEditRequest Restyle(long? seed = null)
    {
        var fields = new Dictionary<string, string> { ["model"] = "wan-vace-1.3b", ["prompt"] = "oil paint" };

        if (seed is { } s)
        {
            fields["seed"] = s.ToString();
        }

        return VideoEditRequest.TryParseForm(false, name => fields.GetValueOrDefault(name), _ => null, Clip, null, out _, out _)!;
    }

    private static string PlanJson(bool whole, params (int Start, int Frames)[] segments) => JsonSerializer.Serialize(new
    {
        model = "wan-vace-1.3b",
        plan = new
        {
            fps = 16.0,
            width = 832,
            height = 480,
            frames = 209,
            overlap = 8,
            whole,
            segments = segments.Select(s => new { start_frame = s.Start, frames = s.Frames, seconds = 5 }).ToArray()
        }
    });

    [Fact]
    public void APlanThatCoversTheClipIsReadWithItsSegmentsInOrder()
    {
        var plan = VideoSegmentPlan.TryParse(PlanJson(false, (0, 81), (73, 81), (128, 81)));

        Assert.NotNull(plan);
        Assert.False(plan.Whole);
        Assert.Equal([0, 1, 2], plan.Segments.Select(s => s.Index));
        Assert.Equal(209, plan.Segments[^1].EndFrame);
        Assert.Equal(5, plan.Segments[1].Seconds);
    }

    [Fact]
    public void APlanWithAGapOutOfOrderOrShortOfTheEndIsRefusedNotJoinedWithAHole()
    {
        // A gap: frames 81–89 in no segment.
        Assert.Null(VideoSegmentPlan.TryParse(PlanJson(false, (0, 81), (90, 81), (128, 81))));

        // Out of order.
        Assert.Null(VideoSegmentPlan.TryParse(PlanJson(false, (0, 81), (128, 81), (73, 81))));

        // Short of the end: the last frame is 208, the last segment ends at 154.
        Assert.Null(VideoSegmentPlan.TryParse(PlanJson(false, (0, 81), (73, 81))));

        // Not starting at the first frame, no segments, or not a plan at all.
        Assert.Null(VideoSegmentPlan.TryParse(PlanJson(false, (1, 81), (73, 81), (128, 81))));
        Assert.Null(VideoSegmentPlan.TryParse(PlanJson(false)));
        Assert.Null(VideoSegmentPlan.TryParse("""{"videos": []}"""));
        Assert.Null(VideoSegmentPlan.TryParse("not json"));
    }

    [Fact]
    public void AWholePlanNeedsNoSegments()
    {
        var plan = VideoSegmentPlan.TryParse(PlanJson(true));

        Assert.NotNull(plan);
        Assert.True(plan.Whole);
        Assert.Empty(plan.Segments);
    }

    [Fact]
    public void ThePlanRequestCarriesTheCallersFieldsTheEditItPlansAndTheHubsCeiling()
    {
        var payload = JsonDocument.Parse(VideoSegmentPlan.PlanPayload(Restyle(7), maxSegments: 12)).RootElement;

        Assert.Equal("video-edit", payload.GetProperty("op").GetString());
        Assert.Equal("plan", payload.GetProperty("operation").GetString());
        Assert.Equal("restyle", payload.GetProperty("edit_operation").GetString());
        Assert.Equal(12, payload.GetProperty("max_segments").GetInt32());
        Assert.Equal("oil paint", payload.GetProperty("prompt").GetString());
    }

    [Fact]
    public void EverySegmentHasThePlansSizeItsOwnWindowAndTheOneSeed()
    {
        var plan = VideoSegmentPlan.TryParse(PlanJson(false, (0, 81), (73, 81), (128, 81)))!;
        var request = Restyle();

        var payloads = plan.Segments.Select(s => JsonDocument.Parse(plan.SegmentPayload(request, s, 4242)).RootElement).ToArray();

        Assert.All(payloads, p =>
        {
            Assert.Equal("restyle", p.GetProperty("operation").GetString());
            Assert.Equal(832, p.GetProperty("width").GetInt32());
            Assert.Equal(480, p.GetProperty("height").GetInt32());
            Assert.Equal(4242, p.GetProperty("seed").GetInt64());
            Assert.Equal(5, p.GetProperty("seconds").GetDouble());
            Assert.Equal(81, p.GetProperty("segment_frames").GetInt32());
        });

        Assert.Equal([0, 73, 128], payloads.Select(p => p.GetProperty("start_frame").GetInt32()));

        // The caller's own payload is untouched: a clip that fits is sent exactly as v3.150 sent it (D1).
        var original = JsonDocument.Parse(request.ToToolPayload()).RootElement;
        Assert.False(original.TryGetProperty("start_frame", out _));
        Assert.False(original.TryGetProperty("seed", out _));
    }

    [Fact]
    public void TheJoinCarriesTheTimelineNoPromptAndEachSegmentUnderItsIndexThenTheSource()
    {
        var plan = VideoSegmentPlan.TryParse(PlanJson(false, (0, 81), (73, 81), (128, 81)))!;
        var request = Restyle();

        var payload = JsonDocument.Parse(plan.JoinPayload(request)).RootElement;

        Assert.Equal("join", payload.GetProperty("operation").GetString());
        Assert.Equal(209, payload.GetProperty("frames").GetInt32());
        Assert.Equal(16, payload.GetProperty("fps").GetDouble());
        Assert.False(payload.TryGetProperty("prompt", out _));
        Assert.False(payload.TryGetProperty("consent", out _));
        Assert.Equal([0, 73, 128], payload.GetProperty("segments").EnumerateArray().Select(s => s.GetProperty("start_frame").GetInt32()));

        var segments = Enumerable.Range(0, 3).Select(i => new ToolAttachment("video-0.mp4", "video/mp4", [(byte)i])).ToArray();
        var parts = VideoSegmentPlan.JoinParts(segments, request.SoundParts);

        Assert.Equal(["segment-0", "segment-1", "segment-2", "video"], parts.Select(p => p.Name));
        Assert.Equal([0, 1, 2], parts.Take(3).Select(p => (int)p.Bytes[0]));
    }
}

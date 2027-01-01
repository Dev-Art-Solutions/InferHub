using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using InferHub.Shared.Contracts;

namespace InferHub.Shared.Images;

/// <summary>
/// A clip request a hub may cut into segments (phase 190; lip sync since 191, D6): what a plan, a segment and the join are
/// sent is the request's own payload with the window written in, and the join is handed the parts whose sound it lays.
/// </summary>
public interface ISegmentableClip : IImageRequest
{
    /// <summary>The caller's seed, or null for one the hub draws and every segment shares.</summary>
    long? Seed { get; }

    /// <summary>What the join lays under the joined picture: the source clip for an edit, the voice for a lip sync.</summary>
    IReadOnlyList<ToolAttachment> SoundParts { get; }

    /// <summary>The edit operation the plan is made for, or null when the kind has only one.</summary>
    string? EditOperation => null;
}

/// <summary>
/// One piece of a long clip (phase 190, D2): <see cref="Frames"/> frames of the plan's timeline from <see cref="StartFrame"/>,
/// asked for as <see cref="Seconds"/>, the recipe's label for that many frames.
/// </summary>
public sealed record VideoSegment(int Index, int StartFrame, int Frames, double Seconds)
{
    public int EndFrame => StartFrame + Frames;
}

/// <summary>
/// The node's answer to <c>operation: "plan"</c> (phase 190, D2): how one clip is cut. The hub reads it and never makes
/// one, because the recipe's grid and the clip's length are both the node's (46 D6).
/// </summary>
/// <param name="Whole">The clip fits one job: the original request is dispatched unchanged (D1).</param>
/// <param name="Frames">The clip's length on the recipe's timeline, at <see cref="Fps"/>.</param>
public sealed record VideoSegmentPlan(
    double Fps,
    int Width,
    int Height,
    int Frames,
    int Overlap,
    bool Whole,
    IReadOnlyList<VideoSegment> Segments)
{
    /// <summary>The operation the worker plans under. Never a client's word: the routes say restyle, inpaint or extend.</summary>
    public const string PlanOperation = "plan";

    /// <summary>The operation that lays the segments on one timeline.</summary>
    public const string JoinOperation = "join";

    /// <summary>The part a segment's clip travels in to the join, by index: <c>segment-0</c>, <c>segment-1</c>, ….</summary>
    public static string SegmentPart(int index) => $"segment-{index}";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// Reads a plan out of the worker's result payload (<c>{"plan": {…}}</c>). Null when it is not one, or when it is
    /// one the hub cannot follow: segments out of order, gaps between them, or a last one that does not reach the end.
    /// A plan like that would join into a clip with a hole in it, and the honest answer is the worker's bug, not a clip.
    /// </summary>
    public static VideoSegmentPlan? TryParse(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(payloadJson);

            if (document.RootElement.ValueKind is not JsonValueKind.Object
                || !document.RootElement.TryGetProperty("plan", out var plan)
                || plan.ValueKind is not JsonValueKind.Object)
            {
                return null;
            }

            var fps = Number(plan, "fps");
            var width = Int(plan, "width");
            var height = Int(plan, "height");
            var frames = Int(plan, "frames");
            var overlap = Int(plan, "overlap") ?? 0;
            var whole = plan.TryGetProperty("whole", out var w) && w.ValueKind is JsonValueKind.True;

            if (fps is not > 0 || width is not > 0 || height is not > 0 || frames is not > 0 || overlap < 0)
            {
                return null;
            }

            var segments = new List<VideoSegment>();

            if (plan.TryGetProperty("segments", out var array) && array.ValueKind is JsonValueKind.Array)
            {
                foreach (var entry in array.EnumerateArray())
                {
                    if (entry.ValueKind is not JsonValueKind.Object
                        || Int(entry, "start_frame") is not { } start
                        || Int(entry, "frames") is not { } length
                        || Number(entry, "seconds") is not { } seconds
                        || start < 0 || length <= 0 || seconds <= 0)
                    {
                        return null;
                    }

                    segments.Add(new VideoSegment(segments.Count, start, length, seconds));
                }
            }

            var parsed = new VideoSegmentPlan(fps.Value, width.Value, height.Value, frames.Value, overlap, whole, segments);
            return whole || parsed.Covers() ? parsed : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Every frame of the clip is in at least one segment, in order, and each next one starts inside or at the end of the
    /// one before — so the join has something to lay on every frame.
    /// </summary>
    public bool Covers()
    {
        if (Segments.Count == 0 || Segments[0].StartFrame != 0)
        {
            return false;
        }

        for (var i = 1; i < Segments.Count; i++)
        {
            if (Segments[i].StartFrame <= Segments[i - 1].StartFrame || Segments[i].StartFrame > Segments[i - 1].EndFrame)
            {
                return false;
            }
        }

        return Segments[^1].EndFrame >= Frames;
    }

    /// <summary>
    /// The plan request (D2): the caller's payload with the operation the worker plans under and the hub's ceiling. The
    /// prompt and the rest travel too, so the worker refuses a bad request here, before a segment is sent anywhere.
    /// </summary>
    public static string PlanPayload(ISegmentableClip request, int maxSegments) => Rewrite(
        request,
        payload =>
        {
            payload["operation"] = PlanOperation;
            if (request.EditOperation is { } operation)
            {
                payload["edit_operation"] = operation;
            }

            payload["max_segments"] = maxSegments;
        });

    /// <summary>
    /// One segment (D3): the caller's payload, the plan's size, the segment's window and the one seed every segment shares.
    /// </summary>
    public string SegmentPayload(ISegmentableClip request, VideoSegment segment, long seed) => Rewrite(
        request,
        payload =>
        {
            payload["width"] = Width;
            payload["height"] = Height;
            payload["seconds"] = segment.Seconds;
            payload["seed"] = seed;
            payload["start_frame"] = segment.StartFrame;
            payload["segment_frames"] = segment.Frames;
        });

    /// <summary>
    /// The join (D4): the timeline the segments are laid on. No prompt: nothing is generated. A lip sync's consent travels
    /// (191 D4), because the join is what lays the voice under the face, and the worker refuses it without one.
    /// </summary>
    public string JoinPayload(ISegmentableClip request)
    {
        var payload = JsonSerializer.SerializeToNode(
            new
            {
                op = request.Capability,
                operation = JoinOperation,
                model = request.Model,
                width = Width,
                height = Height,
                fps = Fps,
                frames = Frames,
                segments = Segments.Select(segment => new { start_frame = segment.StartFrame, frames = segment.Frames }).ToArray()
            },
            Json)!.AsObject();

        if (JsonNode.Parse(request.ToToolPayload())?["consent"] is { } consent)
        {
            payload["consent"] = consent.DeepClone();
        }

        return payload.ToJsonString();
    }

    /// <summary>What the join is sent: each segment's clip under its index, then the parts its sound comes from.</summary>
    public static IReadOnlyList<ToolAttachment> JoinParts(IReadOnlyList<ToolAttachment> segments, IReadOnlyList<ToolAttachment> sound) =>
        [.. segments.Select((clip, index) => clip with { Name = SegmentPart(index) }), .. sound];

    private static string Rewrite(ISegmentableClip request, Action<JsonObject> change)
    {
        var payload = JsonNode.Parse(request.ToToolPayload())!.AsObject();
        change(payload);
        return payload.ToJsonString();
    }

    private static int? Int(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.Number && value.TryGetInt32(out var parsed)
            ? parsed
            : null;

    private static double? Number(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.Number && value.TryGetDouble(out var parsed)
            ? parsed
            : null;
}

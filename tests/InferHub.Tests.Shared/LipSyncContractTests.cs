using System.Text.Json;
using InferHub.Shared.Contracts;
using InferHub.Shared.Images;

namespace InferHub.Tests;

/// <summary>
/// Phase 191: <c>POST /v1/videos/lipsync</c> as multipart, parsed once for both hosts, and its segments.
/// </summary>
public class LipSyncContractTests
{
    private static readonly ToolAttachment Clip = new("my-interview.mp4", "video/mp4", [0, 0, 0, 24, 102, 116, 121, 112]);

    private static readonly ToolAttachment Voice = new("my-voice.wav", "audio/wav", [82, 73, 70, 70]);

    private static LipSyncRequest? Parse(Dictionary<string, string> fields, ToolAttachment? video, ToolAttachment? audio, out string error, out string? param) =>
        LipSyncRequest.TryParseForm(name => fields.GetValueOrDefault(name), video, audio, out error, out param);

    private static LipSyncRequest Valid() =>
        Parse(new() { ["model"] = "musetalk-1.5", ["consent"] = "true" }, Clip, Voice, out _, out _)!;

    [Fact]
    public void AClipAndAVoiceWithConsentBecomeALipSyncJobUnderTheirRoles()
    {
        var request = Parse(new() { ["model"] = "musetalk-1.5", ["consent"] = "true" }, Clip, Voice, out var error, out _);

        Assert.True(request is not null, error);
        Assert.Equal(CapabilityKinds.LipSync, request.Capability);
        Assert.True(CapabilityKinds.IsVideo(request.Capability));

        // The roles, never the caller's filenames (42 D5).
        Assert.Equal(["video", "audio"], request.Attachments.Select(a => a.Name));

        var payload = JsonDocument.Parse(request.ToToolPayload()).RootElement;
        Assert.Equal("lipsync", payload.GetProperty("op").GetString());
        Assert.Equal("musetalk-1.5", payload.GetProperty("model").GetString());
        Assert.True(payload.GetProperty("consent").GetBoolean());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("false")]
    [InlineData("no")]
    [InlineData("maybe")]
    public void WithoutConsentStatedTheRequestIsRefusedSayingWhy(string? consent)
    {
        var fields = new Dictionary<string, string> { ["model"] = "musetalk-1.5" };

        if (consent is not null)
        {
            fields["consent"] = consent;
        }

        Assert.Null(Parse(fields, Clip, Voice, out var error, out var param));
        Assert.Equal("consent", param);
        Assert.Contains("agreed", error);
        Assert.Contains("marked as made by AI", error);
    }

    [Theory]
    [InlineData("TRUE")]
    [InlineData("yes")]
    [InlineData("1")]
    public void ConsentIsReadTheWayAFormSaysYes(string consent)
    {
        Assert.NotNull(Parse(new() { ["model"] = "m", ["consent"] = consent }, Clip, Voice, out var error, out _));
        Assert.Empty(error);
    }

    [Fact]
    public void AMissingModelClipOrVoiceIsRefusedByNameAndAPromptIsRefusedRatherThanIgnored()
    {
        Assert.Null(Parse(new() { ["consent"] = "true" }, Clip, Voice, out _, out var param));
        Assert.Equal("model", param);

        Assert.Null(Parse(new() { ["model"] = "m", ["consent"] = "true" }, null, Voice, out _, out param));
        Assert.Equal("video", param);

        Assert.Null(Parse(new() { ["model"] = "m", ["consent"] = "true" }, Clip, null, out var error, out param));
        Assert.Equal("audio", param);
        Assert.Contains("voice", error);

        Assert.Null(Parse(new() { ["model"] = "m", ["consent"] = "true", ["prompt"] = "smile" }, Clip, Voice, out error, out param));
        Assert.Equal("prompt", param);
        Assert.Contains("takes no prompt", error);
    }

    [Fact]
    public void TheJsonRefusalNamesTheTwoPartsAndConsent()
    {
        Assert.Contains("'video'", LipSyncRequest.JsonRefusal);
        Assert.Contains("'audio'", LipSyncRequest.JsonRefusal);
        Assert.Contains("consent=true", LipSyncRequest.JsonRefusal);
    }

    [Fact]
    public void ThePlanAndEachSegmentCarryConsentTheWindowAndNoEditOperation()
    {
        var request = Valid();

        var plan = JsonDocument.Parse(VideoSegmentPlan.PlanPayload(request, maxSegments: 12)).RootElement;
        Assert.Equal("lipsync", plan.GetProperty("op").GetString());
        Assert.Equal("plan", plan.GetProperty("operation").GetString());
        Assert.True(plan.GetProperty("consent").GetBoolean());
        Assert.False(plan.TryGetProperty("edit_operation", out _));

        // D6: segments of a lip sync meet end to end — no overlap, nothing to crossfade.
        var parsed = VideoSegmentPlan.TryParse(JsonSerializer.Serialize(new
        {
            model = "musetalk-1.5",
            plan = new
            {
                fps = 25.0,
                width = 512,
                height = 512,
                frames = 120,
                overlap = 0,
                whole = false,
                segments = new[]
                {
                    new { start_frame = 0, frames = 50, seconds = 2.0 },
                    new { start_frame = 50, frames = 50, seconds = 2.0 },
                    new { start_frame = 100, frames = 20, seconds = 0.8 }
                }
            }
        }));

        Assert.NotNull(parsed);
        var segments = parsed.Segments.Select(s => JsonDocument.Parse(parsed.SegmentPayload(request, s, 1)).RootElement).ToArray();
        Assert.Equal([0, 50, 100], segments.Select(p => p.GetProperty("start_frame").GetInt32()));
        Assert.Equal([50, 50, 20], segments.Select(p => p.GetProperty("segment_frames").GetInt32()));
        Assert.All(segments, p => Assert.True(p.GetProperty("consent").GetBoolean()));

        // The join is a lip sync's, and the voice is laid once under the joined picture.
        var join = JsonDocument.Parse(parsed.JoinPayload(request)).RootElement;
        Assert.Equal("lipsync", join.GetProperty("op").GetString());
        Assert.Equal("join", join.GetProperty("operation").GetString());
        Assert.True(join.GetProperty("consent").GetBoolean());

        var parts = VideoSegmentPlan.JoinParts(
            [new ToolAttachment("video-0.mp4", "video/mp4", [0]), new ToolAttachment("video-0.mp4", "video/mp4", [1])],
            request.SoundParts);

        Assert.Equal(["segment-0", "segment-1", "audio"], parts.Select(p => p.Name));
    }
}

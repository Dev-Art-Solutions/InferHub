using System.Text.Json;
using InferHub.Shared.Contracts;
using InferHub.Shared.Images;

namespace InferHub.Tests;

/// <summary>
/// Phase 189: OpenAI's <c>/videos/edits</c> and <c>/videos/extensions</c> as multipart, parsed once for both hosts.
/// </summary>
public class VideoEditContractTests
{
    private static readonly Func<string, string?> NoHeaders = _ => null;

    private static readonly ToolAttachment Clip = new("my-holiday.mp4", "video/mp4", [0, 0, 0, 24, 102, 116, 121, 112]);

    private static readonly ToolAttachment Selection = new("selection.png", "image/png", [137, 80, 78, 71]);

    private static VideoEditRequest? Parse(
        bool extension,
        Dictionary<string, string> fields,
        ToolAttachment? video,
        ToolAttachment? mask,
        out string error,
        out string? param,
        Func<string, string?>? headers = null) =>
        VideoEditRequest.TryParseForm(extension, name => fields.GetValueOrDefault(name), headers ?? NoHeaders, video, mask, out error, out param);

    [Fact]
    public void AnEditWithoutAMaskIsARestyleAndCarriesTheClipUnderItsRole()
    {
        var request = Parse(false, new() { ["model"] = "wan-vace-1.3b", ["prompt"] = "as a watercolour", ["seed"] = "7" }, Clip, null, out var error, out _);

        Assert.True(request is not null, error);
        Assert.Equal(VideoEditOperations.Restyle, request.Operation);
        Assert.Equal(CapabilityKinds.VideoEdit, request.Capability);

        // The role, never the caller's filename (42 D5).
        var attachment = Assert.Single(request.Attachments);
        Assert.Equal("video", attachment.Name);

        var payload = JsonDocument.Parse(request.ToToolPayload()).RootElement;
        Assert.Equal("video-edit", payload.GetProperty("op").GetString());
        Assert.Equal("restyle", payload.GetProperty("operation").GetString());
        Assert.False(payload.TryGetProperty("has_mask", out _));
        Assert.Equal(7, payload.GetProperty("seed").GetInt64());
    }

    [Fact]
    public void AnEditWithAMaskIsAnInpaintAndTheMaskTravelsAsMask()
    {
        var request = Parse(false, new() { ["model"] = "m", ["prompt"] = "lava instead of water" }, Clip, Selection, out var error, out _,
            name => name == ImageExtensions.MaskConvention ? "luminance" : null);

        Assert.True(request is not null, error);
        Assert.Equal(VideoEditOperations.Inpaint, request.Operation);
        Assert.Equal(["video", "mask"], request.Attachments.Select(a => a.Name));

        var payload = JsonDocument.Parse(request.ToToolPayload()).RootElement;
        Assert.True(payload.GetProperty("has_mask").GetBoolean());
        Assert.Equal("luminance", payload.GetProperty("mask_convention").GetString());
    }

    [Fact]
    public void AnExtensionNeedsSecondsAndRefusesAMaskByNamingTheOtherRoute()
    {
        Assert.Null(Parse(true, new() { ["model"] = "m", ["prompt"] = "p" }, Clip, null, out var noSeconds, out var param));
        Assert.Equal("seconds", param);
        Assert.Contains("how many seconds to add", noSeconds);

        Assert.Null(Parse(true, new() { ["model"] = "m", ["prompt"] = "p", ["seconds"] = "4" }, Clip, Selection, out var masked, out param));
        Assert.Equal("mask", param);
        Assert.Contains("/v1/videos/edits", masked);

        var request = Parse(true, new() { ["model"] = "m", ["prompt"] = "p", ["seconds"] = "4" }, Clip, null, out var error, out _);

        Assert.True(request is not null, error);
        Assert.Equal(VideoEditOperations.Extend, request.Operation);
        Assert.Equal(4d, JsonDocument.Parse(request.ToToolPayload()).RootElement.GetProperty("seconds").GetDouble());
    }

    [Fact]
    public void WhatTheCallerDidNotNameIsAbsentFromThePayloadSoTheRecipeDecides()
    {
        var request = Parse(false, new() { ["model"] = "m", ["prompt"] = "p" }, Clip, null, out _, out _)!;
        var payload = JsonDocument.Parse(request.ToToolPayload()).RootElement;

        // A null on the wire is read by the worker as "not named", the same as absence; a number chosen here would
        // be the edge deciding what the recipe's defaults are (46 D6).
        foreach (var field in new[] { "width", "height", "seconds", "steps", "guidance", "seed" })
        {
            Assert.True(!payload.TryGetProperty(field, out var value) || value.ValueKind is JsonValueKind.Null, field);
        }
    }

    [Theory]
    [InlineData("model", "")]
    [InlineData("prompt", "")]
    [InlineData("size", "840x480")]
    [InlineData("seconds", "-1")]
    [InlineData("seed", "soon")]
    public void EachBadFieldIsRefusedNamingItself(string field, string value)
    {
        var fields = new Dictionary<string, string> { ["model"] = "m", ["prompt"] = "p", [field] = value };

        Assert.Null(Parse(false, fields, Clip, null, out var error, out var param));
        Assert.Equal(field, param);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void NoClipIsRefusedNamingThePart()
    {
        Assert.Null(Parse(false, new() { ["model"] = "m", ["prompt"] = "p" }, null, null, out var error, out var param));
        Assert.Equal("video", param);
        Assert.Contains("'video' part", error);
    }

    [Fact]
    public void AnUnknownMaskConventionIsRefused()
    {
        Assert.Null(Parse(false, new() { ["model"] = "m", ["prompt"] = "p" }, Clip, Selection, out _, out var param,
            name => name == ImageExtensions.MaskConvention ? "inverted" : null));
        Assert.Equal(ImageExtensions.MaskConvention, param);
    }

    [Fact]
    public void TheJsonRefusalSaysWhyAVideoIdIsNotAcceptedAndHowToSendTheClip()
    {
        var sentence = VideoEditRequest.JsonRefusal("/v1/videos/edits");

        Assert.Contains("multipart/form-data", sentence);
        Assert.Contains("'video' part", sentence);
        Assert.Contains("keeps none", sentence);
    }

    [Fact]
    public void BothVideoKindsAreVideoAndOnlyOneIsAnEdit()
    {
        Assert.True(CapabilityKinds.IsVideo(CapabilityKinds.Video));
        Assert.True(CapabilityKinds.IsVideo(CapabilityKinds.VideoEdit));
        Assert.False(CapabilityKinds.IsVideo(CapabilityKinds.ImageEdit));
        Assert.True(CapabilityKinds.IsWellKnown(CapabilityKinds.VideoEdit));
    }

    [Fact]
    public void AnExtensionIsMeteredByTheFramesItDenoisedNotByTheClipItReturned()
    {
        // 145 frames came back (the 81-frame source and 64 new ones); 81 went through the model.
        var result = new ToolResult(
            Guid.NewGuid(),
            true,
            JsonSerializer.Serialize(new
            {
                steps = 30,
                videos = new[] { new { width = 832, height = 480, frames = 145, fps = 16.0, seconds = 9.0625, seed = 1L, steps = 30, denoisedFrames = 81 } }
            }),
            null,
            [new ToolAttachment("video-0.mp4", "video/mp4", [1])]);

        var request = Parse(true, new() { ["model"] = "m", ["prompt"] = "p", ["seconds"] = "4" }, Clip, null, out _, out _)!;
        var outcome = VideoRenderer.Render(result, request);

        Assert.Equal(200, outcome.Status);
        Assert.Equal(9.0625, outcome.SecondaryUnits!.Value, 4);
        Assert.Equal(832d * 480 * 81 * 30 / 1e6, outcome.Units, 3);
    }
}

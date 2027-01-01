using System.Text.Json;
using InferHub.Coordinator.Auth;
using InferHub.Coordinator.Endpoints;
using InferHub.Shared.Contracts;
using InferHub.Shared.Images;
using InferHub.Shared.OpenAi;
using Microsoft.Extensions.Options;

namespace InferHub.Coordinator.OpenAi;

/// <summary>
/// The ASP.NET-shaped half of the Videos API: reading a header, resolving an id, writing a status.
/// </summary>
/// <remarks>
/// Phase-37 D6's line, for the sixth time: <b>the sentences come from <c>InferHub.Shared</c> and the
/// ten lines that touch <c>HttpContext</c> are per host.</b> Design rule 2 keeps ASP.NET out of the
/// shared library, so this file and its solo twin are the plumbing — and everything either of them
/// could get *differently* wrong (the object's keys, the expiry arithmetic, the three sentences a
/// missing clip earns) is decided in <see cref="VideoRenderer"/>, once.
/// </remarks>
internal static class VideoEdge
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// The response budget, clamped by the attachment cap for phase-46 D4's reason: exceeding the
    /// SignalR message cap tears the connection down rather than failing the message.
    /// </summary>
    /// <summary>
    /// Reads <c>POST /v1/videos</c> as JSON or, with a picture, as multipart (phase 188, D2). Every
    /// sentence comes from <see cref="VideoGenerationRequest"/> and <see cref="ToolAttachmentLimits"/>,
    /// so a hub and a solo node refuse identically.
    /// </summary>
    public static async Task<(VideoGenerationRequest? Request, IResult? Refusal)> ReadAsync(
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        Func<string, string?> header = name =>
            httpContext.Request.Headers.TryGetValue(name, out var values) ? values.ToString() : null;

        VideoGenerationRequest? request;
        string invalid;
        string? invalidParam;

        if (httpContext.Request.HasFormContentType)
        {
            IFormCollection form;

            try
            {
                form = await httpContext.Request.ReadFormAsync(cancellationToken);
            }
            catch (BadHttpRequestException ex)
            {
                return (null, ImageEndpointSupport.Error(400, ex.Message, OpenAiErrorTypes.InvalidRequest));
            }

            var (picture, tooLarge) = await ImageEndpointSupport.PartAsync(
                form,
                VideoGenerationRequest.InputReferencePart,
                ImageEndpointSupport.AttachmentCap(httpContext),
                cancellationToken);

            if (tooLarge is not null)
            {
                return (null, tooLarge);
            }

            request = VideoGenerationRequest.TryParseForm(
                name => form[name].FirstOrDefault(), header, picture, Limits(httpContext), out invalid, out invalidParam);
        }
        else
        {
            using var reader = new StreamReader(httpContext.Request.Body);
            var raw = await reader.ReadToEndAsync(cancellationToken);

            if (string.IsNullOrWhiteSpace(raw))
            {
                return (null, ImageEndpointSupport.Error(400, "request body is required", OpenAiErrorTypes.InvalidRequest));
            }

            request = VideoGenerationRequest.TryParse(raw, header, Limits(httpContext), out invalid, out invalidParam);
        }

        return request is null
            ? (null, ImageEndpointSupport.Error(400, invalid, OpenAiErrorTypes.InvalidRequest, param: invalidParam))
            : (request, null);
    }

    /// <summary>
    /// Reads <c>POST /v1/videos/edits</c> or <c>/v1/videos/extensions</c> (phase 189, D2): multipart only, the clip
    /// in <c>video</c>, an edit's mask in <c>mask</c>. Each part is under the attachment cap and both together under
    /// <c>Images:MaxRequestBytes</c> (50 D4); every sentence is <see cref="VideoEditRequest"/>'s.
    /// </summary>
    public static async Task<(VideoEditRequest? Request, IResult? Refusal)> ReadEditAsync(
        HttpContext httpContext,
        bool extension,
        CancellationToken cancellationToken)
    {
        var route = extension ? "/v1/videos/extensions" : "/v1/videos/edits";

        if (!httpContext.Request.HasFormContentType)
        {
            return (null, ImageEndpointSupport.Error(
                400, VideoEditRequest.JsonRefusal(route), OpenAiErrorTypes.InvalidRequest, param: VideoEditRequest.VideoPart));
        }

        IFormCollection form;

        try
        {
            form = await httpContext.Request.ReadFormAsync(cancellationToken);
        }
        catch (BadHttpRequestException ex)
        {
            return (null, ImageEndpointSupport.Error(400, ex.Message, OpenAiErrorTypes.InvalidRequest));
        }

        var cap = ImageEndpointSupport.AttachmentCap(httpContext);
        var (video, videoRefusal) = await ImageEndpointSupport.PartAsync(form, VideoEditRequest.VideoPart, cap, cancellationToken);

        if (videoRefusal is not null)
        {
            return (null, videoRefusal);
        }

        var (mask, maskRefusal) = await ImageEndpointSupport.PartAsync(form, VideoEditRequest.MaskPart, cap, cancellationToken);

        if (maskRefusal is not null)
        {
            return (null, maskRefusal);
        }

        var total = (video?.Bytes.LongLength ?? 0) + (mask?.Bytes.LongLength ?? 0);
        var limit = ImageEndpointSupport.Limits(httpContext).MaxRequestBytes;

        if (total > limit)
        {
            return (null, ImageEndpointSupport.Error(
                413, ImageEditRequest.TooLargeRequest(total, limit), OpenAiErrorTypes.InvalidRequest, param: VideoEditRequest.VideoPart));
        }

        var request = VideoEditRequest.TryParseForm(
            extension,
            name => form[name].FirstOrDefault(),
            name => httpContext.Request.Headers.TryGetValue(name, out var values) ? values.ToString() : null,
            video,
            mask,
            out var invalid,
            out var invalidParam);

        return request is null
            ? (null, ImageEndpointSupport.Error(400, invalid, OpenAiErrorTypes.InvalidRequest, param: invalidParam))
            : (request, null);
    }

    /// <summary>
    /// Reads <c>POST /v1/videos/lipsync</c> (phase 191, D1): multipart only, the clip in <c>video</c>, the voice in
    /// <c>audio</c>, each under the attachment cap and both under <c>Images:MaxRequestBytes</c>.
    /// </summary>
    public static async Task<(LipSyncRequest? Request, IResult? Refusal)> ReadLipSyncAsync(
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        if (!httpContext.Request.HasFormContentType)
        {
            return (null, ImageEndpointSupport.Error(
                400, LipSyncRequest.JsonRefusal, OpenAiErrorTypes.InvalidRequest, param: LipSyncRequest.VideoPart));
        }

        IFormCollection form;

        try
        {
            form = await httpContext.Request.ReadFormAsync(cancellationToken);
        }
        catch (BadHttpRequestException ex)
        {
            return (null, ImageEndpointSupport.Error(400, ex.Message, OpenAiErrorTypes.InvalidRequest));
        }

        var cap = ImageEndpointSupport.AttachmentCap(httpContext);
        var (video, videoRefusal) = await ImageEndpointSupport.PartAsync(form, LipSyncRequest.VideoPart, cap, cancellationToken);

        if (videoRefusal is not null)
        {
            return (null, videoRefusal);
        }

        var (audio, audioRefusal) = await ImageEndpointSupport.PartAsync(form, LipSyncRequest.AudioPart, cap, cancellationToken);

        if (audioRefusal is not null)
        {
            return (null, audioRefusal);
        }

        var total = (video?.Bytes.LongLength ?? 0) + (audio?.Bytes.LongLength ?? 0);
        var limit = ImageEndpointSupport.Limits(httpContext).MaxRequestBytes;

        if (total > limit)
        {
            return (null, ImageEndpointSupport.Error(
                413, ImageEditRequest.TooLargeRequest(total, limit), OpenAiErrorTypes.InvalidRequest, param: LipSyncRequest.VideoPart));
        }

        var request = LipSyncRequest.TryParseForm(
            name => form[name].FirstOrDefault(), video, audio, out var invalid, out var invalidParam);

        return request is null
            ? (null, ImageEndpointSupport.Error(400, invalid, OpenAiErrorTypes.InvalidRequest, param: invalidParam))
            : (request, null);
    }

    public static VideoLimits Limits(HttpContext httpContext)
    {
        var images = httpContext.RequestServices.GetRequiredService<IOptions<ImageEdgeOptions>>().Value;
        var tools = httpContext.RequestServices.GetRequiredService<IOptions<ToolEdgeOptions>>().Value;

        return new VideoLimits(Math.Min(images.MaxResponseBytes, tools.MaxAttachmentBytes));
    }

    /// <summary>
    /// The record behind a <c>video_…</c> id, scoped to this client <b>and</b> to the video surface.
    /// </summary>
    /// <remarks>
    /// A malformed id, another client's id and an <em>image</em> job's id are all the same null and
    /// therefore the same <c>404</c> (phase-25 D4). "That id is real but it is a picture" tells a
    /// caller something about an id they were never meant to reason about.
    /// </remarks>
    public static ImageJobRecord? Find(HttpContext httpContext, ImageJobStore store, string id) =>
        VideoRenderer.TryParseIdentifier(id, out var parsed)
            ? store.Find(parsed, BearerApiKeyMiddleware.ClientOf(httpContext).Id, CapabilityKinds.IsVideo)
            : null;

    public static long? ExpiresAt(ImageJobRecord record, ImageJobStore store) =>
        VideoRenderer.ExpiresAt(record, store.Options);

    public static IResult NothingToFetch(ImageJobRecord record, ImageJobStore store, string id)
    {
        var (status, message, code) = VideoRenderer.Unavailable(record, store.Options, id);

        return Results.Json(
            OpenAiErrorEnvelope.Create(message, OpenAiErrorTypes.InvalidRequest, code, null),
            JsonOptions,
            statusCode: status);
    }
}

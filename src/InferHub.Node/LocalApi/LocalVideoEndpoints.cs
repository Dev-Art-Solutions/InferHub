using System.Text.Json;
using InferHub.Node.Configuration;
using InferHub.Node.Tools;
using InferHub.Shared.Contracts;
using InferHub.Shared.Images;
using InferHub.Shared.OpenAi;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace InferHub.Node.LocalApi;

/// <summary>
/// OpenAI's Videos API on a standalone node (phase 57; phase-41 D8).
/// </summary>
/// <remarks>
/// Solo gets the surface on the same day the hub does, for phase-37 D2's reason a fifth time: the
/// hub's version is this plus routing, and splitting a client-facing dialect across two releases
/// means building it twice and finding the difference in a parity suite later. Every sentence a
/// caller can read comes from <see cref="VideoRenderer"/>, so the two hosts cannot disagree about
/// what a clip says about itself.
/// </remarks>
internal static class LocalVideoEndpoints
{
    private const string SoloClient = "solo";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapLocalVideoEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/v1/videos", CreateAsync);

        // Phase 189, D2: the hub's two clip-in routes, with the same sentences.
        app.MapPost("/v1/videos/edits", (HttpContext httpContext, LocalImageJobRunner jobs, ToolExecutor executor, CancellationToken cancellationToken)
            => EditAsync(httpContext, jobs, executor, extension: false, cancellationToken));
        app.MapPost("/v1/videos/extensions", (HttpContext httpContext, LocalImageJobRunner jobs, ToolExecutor executor, CancellationToken cancellationToken)
            => EditAsync(httpContext, jobs, executor, extension: true, cancellationToken));

        // Phase 191, D1: the hub's lip-sync route, with the same sentences.
        app.MapPost(LipSyncRequest.Route, LipSyncAsync);
        app.MapGet("/v1/videos/{id}", Get);
        app.MapGet("/v1/videos/{id}/content", Content);
        app.MapDelete("/v1/videos/{id}", Delete);

        app.MapGet("/v1/videos", () => NotImplemented(
            "listing videos is not supported: this node holds no index of jobs to enumerate, and an "
            + "id is itself the capability to fetch the bytes. Keep the id POST /v1/videos returned."));

        app.MapPost("/v1/videos/{id}/remix", (string id) => NotImplemented(
            $"remixing '{id}' is not supported: nothing durable holds the request that made a video "
            + "— no prompt, no negative prompt, by design (rule 7) — so there is nothing here to "
            + "remix from. Send a new request with the prompt you want."));

        return app;
    }

    private static async Task<IResult> CreateAsync(
        HttpContext httpContext,
        LocalImageJobRunner jobs,
        ToolExecutor executor,
        CancellationToken cancellationToken)
    {
        if (LocalApiEndpoints.CapabilityDisabled(httpContext, CapabilityKinds.Video, out var disabled))
        {
            return Error(503, disabled, OpenAiErrorTypes.ApiError, code: "capability_disabled");
        }

        var (request, refusal) = await ReadAsync(httpContext, cancellationToken);

        return refusal ?? Submit(httpContext, jobs, executor, request!);
    }

    private static async Task<IResult> EditAsync(
        HttpContext httpContext,
        LocalImageJobRunner jobs,
        ToolExecutor executor,
        bool extension,
        CancellationToken cancellationToken)
    {
        if (LocalApiEndpoints.CapabilityDisabled(httpContext, CapabilityKinds.VideoEdit, out var disabled))
        {
            return Error(503, disabled, OpenAiErrorTypes.ApiError, code: "capability_disabled");
        }

        var (request, refusal) = await ReadEditAsync(httpContext, extension, cancellationToken);

        return refusal ?? Submit(httpContext, jobs, executor, request!);
    }

    private static async Task<IResult> LipSyncAsync(
        HttpContext httpContext,
        LocalImageJobRunner jobs,
        ToolExecutor executor,
        CancellationToken cancellationToken)
    {
        if (LocalApiEndpoints.CapabilityDisabled(httpContext, CapabilityKinds.LipSync, out var disabled))
        {
            return Error(503, disabled, OpenAiErrorTypes.ApiError, code: "capability_disabled");
        }

        var (request, refusal) = await ReadLipSyncAsync(httpContext, cancellationToken);

        return refusal ?? Submit(httpContext, jobs, executor, request!);
    }

    /// <summary>The hub's <c>VideoEdge.ReadLipSyncAsync</c>, hand-copied for 37 D6's reason; the sentences are shared.</summary>
    private static async Task<(LipSyncRequest? Request, IResult? Refusal)> ReadLipSyncAsync(
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        if (!httpContext.Request.HasFormContentType)
        {
            return (null, Error(400, LipSyncRequest.JsonRefusal, OpenAiErrorTypes.InvalidRequest, param: LipSyncRequest.VideoPart));
        }

        IFormCollection form;

        try
        {
            form = await httpContext.Request.ReadFormAsync(cancellationToken);
        }
        catch (BadHttpRequestException ex)
        {
            return (null, Error(400, ex.Message, OpenAiErrorTypes.InvalidRequest));
        }

        var cap = LocalImageForm.AttachmentCap(httpContext);
        var (video, videoRefusal) = await LocalImageForm.PartAsync(form, LipSyncRequest.VideoPart, cap, cancellationToken);

        if (videoRefusal is not null)
        {
            return (null, videoRefusal);
        }

        var (audio, audioRefusal) = await LocalImageForm.PartAsync(form, LipSyncRequest.AudioPart, cap, cancellationToken);

        if (audioRefusal is not null)
        {
            return (null, audioRefusal);
        }

        var total = (video?.Bytes.LongLength ?? 0) + (audio?.Bytes.LongLength ?? 0);
        var limit = LocalImageForm.Limits(httpContext).MaxRequestBytes;

        if (total > limit)
        {
            return (null, Error(413, ImageEditRequest.TooLargeRequest(total, limit), OpenAiErrorTypes.InvalidRequest, param: LipSyncRequest.VideoPart));
        }

        var request = LipSyncRequest.TryParseForm(name => form[name].FirstOrDefault(), video, audio, out var invalid, out var invalidParam);

        return request is null
            ? (null, Error(400, invalid, OpenAiErrorTypes.InvalidRequest, param: invalidParam))
            : (request, null);
    }

    private static IResult Submit(HttpContext httpContext, LocalImageJobRunner jobs, ToolExecutor executor, IImageRequest request)
    {
        if (!executor.Provides(request.Capability, request.Model))
        {
            httpContext.Response.Headers.RetryAfter = ToolExecutor.CapabilityRetryAfterSeconds.ToString();

            return Error(
                503,
                $"this node does not provide '{request.Capability}' for model '{request.Model}'",
                OpenAiErrorTypes.ApiError,
                code: "capability_unavailable");
        }

        var record = jobs.TrySubmit(SoloClient, request);

        if (record is null)
        {
            httpContext.Response.Headers.RetryAfter = "30";

            return Error(
                503,
                $"the job queue is full ({jobs.Store.Options.MaxQueueDepth} waiting, Images:Jobs:MaxQueueDepth)",
                OpenAiErrorTypes.ApiError,
                code: "queue_full");
        }

        httpContext.Response.Headers.Location = $"/v1/videos/{VideoRenderer.Identifier(record.Id)}";

        return Results.Text(
            VideoRenderer.Object(record, VideoRenderer.ExpiresAt(record, jobs.Store.Options)),
            VideoRenderer.ContentType);
    }

    private static IResult Get(LocalImageJobRunner jobs, string id)
    {
        if (Find(jobs, id) is not { } record)
        {
            return NotFound(id);
        }

        return Results.Text(
            VideoRenderer.Object(record, VideoRenderer.ExpiresAt(record, jobs.Store.Options)),
            VideoRenderer.ContentType);
    }

    private static IResult Content(LocalImageJobRunner jobs, string id)
    {
        if (Find(jobs, id) is not { } record)
        {
            return NotFound(id);
        }

        if (jobs.Store.TryTakeContent(record.Id, SoloClient, 0) is { } clip)
        {
            return Results.Bytes(clip.Bytes, clip.MediaType);
        }

        var (status, message, code) = VideoRenderer.Unavailable(record, jobs.Store.Options, id);

        return Results.Json(
            OpenAiErrorEnvelope.Create(message, OpenAiErrorTypes.InvalidRequest, code, null),
            JsonOptions,
            statusCode: status);
    }

    private static IResult Delete(LocalImageJobRunner jobs, string id)
    {
        if (Find(jobs, id) is not { } record)
        {
            return NotFound(id);
        }

        jobs.Cancel(record.Id, SoloClient);
        jobs.Store.Drop(record.Id, SoloClient);

        return Results.Text(
            JsonSerializer.Serialize(
                new { id = VideoRenderer.Identifier(record.Id), @object = "video", deleted = true },
                JsonOptions),
            VideoRenderer.ContentType);
    }

    private static ImageJobRecord? Find(LocalImageJobRunner jobs, string id) =>
        VideoRenderer.TryParseIdentifier(id, out var parsed)
            ? jobs.Store.Find(parsed, SoloClient, CapabilityKinds.IsVideo)
            : null;

    /// <summary>
    /// The hub's <c>VideoEdge.ReadAsync</c> with the fleet removed (phase 188, D2): JSON, or multipart
    /// with an <c>input_reference</c> picture. The sentences are <see cref="VideoGenerationRequest"/>'s.
    /// </summary>
    private static async Task<(VideoGenerationRequest? Request, IResult? Refusal)> ReadAsync(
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
                return (null, Error(400, ex.Message, OpenAiErrorTypes.InvalidRequest));
            }

            var (picture, tooLarge) = await LocalImageForm.PartAsync(
                form,
                VideoGenerationRequest.InputReferencePart,
                LocalImageForm.AttachmentCap(httpContext),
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
                return (null, Error(400, "request body is required", OpenAiErrorTypes.InvalidRequest));
            }

            request = VideoGenerationRequest.TryParse(raw, header, Limits(httpContext), out invalid, out invalidParam);
        }

        return request is null
            ? (null, Error(400, invalid, OpenAiErrorTypes.InvalidRequest, param: invalidParam))
            : (request, null);
    }

    /// <summary>The hub's <c>VideoEdge.ReadEditAsync</c>, hand-copied for 37 D6's reason; the sentences are shared.</summary>
    private static async Task<(VideoEditRequest? Request, IResult? Refusal)> ReadEditAsync(
        HttpContext httpContext,
        bool extension,
        CancellationToken cancellationToken)
    {
        var route = extension ? "/v1/videos/extensions" : "/v1/videos/edits";

        if (!httpContext.Request.HasFormContentType)
        {
            return (null, Error(400, VideoEditRequest.JsonRefusal(route), OpenAiErrorTypes.InvalidRequest, param: VideoEditRequest.VideoPart));
        }

        IFormCollection form;

        try
        {
            form = await httpContext.Request.ReadFormAsync(cancellationToken);
        }
        catch (BadHttpRequestException ex)
        {
            return (null, Error(400, ex.Message, OpenAiErrorTypes.InvalidRequest));
        }

        var cap = LocalImageForm.AttachmentCap(httpContext);
        var (video, videoRefusal) = await LocalImageForm.PartAsync(form, VideoEditRequest.VideoPart, cap, cancellationToken);

        if (videoRefusal is not null)
        {
            return (null, videoRefusal);
        }

        var (mask, maskRefusal) = await LocalImageForm.PartAsync(form, VideoEditRequest.MaskPart, cap, cancellationToken);

        if (maskRefusal is not null)
        {
            return (null, maskRefusal);
        }

        var total = (video?.Bytes.LongLength ?? 0) + (mask?.Bytes.LongLength ?? 0);
        var limit = LocalImageForm.Limits(httpContext).MaxRequestBytes;

        if (total > limit)
        {
            return (null, Error(413, ImageEditRequest.TooLargeRequest(total, limit), OpenAiErrorTypes.InvalidRequest, param: VideoEditRequest.VideoPart));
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
            ? (null, Error(400, invalid, OpenAiErrorTypes.InvalidRequest, param: invalidParam))
            : (request, null);
    }

    private static VideoLimits Limits(HttpContext httpContext)
    {
        var images = httpContext.RequestServices.GetRequiredService<IOptions<ImageEdgeOptions>>().Value;
        var tools = httpContext.RequestServices.GetRequiredService<IOptions<ToolOptions>>().Value;

        return new VideoLimits(Math.Min(images.MaxResponseBytes, tools.MaxAttachmentBytes));
    }

    private static IResult NotFound(string id) =>
        Error(404, $"video '{id}' not found", OpenAiErrorTypes.NotFound, param: "id", code: "video_not_found");

    private static IResult NotImplemented(string message) =>
        Error(501, message, OpenAiErrorTypes.InvalidRequest, code: "not_supported");

    private static IResult Error(int status, string message, string type, string? param = null, string? code = null)
        => Results.Json(OpenAiErrorEnvelope.Create(message, type, code, param), JsonOptions, statusCode: status);
}

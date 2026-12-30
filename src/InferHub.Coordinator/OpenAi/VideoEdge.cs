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

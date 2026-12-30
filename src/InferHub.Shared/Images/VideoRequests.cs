using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using InferHub.Shared.Contracts;

namespace InferHub.Shared.Images;

/// <summary>
/// The status words OpenAI's Videos API uses, and the mapping from the job states this project
/// already had (phase 57, D1).
/// </summary>
/// <remarks>
/// <para>
/// Phase 47 built <c>/api/images/jobs</c> on an explicit premise — <em>"OpenAI has no asynchronous
/// Images API to adopt"</em> — and phase-21 D3's rule is to adopt the dialect clients already speak
/// and invent only where there is none. For video there <b>is</b> one, and it is asynchronous by
/// construction, so this phase invents nothing: <see cref="ImageJobStates"/> is still the state
/// machine and this is a rendering of it.
/// </para>
/// <para>
/// The mapping loses one distinction on purpose. <c>cancelling</c> renders as <c>in_progress</c>
/// because a job that has been asked to stop is still running (47 D3 — the worker answers from its
/// per-step callback and may well finish), and inventing a status word OpenAI's clients do not know
/// would break the typed enums that are the whole reason for adopting the dialect. What the caller
/// asked for is not lost: the <c>DELETE</c> that asked returned success.
/// </para>
/// </remarks>
public static class VideoStatuses
{
    public const string Queued = "queued";

    public const string InProgress = "in_progress";

    public const string Completed = "completed";

    public const string Failed = "failed";

    /// <summary>
    /// The one word this dialect does not have. A job whose bytes are gone — read once, evicted or
    /// past its retention window — is <c>completed</c> with nothing left to fetch, and the
    /// <c>/content</c> route is the <c>410</c> that says which (47 D6). Reporting it as
    /// <c>failed</c> would say the render did not happen.
    /// </summary>
    public static string From(string? jobState) => jobState switch
    {
        ImageJobStates.Queued => Queued,
        ImageJobStates.Running or ImageJobStates.Cancelling => InProgress,
        ImageJobStates.Succeeded or ImageJobStates.Expired => Completed,
        _ => Failed
    };
}

/// <summary>
/// A video's geometry. It is <see cref="ImageSize"/>'s pair with a <b>different grid</b>, and the
/// difference is not cosmetic (phase 57, D4).
/// </summary>
/// <remarks>
/// <para>
/// <c>WanPipeline.check_inputs</c> in the pinned <c>diffusers==0.36.0</c> requires height and width
/// divisible by <b>16</b>, where every image pipeline this project ships downsamples by 8. Parsing a
/// video size through <see cref="ImageSize.TryParse"/> would accept <c>840x480</c>, hand it to the
/// worker and produce a <c>ValueError</c> out of a library four minutes into a job — the exact shape
/// of refusal-at-the-wrong-end this codebase spends its edge validation avoiding.
/// </para>
/// <para>
/// What the edge still cannot decide is whether a recipe <em>offers</em> this size. That is the
/// worker's catalogue (46 D6's deviation, unchanged), and the refusal names the list.
/// </para>
/// </remarks>
public static class VideoSizes
{
    /// <summary>Every latent video pipeline in the pinned wheel downsamples by this.</summary>
    public const int Grid = 16;

    public const int MinDimension = 64;

    /// <summary>
    /// Lower than <see cref="ImageSize.MaxDimension"/> on purpose: 4096² × 81 frames is not a
    /// request any card in this catalogue can serve, and admitting it at the edge only moves the
    /// refusal to somewhere it costs a dispatch.
    /// </summary>
    public const int MaxDimension = 2048;

    /// <summary>The cloud sizes off the grid (105 D2).</summary>
    public static readonly IReadOnlySet<(int Width, int Height)> VendorSizes = new HashSet<(int, int)> { (1920, 1080), (1080, 1920) };

    public static bool TryParse(string? value, out ImageSize size, out string error)
    {
        size = default;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(value))
        {
            error = "size is empty";
            return false;
        }

        var parts = value.Trim().ToLowerInvariant().Split('x');

        if (parts.Length != 2
            || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var width)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var height))
        {
            error = $"size '{value}' is not a 'WIDTHxHEIGHT' pair, for example '832x480'";
            return false;
        }

        if (width is < MinDimension or > MaxDimension || height is < MinDimension or > MaxDimension)
        {
            error = $"size '{value}' is outside {MinDimension}-{MaxDimension} pixels per side";
            return false;
        }

        // 105 D2: 1920x1080 is how a vendor's 1080p is written, and 1080 is not a multiple of 16. Admitted by
        // name; a GPU recipe that does not offer it still refuses it naming its own list.
        if ((width % Grid != 0 || height % Grid != 0) && !VendorSizes.Contains((width, height)))
        {
            error = $"size '{value}' must have both sides a multiple of {Grid} — a video pipeline "
                    + "downsamples by 16 where an image pipeline downsamples by 8, and this is one "
                    + "of the two grids that differ";
            return false;
        }

        size = new ImageSize(width, height);
        return true;
    }
}

/// <summary>
/// What the edge can decide about a video request before a node is chosen, and the one place it is
/// decided so a hub and a solo node cannot disagree (phase 57, D7).
/// </summary>
/// <param name="MaxResponseBytes">
/// Resolved against <c>Tools:MaxAttachmentBytes</c> exactly as <see cref="ImageLimits"/> is, and for
/// the same reason: exceeding the SignalR message cap <em>tears the connection down</em> rather than
/// failing the message, which is the bug that shipped v3.10.0 dead on arrival.
/// </param>
/// <remarks>
/// <b>There is deliberately no <c>Fits</c> here.</b> An image's upper bound is
/// <c>pixels × 4</c> — uncompressed RGBA, which no PNG can exceed — and an mp4's size is an
/// <em>encoder's</em> output, which no arithmetic at the edge predicts. So the budget is not
/// pre-checked against a geometry: the edge refuses a <c>(size, seconds)</c> pair the recipe does not
/// offer (D5) and the node refuses an oversized attachment before it crosses the wire. Guessing here
/// would produce a refusal that is wrong in both directions.
/// </remarks>
public sealed record VideoLimits(long MaxResponseBytes)
{
    /// <summary>
    /// The longest clip the edge will accept a request for at all. A ceiling on the <em>syntax</em>,
    /// not on the catalogue — the recipe's own list is shorter and the worker names it.
    /// </summary>
    public const double MaxSeconds = 60d;

    public static VideoLimits Default { get; } = new(ToolAttachmentLimits.DefaultMaxBytes);
}

/// <summary>
/// A validated <c>POST /v1/videos</c> request, and the tool payload it becomes.
/// </summary>
/// <remarks>
/// <para>
/// <b>It implements <see cref="IImageRequest"/>, and that is the phase's cheapest decision</b>
/// (57 D10). Phase 47's queue, its per-step progress, its cooperative cancel, its read-once
/// retention and phase 56's archive are the same for a video as for an image, and a parallel
/// registry would be two ideas of fairness on one card — the thing 47 D1 built a single path to
/// prevent. The interface's name is wrong by one word and the wrongness is recorded rather than
/// papered over; renaming eleven types in the phase that adds a modality is 52 D4's mistake.
/// </para>
/// <para>
/// <b>The InferHub extensions travel as headers</b>, phase-46 D1's shape — <c>steps</c>,
/// <c>guidance</c> and <c>seed</c>. <c>seconds</c> and <c>size</c> are OpenAI's own body fields and
/// are honoured only at values the recipe declares; <c>negative_prompt</c> is a body field and never
/// a header, because it is the caller's own words and a header is the one part of a request every
/// proxy in the path writes down by default (rule 7).
/// </para>
/// </remarks>
public sealed record VideoGenerationRequest(
    string Model,
    string Prompt,
    string? NegativePrompt,
    ImageSize? Size,
    double? Seconds,
    int? Steps,
    double? Guidance,
    long? Seed,
    ToolAttachment? InputReference = null) : IImageRequest
{
    public string Capability => CapabilityKinds.Video;

    /// <summary>One clip per request. OpenAI's Videos API has no <c>n</c>, and neither has this.</summary>
    public int Count => 1;

    /// <summary>
    /// OpenAI's own multipart field for the picture a clip starts from (phase 188, D2). It travels as
    /// <see cref="ImagePart"/>, never under the caller's filename (42 D5).
    /// </summary>
    public const string InputReferencePart = "input_reference";

    /// <summary>The role the picture has on the wire to the worker, the same word an edit's picture uses.</summary>
    public const string ImagePart = ImageEditRequest.ImagePart;

    /// <summary>
    /// The picture a clip starts from, or nothing — a text-to-video generation has the prompt as its
    /// whole input, and its dispatch is the v3.148 one byte for byte.
    /// </summary>
    public IReadOnlyList<ToolAttachment> Attachments => InputReference is null ? [] : [InputReference];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public const string StepsHeader = "X-InferHub-Video-Steps";

    public const string GuidanceHeader = "X-InferHub-Video-Guidance";

    public const string SeedHeader = "X-InferHub-Video-Seed";

    /// <summary>
    /// Parses and validates a JSON body and the three extension headers, in the order a caller hits
    /// them.
    /// </summary>
    public static VideoGenerationRequest? TryParse(
        string rawJson,
        Func<string, string?> header,
        VideoLimits limits,
        out string error,
        out string? errorParam)
    {
        errorParam = null;

        JsonElement root;

        try
        {
            using var document = JsonDocument.Parse(rawJson);
            root = document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            error = $"invalid JSON: {ex.Message}";
            return null;
        }

        if (root.ValueKind is not JsonValueKind.Object)
        {
            error = "the request body must be a JSON object";
            return null;
        }

        if (root.TryGetProperty(InputReferencePart, out var reference) && reference.ValueKind is not JsonValueKind.Null)
        {
            // Refused rather than ignored: a caller whose picture vanished would get a clip that
            // starts somewhere else and conclude the model cannot follow a picture.
            error = $"{InputReferencePart} is a file: send the request as multipart/form-data with the picture "
                    + $"in an '{InputReferencePart}' part";
            errorParam = InputReferencePart;
            return null;
        }

        return Core(name => Field(root, name), header, null, limits, out error, out errorParam);
    }

    /// <summary>
    /// Parses a multipart body (phase 188, D2): the same fields as the JSON one, read as form text,
    /// and the picture already read and size-checked by the host — a file over the attachment cap is
    /// a <c>413</c>, which is not this method's shape to return.
    /// </summary>
    public static VideoGenerationRequest? TryParseForm(
        Func<string, string?> form,
        Func<string, string?> header,
        ToolAttachment? inputReference,
        VideoLimits limits,
        out string error,
        out string? errorParam)
    {
        var picture = inputReference is null ? null : inputReference with { Name = ImagePart };

        return Core(form, header, picture, limits, out error, out errorParam);
    }

    private static VideoGenerationRequest? Core(
        Func<string, string?> field,
        Func<string, string?> header,
        ToolAttachment? inputReference,
        VideoLimits limits,
        out string error,
        out string? errorParam)
    {
        _ = limits;
        error = string.Empty;
        errorParam = null;

        var model = field("model");

        if (string.IsNullOrWhiteSpace(model))
        {
            error = "model is required";
            errorParam = "model";
            return null;
        }

        var prompt = field("prompt");

        if (string.IsNullOrWhiteSpace(prompt))
        {
            error = "prompt is required";
            errorParam = "prompt";
            return null;
        }

        ImageSize? size = null;

        if (field("size") is { } rawSize && !string.IsNullOrWhiteSpace(rawSize))
        {
            if (!VideoSizes.TryParse(rawSize, out var parsed, out var sizeError))
            {
                error = sizeError;
                errorParam = "size";
                return null;
            }

            size = parsed;
        }

        // OpenAI spells this as a string in its own examples ("4", "8", "12") and typed SDKs send a
        // number. Both are accepted: refusing one of two spellings the ecosystem uses interchangeably
        // would be this API failing at the one job adopting a dialect is for.
        double? seconds = null;

        if (Blank(field("seconds")) is { } rawSeconds)
        {
            if (!TryReadSeconds(rawSeconds, out var parsed))
            {
                error = "seconds must be a positive number of seconds, for example 5";
                errorParam = "seconds";
                return null;
            }

            if (parsed > VideoLimits.MaxSeconds)
            {
                error = $"seconds must be at most {VideoLimits.MaxSeconds:0} — and the model you "
                        + "named will have a shorter list of its own";
                errorParam = "seconds";
                return null;
            }

            seconds = parsed;
        }

        if (!ImageExtensions.TryInt(header, StepsHeader, 1, ImageExtensions.MaxSteps, out var steps, out error))
        {
            errorParam = StepsHeader;
            return null;
        }

        if (!ImageExtensions.TryDouble(header, GuidanceHeader, 0, 50, out var guidance, out error))
        {
            errorParam = GuidanceHeader;
            return null;
        }

        long? seed = null;

        if (Blank(field("seed")) is { } rawSeed)
        {
            if (!long.TryParse(rawSeed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSeed))
            {
                error = "seed must be a whole number";
                errorParam = "seed";
                return null;
            }

            seed = parsedSeed;
        }

        if (seed is null && !ImageExtensions.TryLong(header, SeedHeader, out seed, out error))
        {
            errorParam = SeedHeader;
            return null;
        }

        return new VideoGenerationRequest(
            model!.Trim(),
            prompt!,
            Blank(field("negative_prompt")),
            size,
            seconds,
            steps,
            guidance,
            seed,
            inputReference);
    }

    /// <summary>
    /// What the worker receives. <c>op: "video"</c> is what routes it inside the worker's one entry
    /// point, and every field the caller did not name is absent — "use the recipe's default" is said
    /// by omission, because a number invented at the edge would be the edge deciding a model's native
    /// geometry (46 D6, and 480p is right for this model and wrong for the next one).
    /// </summary>
    public string ToToolPayload() => JsonSerializer.Serialize(
        new
        {
            op = "video",
            model = Model,
            prompt = Prompt,
            negative_prompt = NegativePrompt,
            width = Size?.Width,
            height = Size?.Height,
            seconds = Seconds,
            steps = Steps,
            guidance = Guidance,
            seed = Seed,

            // Phase 188: said rather than inferred from the attachment count, as an edit's has_mask
            // is. Absent (not false) without a picture, so a text-to-video payload is v3.148's.
            has_image = InputReference is null ? (bool?)null : true
        },
        Json);

    private static bool TryReadSeconds(string raw, out double value) =>
        double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
        && value > 0 && !double.IsNaN(value) && !double.IsInfinity(value);

    /// <summary>
    /// One JSON field as the text a form would carry.
    /// </summary>
    private static string? Field(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value))
        {
            return null;
        }

        // The JSON body keeps v3.148's reading exactly: text fields are strings, `seed` is a number
        // (a string seed there falls through to the header, as it always did), and `seconds` takes
        // either spelling and refuses anything else.
        return (name, value.ValueKind) switch
        {
            (_, JsonValueKind.Null) => null,
            ("seed", JsonValueKind.Number) => value.GetRawText(),
            ("seed", _) => null,
            ("seconds", JsonValueKind.String) => value.GetString() is { Length: > 0 } text ? text : "\"\"",
            ("seconds", _) => value.GetRawText(),
            (_, JsonValueKind.String) => value.GetString(),
            _ => null
        };
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

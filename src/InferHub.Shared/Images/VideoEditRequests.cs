using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using InferHub.Shared.Contracts;

namespace InferHub.Shared.Images;

/// <summary>
/// What a clip that goes in can be asked for (phase 189). The route and the mask say which: an edit with a mask
/// is <see cref="Inpaint"/>, without one <see cref="Restyle"/>, and an extension is <see cref="Extend"/>.
/// </summary>
public static class VideoEditOperations
{
    /// <summary>The whole clip, made again to the prompt, its motion and layout kept.</summary>
    public const string Restyle = "restyle";

    /// <summary>The area a mask picture selects, made again to the prompt in every frame; the rest kept.</summary>
    public const string Inpaint = "inpaint";

    /// <summary>New seconds after the clip's last frame; the answer is the clip and the new seconds.</summary>
    public const string Extend = "extend";
}

/// <summary>
/// A validated <c>POST /v1/videos/edits</c> or <c>POST /v1/videos/extensions</c> request, and the tool payload it
/// becomes (phase 189, D2).
/// </summary>
/// <remarks>
/// <para>
/// OpenAI's two routes name the source as <c>{"video": {"id": …}}</c>, a clip the vendor kept. This hub keeps
/// none: a clip's bytes are handed out once (47 D6), and holding them for a later edit would be keeping clips
/// nobody asked it to keep. So the clip arrives as a multipart part, and a JSON body is a 400 that says so —
/// refused rather than read, because a caller whose clip was not found would otherwise get somebody's guess.
/// </para>
/// <para>
/// It is an <see cref="IImageRequest"/> for 57 D2's reason: one queue, one progress, one cancel, one retention.
/// <see cref="Seconds"/> is null before the worker answers: an extension's <c>seconds</c> is the length of the new
/// part and the clip that comes back is the source plus it, so any number here would describe neither.
/// </para>
/// </remarks>
public sealed record VideoEditRequest(
    string Operation,
    string Model,
    string Prompt,
    string? NegativePrompt,
    ImageSize? Size,
    double? AskedSeconds,
    int? Steps,
    double? Guidance,
    long? Seed,
    string MaskConvention,
    ToolAttachment Video,
    ToolAttachment? Mask) : ISegmentableClip
{
    public string Capability => CapabilityKinds.VideoEdit;

    public int Count => 1;

    /// <summary>The part the clip travels in, on the request and to the worker (42 D5).</summary>
    public const string VideoPart = "video";

    /// <summary>The mask picture's part, edits only.</summary>
    public const string MaskPart = ImageEditRequest.MaskPart;

    public IReadOnlyList<ToolAttachment> Attachments => Mask is null ? [Video] : [Video, Mask];

    /// <summary>The join lays the source's own sound under the joined picture (190 D4).</summary>
    public IReadOnlyList<ToolAttachment> SoundParts => [Video with { Name = VideoPart }];

    public string? EditOperation => Operation;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// The sentence a JSON body earns, on either route: what OpenAI's shape asked for, why it is not kept here,
    /// and how to send the clip instead.
    /// </summary>
    public static string JsonRefusal(string route) =>
        $"{route} takes multipart/form-data with the clip in a '{VideoPart}' part. A video id is not accepted: "
        + "this server hands a clip's bytes out once and keeps none for later, so there is no stored clip to "
        + "edit by id. Send the file.";

    /// <summary>
    /// Reads an edit (<paramref name="extension"/> false) or an extension from form fields and the parts the host
    /// already read and size-checked.
    /// </summary>
    public static VideoEditRequest? TryParseForm(
        bool extension,
        Func<string, string?> form,
        Func<string, string?> header,
        ToolAttachment? video,
        ToolAttachment? mask,
        out string error,
        out string? errorParam)
    {
        error = string.Empty;
        errorParam = null;

        var model = Blank(form("model"));

        if (model is null)
        {
            error = "model is required";
            errorParam = "model";
            return null;
        }

        var prompt = Blank(form("prompt"));

        if (prompt is null)
        {
            error = "prompt is required";
            errorParam = "prompt";
            return null;
        }

        if (video is null || video.Bytes.Length == 0)
        {
            error = $"the clip is required, in a '{VideoPart}' part";
            errorParam = VideoPart;
            return null;
        }

        if (extension && mask is not null)
        {
            // Ignoring it would extend a clip the caller believes is being edited under a mask.
            error = $"an extension takes no mask; to change an area of the clip use /v1/videos/edits with a '{MaskPart}' part";
            errorParam = MaskPart;
            return null;
        }

        ImageSize? size = null;

        if (Blank(form("size")) is { } rawSize)
        {
            if (!VideoSizes.TryParse(rawSize, out var parsed, out var sizeError))
            {
                error = sizeError;
                errorParam = "size";
                return null;
            }

            size = parsed;
        }

        double? seconds = null;

        if (Blank(form("seconds")) is { } rawSeconds)
        {
            if (!double.TryParse(rawSeconds, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                || parsed <= 0 || double.IsNaN(parsed) || double.IsInfinity(parsed) || parsed > VideoLimits.MaxSeconds)
            {
                error = $"seconds must be a positive number of seconds up to {VideoLimits.MaxSeconds:0}, for example 4";
                errorParam = "seconds";
                return null;
            }

            seconds = parsed;
        }
        else if (extension)
        {
            error = "seconds is required on an extension: how many seconds to add after the clip";
            errorParam = "seconds";
            return null;
        }

        if (!ImageExtensions.TryInt(header, VideoGenerationRequest.StepsHeader, 1, ImageExtensions.MaxSteps, out var steps, out error))
        {
            errorParam = VideoGenerationRequest.StepsHeader;
            return null;
        }

        if (!ImageExtensions.TryDouble(header, VideoGenerationRequest.GuidanceHeader, 0, 50, out var guidance, out error))
        {
            errorParam = VideoGenerationRequest.GuidanceHeader;
            return null;
        }

        long? seed = null;

        if (Blank(form("seed")) is { } rawSeed)
        {
            if (!long.TryParse(rawSeed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSeed))
            {
                error = "seed must be a whole number";
                errorParam = "seed";
                return null;
            }

            seed = parsedSeed;
        }

        if (seed is null && !ImageExtensions.TryLong(header, VideoGenerationRequest.SeedHeader, out seed, out error))
        {
            errorParam = VideoGenerationRequest.SeedHeader;
            return null;
        }

        var convention = MaskConventions.Normalise(header(ImageExtensions.MaskConvention));

        if (!MaskConventions.IsKnown(convention))
        {
            error = MaskConventions.Refusal(header(ImageExtensions.MaskConvention));
            errorParam = ImageExtensions.MaskConvention;
            return null;
        }

        var operation = extension
            ? VideoEditOperations.Extend
            : mask is null ? VideoEditOperations.Restyle : VideoEditOperations.Inpaint;

        return new VideoEditRequest(
            operation,
            model,
            prompt,
            Blank(form("negative_prompt")),
            size,
            seconds,
            steps,
            guidance,
            seed,
            convention,
            video with { Name = VideoPart },
            mask is null ? null : mask with { Name = MaskPart });
    }

    /// <summary>
    /// What the worker receives. <c>op: "video-edit"</c> routes it inside the worker; what the caller did not name
    /// is absent, so the recipe decides (46 D6). <c>has_mask</c> is said, not inferred from the file count (50).
    /// </summary>
    public string ToToolPayload() => JsonSerializer.Serialize(
        new
        {
            op = CapabilityKinds.VideoEdit,
            operation = Operation,
            model = Model,
            prompt = Prompt,
            negative_prompt = NegativePrompt,
            width = Size?.Width,
            height = Size?.Height,
            seconds = AskedSeconds,
            steps = Steps,
            guidance = Guidance,
            seed = Seed,
            has_mask = Mask is null ? (bool?)null : true,
            mask_convention = Mask is null ? null : MaskConvention
        },
        Json);

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

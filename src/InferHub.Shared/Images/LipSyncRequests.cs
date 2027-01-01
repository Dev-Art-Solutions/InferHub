using System.Text.Json;
using System.Text.Json.Serialization;
using InferHub.Shared.Contracts;

namespace InferHub.Shared.Images;

/// <summary>
/// A validated <c>POST /v1/videos/lipsync</c> request (phase 191, D1): a clip and a voice in, the same clip with the
/// mouth following the voice out.
/// </summary>
/// <remarks>
/// <para>
/// No vendor API defines lip sync, so the route is this server's, shaped like 189's: multipart, the clip in
/// <c>video</c>, the voice in <c>audio</c>, the answer a queued <c>video</c> object read back from
/// <c>/v1/videos/{id}/content</c>. It is an <see cref="IImageRequest"/> for 57 D2's reason: one queue, one progress, one
/// cancel, one retention.
/// </para>
/// <para>
/// <b><c>consent</c> is required and must be <c>true</c></b> (191 D4). Putting words in a real person's mouth needs that
/// person's agreement; the server cannot check it, so the request has to state it, and a request that does not is a 400
/// that says why. Nothing stores the statement beyond the job, and the answer carries the AI mark whatever was stated.
/// </para>
/// </remarks>
public sealed record LipSyncRequest(string Model, ToolAttachment Video, ToolAttachment Audio, long? Seed = null) : ISegmentableClip
{
    public string Capability => CapabilityKinds.LipSync;

    public int Count => 1;

    public ImageSize? Size => null;

    public int? Steps => null;

    /// <summary>The part the clip travels in (42 D5).</summary>
    public const string VideoPart = VideoEditRequest.VideoPart;

    /// <summary>The part the voice travels in.</summary>
    public const string AudioPart = "audio";

    /// <summary>The field that states the people in the clip agreed (D4).</summary>
    public const string ConsentField = "consent";

    public const string Route = "/v1/videos/lipsync";

    public IReadOnlyList<ToolAttachment> Attachments => [Video, Audio];

    /// <summary>The join lays the voice under the joined picture, once, so it is never cut with the segments (D6).</summary>
    public IReadOnlyList<ToolAttachment> SoundParts => [Audio];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string JsonRefusal =>
        $"{Route} takes multipart/form-data: the clip in a '{VideoPart}' part, the voice in an '{AudioPart}' part, "
        + $"'model', and '{ConsentField}=true'. A video id is not accepted: this server keeps no clip to sync by id.";

    public static string ConsentRefusal =>
        $"'{ConsentField}' must be true: it states that every person whose face is in the clip agreed to have words put in "
        + "their mouth. This server cannot check it, so it will not make the clip without it. The answer is marked as made "
        + "by AI in its metadata either way.";

    /// <summary>
    /// Reads a request from form fields and the two parts the host already read and size-checked.
    /// </summary>
    public static LipSyncRequest? TryParseForm(
        Func<string, string?> form,
        ToolAttachment? video,
        ToolAttachment? audio,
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

        if (video is null || video.Bytes.Length == 0)
        {
            error = $"the clip is required, in a '{VideoPart}' part";
            errorParam = VideoPart;
            return null;
        }

        if (audio is null || audio.Bytes.Length == 0)
        {
            error = $"the voice is required, in an '{AudioPart}' part: the clip's mouth follows it";
            errorParam = AudioPart;
            return null;
        }

        if (!IsYes(Blank(form(ConsentField))))
        {
            error = ConsentRefusal;
            errorParam = ConsentField;
            return null;
        }

        // A prompt means nothing to a lip-sync model. Ignoring one would let a caller believe it steered the clip.
        if (Blank(form("prompt")) is not null)
        {
            error = "a lip sync takes no prompt: the voice is the only thing that changes the clip";
            errorParam = "prompt";
            return null;
        }

        return new LipSyncRequest(model, video with { Name = VideoPart }, audio with { Name = AudioPart });
    }

    /// <summary>What the worker receives. <c>consent</c> is passed on so the worker refuses a payload without it too.</summary>
    public string ToToolPayload() => JsonSerializer.Serialize(
        new { op = CapabilityKinds.LipSync, model = Model, consent = true },
        Json);

    private static bool IsYes(string? value) =>
        value is not null && (string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase)
            || value == "1");

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

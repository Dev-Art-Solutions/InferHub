using Microsoft.Extensions.Options;

namespace InferHub.Coordinator.Services;

/// <summary>
/// <c>Images:Video:Segments</c> (phase 190): one long clip cut into overlapping segments, each a job for any node that has
/// the model, joined on one of them. Off by default, and off means v3.150 byte for byte (D1).
/// </summary>
public sealed class VideoSegmentOptions
{
    public const string SectionName = "Images:Video:Segments";

    /// <summary>Whether a restyle or inpaint without <c>seconds</c> is planned by a node first. Default false.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The most segments one clip may be cut into; the node refuses a longer clip naming both numbers. Default 24 —
    /// about two minutes of a 5-second recipe, and the ceiling on what the hub holds in memory for one clip before the
    /// join: this many segments of at most <c>Images:MaxResponseBytes</c> each.
    /// </summary>
    public int MaxSegments { get; set; } = 24;

    /// <summary>
    /// How many times a segment, the plan or the join is sent when its node disappears (D5). Default 2: one loss is
    /// survived. A worker's refusal is never sent again, because it would refuse again.
    /// </summary>
    public int MaxAttempts { get; set; } = 2;
}

public sealed class VideoSegmentOptionsValidator : IValidateOptions<VideoSegmentOptions>
{
    public ValidateOptionsResult Validate(string? name, VideoSegmentOptions options)
    {
        if (options.MaxSegments is < 2 or > 256)
        {
            return ValidateOptionsResult.Fail(
                $"{VideoSegmentOptions.SectionName}:{nameof(VideoSegmentOptions.MaxSegments)} must be 2–256 (got {options.MaxSegments}).");
        }

        if (options.MaxAttempts is < 1 or > 5)
        {
            return ValidateOptionsResult.Fail(
                $"{VideoSegmentOptions.SectionName}:{nameof(VideoSegmentOptions.MaxAttempts)} must be 1–5 (got {options.MaxAttempts}).");
        }

        return ValidateOptionsResult.Success;
    }
}

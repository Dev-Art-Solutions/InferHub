namespace InferHub.Shared.Models;

/// <summary>
/// Phase 185: Ollama's own equivalence — a name with no tag is its <c>:latest</c>. Ollama lists <c>nomic-embed-text:latest</c>
/// and answers to <c>nomic-embed-text</c>; an engine that lists bare names is asked the other way round.
/// </summary>
public static class ModelTag
{
    private const string Latest = ":latest";

    /// <summary>The other way to write this name, or null when it carries a tag of its own. A registry's port is not a tag.</summary>
    public static string? Twin(string? name)
    {
        var trimmed = name?.Trim() ?? string.Empty;

        if (trimmed.EndsWith(Latest, StringComparison.OrdinalIgnoreCase))
        {
            return trimmed.Length > Latest.Length ? trimmed[..^Latest.Length] : null;
        }

        return trimmed.Length == 0 || trimmed[(trimmed.LastIndexOf('/') + 1)..].Contains(':') ? null : trimmed + Latest;
    }

    /// <summary>Whether two names are one model: case aside, and a bare name is its <c>:latest</c>.</summary>
    public static bool Same(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a)
        && !string.IsNullOrWhiteSpace(b)
        && (string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase)
            || string.Equals(Twin(a), b.Trim(), StringComparison.OrdinalIgnoreCase));
}

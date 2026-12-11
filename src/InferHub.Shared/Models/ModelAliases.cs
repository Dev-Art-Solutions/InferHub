using System.Text.Json;
using System.Text.Json.Nodes;

namespace InferHub.Shared.Models;

/// <summary>
/// Phase 171: the <c>Models:</c> section, the same on a hub and on a solo node — names a client may ask for that are not a
/// model, and the models that answer them.
/// </summary>
/// <remarks>
/// A list rather than a map of name to models, because configuration reads a colon in a key as a path: <c>"qwen3:8b": […]</c>
/// would silently become a section <c>qwen3</c> with a key <c>8b</c>, and an environment variable cannot hold a <c>*</c> in
/// its name.
/// </remarks>
public sealed class ModelAliasOptions
{
    public const string SectionName = "Models";

    public List<ModelAlias> Aliases { get; set; } = [];

    /// <summary>What is wrong with it, each a sentence naming the key — empty when nothing is.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < Aliases.Count; i++)
        {
            var key = $"{SectionName}:{nameof(Aliases)}:{i}";
            var alias = Aliases[i];
            var name = alias.Name?.Trim() ?? string.Empty;

            if (name.Length == 0)
            {
                problems.Add($"{key}:{nameof(ModelAlias.Name)} is empty; it is the name a client asks for.");
                continue;
            }

            if (name.IndexOf('*') is >= 0 and var star && star != name.Length - 1)
            {
                problems.Add($"{key}:{nameof(ModelAlias.Name)} is '{name}'; a '*' may only be the last character.");
            }

            if (!seen.Add(name))
            {
                problems.Add($"{key}:{nameof(ModelAlias.Name)} '{name}' is listed twice.");
            }

            if (alias.Models.Count == 0 || alias.Models.Any(string.IsNullOrWhiteSpace))
            {
                problems.Add($"{key}:{nameof(ModelAlias.Models)} for '{name}' must name at least one model, and no empty ones.");
            }

            if (alias.Models.FirstOrDefault(model => model?.Contains('*') == true) is { } wild)
            {
                problems.Add($"{key}:{nameof(ModelAlias.Models)} for '{name}' holds '{wild}'; a '*' belongs in the name, not in a model.");
            }
        }

        return problems;
    }
}

public sealed class ModelAlias
{
    /// <summary>The name asked for: exact, or a beginning followed by <c>*</c>.</summary>
    public string? Name { get; set; }

    /// <summary>The models that answer it, first choice first.</summary>
    public List<string> Models { get; set; } = [];
}

/// <summary>The lookup: an exact name before a pattern, and the longest pattern before a shorter one.</summary>
public sealed class ModelAliasTable
{
    public static readonly ModelAliasTable Empty = new([]);

    private readonly Dictionary<string, IReadOnlyList<string>> exact = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Prefix, IReadOnlyList<string> Models)> patterns = [];

    private ModelAliasTable(IEnumerable<ModelAlias> aliases)
    {
        foreach (var alias in aliases)
        {
            var name = alias.Name?.Trim() ?? string.Empty;
            IReadOnlyList<string> models = alias.Models
                .Select(model => model.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            All.Add((name, models));

            if (name.EndsWith('*'))
            {
                patterns.Add((name[..^1], models));
            }
            else
            {
                exact[name] = models;
            }
        }

        patterns.Sort((a, b) => b.Prefix.Length.CompareTo(a.Prefix.Length));
    }

    /// <summary>Throws nothing: a section with problems is the host's to refuse (<see cref="ModelAliasOptions.Problems"/>).</summary>
    public static ModelAliasTable From(ModelAliasOptions options) =>
        options.Aliases.Count == 0 || options.Problems().Count > 0 ? Empty : new ModelAliasTable(options.Aliases);

    public bool IsEmpty => All.Count == 0;

    /// <summary>As configured, in order — for a console.</summary>
    public List<(string Name, IReadOnlyList<string> Models)> All { get; } = [];

    /// <summary>The names that are exactly one name, so a model list can show them.</summary>
    public IReadOnlyCollection<string> Names => exact.Keys;

    public IReadOnlyList<string>? Match(string name)
    {
        if (IsEmpty)
        {
            return null;
        }

        name = name.Trim();

        if (exact.TryGetValue(name, out var models))
        {
            return models;
        }

        foreach (var (prefix, targets) in patterns)
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return targets;
            }
        }

        return null;
    }
}

public static class ModelNameJson
{
    /// <summary>The response header that says which model answered, sent only when it is not the one asked for.</summary>
    public const string Header = "X-InferHub-Model";

    /// <summary>The body with its top-level <c>model</c> set; anything that is not a JSON object comes back as it was.</summary>
    public static string Set(string json, string model)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject body)
            {
                return json;
            }

            body["model"] = JsonValue.Create(model);
            return body.ToJsonString();
        }
        catch (JsonException)
        {
            return json;
        }
    }

    /// <summary>
    /// The same for an answer, and only where it names a model already: an error chunk carries none and must not be given one.
    /// </summary>
    public static string SetIfPresent(string json, string model)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject body || !body.ContainsKey("model"))
            {
                return json;
            }

            body["model"] = JsonValue.Create(model);
            return body.ToJsonString();
        }
        catch (JsonException)
        {
            return json;
        }
    }
}

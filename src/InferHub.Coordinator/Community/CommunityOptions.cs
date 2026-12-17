using InferHub.Shared.Community;
using Microsoft.Extensions.Options;

namespace InferHub.Coordinator.Community;

/// <summary>
/// Phase 175. <c>Community:</c> — points for the machines that answer for others. Off by default. Whether a community node may
/// be sent a request does not depend on this section: that is the sender's word, always (D1).
/// </summary>
public sealed class CommunityOptions
{
    public const string SectionName = "Community";
    public const string PersistenceFile = "file";
    public const string PersistenceNone = "none";

    public bool Enabled { get; set; }

    public string Persistence { get; set; } = PersistenceFile;

    public string DataDirectory { get; set; } = "./data/community";

    /// <summary>One entry per account, model and this many seconds: how much a crash can lose, and how little an entry tells.</summary>
    public int EntrySeconds { get; set; } = 60;

    public CommunityRates Rates { get; set; } = new();

    public CommunityDoorOptions Door { get; set; } = new();

    public CommunitySpendingOptions Spending { get; set; } = new();

    public bool Persists => string.Equals(Persistence?.Trim(), PersistenceFile, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Phase 176 D3: how much of this coordinator the machines that came with <c>Auth:CommunityEnrollmentSecret</c> may take. Read
/// whether or not points are kept, and again on every connection.
/// </summary>
public sealed class CommunityDoorOptions
{
    /// <summary>Connections in all. The limit that holds: a new account costs nothing.</summary>
    public int MaxNodes { get; set; } = 100;

    public int NodesPerAccount { get; set; } = 4;

    /// <summary>Requests one of them works on at once; a node that says fewer gets fewer.</summary>
    public int RequestsPerNode { get; set; } = 2;

    public int ModelsPerNode { get; set; } = 100;

    /// <summary>Accounts whose nodes are refused. One that is connected stays until it is deregistered.</summary>
    public List<string> Blocked { get; set; } = [];
}

/// <summary>
/// Phase 177: requests pay for the work community nodes do, from the account of the key that signed their token. Off: the work is
/// paid from <see cref="AccountId.Issuance"/>, as in 175. On: points appear only by a grant, and the rest only change hands.
/// </summary>
public sealed class CommunitySpendingOptions
{
    public bool Enabled { get; set; }

    /// <summary>D2: generated tokens a request holds points for when it does not say how many it wants (max_tokens, num_predict).</summary>
    public int GeneratedTokensHeld { get; set; } = 2048;

    /// <summary>A hold nobody settled — a path that lost its job — gives its points back after this; it never moves a point.</summary>
    public int HoldMinutes { get; set; } = 60;

    /// <summary>D1: the longest a token may live, counted from now. A token is a bearer's: this is how long a copied one is worth anything.</summary>
    public int TokenMaxDays { get; set; } = 30;
}

/// <summary>What work is worth, in points. The operator's numbers only: nothing a node says about itself changes a price.</summary>
public sealed class CommunityRates
{
    public decimal PromptPer1K { get; set; } = 0.2m;

    public decimal GeneratedPer1K { get; set; } = 1m;

    /// <summary>The first that matches multiplies both rates. A list, because a model's name has a ':' and a configuration key cannot.</summary>
    public List<CommunityModelRate> Models { get; set; } = [];

    public long MicroPoints(string model, long promptTokens, long generatedTokens, decimal share = 1m)
    {
        var multiplier = Models.FirstOrDefault(m => m.Matches(model))?.Multiplier ?? 1m;
        var points = (promptTokens * PromptPer1K + generatedTokens * GeneratedPer1K) / 1000m * multiplier * share;
        return (long)decimal.Floor(points * PointsChain.MicroPerPoint);
    }
}

public sealed class CommunityModelRate
{
    /// <summary>An exact name, or a prefix ending in <c>*</c>.</summary>
    public string Model { get; set; } = "";

    public decimal Multiplier { get; set; } = 1m;

    public bool Matches(string model)
    {
        var pattern = Model.Trim();
        return pattern.EndsWith('*')
            ? model.StartsWith(pattern[..^1], StringComparison.OrdinalIgnoreCase)
            : Services.NodeRegistry.ModelNamesMatch(pattern, model);
    }
}

public sealed class CommunityOptionsValidator(IConfiguration configuration) : IValidateOptions<CommunityOptions>
{
    private const decimal MaxRate = 10_000m;

    public ValidateOptionsResult Validate(string? name, CommunityOptions options)
    {
        var failures = new List<string>();

        void AtLeastOne(string key, int value)
        {
            if (value < 1)
            {
                failures.Add($"Community:Door:{key} must be at least 1 (got {value}). To close the door, leave Auth:CommunityEnrollmentSecret empty.");
            }
        }

        AtLeastOne(nameof(CommunityDoorOptions.MaxNodes), options.Door.MaxNodes);
        AtLeastOne(nameof(CommunityDoorOptions.NodesPerAccount), options.Door.NodesPerAccount);
        AtLeastOne(nameof(CommunityDoorOptions.RequestsPerNode), options.Door.RequestsPerNode);
        AtLeastOne(nameof(CommunityDoorOptions.ModelsPerNode), options.Door.ModelsPerNode);

        // A mistyped one would block nobody, and look as if it worked.
        foreach (var account in options.Door.Blocked.Where(a => AccountId.Normalize(a) is null))
        {
            failures.Add($"Community:Door:Blocked '{account}' is not a community account (ih1…, 42 characters).");
        }

        // Without a book there is nothing to spend, and a request that meant to pay would go free and look as if it paid.
        if (options.Spending.Enabled && !options.Enabled)
        {
            failures.Add("Community:Spending:Enabled needs Community:Enabled: without the book there are no points to spend.");
        }

        if (!options.Enabled)
        {
            return failures.Count > 0 ? ValidateOptionsResult.Fail(failures) : ValidateOptionsResult.Success;
        }

        if (!options.Persists && !string.Equals(options.Persistence?.Trim(), CommunityOptions.PersistenceNone, StringComparison.OrdinalIgnoreCase))
        {
            failures.Add($"Community:Persistence must be file or none (got '{options.Persistence}').");
        }

        if (options.Persists && string.IsNullOrWhiteSpace(options.DataDirectory))
        {
            failures.Add("Community:DataDirectory must be set while Community:Persistence is file.");
        }

        if (options.EntrySeconds is < 1 or > 3600)
        {
            failures.Add($"Community:EntrySeconds must be from 1 to 3600 (got {options.EntrySeconds}).");
        }

        if (options.Rates.PromptPer1K is < 0 or > MaxRate || options.Rates.GeneratedPer1K is < 0 or > MaxRate)
        {
            failures.Add($"Community:Rates:PromptPer1K and GeneratedPer1K must be from 0 to {MaxRate:0}.");
        }

        foreach (var rate in options.Rates.Models.Where(r => string.IsNullOrWhiteSpace(r.Model) || r.Multiplier is < 0 or > MaxRate))
        {
            failures.Add($"Community:Rates:Models '{rate.Model}' needs a Model and a Multiplier from 0 to {MaxRate:0}.");
        }

        if (options.Spending.Enabled && !options.Persists)
        {
            failures.Add("Community:Spending:Enabled needs Community:Persistence=file: granted points must outlive a restart, and a token names the coordinator by the key kept beside the book.");
        }

        if (options.Spending.GeneratedTokensHeld is < 1 or > 1_000_000)
        {
            failures.Add($"Community:Spending:GeneratedTokensHeld must be from 1 to 1000000 (got {options.Spending.GeneratedTokensHeld}).");
        }

        if (options.Spending.HoldMinutes is < 1 or > 1440)
        {
            failures.Add($"Community:Spending:HoldMinutes must be from 1 to 1440 (got {options.Spending.HoldMinutes}).");
        }

        if (options.Spending.TokenMaxDays is < 1 or > 365)
        {
            failures.Add($"Community:Spending:TokenMaxDays must be from 1 to 365 (got {options.Spending.TokenMaxDays}).");
        }

        // Two members would each write a book of their own, and an account would have two balances.
        if (configuration.GetValue("Cluster:Enabled", false))
        {
            failures.Add("Community:Enabled cannot be used with Cluster:Enabled: each coordinator would keep its own book, and an account would have two balances.");
        }

        return failures.Count > 0 ? ValidateOptionsResult.Fail(failures) : ValidateOptionsResult.Success;
    }
}

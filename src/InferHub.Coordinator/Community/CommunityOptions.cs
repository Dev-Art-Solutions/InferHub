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

    public CommunityCheckingOptions Checking { get; set; } = new();

    public CommunityScatterOptions Scatter { get; set; } = new();

    public CommunityNamesOptions Names { get; set; } = new();

    public CommunityStatementsOptions Statements { get; set; } = new();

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

/// <summary>
/// Phase 178: whether the work was done. Off: an answer is paid when it arrives, as in 177. On: what an answer earned waits
/// <see cref="UncheckedMinutes"/> before it reaches the book; meanwhile a known-answer question or a second opinion that the account's
/// node fails costs it everything still waiting, and its turn for <see cref="BenchMinutes"/>.
/// </summary>
public sealed class CommunityCheckingOptions
{
    public bool Enabled { get; set; }

    /// <summary>D1: how long an earning waits for a check before it is written. What a failed check can still take back.</summary>
    public int UncheckedMinutes { get; set; } = 10;

    /// <summary>D4: how long an account that failed a check is sent no community work.</summary>
    public int BenchMinutes { get; set; } = 60;

    /// <summary>D3: the share of community answers asked again of one of the operator's own nodes, and compared. 0 asks none.</summary>
    public double SecondOpinionShare { get; set; } = 0.05;

    /// <summary>D3: the second opinions run at once; one more is not asked, rather than queued on the operator's machines.</summary>
    public int SecondOpinionsAtOnce { get; set; } = 2;

    /// <summary>D3: the cosine two embeddings of the same text must reach.</summary>
    public double EmbedAgreement { get; set; } = 0.95;

    /// <summary>D3: the share of words two greedy answers to the same request must have in common.</summary>
    public double TextAgreement { get; set; } = 0.5;

    /// <summary>D2: about how often each community node is asked one of <see cref="KnownAnswers"/>, in minutes.</summary>
    public int ProbeMinutes { get; set; } = 30;

    /// <summary>D2: questions whose answer the operator knows. Kept in this file and never published: a node that knew them could pass them.</summary>
    public List<CommunityKnownAnswer> KnownAnswers { get; set; } = [];
}

/// <summary>
/// Phase 179: work split so that no account gets more than a share of it. Nothing here turns it on: the sender asks, per request, and
/// like their yes (175 D1) it does not depend on <see cref="CommunityOptions.Enabled"/>.
/// </summary>
public sealed class CommunityScatterOptions
{
    /// <summary>The most of a batch or a document one account is sent, when the sender does not say: 0.01 to 0.5.</summary>
    public decimal MaxShare { get; set; } = 0.5m;

    /// <summary>About how many characters of a document go in one part, when the sender does not say.</summary>
    public int PartChars { get; set; } = 4000;

    /// <summary>The longest document taken.</summary>
    public int MaxDocumentChars { get; set; } = 1_000_000;

    /// <summary>Parts of one document in flight at once.</summary>
    public int Parallel { get; set; } = 4;

    /// <summary>How long a part of a document waits for a machine that may take it before the document fails.</summary>
    public int WaitSeconds { get; set; } = 120;
}

/// <summary>
/// Phase 180: what is looked for when a sender asks to keep names at home. Nothing here turns it on: the sender asks, per request, and like
/// their yes (175 D1) it does not depend on <see cref="CommunityOptions.Enabled"/>.
/// </summary>
public sealed class CommunityNamesOptions
{
    /// <summary>
    /// The patterns looked for (D2): email, link, iban, card, phone, ip, amount, number. Empty is all of them (a list in configuration is
    /// added to, never replaced, so the default cannot be the full list); <c>none</c> is none.
    /// </summary>
    public List<string> Find { get; set; } = [];

    /// <summary>The patterns <see cref="Find"/> names.</summary>
    public IReadOnlyList<string> Patterns =>
        Find.Count == 0 ? NameMap.PatternKinds : [.. NameMap.PatternKinds.Where(k => Find.Contains(k, StringComparer.OrdinalIgnoreCase))];

    /// <summary>A model on the operator's own nodes that names the people, organisations and places in a request (D3). Empty: none.</summary>
    public string? FinderModel { get; set; }

    /// <summary>How long the finder may take before the request is refused.</summary>
    public int FinderSeconds { get; set; } = 60;

    /// <summary>The longest text the finder reads; a longer request that asked to keep its names is refused.</summary>
    public int FinderMaxChars { get; set; } = 32_000;
}

/// <summary>
/// Phase 182: a signed statement of the whole book at the end of every period, beside it in <c>statements.jsonl</c>, and a proof per
/// account against it. Off: nothing is written. On: needs the book in a file, whose receipt key signs the statements.
/// </summary>
public sealed class CommunityStatementsOptions
{
    public bool Enabled { get; set; }

    /// <summary>How long a period is. Periods start at whole multiples of it since 1970 (UTC), so 24 is a calendar day.</summary>
    public int PeriodHours { get; set; } = 24;
}

/// <summary>Phase 178 D2: a question for one model, and words of which an honest answer contains at least one.</summary>
public sealed class CommunityKnownAnswer
{
    public string Model { get; set; } = "";

    public string Prompt { get; set; } = "";

    public List<string> Expect { get; set; } = [];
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

        if (!CommunityScatter.IsShare(options.Scatter.MaxShare))
        {
            failures.Add($"Community:Scatter:MaxShare must be from {CommunityScatter.LeastShare} to {CommunityScatter.MostShare} (got {options.Scatter.MaxShare}).");
        }

        void ScatterAtLeast(string key, int value, int least)
        {
            if (value < least)
            {
                failures.Add($"Community:Scatter:{key} must be at least {least} (got {value}).");
            }
        }

        ScatterAtLeast(nameof(CommunityScatterOptions.PartChars), options.Scatter.PartChars, DocumentScatter.LeastPartChars);
        ScatterAtLeast(nameof(CommunityScatterOptions.MaxDocumentChars), options.Scatter.MaxDocumentChars, 1);
        ScatterAtLeast(nameof(CommunityScatterOptions.Parallel), options.Scatter.Parallel, 1);
        ScatterAtLeast(nameof(CommunityScatterOptions.WaitSeconds), options.Scatter.WaitSeconds, 1);

        // A misspelt kind would find nothing, and look as if it worked (180).
        foreach (var kind in options.Names.Find.Where(k => !NameMap.PatternKinds.Contains(k, StringComparer.OrdinalIgnoreCase) && !string.Equals(k, "none", StringComparison.OrdinalIgnoreCase)))
        {
            failures.Add($"Community:Names:Find '{kind}' is not a pattern ({string.Join(", ", NameMap.PatternKinds)}, or none).");
        }

        if (options.Names.FinderSeconds < 1)
        {
            failures.Add($"Community:Names:FinderSeconds must be at least 1 (got {options.Names.FinderSeconds}).");
        }

        if (options.Names.FinderMaxChars < 1)
        {
            failures.Add($"Community:Names:FinderMaxChars must be at least 1 (got {options.Names.FinderMaxChars}).");
        }

        if (options.Checking.Enabled && !options.Enabled)
        {
            failures.Add("Community:Checking:Enabled needs Community:Enabled: without the book there is nothing to hold back.");
        }

        // Without a book there is nothing to spend, and a request that meant to pay would go free and look as if it paid.
        if (options.Spending.Enabled && !options.Enabled)
        {
            failures.Add("Community:Spending:Enabled needs Community:Enabled: without the book there are no points to spend.");
        }

        if (options.Statements.Enabled && !options.Enabled)
        {
            failures.Add("Community:Statements:Enabled needs Community:Enabled: without the book there is nothing to state.");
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

        // Phase 182: a statement is signed with the key kept beside the book, and a book in memory has neither.
        if (options.Statements.Enabled && !options.Persists)
        {
            failures.Add("Community:Statements:Enabled needs Community:Persistence=file: a statement is signed with the key kept beside the book, and must outlive a restart.");
        }

        if (options.Statements.PeriodHours is < 1 or > 744)
        {
            failures.Add($"Community:Statements:PeriodHours must be from 1 to 744 (got {options.Statements.PeriodHours}).");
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

        if (options.Checking.Enabled)
        {
            void Between(string key, double value, double low, double high)
            {
                if (double.IsNaN(value) || value < low || value > high)
                {
                    failures.Add($"Community:Checking:{key} must be from {low} to {high} (got {value}).");
                }
            }

            Between(nameof(CommunityCheckingOptions.UncheckedMinutes), options.Checking.UncheckedMinutes, 1, 1440);
            Between(nameof(CommunityCheckingOptions.BenchMinutes), options.Checking.BenchMinutes, 1, 10080);
            Between(nameof(CommunityCheckingOptions.SecondOpinionShare), options.Checking.SecondOpinionShare, 0, 1);
            Between(nameof(CommunityCheckingOptions.SecondOpinionsAtOnce), options.Checking.SecondOpinionsAtOnce, 1, 64);
            Between(nameof(CommunityCheckingOptions.EmbedAgreement), options.Checking.EmbedAgreement, 0, 1);
            Between(nameof(CommunityCheckingOptions.TextAgreement), options.Checking.TextAgreement, 0, 1);
            Between(nameof(CommunityCheckingOptions.ProbeMinutes), options.Checking.ProbeMinutes, 1, 1440);

            foreach (var known in options.Checking.KnownAnswers.Where(k =>
                string.IsNullOrWhiteSpace(k.Model) || string.IsNullOrWhiteSpace(k.Prompt) || !k.Expect.Any(e => !string.IsNullOrWhiteSpace(e))))
            {
                failures.Add($"Community:Checking:KnownAnswers '{known.Model}' needs a Model, a Prompt and at least one Expect.");
            }

            // Nothing is checked, and an earning would wait for a check that never comes.
            if (options.Checking.SecondOpinionShare == 0 && options.Checking.KnownAnswers.Count == 0)
            {
                failures.Add("Community:Checking:Enabled checks nothing with SecondOpinionShare 0 and no KnownAnswers: earnings would only wait.");
            }
        }

        // Two members would each write a book of their own, and an account would have two balances.
        if (configuration.GetValue("Cluster:Enabled", false))
        {
            failures.Add("Community:Enabled cannot be used with Cluster:Enabled: each coordinator would keep its own book, and an account would have two balances.");
        }

        return failures.Count > 0 ? ValidateOptionsResult.Fail(failures) : ValidateOptionsResult.Success;
    }
}

using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

namespace InferHub.Coordinator.Community;

/// <summary>
/// Phase 180: what one job's text had in place of its placeholders, and the way back. Made where the job leaves for a machine of another
/// owner, kept while the answer comes back, and dropped with the job: it is never written, logged or counted by value.
/// </summary>
public sealed partial class NameMap
{
    /// <summary>The kinds a pattern finds, in the order they are tried (D2). The operator may leave some out (<c>Community:Names:Find</c>).</summary>
    public static readonly IReadOnlyList<string> PatternKinds = ["email", "link", "iban", "card", "phone", "ip", "amount", "number"];

    /// <summary>Every placeholder's kind as it is written in the text: the sender's words, the finder's three, then the patterns.</summary>
    private static readonly string[] Labels = ["NAME", "PERSON", "ORG", "PLACE", "EMAIL", "LINK", "IBAN", "CARD", "PHONE", "IP", "AMOUNT", "NUMBER"];

    private readonly Dictionary<string, string> back = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Label, string Key), string> forth = [];
    private readonly Dictionary<string, int> next = new(StringComparer.Ordinal);
    private readonly IReadOnlyList<(string Label, Regex Pattern)> finders;
    private readonly HashSet<string> taken;

    /// <param name="words">The sender's own list (<c>X-InferHub-Names-Words</c>): each is <c>NAME_n</c> wherever it stands as a whole word, in any case.</param>
    /// <param name="found">What the operator's finder found in this job's text, by kind (person, org, place).</param>
    /// <param name="patterns">Which of <see cref="PatternKinds"/> are looked for.</param>
    /// <param name="original">The job's text as it was, so that no placeholder is one the text already had (it would come back as a name).</param>
    public NameMap(IEnumerable<string> words, IEnumerable<FoundName> found, IEnumerable<string> patterns, string original)
    {
        taken = [.. Placeholder().Matches(original).Select(m => m.Value)];
        var list = new List<(string, Regex)>();

        // The sender's words and the finder's names together, longest first, so "Ivan Petrov" is one name and not "Ivan" and a stray
        // surname — whichever of the two named it.
        var names = words.Select(w => (Label: "NAME", Value: w.Trim()))
            .Concat(found.Select(f => (f.Label, Value: f.Value.Trim())))
            .Where(n => n.Value.Length >= 2)
            .DistinctBy(n => n.Value.ToLowerInvariant())
            .OrderByDescending(n => n.Value.Length);

        foreach (var (label, value) in names)
        {
            list.Add((label, Whole(value)));
        }

        var wanted = new HashSet<string>(patterns, StringComparer.OrdinalIgnoreCase);

        foreach (var kind in PatternKinds.Where(wanted.Contains))
        {
            list.Add((kind.ToUpperInvariant(), PatternOf(kind)));
        }

        finders = list;
    }

    /// <summary>How many different values were replaced. A count is all anybody learns of them (rule 7).</summary>
    public int Count => back.Count;

    /// <summary>The text as the machine sees it. The same value is the same placeholder everywhere in this job, across its messages.</summary>
    public string Replace(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        foreach (var (label, pattern) in finders)
        {
            text = pattern.Replace(text, match => Valid(label, match.Value) ? PlaceholderOf(label, match.Value) : match.Value);
        }

        return text;
    }

    /// <summary>The answer with the values back. A placeholder this map did not make, or one the model rewrote, stays as it is written.</summary>
    public string Restore(string text) =>
        string.IsNullOrEmpty(text) || back.Count == 0
            ? text
            : Placeholder().Replace(text, match => back.TryGetValue(match.Value, out var value) ? value : match.Value);

    /// <summary>
    /// Phase 180 D4, for a stream: how much of the end of <paramref name="text"/> could still be the start of a placeholder, and must wait
    /// for the next piece. A placeholder starts after a character that is not a letter, digit or underscore, so only such a last run waits.
    /// </summary>
    public static int Undecided(string text)
    {
        var run = 0;

        for (var i = text.Length - 1; i >= 0 && IsWordChar(text[i]); i--)
        {
            run++;
        }

        // Longer than any placeholder: whatever comes next, this run cannot be one, because one starts at the run's start.
        return run > MaxPlaceholderLength ? 0 : run;
    }

    private const int MaxPlaceholderLength = 16;

    private static bool IsWordChar(char c) => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_';

    private string PlaceholderOf(string label, string value)
    {
        // A name in another case is the same name; a number is itself.
        var key = (label, label is "NAME" or "PERSON" or "ORG" or "PLACE" or "EMAIL" ? value.ToLowerInvariant() : value);

        if (forth.TryGetValue(key, out var placeholder))
        {
            return placeholder;
        }

        var n = next.GetValueOrDefault(label);

        do
        {
            placeholder = $"{label}_{++n}";
        }
        while (taken.Contains(placeholder));

        next[label] = n;
        forth[key] = placeholder;
        back[placeholder] = value;
        return placeholder;
    }

    private static Regex Whole(string value) =>
        new($@"(?<![\p{{L}}\p{{N}}_]){Regex.Escape(value)}(?![\p{{L}}\p{{N}}_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static Regex PatternOf(string kind) => kind switch
    {
        "email" => Email(),
        "link" => Link(),
        "iban" => Iban(),
        "card" => Card(),
        "phone" => Phone(),
        "ip" => IpV4(),
        "amount" => Amount(),
        "number" => LongNumber(),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "not a pattern kind")
    };

    /// <summary>A pattern's match that is not what it looks like is left alone: a card number has its check digit, an IBAN its 97.</summary>
    private static bool Valid(string label, string value) => label switch
    {
        "CARD" => Luhn(value),
        "IBAN" => Mod97(value),
        "IP" => value.Split('.').All(p => int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out var b) && b <= 255),
        "PHONE" => value.Count(char.IsAsciiDigit) is >= 7 and <= 15,
        _ => true
    };

    private static bool Luhn(string value)
    {
        var digits = value.Where(char.IsAsciiDigit).Select(c => c - '0').ToArray();

        if (digits.Length is < 13 or > 19)
        {
            return false;
        }

        var sum = 0;

        for (var i = 0; i < digits.Length; i++)
        {
            var d = digits[digits.Length - 1 - i];

            if (i % 2 == 1)
            {
                d *= 2;

                if (d > 9)
                {
                    d -= 9;
                }
            }

            sum += d;
        }

        return sum % 10 == 0;
    }

    private static bool Mod97(string value)
    {
        var compact = value.Replace(" ", "", StringComparison.Ordinal).ToUpperInvariant();

        if (compact.Length is < 15 or > 34)
        {
            return false;
        }

        var moved = compact[4..] + compact[..4];
        var digits = new StringBuilder();

        foreach (var c in moved)
        {
            digits.Append(char.IsAsciiDigit(c) ? c.ToString() : (c - 'A' + 10).ToString(CultureInfo.InvariantCulture));
        }

        return BigInteger.Parse(digits.ToString(), CultureInfo.InvariantCulture) % 97 == 1;
    }

    [GeneratedRegex(@"(?<![A-Za-z0-9_])(?:NAME|PERSON|ORG|PLACE|EMAIL|LINK|IBAN|CARD|PHONE|IP|AMOUNT|NUMBER)_\d+(?!\d)", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"(?<![\w.+-])[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}(?![\w])", RegexOptions.CultureInvariant)]
    private static partial Regex Email();

    [GeneratedRegex(@"\b(?:https?|ftp)://[^\s<>""'`)\]]*[^\s<>""'`)\].,;:!?]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Link();

    [GeneratedRegex(@"(?<![A-Za-z0-9])[A-Z]{2}\d{2}(?: ?[A-Z0-9]{4}){2,7}(?: ?[A-Z0-9]{1,4})?(?![A-Za-z0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex Iban();

    [GeneratedRegex(@"(?<![\d\w])\d(?:[ -]?\d){12,18}(?![\d\w])", RegexOptions.CultureInvariant)]
    private static partial Regex Card();

    // Starts with +, 0 or (: a date or a plain count does not. A number written as 555-123-4567 is not found (said in D2).
    [GeneratedRegex(@"(?<![\w+])(?:\+|\(|0)[\d ()./-]{5,}\d(?![\w])", RegexOptions.CultureInvariant)]
    private static partial Regex Phone();

    [GeneratedRegex(@"(?<![\w.])\d{1,3}(?:\.\d{1,3}){3}(?![\w.]\d)", RegexOptions.CultureInvariant)]
    private static partial Regex IpV4();

    [GeneratedRegex(@"(?<![\w])(?:[€$£¥]\s?\d(?:[\d,.  ]*\d)?|\d(?:[\d,.  ]*\d)?\s?(?:€|\$|£|лв\.?|лева|EUR|USD|GBP|BGN|CHF)(?![\p{L}]))", RegexOptions.CultureInvariant)]
    private static partial Regex Amount();

    [GeneratedRegex(@"(?<![\w.,])\d{5,}(?![\w])", RegexOptions.CultureInvariant)]
    private static partial Regex LongNumber();
}

/// <summary>A value the operator's finder (180 D3) found in a job's text, with the kind it is written as: PERSON, ORG or PLACE.</summary>
public sealed record FoundName(string Label, string Value);

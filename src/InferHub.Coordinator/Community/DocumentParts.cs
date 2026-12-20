namespace InferHub.Coordinator.Community;

/// <param name="Text">What is sent, without the space around it.</param>
/// <param name="Break">What stood between this part and the next, for joining the answers: a paragraph, a line or a space.</param>
public sealed record DocumentPart(string Text, string Break);

/// <summary>
/// Phase 179 D4: a document in near-equal parts, cut where a reader would cut it — a paragraph, else a line, a sentence, a word — and
/// never overlapping: what two parts shared would be said twice in the joined answer.
/// </summary>
public static class DocumentParts
{
    /// <summary>
    /// Enough parts that each is about <paramref name="partChars"/> at most, and a multiple of the fewest accounts the share allows, so
    /// that many accounts can take all of them. Fewer come back only when the text has no more to give.
    /// </summary>
    public static IReadOnlyList<DocumentPart> Split(string document, int partChars, decimal maxShare)
    {
        var text = document.Trim();

        if (text.Length == 0)
        {
            return [];
        }

        var accounts = (int)decimal.Ceiling(1 / maxShare);
        var wanted = (text.Length + partChars - 1) / partChars;
        var count = Math.Min((wanted + accounts - 1) / accounts * accounts, text.Length);
        var size = text.Length / (double)count;
        var parts = new List<DocumentPart>(count);
        var start = 0;

        for (var i = 1; i <= count; i++)
        {
            var end = i == count ? text.Length : Cut(text, (int)(i * size), (int)(size / 4), start);
            var piece = text[start..end];
            var trimmed = piece.Trim();

            if (trimmed.Length > 0)
            {
                parts.Add(new DocumentPart(trimmed, BreakOf(piece[piece.TrimEnd().Length..] + Leading(text, end))));
            }

            start = end;
        }

        return parts;
    }

    /// <summary>The best place to cut within <paramref name="slack"/> of <paramref name="ideal"/>: the strongest break, and of those the nearest.</summary>
    private static int Cut(string text, int ideal, int slack, int start)
    {
        var low = Math.Max(start + 1, ideal - slack);
        var high = Math.Min(text.Length - 1, ideal + slack);
        var (best, strength) = (Math.Clamp(ideal, low, Math.Max(low, high)), 0);

        for (var distance = 0; distance <= slack; distance++)
        {
            foreach (var at in distance == 0 ? [ideal] : new[] { ideal - distance, ideal + distance })
            {
                if (at >= low && at <= high && Strength(text, at) is var found && found > strength)
                {
                    (best, strength) = (at, found);
                }
            }
        }

        // Never through a surrogate pair: half a character is not text.
        return strength == 0 && best < text.Length && char.IsLowSurrogate(text[best]) && best - 1 > start ? best - 1 : best;
    }

    private static int Strength(string text, int at)
    {
        var before = text[at - 1];

        if (before == '\n')
        {
            var back = at - 2;

            while (back >= 0 && text[back] is ' ' or '\t' or '\r')
            {
                back--;
            }

            return back >= 0 && text[back] == '\n' ? 4 : 3;
        }

        if (!char.IsWhiteSpace(before))
        {
            return 0;
        }

        return at >= 2 && text[at - 2] is '.' or '!' or '?' or '…' or '。' ? 2 : 1;
    }

    private static string Leading(string text, int at)
    {
        var end = at;

        while (end < text.Length && char.IsWhiteSpace(text[end]))
        {
            end++;
        }

        return text[at..end];
    }

    private static string BreakOf(string space) => space.Count(c => c == '\n') switch
    {
        0 => space.Length == 0 ? "" : " ",
        1 => "\n",
        _ => "\n\n"
    };
}

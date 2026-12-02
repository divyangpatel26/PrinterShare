namespace PrinterShare.Agent.Printing;

/// <summary>
/// Parses page ranges like "1-3, 5, 8-10". 1-based, inclusive, order preserved as written,
/// duplicates rejected. Mirrors mac/Sources/PrinterShareCore/PageRange.swift.
/// </summary>
public static class PageRange
{
    public sealed class PageRangeException(string message) : Exception(message);

    public const int MaxPages = 100_000;

    /// <summary>Returns 0-based page indexes in print order.</summary>
    public static IReadOnlyList<int> Parse(string? text, int pageCount)
    {
        if (pageCount <= 0) throw new PageRangeException("The document has no pages.");
        if (string.IsNullOrWhiteSpace(text))
            return Enumerable.Range(0, pageCount).ToArray();

        var result = new List<int>();
        var seen = new HashSet<int>();
        foreach (var rawPart in text.Split(','))
        {
            var part = rawPart.Trim();
            if (part.Length == 0) throw new PageRangeException("Page range has an empty item (check for extra commas).");

            int start, end;
            var dash = part.IndexOf('-');
            if (dash < 0)
            {
                start = end = ParseNumber(part, part);
            }
            else
            {
                var left = part[..dash].Trim();
                var right = part[(dash + 1)..].Trim();
                if (left.Length == 0 || right.Length == 0 || right.Contains('-'))
                    throw new PageRangeException($"\"{part}\" is not a valid range. Use a form like 2-5.");
                start = ParseNumber(left, part);
                end = ParseNumber(right, part);
                if (end < start)
                    throw new PageRangeException($"\"{part}\" goes backwards. Write it as {end}-{start}.");
            }

            if (start < 1) throw new PageRangeException("Page numbers start at 1.");
            if (end > pageCount)
                throw new PageRangeException(pageCount == 1
                    ? $"Page {end} doesn't exist. This document has 1 page."
                    : $"Page {end} doesn't exist. This document has {pageCount} pages.");

            for (var p = start; p <= end; p++)
            {
                if (!seen.Add(p)) throw new PageRangeException($"Page {p} is listed more than once.");
                result.Add(p - 1);
            }
        }
        return result;
    }

    private static int ParseNumber(string s, string part)
    {
        foreach (var c in s)
            if (c is < '0' or > '9')
                throw new PageRangeException($"\"{part}\" is not a valid page or range. Use numbers like 1-3, 5.");
        if (s.Length > 6 || !int.TryParse(s, out var n) || n > MaxPages)
            throw new PageRangeException($"\"{part}\" is too large.");
        return n;
    }
}

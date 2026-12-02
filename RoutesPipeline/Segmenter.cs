using System.Text.RegularExpressions;

namespace RoutesPipeline;

public sealed record Chunk(string Text, bool Known);

/// <summary>Splits a route written without separators, using station names that are already known.</summary>
public static class Segmenter
{
    static readonly Regex Seps = new(@"[.،,]", RegexOptions.Compiled);

    /// <summary>Fewest unknown words first, then fewest chunks.</summary>
    public static (List<Chunk> Chunks, int Unknown) Segment(string text, HashSet<string> lexicon, int maxLen = 7)
    {
        var toks = Seps.Replace(text, " ")
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Where(t => ArabicText.StationKey(t).Length > 0)
            .ToList();
        var norm = toks.Select(ArabicText.StationKey).ToList();
        int n = toks.Count;
        const int INF = 1_000_000_000;

        var bu = new int[n + 1];                 // unknown words so far
        var bc = new int[n + 1];                 // chunks so far
        var backJ = new int[n + 1];
        var backKnown = new bool[n + 1];
        for (int i = 1; i <= n; i++) { bu[i] = INF; bc[i] = INF; }

        static bool Less(int a1, int a2, int b1, int b2) => a1 < b1 || (a1 == b1 && a2 < b2);

        for (int i = 1; i <= n; i++)
        {
            int cu = bu[i - 1] + 1, cc = bc[i - 1] + 1;                 // treat word i as unknown
            if (Less(cu, cc, bu[i], bc[i])) { bu[i] = cu; bc[i] = cc; backJ[i] = i - 1; backKnown[i] = false; }

            for (int j = Math.Max(0, i - maxLen); j < i; j++)           // or a known multi-word name
            {
                if (bu[j] == INF) continue;
                if (!lexicon.Contains(string.Join(' ', norm.Skip(j).Take(i - j)))) continue;
                cu = bu[j]; cc = bc[j] + 1;
                if (Less(cu, cc, bu[i], bc[i])) { bu[i] = cu; bc[i] = cc; backJ[i] = j; backKnown[i] = true; }
            }
        }

        var chunks = new List<Chunk>();
        for (int i = n; i > 0;)
        {
            int j = backJ[i];
            chunks.Add(new Chunk(string.Join(' ', toks.Skip(j).Take(i - j)), backKnown[i]));
            i = j;
        }
        chunks.Reverse();

        var merged = new List<Chunk>();                                  // join neighbouring unknown words
        foreach (var c in chunks)
        {
            if (merged.Count > 0 && !c.Known && !merged[^1].Known)
                merged[^1] = merged[^1] with { Text = merged[^1].Text + " " + c.Text };
            else
                merged.Add(c);
        }
        return (merged, bu[n]);
    }
}

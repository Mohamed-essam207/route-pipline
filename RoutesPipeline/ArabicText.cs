using System.Text.RegularExpressions;

namespace RoutesPipeline;

/// <summary>Arabic text helpers: whitespace cleanup, spelling-insensitive keys, line-number parsing.</summary>
public static class ArabicText
{
    static readonly Regex Ws = new(@"\s+", RegexOptions.Compiled);
    static readonly Regex Diacritics = new("[ً-ْـ]", RegexOptions.Compiled);
    static readonly Regex Hamza = new("[أإآٱ]", RegexOptions.Compiled);   // alef variants
    static readonly Regex NotWord = new(@"[^\w\s]", RegexOptions.Compiled);
    static readonly Regex NumberRe = new(@"^(?<pre>[A-Za-z]+)?\s*(?<num>\d+)\s*(?<rest>.*)$", RegexOptions.Compiled);
    static readonly Regex Digits = new(@"\d+", RegexOptions.Compiled);

    public static string Clean(string? s) =>
        Ws.Replace((s ?? "").Replace(' ', ' '), " ").Trim();

    /// <summary>Normalised key used to match spellings (hamza, ya, ta marbuta, punctuation).</summary>
    public static string StationKey(string s)
    {
        s = Diacritics.Replace(s, "");
        s = Hamza.Replace(s, "ا").Replace('ى', 'ي').Replace('ة', 'ه');
        s = NotWord.Replace(s, " ");
        return Ws.Replace(s, " ").Trim();
    }

    /// <summary>Splits "24 ط", "41*", "5 (الخط القديم 12)" into the displayed number and the old number.</summary>
    public static (string Display, string? Old) ParseNumber(string? value)
    {
        var s = Clean(value);
        var m = NumberRe.Match(s);
        if (!m.Success) return (s, null);

        var pre = m.Groups["pre"].Value;
        var num = m.Groups["num"].Value.TrimStart('0');
        if (num.Length == 0) num = "0";
        var rest = m.Groups["rest"].Value.Trim();

        string? old = null;
        if (rest.Contains("الخط القديم") || rest.Contains("الخط القديك"))   // the source file has this typo
        {
            var d = Digits.Matches(rest);
            old = d.Count > 0 ? d[d.Count - 1].Value : null;
            rest = "";
        }

        var suffix = rest.Replace(" ", "");
        var shown = pre + num + (suffix is "/" or "//" or "*" ? suffix : (suffix.Length > 0 ? " " + suffix : ""));
        return (shown, string.IsNullOrEmpty(old) ? null : old);
    }
}

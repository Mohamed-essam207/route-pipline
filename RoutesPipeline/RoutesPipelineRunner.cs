using System.Security.Cryptography;
using System.Text;
using ClosedXML.Excel;

namespace RoutesPipeline;

/// <summary>
/// Excel (uploaded by the admin) -> clean -> checks -> diff against what is published -> lines ready for SQL Server.
/// Pure logic: it never touches the database, so it can be used for "preview" and for "publish".
/// </summary>
public static class RoutesPipelineRunner
{
    // words that are not a station name by themselves ("street", "square", "bridge", ...)
    static readonly HashSet<string> Generic = new()
    {
        "شارع", "ش", "ميدان", "م", "طريق", "كوبري", "كوبرى", "محور", "نفق", "موقف", "محطه", "الحي", "حي",
    };

    public static PipelineResult Run(Stream xlsx, string fileName, IReadOnlyDictionary<string, LineSnapshot>? previous, Translations tr)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        using var wb = new XLWorkbook(xlsx);

        // ---- bus / minibus sheet
        var main = ExcelReader.ReadMainLines(wb);

        var seen = new HashSet<string>();                       // exact duplicates: same number, type, start, end, route text
        var uniq = new List<RouteLine>();
        int dup = 0;
        foreach (var l in main)
        {
            if (!seen.Add(string.Join("\u0001", l.Number, l.TypeEn, l.Start, l.End, l.Route))) { dup++; continue; }
            uniq.Add(l);
        }
        main = uniq;
        if (dup > 0) warnings.Add($"{dup} exact duplicate rows removed");

        // lexicon from the lines that already have separators, then split the others
        var names = main.Where(l => l.Stops != null).SelectMany(l => l.Stops!)
            .Concat(main.Select(l => l.Start)).Concat(main.Select(l => l.End));
        var lexicon = BuildLexicon(names);
        foreach (var l in main.Where(x => x.Stops == null))
        {
            var (chunks, unknown) = Segmenter.Segment(l.Route, lexicon);
            if (chunks.Count >= 2)
            {
                l.Stops = chunks.Select(c => c.Text).ToList();
                l.Status = unknown == 0 ? "auto_split" : "draft_split";
            }
            else
            {
                l.Stops = new List<string> { l.Start, l.End };
                l.Status = "terminals_only";
            }
        }

        // duplicates after splitting: same number + type + start + end + same stops (spelling-insensitive)
        var seenKeys = new HashSet<string>();
        var uniqMain = new List<RouteLine>();
        var sameKey = new Dictionary<string, List<RouteLine>>();
        foreach (var l in main)
        {
            var stopsKey = string.Join("\u001e", l.Stops!.Select(ArabicText.StationKey));
            var key = string.Join("\u0001", ArabicText.StationKey(l.Number), l.TypeEn, ArabicText.StationKey(l.Start), ArabicText.StationKey(l.End));
            if (!seenKeys.Add(key + "\u0002" + stopsKey))
            {
                warnings.Add($"{l.TypeAr} {l.Number} ({l.Start} -> {l.End}): duplicate line removed (same number, start, end and route)");
                continue;
            }
            if (!sameKey.TryGetValue(key, out var list)) sameKey[key] = list = new List<RouteLine>();
            list.Add(l);
            uniqMain.Add(l);
        }
        foreach (var ls in sameKey.Values.Where(x => x.Count > 1))
            warnings.Add($"{ls[0].TypeAr} {ls[0].Number} ({ls[0].Start} -> {ls[0].End}): {ls.Count} lines with the same number/start/end but different routes, kept all");
        main = uniqMain;

        // ---- new cities sheet
        var city = ExcelReader.ReadCityLines(wb, warnings);
        var seenCity = new Dictionary<string, List<string>>();
        var uniqCity = new List<RouteLine>();
        foreach (var l in city)
        {
            var k = l.City + "\u0001" + l.Number;
            if (seenCity.TryGetValue(k, out var prevStops))
            {
                if (prevStops.SequenceEqual(l.Stops!))
                {
                    warnings.Add($"{l.Number} ({l.City}): exact duplicate line removed");
                    continue;
                }
                warnings.Add($"{l.Number} ({l.City}): same code used for two different routes, please give one a new code");
            }
            else seenCity[k] = l.Stops!;
            uniqCity.Add(l);
        }
        city = uniqCity;
        var lines = main.Concat(city).ToList();

        // a generic word alone between two separators ("ميدان، الدقى") belongs to the next name
        int merged = 0;
        foreach (var l in lines)
        {
            var output = new List<string>();
            var stops = l.Stops!;
            for (int i = 0; i < stops.Count;)
            {
                if (Generic.Contains(ArabicText.StationKey(stops[i])) && i + 1 < stops.Count)
                {
                    output.Add(stops[i] + " " + stops[i + 1]);
                    i += 2;
                    merged++;
                }
                else { output.Add(stops[i]); i++; }
            }
            l.Stops = output;
        }
        if (merged > 0) warnings.Add($"{merged} stray generic words (شارع / ميدان / كوبري ...) were joined to the next stop name");

        // ---- ids + checks
        var used = new HashSet<string>();
        foreach (var l in lines)
        {
            l.Id = StableId(l, used);
            var who = $"{(l.Kind == "main" ? l.TypeAr : l.City)} {l.Number}";
            if (l.Number.Length == 0) errors.Add($"line without a number: {who} {l.Start}");
            if (l.Stops!.Count < 2) errors.Add($"{who} ({l.Start} -> {l.End}): fewer than 2 stops");
            if (l.Stops.Count > 0)
            {
                if (l.Start.Length == 0) { l.Start = l.Stops[0]; warnings.Add($"{who}: start cell is empty in Excel, used \"{l.Start}\" from the route"); }
                if (l.End.Length == 0) { l.End = l.Stops[^1]; warnings.Add($"{who}: end cell is empty in Excel, used \"{l.End}\" from the route"); }
            }
            if (l.Status is "draft_split" or "terminals_only")
                warnings.Add($"{who} ({l.Start} -> {l.End}): stops are a draft, please add separators in the Excel route");
            foreach (var s in l.Stops)
                if (Generic.Contains(ArabicText.StationKey(s)))
                    warnings.Add($"{who}: stop \"{s}\" is only a generic word (probably a bad split)");
        }

        // ---- translations
        var missing = new Dictionary<string, string>();
        string En(string name)
        {
            var k = ArabicText.StationKey(name);
            if (tr.Places.TryGetValue(k, out var v)) return v;
            missing.TryAdd(k, name);
            return name;
        }

        var published = new List<PublishedLine>();
        foreach (var l in lines)
        {
            bool isMain = l.Kind == "main";
            published.Add(new PublishedLine
            {
                Id = l.Id,
                Number = l.Number,
                OldNumber = l.OldNumber,
                VehicleTypeAr = isMain ? l.TypeAr : "خط مدينة",
                VehicleTypeEn = isMain ? l.TypeEn : "City line",
                CityAr = isMain ? "القاهرة الكبرى" : l.City,
                CityEn = isMain ? "Greater Cairo" : (tr.Cities.TryGetValue(l.City, out var ce) ? ce : l.City),
                Status = l.Status ?? "verified",
                FromAr = l.Start, FromEn = En(l.Start),
                ToAr = l.End, ToEn = En(l.End),
                Stops = l.Stops!.Select(s => new StopName(s, En(s))).ToList(),
            });
        }

        // ---- what changed since the last publish
        var current = published.ToDictionary(p => p.Id, p => new LineSnapshot(Signature(p), p.FromAr, p.ToAr));
        var added = new List<string>(); var removed = new List<string>(); var edited = new List<string>();
        if (previous == null)
        {
            added.AddRange(current.Keys.OrderBy(x => x, StringComparer.Ordinal));
        }
        else
        {
            added.AddRange(current.Keys.Where(k => !previous.ContainsKey(k)).OrderBy(x => x, StringComparer.Ordinal));
            removed.AddRange(previous.Keys.Where(k => !current.ContainsKey(k)).OrderBy(x => x, StringComparer.Ordinal));
            edited.AddRange(published.Select(p => p.Id).Where(k => previous.TryGetValue(k, out var old) && old.Signature != current[k].Signature));
        }

        var result = new PipelineResult
        {
            Lines = published, Errors = errors, Warnings = warnings, MissingTranslations = missing,
            Added = added, Removed = removed, Edited = edited,
            MainCount = main.Count, CityCount = city.Count,
        };
        result.Version = VersionOf(published);
        result.ReportMarkdown = BuildReport(fileName, lines, result, previous == null, current, previous);
        return result;
    }

    // ------------------------------------------------------------------ helpers
    static HashSet<string> BuildLexicon(IEnumerable<string> names)
    {
        var lex = new HashSet<string>();
        foreach (var n in names)
        {
            var k = ArabicText.StationKey(n);
            if (k.Length > 0 && !Generic.Contains(k) && !k.All(char.IsDigit)) lex.Add(k);
        }
        return lex;
    }

    /// <summary>Stable id: does not depend on the row position, so editing the Excel never renumbers other lines.</summary>
    static string StableId(RouteLine l, HashSet<string> used)
    {
        string baseId;
        if (l.Kind == "city") baseId = l.Number;
        else
        {
            var h = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes($"{ArabicText.StationKey(l.Start)}|{ArabicText.StationKey(l.End)}")))
                .ToLowerInvariant()[..6];
            baseId = $"{l.TypeCode}{l.Number.Replace(" ", "")}-{h}";
        }
        var cand = baseId; int k = 2;
        while (used.Contains(cand)) { cand = $"{baseId}-{k}"; k++; }
        used.Add(cand);
        return cand;
    }

    /// <summary>One string that changes whenever anything visible in the line changes (Arabic or English).</summary>
    public static string Signature(string number, string? old, string vehicleAr, string cityAr, string status,
                                   string fromAr, string toAr, IEnumerable<string> stopsAr,
                                   string fromEn, string toEn, IEnumerable<string> stopsEn) =>
        string.Join("\u001f", number, old ?? "", vehicleAr, cityAr, status, fromAr, toAr, string.Join("\u001e", stopsAr),
                    fromEn, toEn, string.Join("\u001e", stopsEn));

    static string Signature(PublishedLine p) =>
        Signature(p.Number, p.OldNumber, p.VehicleTypeAr, p.CityAr, p.Status, p.FromAr, p.ToAr, p.Stops.Select(s => s.Ar),
                  p.FromEn, p.ToEn, p.Stops.Select(s => s.En));

    static string VersionOf(List<PublishedLine> lines)
    {
        var text = string.Join("\n", lines.OrderBy(l => l.Id, StringComparer.Ordinal).Select(l => l.Id + "\u001f" + Signature(l)));
        return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant()[..10];
    }

    static string BuildReport(string fileName, List<RouteLine> lines, PipelineResult r, bool firstRun,
                              Dictionary<string, LineSnapshot> current, IReadOnlyDictionary<string, LineSnapshot>? previous)
    {
        var sb = new StringBuilder();
        var status = lines.GroupBy(l => l.Status ?? "verified").OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"{g.Key} {g.Count()}");
        sb.AppendLine($"# Routes pipeline report - {DateTime.Now:yyyy-MM-dd HH:mm}").AppendLine();
        sb.AppendLine($"Input: `{fileName}`").AppendLine();
        sb.AppendLine($"- Lines: **{lines.Count}** ({r.MainCount} bus/minibus, {r.CityCount} new-city lines)");
        sb.AppendLine("- Stops status: " + string.Join(", ", status));
        sb.AppendLine($"- Errors (block publishing): **{r.Errors.Count}**");
        sb.AppendLine($"- Warnings: {r.Warnings.Count}");
        sb.AppendLine($"- Names without English translation: {r.MissingTranslations.Count}").AppendLine();
        sb.AppendLine("## Changes since last publish");
        if (firstRun) sb.AppendLine("- First run: everything is new.");
        else
        {
            sb.AppendLine($"- Added: {r.Added.Count}").AppendLine($"- Removed: {r.Removed.Count}").AppendLine($"- Edited: {r.Edited.Count}");
            void Section(string tag, List<string> ids, IReadOnlyDictionary<string, LineSnapshot> src)
            {
                foreach (var id in ids.Take(30))
                    sb.AppendLine($"  - {tag}: {id} ({src[id].From} -> {src[id].To})");
            }
            Section("Added", r.Added, current);
            Section("Removed", r.Removed, previous!);
            Section("Edited", r.Edited, current);
        }
        sb.AppendLine();
        if (r.Errors.Count > 0) { sb.AppendLine("## Errors"); foreach (var e in r.Errors) sb.AppendLine("- " + e); sb.AppendLine(); }
        if (r.Warnings.Count > 0) { sb.AppendLine("## Warnings"); foreach (var w in r.Warnings.Take(200)) sb.AppendLine("- " + w); }
        return sb.ToString();
    }
}

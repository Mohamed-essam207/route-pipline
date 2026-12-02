// Command line tool to try the pipeline on your own computer.
//
//   dotnet run --project RoutesPipeline.Cli -- "masr bus.xlsx"
//   dotnet run --project RoutesPipeline.Cli -- "masr bus.xlsx" --golden tests/golden/routes_ar.json
//   dotnet run --project RoutesPipeline.Cli -- "masr bus.xlsx" --publish "Server=.;Database=MyApp;Trusted_Connection=True;TrustServerCertificate=True"
//
// Without --publish nothing is written to a database: it only checks the file and writes report.md + the two JSON files.
using System.Text.Encodings.Web;
using System.Text.Json;
using RoutesPipeline;

if (args.Length == 0 || args[0].StartsWith("--"))
{
    Console.WriteLine("Usage: RoutesPipeline.Cli <routes.xlsx> [--out folder] [--golden routes_ar.json] [--publish \"connection string\"] [--legacy [--since previous_routes_ar.json]] [--sync-sheets]");
    return 2;
}

string? Opt(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }

var jsonOptions = new JsonSerializerOptions
{
    WriteIndented = true,
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,      // keep Arabic readable
};

var xlsx = args[0];
var outDir = Opt("--out") ?? "output";
var golden = Opt("--golden");
var connectionString = Opt("--publish");

// --sync-sheets: write a copy of the workbook where new lines of the main sheet are also added to the bus / minibus sheets.
if (args.Contains("--sync-sheets"))
{
    Directory.CreateDirectory(outDir);
    var syncedPath = Path.Combine(outDir, Path.GetFileNameWithoutExtension(xlsx) + "_synced.xlsx");
    var added = SheetSync.Sync(xlsx, syncedPath);
    foreach (var kv in added) Console.WriteLine($"Sheet '{kv.Key}': {kv.Value} new line(s) added.");
    Console.WriteLine($"Updated copy saved to {syncedPath}");
    return 0;
}

var translations = Translations.LoadEmbedded();
var store = connectionString == null ? null : new SqlRoutesStore(connectionString);
var previous = store == null ? null : await store.LoadSnapshotsAsync();

// FileShare.ReadWrite: still works when the file is open in Excel.
await using var stream = new FileStream(xlsx, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
var result = RoutesPipelineRunner.Run(stream, Path.GetFileName(xlsx), previous, translations);

Directory.CreateDirectory(outDir);
File.WriteAllText(Path.Combine(outDir, "report.md"), result.ReportMarkdown);
WriteJson(Path.Combine(outDir, "routes_ar.json"), "ar", result, jsonOptions);
WriteJson(Path.Combine(outDir, "routes_en.json"), "en", result, jsonOptions);
if (args.Contains("--legacy"))
{
    // Same two files in the older format that POST /api/RouteImport/import expects.
    // With --since <previous routes_ar.json> only the lines that were not in that file are written (add-only import).
    var legacyLines = result.Lines;
    var since = Opt("--since");
    if (since != null)
    {
        using var prev = JsonDocument.Parse(File.ReadAllText(since));
        var oldIds = prev.RootElement.GetProperty("lines").EnumerateArray()
                         .Select(x => x.GetProperty("id").GetString()!).ToHashSet();
        legacyLines = result.Lines.Where(l => !oldIds.Contains(l.Id)).ToList();
        Console.WriteLine($"Legacy files contain only the new lines: {legacyLines.Count} (lines already in {since}: {oldIds.Count}).");
    }
    Directory.CreateDirectory(Path.Combine(outDir, "legacy"));
    WriteLegacy(Path.Combine(outDir, "legacy", "routes_ar.json"), "ar", legacyLines, jsonOptions);
    WriteLegacy(Path.Combine(outDir, "legacy", "routes_en.json"), "en", legacyLines, jsonOptions);
    Console.WriteLine($"Legacy import files written to {Path.Combine(outDir, "legacy")}");
}
if (result.MissingTranslations.Count > 0)
    File.WriteAllText(Path.Combine(outDir, "to_translate.json"),
        JsonSerializer.Serialize(result.MissingTranslations, jsonOptions));

Console.WriteLine($"Lines: {result.Lines.Count}   Errors: {result.Errors.Count}   Warnings: {result.Warnings.Count}   Version: {result.Version}");
Console.WriteLine($"Added {result.Added.Count}, removed {result.Removed.Count}, edited {result.Edited.Count}.  Report: {Path.Combine(outDir, "report.md")}");

// Parity check against the output of the Python pipeline (same ids, same stops).
if (golden != null)
{
    using var doc = JsonDocument.Parse(File.ReadAllText(golden));
    var expected = doc.RootElement.GetProperty("lines").EnumerateArray().ToDictionary(
        l => l.GetProperty("id").GetString()!,
        l => l.GetProperty("stops").EnumerateArray().Select(s => s.GetString()!).ToList());
    int same = 0;
    var problems = new List<string>();
    foreach (var l in result.Lines)
    {
        if (!expected.TryGetValue(l.Id, out var stops)) { problems.Add($"{l.Id}: not in the golden file"); continue; }
        if (stops.SequenceEqual(l.Stops.Select(s => s.Ar))) same++; else problems.Add($"{l.Id}: stops are different");
    }
    foreach (var id in expected.Keys.Except(result.Lines.Select(l => l.Id))) problems.Add($"{id}: only in the golden file");
    Console.WriteLine($"Parity with golden file: {same}/{expected.Count} lines identical.");
    foreach (var p in problems.Take(20)) Console.WriteLine("  " + p);
}

if (!result.IsPublishable) { Console.WriteLine("STOPPED: fix the errors in report.md. Nothing was published."); return 1; }

if (store != null)
{
    bool published = await store.PublishAsync(result, Environment.UserName);
    Console.WriteLine(published ? "Published to SQL Server." : "Nothing to publish: the database already has this version.");
}
return 0;

static void WriteJson(string path, string lang, PipelineResult r, JsonSerializerOptions options)
{
    bool ar = lang == "ar";
    var lines = r.Lines.Select(l => new Dictionary<string, object?>
    {
        ["id"] = l.Id,
        ["number"] = l.Number,
        ["old_number"] = l.OldNumber,
        ["vehicle_type"] = ar ? l.VehicleTypeAr : l.VehicleTypeEn,
        ["city"] = ar ? l.CityAr : l.CityEn,
        ["stops_status"] = l.Status,
        ["from"] = ar ? l.FromAr : l.FromEn,
        ["to"] = ar ? l.ToAr : l.ToEn,
        ["stops"] = l.Stops.Select(s => ar ? s.Ar : s.En).ToList(),
    }).ToList();
    var doc = new Dictionary<string, object?> { ["language"] = lang, ["version"] = r.Version, ["count"] = lines.Count, ["lines"] = lines };
    File.WriteAllText(path, JsonSerializer.Serialize(doc, options));
}

// Older format: a plain array, one object per line. metro_stations is always empty (not in our Excel file).
static void WriteLegacy(string path, string lang, List<PublishedLine> lines, JsonSerializerOptions options)
{
    bool ar = lang == "ar";
    var items = lines.Select(l =>
    {
        // Names stay exactly as in the Excel file (bus / minibus / city line), only translated for the English file.
        var type = ar ? l.VehicleTypeAr : l.VehicleTypeEn;
        return new Dictionary<string, object?>
        {
            ["transport_type"] = type,
            ["line_number"] = l.Number,
            ["start_point"] = ar ? l.FromAr : l.FromEn,
            ["end_point"] = ar ? l.ToAr : l.ToEn,
            ["full_route"] = string.Join(" - ", l.Stops.Select(s => ar ? s.Ar : s.En)),
            ["operator"] = type,
            ["metro_stations"] = new List<string>(),
        };
    }).ToList();
    File.WriteAllText(path, JsonSerializer.Serialize(items, options));
}
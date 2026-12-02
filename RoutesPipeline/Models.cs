using System.Reflection;
using System.Text.Json;

namespace RoutesPipeline;

/// <summary>A line as read from the Excel file (before translation).</summary>
public sealed class RouteLine
{
    public string Kind = "main";               // main = bus/minibus sheet, city = new-cities sheet
    public string Number = "";
    public string? OldNumber;
    public string TypeAr = "", TypeEn = "", TypeCode = "";
    public string City = "";
    public string Start = "", End = "";
    public string Route = "";
    public List<string>? Stops;
    public string? Status;                     // verified | auto_split | draft_split | terminals_only
    public string Id = "";
}

public sealed record StopName(string Ar, string En);

/// <summary>A clean line, with Arabic and English names, ready to publish.</summary>
public sealed class PublishedLine
{
    public string Id = "", Number = "";
    public string? OldNumber;
    public string VehicleTypeAr = "", VehicleTypeEn = "", CityAr = "", CityEn = "", Status = "";
    public string FromAr = "", FromEn = "", ToAr = "", ToEn = "";
    public List<StopName> Stops = new();
}

/// <summary>What is currently published in the database; used to build the "what changed" report.</summary>
public sealed record LineSnapshot(string Signature, string From, string To);

public sealed class Translations
{
    public Dictionary<string, string> Places { get; init; } = new();
    public Dictionary<string, string> Cities { get; init; } = new();

    public static Translations FromJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var t = new Translations();
        foreach (var p in doc.RootElement.GetProperty("places").EnumerateObject()) t.Places[p.Name] = p.Value.GetString() ?? "";
        foreach (var p in doc.RootElement.GetProperty("cities").EnumerateObject()) t.Cities[p.Name] = p.Value.GetString() ?? "";
        return t;
    }

    public static Translations LoadEmbedded()
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("translations.json")
                      ?? throw new InvalidOperationException("translations.json is not embedded in the assembly");
        using var r = new StreamReader(s);
        return FromJson(r.ReadToEnd());
    }
}

public sealed class PipelineResult
{
    public List<PublishedLine> Lines { get; init; } = new();
    public List<string> Errors { get; init; } = new();
    public List<string> Warnings { get; init; } = new();
    public Dictionary<string, string> MissingTranslations { get; init; } = new();
    public List<string> Added { get; init; } = new();
    public List<string> Removed { get; init; } = new();
    public List<string> Edited { get; init; } = new();
    public string Version { get; set; } = "";
    public string ReportMarkdown { get; set; } = "";
    public int MainCount { get; set; }
    public int CityCount { get; set; }

    /// <summary>Only data without blocking errors may be written to the database.</summary>
    public bool IsPublishable => Errors.Count == 0;

    /// <summary>Small object for the admin dashboard (preview before publishing).</summary>
    public object ToSummary() => new
    {
        version = Version,
        publishable = IsPublishable,
        lines = Lines.Count,
        busAndMinibus = MainCount,
        cityLines = CityCount,
        errors = Errors,
        warnings = Warnings.Take(200),
        added = Added.Take(100),
        removed = Removed.Take(100),
        edited = Edited.Take(100),
        addedCount = Added.Count,
        removedCount = Removed.Count,
        editedCount = Edited.Count,
        missingEnglishNames = MissingTranslations.Values,
    };
}

using System.Text.Encodings.Web;
using System.Text.Json;

namespace RoutesPipeline;

/// <summary>
/// Builds the two JSON files that the backend import (POST api/RouteImport/import) expects:
/// one array, one object per line, fields transport_type, line_number, start_point, end_point,
/// full_route, operator, metro_stations. Names are the vehicle types exactly as written in the Excel file.
/// </summary>
public static class LegacyExport
{
    static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,      // keep Arabic readable
    };

    // The backend splits full_route on every '-', so a hyphen inside a stop name ("Al-Azhar") would create an extra stop.
    static string StopText(string name) =>
        System.Text.RegularExpressions.Regex.Replace(name.Replace('-', ' ').Replace('\u2013', ' '), @"\s+", " ").Trim();

    /// <summary>Returns the JSON text for one language ("ar" or "en").</summary>
    public static string ToJson(IEnumerable<PublishedLine> lines, string lang)
    {
        bool ar = lang == "ar";
        var items = lines.Select(l =>
        {
            var type = ar ? l.VehicleTypeAr : l.VehicleTypeEn;
            return new Dictionary<string, object?>
            {
                ["transport_type"] = type,
                ["line_number"] = l.Number,
                ["start_point"] = ar ? l.FromAr : l.FromEn,
                ["end_point"] = ar ? l.ToAr : l.ToEn,
                ["full_route"] = string.Join(" - ", l.Stops.Select(s => StopText(ar ? s.Ar : s.En))),
                ["operator"] = type,
                ["metro_stations"] = new List<string>(),     // not in our Excel file
            };
        }).ToList();
        return JsonSerializer.Serialize(items, Options);
    }
}
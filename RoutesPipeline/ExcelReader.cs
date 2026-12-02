using System.Text.RegularExpressions;
using ClosedXML.Excel;

namespace RoutesPipeline;

/// <summary>Reads the two sheets of the admin's Excel file.</summary>
public static class ExcelReader
{
    public const string MainSheet = "كل المواصلات";
    public const string CitySheet = "اكتوبر والمدن الحديدة";

    static readonly Dictionary<string, (string En, string Code)> Types = new()
    {
        ["اتوبيس"] = ("Bus", "B"),
        ["ميني باص"] = ("Minibus", "M"),
    };

    static readonly Regex RouteSeps = new(@"\s*[.،]\s*", RegexOptions.Compiled);
    static readonly Regex HasSep = new(@"[.،]", RegexOptions.Compiled);
    static readonly Regex CityStopSeps = new(@"\s+\.\s*|\.$|[،,]|\s*[-–]\s*", RegexOptions.Compiled);
    static readonly Regex CodeRe = new(@"^\s*([A-Za-z]{1,3}\d*)\s*:\s*(.+)$", RegexOptions.Compiled);
    static readonly Regex GateRe = new(@"بوابة\s*\d+$", RegexOptions.Compiled);
    static readonly Regex AllDigits = new(@"^\d+$", RegexOptions.Compiled);
    static readonly Regex TrailingDigits = new(@"\d+$", RegexOptions.Compiled);
    static readonly Regex AndAl = new(@"\sو(?=ال)", RegexOptions.Compiled);
    static readonly Regex TrimEndSeps = new(@"[،.\s]+$", RegexOptions.Compiled);

    static string?[] ReadRow(IXLWorksheet ws, int row, int width)
    {
        var a = new string?[width];
        for (int c = 1; c <= width; c++)
        {
            var cell = ws.Cell(row, c);
            a[c - 1] = cell.IsEmpty() ? null : cell.GetString();
        }
        return a;
    }

    static bool Has(string? s) => !string.IsNullOrEmpty(s);

    public static List<RouteLine> ReadMainLines(XLWorkbook wb)
    {
        var ws = wb.Worksheet(MainSheet);
        int last = ws.LastRowUsed()?.RowNumber() ?? 0;
        var lines = new List<RouteLine>();
        for (int r = 1; r <= last; r++)
        {
            var row = ReadRow(ws, r, 5);
            // data rows are the ones whose 2nd column is a vehicle type; header/title rows are skipped
            if (!Has(row[1])) continue;
            var typeAr = ArabicText.Clean(row[1]).Trim('(', ')').Trim();
            if (!Types.TryGetValue(typeAr, out var type)) continue;
            if (!Has(row[2]) && !Has(row[3])) continue;

            var (number, old) = ArabicText.ParseNumber(row[0]);
            var route = ArabicText.Clean(row[3]);
            List<string> parts = HasSep.IsMatch(route)
                ? RouteSeps.Split(route).Select(ArabicText.Clean).Where(p => p.Length > 0).ToList()
                : new List<string>();
            bool split = parts.Count >= 2;

            lines.Add(new RouteLine
            {
                Kind = "main",
                Number = number,
                OldNumber = old,
                TypeAr = typeAr,
                TypeEn = type.En,
                TypeCode = type.Code,
                Start = ArabicText.Clean(row[2]).TrimEnd('.').Trim(),
                End = ArabicText.Clean(row[4]).TrimEnd('.').Trim(),
                Route = route,
                Stops = split ? parts : null,
                Status = split ? "verified" : null,
            });
        }
        return lines;
    }

    static List<string> SplitCityStops(string text)
    {
        var parts = CityStopSeps.Split(text).Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
        var output = new List<string>();
        foreach (var p in parts)
        {
            if (AllDigits.IsMatch(p) && output.Count > 0 && GateRe.IsMatch(output[^1]))
                output.Add(TrailingDigits.Replace(output[^1], p));       // "gate 1, 2, 3" -> three gates
            else
                output.Add(p);
        }
        return output;
    }

    /// <summary>Rows: code | start | route | end (or code | route), with a merged city heading above each group.
    /// A single cell "NC2: stops" is accepted too.</summary>
    public static List<RouteLine> ReadCityLines(XLWorkbook wb, List<string> warnings)
    {
        var ws = wb.Worksheet(CitySheet);
        int last = ws.LastRowUsed()?.RowNumber() ?? 0;
        int width = Math.Max(6, ws.LastColumnUsed()?.ColumnNumber() ?? 0);
        string city = "";
        var output = new List<RouteLine>();

        for (int i = 1; i <= last; i++)
        {
            var r = ReadRow(ws, i, width);
            var cells = r.Where(c => Has(c) && ArabicText.Clean(c).Length > 0).Select(ArabicText.Clean).ToList();
            if (cells.Count == 0 || cells[0] == "اسم الخط" || cells[0] == "خط السير") continue;

            string code, text, startCell = "", endCell = "";
            if (cells.Count == 1)
            {
                var m = CodeRe.Match(cells[0]);
                if (m.Success) { code = m.Groups[1].Value; text = m.Groups[2].Value; }
                else
                {
                    if (cells[0].Contains(":-") || cells[0].StartsWith("وفي مدينة"))
                        warnings.Add($"city sheet row {i}: free text without line codes, skipped (give each line a code)");
                    else
                        city = cells[0];
                    continue;
                }
            }
            else if (Has(r[2]) && ArabicText.Clean(r[2]).Length > 0)
            {
                code = ArabicText.Clean(r[0]); text = ArabicText.Clean(r[2]);
                startCell = ArabicText.Clean(r[1]); endCell = ArabicText.Clean(r[3]);
            }
            else { code = cells[0]; text = cells[1]; }

            var stops = SplitCityStops(TrimEndSeps.Replace(text, ""));
            if (stops.Count == 0) { warnings.Add($"{code}: route is empty, line skipped"); continue; }
            if (stops.Count == 1 && AndAl.IsMatch(stops[0]))              // "A والB" written as one stop
            {
                stops = Regex.Split(stops[0], @"\s+و(?=ال)").Select(p => p.Trim()).ToList();
                warnings.Add($"{code}: split \"{text}\" on \"و\" into {stops.Count} stops, please confirm");
            }

            output.Add(new RouteLine
            {
                Kind = "city",
                City = city,
                Number = code,
                Stops = stops,
                Start = startCell.Length > 0 ? startCell : stops[0],
                End = endCell.Length > 0 ? endCell : stops[^1],
                Status = "verified",
            });
        }
        return output;
    }
}

using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using ClosedXML.Excel;

namespace RoutesPipeline;

/// <summary>
/// Copies new lines from the main sheet into the per-type sheets (buses / minibuses).
/// Nothing that already exists is changed: only missing lines are appended at the end of the right sheet.
/// City lines are not handled here.
///
/// The workbook is read with ClosedXML, but the new rows are written straight into the .xlsx package (XML),
/// so everything else (conditional formatting, colours, widths, other sheets) stays exactly as it was.
/// </summary>
public static class SheetSync
{
    // vehicle type in the main sheet  ->  name of the sheet that holds that type
    static readonly Dictionary<string, string> TargetSheets = new()
    {
        ["اتوبيس"] = "اتوبيسات نقل عام",
        ["ميني باص"] = "ميني باص",
    };

    const int FirstDataRow = 3;     // row 1 = title, row 2 = column headings
    static readonly XNamespace Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    static readonly XNamespace Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    static readonly XNamespace PkgRel = "http://schemas.openxmlformats.org/package/2006/relationships";

    sealed record NewRow(bool IsNumber, double Number, string Text, string Start, string Route, string End);

    /// <summary>Reads inputPath, writes the updated copy to outputPath and returns how many lines were added per sheet.</summary>
    public static Dictionary<string, int> Sync(string inputPath, string outputPath)
    {
        var toAdd = new Dictionary<string, List<NewRow>>();
        var lastDataRow = new Dictionary<string, int>();

        // 1) find what is missing (read only)
        using (var stream = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var wb = new XLWorkbook(stream))
        {
            var main = wb.Worksheet(ExcelReader.MainSheet);
            var existing = new Dictionary<string, HashSet<string>>();
            foreach (var name in TargetSheets.Values)
            {
                var set = new HashSet<string>();
                var ws = wb.Worksheet(name);
                int last = ws.LastRowUsed()?.RowNumber() ?? FirstDataRow - 1;
                for (int r = FirstDataRow; r <= last; r++)
                    set.Add(Key(ws.Cell(r, 1), ws.Cell(r, 2), ws.Cell(r, 4)));
                existing[name] = set;
                lastDataRow[name] = last;
                toAdd[name] = new List<NewRow>();
            }

            int mainLast = main.LastRowUsed()?.RowNumber() ?? 0;
            for (int r = FirstDataRow; r <= mainLast; r++)
            {
                var typeText = ArabicText.Clean(main.Cell(r, 2).GetString()).Trim('(', ')').Trim();
                if (!TargetSheets.TryGetValue(typeText, out var sheetName)) continue;
                if (main.Cell(r, 3).IsEmpty() && main.Cell(r, 4).IsEmpty()) continue;

                var key = Key(main.Cell(r, 1), main.Cell(r, 3), main.Cell(r, 5));
                if (!existing[sheetName].Add(key)) continue;           // already there

                var numCell = main.Cell(r, 1);
                bool isNum = numCell.DataType == XLDataType.Number;
                toAdd[sheetName].Add(new NewRow(isNum, isNum ? numCell.GetDouble() : 0, numCell.GetString(),
                    main.Cell(r, 3).GetString(), main.Cell(r, 4).GetString(), main.Cell(r, 5).GetString()));
            }
        }

        // 2) copy the file, then add the rows inside the copy
        using (var src = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var dst = new FileStream(outputPath, FileMode.Create, FileAccess.Write))
            src.CopyTo(dst);

        var result = TargetSheets.Values.ToDictionary(n => n, n => toAdd[n].Count);
        if (result.Values.Sum() == 0) return result;

        using var zip = ZipFile.Open(outputPath, ZipArchiveMode.Update);
        foreach (var (sheetName, rows) in toAdd)
        {
            if (rows.Count == 0) continue;
            var path = FindSheetPath(zip, sheetName);
            var doc = LoadXml(zip, path);
            AppendRows(doc, rows, lastDataRow[sheetName]);
            SaveXml(zip, path, doc);
        }
        return result;
    }

    // ------------------------------------------------------------------ XML helpers
    static string FindSheetPath(ZipArchive zip, string sheetName)
    {
        var wbDoc = LoadXml(zip, "xl/workbook.xml");
        var sheet = wbDoc.Root!.Element(Main + "sheets")!.Elements(Main + "sheet")
                         .First(s => (string?)s.Attribute("name") == sheetName);
        var rid = (string)sheet.Attribute(Rel + "id")!;
        var rels = LoadXml(zip, "xl/_rels/workbook.xml.rels");
        var target = (string)rels.Root!.Elements(PkgRel + "Relationship").First(x => (string?)x.Attribute("Id") == rid).Attribute("Target")!;
        return target.StartsWith("/") ? target.TrimStart('/') : "xl/" + target;
    }

    static void AppendRows(XDocument doc, List<NewRow> rows, int lastDataRow)
    {
        var sheetData = doc.Root!.Element(Main + "sheetData")!;

        // the row we copy the look from, and the place where new rows go (right after it)
        var prev = sheetData.Elements(Main + "row")
                            .Where(x => (int)x.Attribute("r")! <= lastDataRow)
                            .OrderBy(x => (int)x.Attribute("r")!).LastOrDefault();
        var styles = new Dictionary<string, string?>();
        if (prev != null)
            foreach (var c in prev.Elements(Main + "c"))
                styles[ColumnOf((string)c.Attribute("r")!)] = (string?)c.Attribute("s");

        int rowNo = lastDataRow;
        XElement? cursor = prev;
        foreach (var nr in rows)
        {
            rowNo++;
            // an empty formatted row may already sit at this position: replace it
            sheetData.Elements(Main + "row").Where(x => (int)x.Attribute("r")! == rowNo).Remove();

            var row = new XElement(Main + "row", new XAttribute("r", rowNo));
            if (prev != null)
                foreach (var a in prev.Attributes().Where(a => a.Name.LocalName is "ht" or "customHeight" or "s" or "customFormat"))
                    row.Add(new XAttribute(a.Name, a.Value));

            row.Add(MakeCell("A", rowNo, styles, nr.IsNumber, nr.Number, nr.Text));
            row.Add(MakeCell("B", rowNo, styles, false, 0, nr.Start));
            row.Add(MakeCell("C", rowNo, styles, false, 0, nr.Route));
            row.Add(MakeCell("D", rowNo, styles, false, 0, nr.End));

            if (cursor != null) cursor.AddAfterSelf(row); else sheetData.AddFirst(row);
            cursor = row;
        }

        // keep the sheet's used-range in sync
        var dim = doc.Root.Element(Main + "dimension");
        if (dim != null && (string?)dim.Attribute("ref") is { } oldRef)
            dim.SetAttributeValue("ref", System.Text.RegularExpressions.Regex.Replace(oldRef, @"\d+$", rowNo.ToString()));
    }

    static XElement MakeCell(string col, int row, Dictionary<string, string?> styles, bool isNumber, double number, string text)
    {
        var cell = new XElement(Main + "c", new XAttribute("r", col + row));
        if (styles.TryGetValue(col, out var s) && s != null) cell.Add(new XAttribute("s", s));
        if (isNumber)
        {
            cell.Add(new XElement(Main + "v", number.ToString("R", CultureInfo.InvariantCulture)));
        }
        else
        {
            cell.Add(new XAttribute("t", "inlineStr"));
            var t = new XElement(Main + "t", text);
            t.SetAttributeValue(XNamespace.Xml + "space", "preserve");
            cell.Add(new XElement(Main + "is", t));
        }
        return cell;
    }

    static string ColumnOf(string reference) => new string(reference.TakeWhile(char.IsLetter).ToArray());

    static XDocument LoadXml(ZipArchive zip, string path)
    {
        using var s = zip.GetEntry(path)!.Open();
        return XDocument.Load(s);
    }

    static void SaveXml(ZipArchive zip, string path, XDocument doc)
    {
        zip.GetEntry(path)!.Delete();
        var entry = zip.CreateEntry(path);
        using var s = entry.Open();
        using var w = XmlWriter.Create(s, new XmlWriterSettings { Encoding = new UTF8Encoding(false) });
        doc.Save(w);
    }

    static string Key(IXLCell number, IXLCell start, IXLCell end) =>
        ArabicText.Clean(number.GetString()) + "|" +
        ArabicText.StationKey(ArabicText.Clean(start.GetString())) + "|" +
        ArabicText.StationKey(ArabicText.Clean(end.GetString()));
}
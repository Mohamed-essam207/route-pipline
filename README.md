# Routes pipeline for .NET + SQL Server

The admin uploads the routes Excel file from the dashboard. The backend cleans it, checks it,
shows what changed, and (after the admin confirms) updates SQL Server in one transaction.
The passenger app and the search read the new data immediately.

```
Admin dashboard --upload--> POST api/admin/routes/preview   (report only, nothing changes)
                --confirm-> POST api/admin/routes/publish   (SQL Server updated, all-or-nothing)
Passenger app   ----------> GET  api/routes/version         (tiny: did it change?)
                ----------> GET  api/routes?lang=ar|en       (only when the version is new)
```

## What is in here
| Path | What it is |
|---|---|
| `RoutesPipeline/` | The class library: Excel reader, cleaning, checks, diff, translation, SQL Server store. |
| `RoutesPipeline.Cli/` | A small console tool to try everything on your computer, with or without a database. |
| `sql/001_create_tables.sql` | The 4 tables (lines, stops, version, publish history). |
| `Sample/RoutesControllers.cs` | Example ASP.NET Core controllers (admin preview/publish + passenger endpoints). |
| `tests/` | Your Excel file and the JSON produced by the Python version (to prove both give the same result). |

## 1. Build
```
dotnet new sln -n RoutesPipeline
dotnet sln add RoutesPipeline RoutesPipeline.Cli
dotnet build
```
Needs the .NET 8 SDK. NuGet packages: ClosedXML (reads .xlsx), Microsoft.Data.SqlClient.

## 2. Check it gives the same result as the Python version (no database needed)
```
dotnet run --project RoutesPipeline.Cli -- tests/masr_bus.xlsx --golden tests/golden/routes_ar.json
```
Expected:
```
Lines: 676   Errors: 0   Warnings: 17
Parity with golden file: 676/676 lines identical.
```
`output/report.md`, `routes_ar.json` and `routes_en.json` are written in `output/`.
If the parity line shows differences, send me the printed lines.

## 3. Create the tables
Run `sql/001_create_tables.sql` on the app database (SSMS or `sqlcmd`). It can be run again safely.

## 4. Publish from the command line (first load)
```
dotnet run --project RoutesPipeline.Cli -- tests/masr_bus.xlsx --publish "Server=.;Database=YourDb;Trusted_Connection=True;TrustServerCertificate=True"
```
Then in SSMS:
```sql
SELECT * FROM dbo.RoutesVersion;
SELECT COUNT(*) FROM dbo.RouteLines WHERE IsActive = 1;      -- 676
SELECT TOP 20 * FROM dbo.RouteLineStops ORDER BY LineId, StopOrder;
```
Run the same command again: it should say `Added 0, removed 0, edited 0` and `Nothing to publish`.

## 5. Connect to the backend
1. Add a reference to the `RoutesPipeline` project (or its DLL).
2. Register in `Program.cs`:
   ```csharp
   builder.Services.AddSingleton(Translations.LoadEmbedded());
   builder.Services.AddSingleton(new SqlRoutesStore(builder.Configuration.GetConnectionString("Default")!));
   ```
3. Copy the controllers from `Sample/RoutesControllers.cs` and adjust the authorization to your admin role.
4. Dashboard: a file upload that calls `preview`, shows the report (errors, warnings, added / removed / edited), and a Publish button that calls `publish`.
5. Search / trip planning: read `dbo.RouteLines` and `dbo.RouteLineStops` (only `IsActive = 1`).

## 6. Import into the team backend (POST api/RouteImport/import)
The backend import takes two JSON files (`arabicFile`, `englishFile`) in the older format.
```
# all lines
dotnet run --project RoutesPipeline.Cli -- routes.xlsx --legacy
#   -> output/legacy/routes_ar.json and routes_en.json   (these are the files to upload)
#   keep output/routes_ar.json as last_routes_ar.json (it has the line ids)

# later, after lines were added to the Excel file: only the new lines
dotnet run --project RoutesPipeline.Cli -- routes_new.xlsx --legacy --since last_routes_ar.json

# copy new lines from the main sheet into the bus / minibus sheets (writes a new file, original untouched)
dotnet run --project RoutesPipeline.Cli -- routes_new.xlsx --sync-sheets
#   -> output/routes_new_synced.xlsx   (city lines are not touched)
```
Names in `transport_type` / `operator` are the vehicle types as written in the Excel file. `metro_stations` is always `[]`.
Close the Excel file before running, or the tool may not be able to read it.

## Rules the pipeline follows
- A line that is no longer in the Excel file is marked `IsActive = 0`, never deleted, so bookings and history keep working.
- Blocking errors (a line with fewer than 2 stops, a line without a number) stop the publish: HTTP 422 and the database is untouched.
- The line id does not depend on the row position, so editing the Excel never renumbers other lines.
  Bus/minibus: type letter + number + short hash of start/end (`M950-3a509f`). City lines: their code (`Z1`).
- Routes written without separators are split using station names already known (`stops_status` = `auto_split` or `draft_split`).
- English names come from `RoutesPipeline/translations.json` (compiled into the DLL). A name without a translation is
  kept in Arabic and listed in `MissingTranslations`; add it to the file and rebuild.

## Known limits
- Not compiled or run where it was written (no .NET SDK there). Step 2 is the check that it behaves like the Python version.
- Translations are a file in the DLL. If admins should add English names from the dashboard, move them to a table.
using System.Data;
using Microsoft.Data.SqlClient;

namespace RoutesPipeline;

/// <summary>A line as the passenger app receives it (one language).</summary>
public sealed record RouteDto(string Id, string Number, string? OldNumber, string VehicleType, string City,
                              string StopsStatus, string From, string To, List<string> Stops);

/// <summary>Reads and writes the route tables in SQL Server (see sql/001_create_tables.sql).</summary>
public sealed class SqlRoutesStore
{
    readonly string _connectionString;
    public SqlRoutesStore(string connectionString) => _connectionString = connectionString;

    // ------------------------------------------------------------------ for the admin: what is published now
    public async Task<Dictionary<string, LineSnapshot>> LoadSnapshotsAsync(CancellationToken ct = default)
    {
        const string sql = @"
            SELECT l.LineId, l.LineNumber, l.OldNumber, l.VehicleTypeAr, l.CityAr, l.StopsStatus, l.FromAr, l.ToAr, s.NameAr, l.FromEn, l.ToEn, s.NameEn
            FROM dbo.RouteLines l
            LEFT JOIN dbo.RouteLineStops s ON s.LineId = l.LineId
            WHERE l.IsActive = 1
            ORDER BY l.LineId, s.StopOrder";

        var heads = new Dictionary<string, (string Number, string? Old, string Veh, string City, string Status, string FromAr, string ToAr, string FromEn, string ToEn)>();
        var stopsAr = new Dictionary<string, List<string>>();
        var stopsEn = new Dictionary<string, List<string>>();

        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            var id = rd.GetString(0);
            if (!heads.ContainsKey(id))
            {
                heads[id] = (rd.GetString(1), rd.IsDBNull(2) ? null : rd.GetString(2), rd.GetString(3), rd.GetString(4),
                             rd.GetString(5), rd.GetString(6), rd.GetString(7), rd.GetString(9), rd.GetString(10));
                stopsAr[id] = new List<string>();
                stopsEn[id] = new List<string>();
            }
            if (!rd.IsDBNull(8)) stopsAr[id].Add(rd.GetString(8));
            if (!rd.IsDBNull(11)) stopsEn[id].Add(rd.GetString(11));
        }

        return heads.ToDictionary(
            kv => kv.Key,
            kv => new LineSnapshot(
                RoutesPipelineRunner.Signature(kv.Value.Number, kv.Value.Old, kv.Value.Veh, kv.Value.City, kv.Value.Status,
                                               kv.Value.FromAr, kv.Value.ToAr, stopsAr[kv.Key],
                                               kv.Value.FromEn, kv.Value.ToEn, stopsEn[kv.Key]),
                kv.Value.FromAr, kv.Value.ToAr));
    }

    // ------------------------------------------------------------------ publish (one transaction: all or nothing)
    /// <summary>Returns false (and writes nothing) when the database already holds exactly this data.</summary>
    public async Task<bool> PublishAsync(PipelineResult result, string? publishedBy, CancellationToken ct = default)
    {
        if (!result.IsPublishable) throw new InvalidOperationException("Result has blocking errors; nothing was published.");

        var published = await GetVersionAsync(ct);
        if (published != null && published.Value.Version == result.Version &&
            result.Added.Count == 0 && result.Removed.Count == 0 && result.Edited.Count == 0)
            return false;

        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            // 1) lines that are no longer in the Excel file become inactive (never deleted)
            var idTable = new DataTable();
            idTable.Columns.Add("LineId", typeof(string));
            foreach (var l in result.Lines) idTable.Rows.Add(l.Id);

            await Exec(conn, tx, "CREATE TABLE #ids (LineId NVARCHAR(100) NOT NULL PRIMARY KEY);", ct);
            using (var bulk = new SqlBulkCopy(conn, SqlBulkCopyOptions.Default, tx) { DestinationTableName = "#ids" })
            {
                bulk.ColumnMappings.Add("LineId", "LineId");
                await bulk.WriteToServerAsync(idTable, ct);
            }
            await Exec(conn, tx, @"UPDATE l SET IsActive = 0, UpdatedAt = SYSUTCDATETIME()
                                   FROM dbo.RouteLines l
                                   WHERE l.IsActive = 1 AND NOT EXISTS (SELECT 1 FROM #ids i WHERE i.LineId = l.LineId);", ct);

            // 2) added and edited lines: upsert the line, replace its stops
            var changed = new HashSet<string>(result.Added.Concat(result.Edited));
            foreach (var l in result.Lines.Where(x => changed.Contains(x.Id)))
            {
                await using (var cmd = new SqlCommand(@"
                    MERGE dbo.RouteLines AS t
                    USING (SELECT @id AS LineId) AS s ON t.LineId = s.LineId
                    WHEN MATCHED THEN UPDATE SET
                        LineNumber = @num, OldNumber = @old, VehicleTypeAr = @vAr, VehicleTypeEn = @vEn, CityAr = @cAr, CityEn = @cEn,
                        StopsStatus = @st, FromAr = @fAr, FromEn = @fEn, ToAr = @tAr, ToEn = @tEn, IsActive = 1, UpdatedAt = SYSUTCDATETIME()
                    WHEN NOT MATCHED THEN INSERT
                        (LineId, LineNumber, OldNumber, VehicleTypeAr, VehicleTypeEn, CityAr, CityEn, StopsStatus, FromAr, FromEn, ToAr, ToEn)
                        VALUES (@id, @num, @old, @vAr, @vEn, @cAr, @cEn, @st, @fAr, @fEn, @tAr, @tEn);", conn, tx))
                {
                    cmd.Parameters.AddWithValue("@id", l.Id);
                    cmd.Parameters.AddWithValue("@num", l.Number);
                    cmd.Parameters.AddWithValue("@old", (object?)l.OldNumber ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@vAr", l.VehicleTypeAr);
                    cmd.Parameters.AddWithValue("@vEn", l.VehicleTypeEn);
                    cmd.Parameters.AddWithValue("@cAr", l.CityAr);
                    cmd.Parameters.AddWithValue("@cEn", l.CityEn);
                    cmd.Parameters.AddWithValue("@st", l.Status);
                    cmd.Parameters.AddWithValue("@fAr", l.FromAr);
                    cmd.Parameters.AddWithValue("@fEn", l.FromEn);
                    cmd.Parameters.AddWithValue("@tAr", l.ToAr);
                    cmd.Parameters.AddWithValue("@tEn", l.ToEn);
                    await cmd.ExecuteNonQueryAsync(ct);
                }

                await using (var del = new SqlCommand("DELETE FROM dbo.RouteLineStops WHERE LineId = @id", conn, tx))
                {
                    del.Parameters.AddWithValue("@id", l.Id);
                    await del.ExecuteNonQueryAsync(ct);
                }

                await using var ins = new SqlCommand(
                    "INSERT INTO dbo.RouteLineStops (LineId, StopOrder, NameAr, NameEn) VALUES (@id, @o, @ar, @en)", conn, tx);
                var pId = ins.Parameters.Add("@id", SqlDbType.NVarChar, 100);
                var pOrder = ins.Parameters.Add("@o", SqlDbType.Int);
                var pAr = ins.Parameters.Add("@ar", SqlDbType.NVarChar, 300);
                var pEn = ins.Parameters.Add("@en", SqlDbType.NVarChar, 300);
                for (int i = 0; i < l.Stops.Count; i++)
                {
                    pId.Value = l.Id; pOrder.Value = i + 1; pAr.Value = l.Stops[i].Ar; pEn.Value = l.Stops[i].En;
                    await ins.ExecuteNonQueryAsync(ct);
                }
            }

            // 3) version row + history
            await using (var v = new SqlCommand(@"
                MERGE dbo.RoutesVersion AS t USING (SELECT 1 AS Id) AS s ON t.Id = s.Id
                WHEN MATCHED THEN UPDATE SET Version = @v, LineCount = @n, PublishedAt = SYSUTCDATETIME()
                WHEN NOT MATCHED THEN INSERT (Id, Version, LineCount, PublishedAt) VALUES (1, @v, @n, SYSUTCDATETIME());", conn, tx))
            {
                v.Parameters.AddWithValue("@v", result.Version);
                v.Parameters.AddWithValue("@n", result.Lines.Count);
                await v.ExecuteNonQueryAsync(ct);
            }
            await using (var log = new SqlCommand(@"
                INSERT INTO dbo.RoutesPublishLog (Version, LineCount, AddedCount, RemovedCount, EditedCount, ReportMd, PublishedBy)
                VALUES (@v, @n, @a, @r, @e, @md, @by);", conn, tx))
            {
                log.Parameters.AddWithValue("@v", result.Version);
                log.Parameters.AddWithValue("@n", result.Lines.Count);
                log.Parameters.AddWithValue("@a", result.Added.Count);
                log.Parameters.AddWithValue("@r", result.Removed.Count);
                log.Parameters.AddWithValue("@e", result.Edited.Count);
                log.Parameters.AddWithValue("@md", result.ReportMarkdown);
                log.Parameters.AddWithValue("@by", (object?)publishedBy ?? DBNull.Value);
                await log.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
            return true;
        }
        catch
        {
            await tx.RollbackAsync(ct);      // the database stays exactly as it was
            throw;
        }
    }

    // ------------------------------------------------------------------ for the passenger app
    public async Task<(string Version, int Count, DateTime PublishedAt)?> GetVersionAsync(CancellationToken ct = default)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand("SELECT Version, LineCount, PublishedAt FROM dbo.RoutesVersion WHERE Id = 1", conn);
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        if (!await rd.ReadAsync(ct)) return null;
        return (rd.GetString(0), rd.GetInt32(1), rd.GetDateTime(2));
    }

    /// <summary>All active lines in one language ("ar" or "en").</summary>
    public async Task<List<RouteDto>> GetRoutesAsync(string lang, CancellationToken ct = default)
    {
        var sx = lang == "en" ? "En" : "Ar";       // only these two values reach the SQL text
        var sql = $@"
            SELECT l.LineId, l.LineNumber, l.OldNumber, l.VehicleType{sx}, l.City{sx}, l.StopsStatus, l.From{sx}, l.To{sx}, s.Name{sx}
            FROM dbo.RouteLines l
            LEFT JOIN dbo.RouteLineStops s ON s.LineId = l.LineId
            WHERE l.IsActive = 1
            ORDER BY l.LineId, s.StopOrder";

        var result = new List<RouteDto>();
        RouteDto? current = null;
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            var id = rd.GetString(0);
            if (current == null || current.Id != id)
            {
                current = new RouteDto(id, rd.GetString(1), rd.IsDBNull(2) ? null : rd.GetString(2), rd.GetString(3), rd.GetString(4),
                                       rd.GetString(5), rd.GetString(6), rd.GetString(7), new List<string>());
                result.Add(current);
            }
            if (!rd.IsDBNull(8)) current.Stops.Add(rd.GetString(8));
        }
        return result;
    }

    static async Task Exec(SqlConnection conn, SqlTransaction tx, string sql, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(sql, conn, tx);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
// Example ASP.NET Core controllers. Copy into the backend project and adjust namespaces / authorization.
//
// Program.cs registration:
//     builder.Services.AddSingleton(Translations.LoadEmbedded());
//     builder.Services.AddSingleton(new SqlRoutesStore(builder.Configuration.GetConnectionString("Default")!));
//
// Flow:
//   1. Admin dashboard uploads the Excel file to POST api/admin/routes/preview  -> report only, nothing changes.
//   2. Admin reads "added / removed / edited / errors", then presses Publish -> POST api/admin/routes/publish.
//   3. The database is updated in one transaction; the passenger app and the search read the new data immediately.
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RoutesPipeline;

[ApiController]
public class AdminRoutesController : ControllerBase
{
    readonly SqlRoutesStore _store;
    readonly Translations _translations;

    public AdminRoutesController(SqlRoutesStore store, Translations translations)
    {
        _store = store;
        _translations = translations;
    }

    /// <summary>Checks the Excel file and shows what would change. Does not touch the database.</summary>
    [HttpPost("api/admin/routes/preview")]
    [Authorize(Roles = "admin")]
    [RequestSizeLimit(10_000_000)]
    public async Task<IActionResult> Preview(IFormFile file, CancellationToken ct)
    {
        var result = await RunAsync(file, ct);
        return Ok(result.ToSummary());
    }

    /// <summary>Publishes the Excel file. Blocking errors stop it (HTTP 422) and the database stays unchanged.</summary>
    [HttpPost("api/admin/routes/publish")]
    [Authorize(Roles = "admin")]
    [RequestSizeLimit(10_000_000)]
    public async Task<IActionResult> Publish(IFormFile file, CancellationToken ct)
    {
        var result = await RunAsync(file, ct);
        if (!result.IsPublishable) return UnprocessableEntity(result.ToSummary());

        await _store.PublishAsync(result, User.Identity?.Name, ct);
        return Ok(result.ToSummary());
    }

    async Task<PipelineResult> RunAsync(IFormFile file, CancellationToken ct)
    {
        var previous = await _store.LoadSnapshotsAsync(ct);
        await using var stream = file.OpenReadStream();
        return RoutesPipelineRunner.Run(stream, file.FileName, previous, _translations);
    }
}

[ApiController]
public class RoutesController : ControllerBase
{
    readonly SqlRoutesStore _store;
    public RoutesController(SqlRoutesStore store) => _store = store;

    /// <summary>Tiny call: the app asks "did the routes change?" and only downloads them when the version is new.</summary>
    [HttpGet("api/routes/version")]
    public async Task<IActionResult> Version(CancellationToken ct)
    {
        var v = await _store.GetVersionAsync(ct);
        return v == null ? NotFound() : Ok(new { version = v.Value.Version, count = v.Value.Count, publishedAt = v.Value.PublishedAt });
    }

    /// <summary>All active lines in Arabic or English. Supports ETag so unchanged data returns 304.</summary>
    [HttpGet("api/routes")]
    public async Task<IActionResult> Get([FromQuery] string lang = "ar", CancellationToken ct = default)
    {
        lang = lang == "en" ? "en" : "ar";
        var v = await _store.GetVersionAsync(ct);
        var etag = v == null ? null : $"\"{v.Value.Version}-{lang}\"";
        if (etag != null && Request.Headers.IfNoneMatch == etag) return StatusCode(StatusCodes.Status304NotModified);
        if (etag != null) Response.Headers.ETag = etag;

        return Ok(new { language = lang, version = v?.Version, lines = await _store.GetRoutesAsync(lang, ct) });
    }
}

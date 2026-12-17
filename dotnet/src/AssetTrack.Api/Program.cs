using System.Security.Cryptography;
using AssetTrack.Api.Data;
using AssetTrack.Api.Endpoints;
using AssetTrack.Api.Security;
using Microsoft.EntityFrameworkCore;

// AIS AssetTrack server - .NET 10 edition. Developed by RYZ Systems
var builder = WebApplication.CreateBuilder(args);
var cfg = builder.Configuration;

// Database: "SqlServer" (production: SQL Server 2008 R2 AISCHNAWIP2) or "Sqlite" (test / portable)
var conn = cfg.GetConnectionString("AssetTrack") ?? "Data Source=pallet.db";
var provider = cfg["Database:Provider"] ?? (conn.Contains("Data Source=") && conn.EndsWith(".db") ? "Sqlite" : "SqlServer");
builder.Services.AddDbContext<AppDb>(o =>
{
    if (provider == "Sqlite") o.UseSqlite(conn);
    // compatibility level 100 = SQL Server 2008 / 2008 R2: EF Core never uses OPENJSON / newer T-SQL
    else o.UseSqlServer(conn, s => s.UseCompatibilityLevel(100).EnableRetryOnFailure(3));
});

var opt = cfg.GetSection("AssetTrack").Get<ServerOptions>() ?? new ServerOptions();
opt.JwtSecret = Program.LoadSecret(opt.JwtSecret, cfg["AssetTrack:SecretFile"] ?? "secret.key");
builder.Services.AddSingleton(opt);
builder.Services.AddScoped<AuthService>();
builder.Services.AddScoped<AssetTrack.Api.Gcs.GcsApply>();
builder.Services.AddScoped<AssetTrack.Api.Gcs.PdiMatch>();
builder.Services.AddScoped<AssetTrack.Api.Gcs.Loading>();
builder.Services.AddScoped<AssetTrack.Api.Gcs.GateOut>();
builder.Services.AddScoped<AssetTrack.Api.Documents.GatePassPdf>();
builder.Services.AddScoped<AssetTrack.Api.Documents.ChallanPdf>();
builder.Services.AddSingleton<AssetTrack.Api.Documents.PlantPrinter>();
builder.Services.AddScoped<AssetTrack.Api.Integration.Ebs>();
builder.Services.AddScoped<AssetTrack.Api.Returns.Slips>();
builder.Services.AddScoped<AssetTrack.Api.Sync.EventSync>();
builder.Services.AddScoped<AssetTrack.Api.Pallets.Zones>();
builder.Services.AddScoped<AssetTrack.Api.Pallets.Dock>();
builder.Services.AddScoped<AssetTrack.Api.Pallets.Pdi>();
builder.Services.AddScoped<AssetTrack.Api.Parts.Wms>();
builder.Services.AddScoped<AssetTrack.Api.Parts.PickLists>();
builder.Services.AddScoped<AssetTrack.Api.Reports.ReportService>();
builder.Services.AddScoped<AssetTrack.Api.Reports.Reminders>();
builder.Services.AddScoped<AssetTrack.Api.Parts.MasterIo>();
builder.Services.AddScoped<AssetTrack.Api.Returns.DocRead>();
builder.Services.AddHostedService<AssetTrack.Api.Integration.RetryJob>();
builder.Services.AddHttpClient("ebs");
builder.Services.AddScoped<AssetTrack.Api.Documents.PdiSheetPdf>();
builder.Services.AddScoped<AssetTrack.Api.Gcs.GcsInbox>();
builder.Services.AddScoped<AssetTrack.Api.Gcs.IGcsSource, AssetTrack.Api.Gcs.FtpSource>();
builder.Services.AddHostedService<AssetTrack.Api.Gcs.GcsScheduler>();
builder.Services.AddHttpClient("bench", c => c.Timeout = TimeSpan.FromSeconds(20));
builder.Services.AddScoped<AssetTrack.Api.Bench.BenchPull>();
builder.Services.AddHostedService<AssetTrack.Api.Bench.BenchScheduler>();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNamingPolicy = null);   // field names exactly as written

var app = builder.Build();

app.UseStaticFiles();                // /static (current web console assets), /brand (logos)
app.UseMiddleware<AssetTrack.Api.Activity.ActivityMiddleware>();          // activity log (outside the error handler: sees every status)

// every error goes out as {"detail": "..."} with its status - as FastAPI does, so the HHT shows the same messages
app.Use(async (ctx, next) =>
{
    try { await next(); }
    catch (ApiError e) { ctx.Response.StatusCode = e.Status; await ctx.Response.WriteAsJsonAsync(new { detail = e.Message }); }
    catch (BadHttpRequestException e) { ctx.Response.StatusCode = 422; await ctx.Response.WriteAsJsonAsync(new { detail = e.Message }); }
});

using (var scope = app.Services.CreateScope())
{
    await Seed.Run(scope.ServiceProvider.GetRequiredService<AppDb>(), opt);
    if (cfg["AssetTrack:DemoData"] == "1") await AssetTrack.Api.Data.DemoData.Run(scope.ServiceProvider.GetRequiredService<AppDb>());   // CI screenshots only
}

AuthEndpoints.Map(app);
CoreEndpoints.Map(app);
MasterEndpoints.Map(app);
PalletEndpoints.Map(app);
GcsEndpoints.Map(app);
BenchEndpoints.Map(app);
PdiEndpoints.Map(app);
LoadingEndpoints.Map(app);
TagEndpoints.Map(app);
CardPalletEndpoints.Map(app);
ReturnEndpoints.Map(app);
SyncEndpoints.Map(app);
PartPdiEndpoints.Map(app);
PartsEndpoints.Map(app);
ReportEndpoints.Map(app);
ReminderEndpoints.Map(app);
MasterIoEndpoints.Map(app);
ExternalEndpoints.Map(app);
ActivityEndpoints.Map(app);
HhtEndpoints.Map(app);
// web console: the new React console (Phase 4) at / and /app/; the classic console stays at /classic during the trial.
// Setting AssetTrack:Console = classic puts the classic console back at /.
string WebRoot(IWebHostEnvironment env) => env.WebRootPath ?? Path.Combine(AppContext.BaseDirectory, "wwwroot");
IResult Classic(IWebHostEnvironment env)
{
    var f = Path.Combine(WebRoot(env), "static", "index.html");
    var html = File.Exists(f) ? File.ReadAllText(f).Replace("%%APP_VERSION%%", Program.Version) : "<h1>AIS AssetTrack</h1><p>Web console files missing.</p>";
    return Results.Content(html, "text/html; charset=utf-8");
}
IResult NewConsole(IWebHostEnvironment env)
{
    var f = Path.Combine(WebRoot(env), "app", "index.html");
    return File.Exists(f) ? Results.Content(File.ReadAllText(f), "text/html; charset=utf-8") : Classic(env);   // bundle missing: fall back to the classic console
}
var noCache = (Func<EndpointFilterInvocationContext, EndpointFilterDelegate, ValueTask<object?>>)(async (ic, next) =>
    { var h = ic.HttpContext.Response.Headers; h.CacheControl = "no-cache, no-store, must-revalidate"; h.Pragma = "no-cache"; h.Expires = "0"; return await next(ic); });
app.MapGet("/", (IWebHostEnvironment env) => string.Equals(cfg["AssetTrack:Console"], "classic", StringComparison.OrdinalIgnoreCase) ? Classic(env) : NewConsole(env)).AddEndpointFilter(noCache);
app.MapGet("/classic", (IWebHostEnvironment env) => Classic(env)).AddEndpointFilter(noCache);
app.MapGet("/app", (HttpContext ctx, IWebHostEnvironment env) =>
    (ctx.Request.Path.Value ?? "").EndsWith('/') ? NewConsole(env) : Results.Redirect("/app/")).AddEndpointFilter(noCache);   // "/app" and "/app/" are one route
WebActionEndpoints.Map(app);
app.Run();

public partial class Program
{
    public const string Version = "2.0.0-alpha.41";
    public const string Developer = "Developed by RYZ Systems";

    /// <summary>Same order as the Python server: setting -> secret.key next to the database (shared with Python) -> made once.</summary>
    public static string LoadSecret(string? configured, string file)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (configured.Length < 32) throw new InvalidOperationException("AssetTrack:JwtSecret must be 32+ random characters");
            return configured;
        }
        if (File.Exists(file)) return File.ReadAllText(file).Trim();
        var v = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        File.WriteAllText(file, v);
        return v;
    }
}

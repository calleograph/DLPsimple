using System.Net;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
// Operator logs should not receive timeline query values such as account names or search terms.
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
var dataDirectory = Path.GetFullPath(Store.Setting("DLP_DATA_DIR") is { Length: > 0 } path
    ? path : "/var/lib/dlpsimple");
Directory.CreateDirectory(dataDirectory);
var secret = new Secrets(Store.Setting("DLP_KEY"));
var database = new NpgsqlConnectionStringBuilder(builder.Configuration.GetConnectionString("Database"))
{
    ApplicationName = "DLPsimple",
    MaxPoolSize = 32,
    CommandTimeout = 12
};
if (Store.Setting("DLP_DB_PASSWORD") is { Length: > 0 } dbPassword)
    database.Password = dbPassword;
if (string.IsNullOrEmpty(database.Host) || string.IsNullOrEmpty(database.Database))
    throw new InvalidOperationException("Set ConnectionStrings__Database.");

builder.Services.AddSingleton(secret);
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(database.ConnectionString));
builder.Services.AddSingleton<Store>();
builder.Services.AddSingleton<StorageLimits>();
builder.Services.AddSingleton<ReleaseCatalog>();
builder.Services.AddSingleton(new PasswordHasher<string>(Microsoft.Extensions.Options.Options.Create(
    new PasswordHasherOptions { IterationCount = 210_000 })));
builder.Services.AddDataProtection()
    .SetApplicationName("DLPsimple")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataDirectory, "cookie-keys")));
builder.Services.AddHostedService<Retention>();
builder.Services.AddHostedService<ScheduledReports>();
builder.Services.AddHostedService<AlertMonitor>();
builder.Services.AddHostedService<WebhookWorker>();
builder.Services.AddHostedService<BackupScheduler>();
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(options =>
{
    options.MemoryBufferThreshold = 8 * 1024 * 1024;
    options.MultipartBodyLengthLimit = 8 * 1024 * 1024;
    options.ValueLengthLimit = 512;
    options.ValueCountLimit = 8;
});
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 16 * 1024 * 1024);
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedFor;
    options.ForwardLimit = 1;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
    options.KnownProxies.Add(IPAddress.Loopback);
    options.KnownProxies.Add(IPAddress.IPv6Loopback);
});
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
{
    options.Cookie.Name = "__Host-DLPsimple";
    options.Cookie.Path = "/";
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
    options.SlidingExpiration = false;
    options.Events = new CookieAuthenticationEvents
    {
        OnRedirectToLogin = ctx => Problem(ctx.Response, "Войдите в систему.", 401),
        OnRedirectToAccessDenied = ctx => Problem(ctx.Response, "Доступ запрещён.", 403),
        OnValidatePrincipal = Accounts.ValidatePrincipal
    };
});
builder.Services.AddAuthorizationBuilder()
    .AddPolicy("manage", policy => policy.RequireRole("admin", "owner"))
    .AddPolicy("investigate", policy => policy.RequireRole("analyst", "owner"))
    .AddPolicy("owner", policy => policy.RequireRole("owner"));
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("auth", context =>
        RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ =>
            new FixedWindowRateLimiterOptions { PermitLimit = 8, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    options.AddPolicy("enroll", context =>
        RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ =>
            new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    options.AddPolicy("public-api", context =>
        RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ =>
            new FixedWindowRateLimiterOptions { PermitLimit = 300, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    options.AddPolicy("capture", context =>
        // Continuous capture must not share one NAT quota across registered workstations.
        RateLimitPartition.GetFixedWindowLimiter((context.Request.Headers.Authorization.ToString() is { Length: > 0 } credential
            ? credential : context.Connection.RemoteIpAddress?.ToString()) ?? "unknown", _ =>
            new FixedWindowRateLimiterOptions { PermitLimit = 300, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});

var app = builder.Build();
app.UseForwardedHeaders();
app.Use(async (context, next) =>
{
    var request = context.Request;
    var response = context.Response;
    response.Headers["X-Content-Type-Options"] = "nosniff";
    response.Headers["X-Frame-Options"] = "DENY";
    response.Headers["Referrer-Policy"] = "no-referrer";
    response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    response.Headers["Content-Security-Policy"] =
        "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' blob: data:; connect-src 'self'; " +
        "font-src 'self'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";
    if (request.Path.StartsWithSegments("/api"))
        response.Headers.CacheControl = "no-store";
    if (!request.IsHttps && request.Path != "/healthz" &&
        !(app.Environment.IsDevelopment() && Store.Setting("DLP_ALLOW_HTTP") == "1"))
    {
        await Problem(response, "Подключитесь к серверу по HTTPS.", 400);
        return;
    }
    if (request.IsHttps)
        response.Headers.StrictTransportSecurity = "max-age=31536000";

    var mutation = request.Method is not ("GET" or "HEAD" or "OPTIONS");
    if (mutation && request.Path.StartsWithSegments("/api") &&
        !request.Path.StartsWithSegments("/api/v1/device") &&
        request.Path != "/api/v1/enroll" && request.Headers["X-DLP-Request"] != "1")
    {
        await Problem(response, "Требуется заголовок X-DLP-Request.", 403);
        return;
    }
    try
    {
        await next();
    }
    catch (RequestError error) when (!response.HasStarted)
    {
        await Problem(response, error.Message, error.Status);
    }
    catch (BadHttpRequestException error) when (!response.HasStarted)
    {
        await Problem(response, "Некорректный запрос или превышен допустимый размер.", error.StatusCode);
    }
    catch (Exception error) when (!response.HasStarted)
    {
        if (error is OperationCanceledException && context.RequestAborted.IsCancellationRequested)
            return;
        app.Logger.LogError("Ошибка запроса {RequestId} ({ErrorType}).", context.TraceIdentifier, error.GetType().Name);
        await Problem(response, "Внутренняя ошибка. Для диагностики используйте идентификатор запроса.", 500);
    }
});
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = context =>
    {
        // Browser modules import each other without hashed file names; revalidate them after an upgrade.
        if (context.File.Name.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ||
            context.File.Name.EndsWith(".css", StringComparison.OrdinalIgnoreCase) ||
            context.File.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            context.Context.Response.Headers.CacheControl = "no-cache";
    }
});
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

await app.Services.GetRequiredService<Store>().Migrate();

app.MapGet("/healthz", async (Store store, CancellationToken ct) =>
{
    await using var db = await store.Open(ct);
    return await Store.Scalar<int>(db, "SELECT 1") == 1
        ? Results.Json(new { status = "ok" })
        : Results.StatusCode(503);
});
app.MapGet("/readonly/", () => Results.Content("""
<!doctype html>
<html lang="ru"><head><meta charset="utf-8"><title>DLPsimple — только чтение</title>
<meta name="viewport" content="width=device-width, initial-scale=1">
<link rel="stylesheet" href="/readonly.css"></head>
<body><h1>DLPsimple — режим только для чтения</h1>
<p>Сводка без редактирования. Для входа и управления откройте <a href="/">основную консоль</a>.</p>
<section id="status"><pre id="out">Загрузка…</pre></section>
<script src="/readonly.js" defer></script></body></html>
""", "text/html; charset=utf-8"));

var api = app.MapGroup("/api/v1");
Accounts.Map(api);
Devices.Map(api);
WindowsRollouts.Map(api);
SoftwareInventory.Map(api);
Investigations.Map(api);
FileStores.Map(api);
Shares.Map(api);
Administration.Map(api);
DatabaseAdmin.Map(api);
ManagementSummary.Map(api);
ContentRules.Map(api);
Notifications.Map(api);
RetentionRules.Map(api);
SavedReports.Map(api);
ApiKeys.Map(api);
Webhooks.Map(api);
ShadowCopies.Map(api);
ExternalMedia.Map(api);
Operations.Map(api);
Integrations.Map(api);
IntegrationFlows.Map(api);
VisualMaterials.Map(api);
Workstations.Map(api);
Configuration.Map(api);
Catalog.Map(api);
EventShards.Map(api);
Skud.Map(api);
api.MapGet("/server-releases", (ReleaseCatalog releases, HttpContext http, Store store) => releases.List(http, store)).RequireAuthorization("manage");
app.MapFallback("/api/{**path}", () => Results.Problem("Нет такого метода API.", statusCode: 404));
app.Run();

static Task Problem(HttpResponse response, string detail, int status)
    => Results.Problem(detail, statusCode: status,
        extensions: new Dictionary<string, object?> { ["requestId"] = response.HttpContext.TraceIdentifier })
        .ExecuteAsync(response.HttpContext);

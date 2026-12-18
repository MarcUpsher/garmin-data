using Garmin.Api;
using Garmin.Api.Endpoints;
using Garmin.Data;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(builder.Configuration["urls"] ?? "http://127.0.0.1:5080");
var defaultDataDirectory = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "garmin-data");
var databasePath = Path.GetFullPath(Environment.GetEnvironmentVariable("GARMIN_DB_PATH")
    ?? Path.Combine(defaultDataDirectory, "activities.db"));
Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);

builder.Services.AddDbContext<GarminDbContext>(options =>
    options.UseSqlite($"Data Source={databasePath}"));
builder.Services.AddHttpClient<GarminConnectSteps>()
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<GarminBluetooth>();
builder.Services.AddSingleton(sp => ActivatorUtilities.CreateInstance<HistoricalPerformanceService>(sp, databasePath));
builder.Services.AddSingleton(sp => ActivatorUtilities.CreateInstance<RunningEfficiencyWorker>(sp, databasePath));
builder.Services.AddHostedService(sp => sp.GetRequiredService<RunningEfficiencyWorker>());
builder.Services.AddCors(options => options.AddPolicy("local-angular", policy => policy
    .WithOrigins("http://localhost:4200", "http://127.0.0.1:4200")
    .AllowAnyHeader()
    .AllowAnyMethod()));

using var syncLock = new SemaphoreSlim(1, 1);
builder.Services.AddSingleton(syncLock);
builder.Services.AddSingleton(sp => ActivatorUtilities.CreateInstance<UsbSyncWorker>(sp, databasePath));
builder.Services.AddHostedService(sp => sp.GetRequiredService<UsbSyncWorker>());

var app = builder.Build();
app.UseCors("local-angular");
// Published containers include Angular's production build in wwwroot. The
// separate Angular development server remains usable when those files are absent.
var webRoot = app.Environment.WebRootPath ?? Path.Combine(app.Environment.ContentRootPath, "wwwroot");
if (File.Exists(Path.Combine(webRoot, "index.html")))
{
    var staticOptions = new StaticFileOptions
    {
        OnPrepareResponse = context =>
        {
            if (context.File.Name == "index.html")
                context.Context.Response.Headers.CacheControl = "no-cache";
        }
    };
    app.UseDefaultFiles();
    app.UseStaticFiles(staticOptions);
    app.MapFallbackToFile("index.html", staticOptions);
}
// Unknown API routes must return 404 instead of the Angular entry page.
app.Map("/api/{**path}", () => Results.NotFound());

await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<GarminDbContext>();
    await db.Database.MigrateAsync();
}

app.MapActivitiesEndpoints();
app.MapTrendsEndpoints(syncLock);
app.MapWellnessEndpoints(syncLock);
app.MapSyncEndpoints(syncLock);
app.MapGet("/api/health", () => Results.Ok(new { status = "ok" }));

app.Run();

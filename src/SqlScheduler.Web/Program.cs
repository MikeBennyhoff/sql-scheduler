using SqlScheduler.Core.Data;
using SqlScheduler.Core.Execution;
using SqlScheduler.Core.Security;
using SqlScheduler.Web;

var builder = WebApplication.CreateBuilder(args);

// Runs as a Windows Service in production (installed alongside SqlScheduler.Service under
// the same dedicated service account); falls back to a console app when run directly (dev/debug).
builder.Host.UseWindowsService(options => options.ServiceName = "SqlScheduler.Web");

builder.Services.AddRazorPages();
builder.AddWebSecurity();   // Windows sign-in on everything: whoever can use this app can run code as the service account

var connectionString = builder.Configuration.GetConnectionString("SchedulerDb")
    ?? throw new InvalidOperationException("Missing ConnectionStrings:SchedulerDb in configuration.");

builder.Services.AddSingleton(new SchedulerDbOptions { ConnectionString = connectionString });
builder.Services.AddSingleton<ICredentialProtector, DpapiCredentialProtector>();
var resultsOptions = ResultsDbOptions.FromSchedulerConnection(connectionString, builder.Configuration.GetConnectionString("ResultsDb"));
resultsOptions.CsvAllowedFolders = builder.Configuration.GetSection("Csv:AllowedFolders").Get<string[]>() ?? [];
builder.Services.AddSingleton(resultsOptions);
builder.Services.AddSingleton<IResultSettingsRepository, SqlResultSettingsRepository>();
builder.Services.AddSingleton<IJobOptionsRepository, SqlJobOptionsRepository>();
builder.Services.AddScoped<IJobRepository, SqlJobRepository>();
builder.Services.AddScoped<ISqlConnectionRepository, SqlConnectionRepository>();
builder.Services.AddSingleton<HeartbeatWriter>();

var app = builder.Build();
await SqlConnectionRepository.EnsureSchemaAsync(app.Services.GetRequiredService<SchedulerDbOptions>());
await app.Services.GetRequiredService<IResultSettingsRepository>().EnsureSchemaAsync();   // idempotent
await app.Services.GetRequiredService<IJobOptionsRepository>().EnsureSchemaAsync();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

// No HTTPS redirect by default — this is an internal admin tool with no cert configured
// out of the box (appsettings:Urls binds http:// only). Add a cert + re-enable if needed.
app.UseRouting();
app.UseWebSecurity();

app.MapStaticAssets();
app.MapRazorPages()
   .WithStaticAssets();

await app.RunLocalOnlyAsync();

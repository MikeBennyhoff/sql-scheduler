using SqlScheduler.Core.Data;
using SqlScheduler.Core.Execution;
using SqlScheduler.Core.Scheduling;
using SqlScheduler.Core.Security;
using SqlScheduler.Service;

var builder = Host.CreateApplicationBuilder(args);

// Runs as a Windows Service in production (installed via sc.exe / New-Service under the
// dedicated service account); falls back to a console app when run directly (dev/debug).
builder.Services.AddWindowsService(options => options.ServiceName = "SqlScheduler");

var connectionString = builder.Configuration.GetConnectionString("SchedulerDb")
    ?? throw new InvalidOperationException("Missing ConnectionStrings:SchedulerDb in configuration.");

builder.Services.AddSingleton(new SchedulerDbOptions { ConnectionString = connectionString });
builder.Services.AddSingleton<ICredentialProtector, DpapiCredentialProtector>();
builder.Services.AddSingleton<IJobRepository, SqlJobRepository>();
builder.Services.AddSingleton<ISqlConnectionRepository, SqlConnectionRepository>();
builder.Services.AddSingleton<HeartbeatWriter>();

var resultsOptions = ResultsDbOptions.FromSchedulerConnection(connectionString, builder.Configuration.GetConnectionString("ResultsDb"));
resultsOptions.CsvAllowedFolders = builder.Configuration.GetSection("Csv:AllowedFolders").Get<string[]>() ?? [];
builder.Services.AddSingleton(resultsOptions);
var maintenanceOptions = new MaintenanceOptions();
builder.Configuration.GetSection("Maintenance").Bind(maintenanceOptions);
builder.Services.AddSingleton(maintenanceOptions);
builder.Services.AddSingleton<Maintenance>();
builder.Services.AddSingleton<IResultSettingsRepository, SqlResultSettingsRepository>();
builder.Services.AddSingleton<IJobOptionsRepository, SqlJobOptionsRepository>();

// Failure alerts go to your own SMTP server; off until the Smtp section of appsettings is filled in.
var smtpOptions = new SmtpOptions();
builder.Configuration.GetSection("Smtp").Bind(smtpOptions);
var smtpProblem = SqlScheduler.Core.Security.MailRules.Problem(smtpOptions.Enabled, smtpOptions.EnableSsl, smtpOptions.UserName);
if (smtpProblem is not null) smtpOptions.Enabled = false;
builder.Services.AddSingleton(smtpOptions);
builder.Services.AddSingleton<IAlertMailSender, SmtpAlertMailSender>();
builder.Services.AddSingleton<IJobFailureNotifier, MailJobFailureNotifier>();

builder.Services.AddSingleton<IJobExecutor>(_ => new ProcessJobExecutor());
builder.Services.AddSingleton<IJobExecutor, TsqlJobExecutor>();
builder.Services.AddSingleton(sp => new JobDispatcher(sp.GetRequiredService<IJobRepository>(), sp.GetServices<IJobExecutor>(),
    sp.GetRequiredService<ILogger<JobDispatcher>>(), sp.GetService<IJobFailureNotifier>(),
    builder.Configuration.GetValue("Scheduler:MaxConcurrentJobs", 8)));

builder.Services.AddHostedService<SchedulerWorker>();

var host = builder.Build();
if (smtpProblem is not null) host.Services.GetRequiredService<ILogger<SchedulerWorker>>().LogError("{Problem}", smtpProblem);
await SqlConnectionRepository.EnsureSchemaAsync(host.Services.GetRequiredService<SchedulerDbOptions>());
await host.Services.GetRequiredService<IResultSettingsRepository>().EnsureSchemaAsync();
await host.Services.GetRequiredService<IJobOptionsRepository>().EnsureSchemaAsync();   // idempotent: an upgraded install gets dbo.JobResultSettings with no separate migration
host.Run();

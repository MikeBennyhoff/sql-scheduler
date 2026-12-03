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

builder.Services.AddSingleton(ResultsDbOptions.FromSchedulerConnection(connectionString, builder.Configuration.GetConnectionString("ResultsDb")));
builder.Services.AddSingleton<IResultSettingsRepository, SqlResultSettingsRepository>();
builder.Services.AddSingleton<IJobOptionsRepository, SqlJobOptionsRepository>();

// Failure alerts go to your own SMTP server; off until the Smtp section of appsettings is filled in.
var smtpOptions = new SmtpOptions();
builder.Configuration.GetSection("Smtp").Bind(smtpOptions);
builder.Services.AddSingleton(smtpOptions);
builder.Services.AddSingleton<IAlertMailSender, SmtpAlertMailSender>();
builder.Services.AddSingleton<IJobFailureNotifier, MailJobFailureNotifier>();

builder.Services.AddSingleton<IJobExecutor, ProcessJobExecutor>();
builder.Services.AddSingleton<IJobExecutor, TsqlJobExecutor>();
builder.Services.AddSingleton<JobDispatcher>();

builder.Services.AddHostedService<SchedulerWorker>();

var host = builder.Build();
await host.Services.GetRequiredService<IResultSettingsRepository>().EnsureSchemaAsync();
await host.Services.GetRequiredService<IJobOptionsRepository>().EnsureSchemaAsync();   // idempotent: an upgraded install gets dbo.JobResultSettings with no separate migration
host.Run();

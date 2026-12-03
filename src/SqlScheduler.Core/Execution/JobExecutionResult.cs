using SqlScheduler.Core.Models;

namespace SqlScheduler.Core.Execution;

public sealed record JobExecutionResult(JobStatus Status, int? ExitCode, string? Output, string? ErrorMessage);

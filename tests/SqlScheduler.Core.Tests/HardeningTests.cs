using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using SqlScheduler.Core.Execution;
using SqlScheduler.Core.Models;
using SqlScheduler.Core.Security;
using Xunit;

namespace SqlScheduler.Core.Tests;

[SupportedOSPlatform("windows")]
public class HardeningTests
{
    [Theory]
    [InlineData("=1+1", true, "'=1+1")]
    [InlineData("@x", true, "'@x")]
    [InlineData("-cmd", true, "'-cmd")]
    [InlineData("-12.5", false, "-12.5")]
    [InlineData("plain", true, "plain")]
    [InlineData("=a,b", true, "\"'=a,b\"")]
    public void Csv_text_cannot_become_a_formula(string value, bool isText, string expected)
        => Assert.Equal(expected, CsvRules.Cell(value, isText));

    [Fact]
    public void Csv_folders_are_local_and_outside_system_folders()
    {
        Assert.NotNull(CsvRules.FolderProblem(@"\\server\share\out"));
        Assert.NotNull(CsvRules.FolderProblem(@"relative\out"));
        Assert.NotNull(CsvRules.FolderProblem(Environment.GetFolderPath(Environment.SpecialFolder.Windows) + @"\out"));
        Assert.NotNull(CsvRules.FolderProblem(@"C:\SqlScheduler\Web", installFolder: @"C:\SqlScheduler"));
        Assert.Null(CsvRules.FolderProblem(@"C:\Results"));
        Assert.Null(CsvRules.FolderProblem(@"C:\Results\daily", [@"C:\Results"]));
        Assert.NotNull(CsvRules.FolderProblem(@"C:\ResultsOther", [@"C:\Results"]));
    }

    [Fact]
    public void A_script_others_can_change_is_refused()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "sqlsched-trust-" + Guid.NewGuid().ToString("N")));
        try
        {
            var script = Path.Combine(dir.FullName, "job.ps1");
            File.WriteAllText(script, "'x'");
            Assert.Null(FileTrust.Problem(script));

            var info = new FileInfo(script);
            var security = info.GetAccessControl();
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-5-11"), FileSystemRights.Modify, AccessControlType.Allow));
            info.SetAccessControl(security);

            Assert.NotNull(FileTrust.Problem(script));
            Assert.NotNull(ProcessJobExecutor.TrustProblem(new ScheduledJob
            {
                Name = "t", ScheduleType = ScheduleType.Interval, ScheduleExpr = "60", JobType = JobType.PowerShell, Command = script
            }));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task A_very_long_line_is_capped()
    {
        var job = new ScheduledJob
        {
            Name = "long", ScheduleType = ScheduleType.Interval, ScheduleExpr = "60", JobType = JobType.Cmd, TimeoutSeconds = 30,
            Command = "for /L %i in (1,1,3000) do @<nul set /p=0123456789012345"
        };
        var result = await new ProcessJobExecutor().ExecuteAsync(job);
        Assert.True(result.Output!.Length < OutputCapture.MaxChars + 100);
        Assert.Contains("truncated", result.Output);
    }

    [Fact]
    public void Interpreters_are_started_by_full_path()
    {
        Assert.True(Path.IsPathFullyQualified(ProcessJobExecutor.PowerShellExe()));
        Assert.True(File.Exists(ProcessJobExecutor.CmdExe()));
    }

    [Fact]
    public async Task A_script_that_mentions_PARSEONLY_is_never_sent_to_the_server()
    {
        var issues = await TsqlSyntaxCheck.CheckAsync("Server=nowhere.invalid;Integrated Security=true", "set parseonly off; select 1", default);
        Assert.Single(issues!);
    }
}

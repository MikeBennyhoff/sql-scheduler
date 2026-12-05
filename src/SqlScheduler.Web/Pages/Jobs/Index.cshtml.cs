using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SqlScheduler.Core.Data;
using SqlScheduler.Core.Models;

namespace SqlScheduler.Web.Pages.Jobs;

public class IndexModel : PageModel
{
    private readonly IJobRepository _jobs;

    private readonly RunAsAccountRepository _accounts;
    private HashSet<int> _accountIds = [];

    public IndexModel(IJobRepository jobs, RunAsAccountRepository accounts)
    {
        _jobs = jobs;
        _accounts = accounts;
    }

    /// <summary>The job is set to run as a saved Windows account that is gone (-1 after a Replace), so it cannot run.</summary>
    public bool AccountMissing(ScheduledJob job) => job.RunAsAccountId is int id && !_accountIds.Contains(id);

    public IReadOnlyList<ScheduledJob> Jobs { get; private set; } = Array.Empty<ScheduledJob>();

    public async Task OnGetAsync()
    {
        Jobs = await _jobs.ListAllAsync();
        _accountIds = (await _accounts.ListAsync()).Select(a => a.AccountId).ToHashSet();
    }

    public async Task<IActionResult> OnPostRunNowAsync(int jobId)
    {
        await _jobs.RunNowAsync(jobId);
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostDeleteAsync(int jobId)
    {
        var result = await _jobs.DeleteAsync(jobId);
        TempData["FlashOk"] = result == JobDeleteResult.Deleted;
        TempData["Flash"] = result switch
        {
            JobDeleteResult.Deleted => "Job deleted, together with its run history.",
            JobDeleteResult.Running => "That job is running right now and was not deleted. Disable it, wait for the run to finish, then delete it.",
            _ => "That job no longer exists."
        };
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostToggleEnabledAsync(int jobId, bool enable)
    {
        await _jobs.SetEnabledAsync(jobId, enable);
        return RedirectToPage();
    }
}

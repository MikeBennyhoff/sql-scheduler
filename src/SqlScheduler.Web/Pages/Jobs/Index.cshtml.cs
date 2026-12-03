using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SqlScheduler.Core.Data;
using SqlScheduler.Core.Models;

namespace SqlScheduler.Web.Pages.Jobs;

public class IndexModel : PageModel
{
    private readonly IJobRepository _jobs;

    public IndexModel(IJobRepository jobs) => _jobs = jobs;

    public IReadOnlyList<ScheduledJob> Jobs { get; private set; } = Array.Empty<ScheduledJob>();

    public async Task OnGetAsync()
    {
        Jobs = await _jobs.ListAllAsync();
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

using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Data.SqlClient;
using SqlScheduler.Core.Data;
using SqlScheduler.Core.Execution;
using SqlScheduler.Core.Models;
using SqlScheduler.Core.Security;

namespace SqlScheduler.Web.Pages.Connections;

public class IndexModel : PageModel
{
    private readonly ISqlConnectionRepository _connections;
    private readonly ICredentialProtector _protector;

    private readonly RunAsAccountRepository _accounts;

    public IndexModel(ISqlConnectionRepository connections, ICredentialProtector protector, RunAsAccountRepository accounts)
    {
        _connections = connections;
        _protector = protector;
        _accounts = accounts;
    }

    public IReadOnlyDictionary<int, string> AccountLabels { get; private set; } = new Dictionary<int, string>();

    public IReadOnlyList<SqlConnectionProfile> Connections { get; private set; } = Array.Empty<SqlConnectionProfile>();

    public async Task OnGetAsync()
    {
        Connections = await _connections.ListAsync();
        AccountLabels = (await _accounts.ListAsync()).ToDictionary(a => a.AccountId, a => a.Label);
    }

    public async Task<IActionResult> OnPostDeleteAsync(int connectionId)
    {
        var result = await _connections.DeleteAsync(connectionId);
        TempData["FlashOk"] = result.Outcome == ConnectionDeleteOutcome.Deleted;
        TempData["Flash"] = result.Outcome switch
        {
            ConnectionDeleteOutcome.Deleted => "Connection deleted.",
            ConnectionDeleteOutcome.InUse => "That connection is still used by " + (result.UsedByJobs.Count == 1 ? "this job" : $"these {result.UsedByJobs.Count} jobs") + ": " + string.Join(", ", result.UsedByJobs) + ". Delete or change those jobs first.",
            _ => "That connection no longer exists."
        };
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostTestAsync(int connectionId)
    {
        var profile = await _connections.GetAsync(connectionId);
        if (profile is not null)
        {
            try
            {
                var opener = new ConnectionOpener(_protector, _accounts);
                await using var conn = opener.Create(profile);
                await opener.OpenAsync(conn, profile);
                await using var who = new SqlCommand("SELECT CONCAT(SUSER_SNAME(), N' on ', @@SERVERNAME)", conn);
                await _connections.RecordTestResultAsync(connectionId, true, $"Connected as {await who.ExecuteScalarAsync()}.", DateTime.UtcNow);
            }
            catch (Exception ex)
            {
                var message = ConnectionAdvice.Explain(profile.AuthMode, ex.Message);
                await _connections.RecordTestResultAsync(connectionId, false, message.Length > 1000 ? message[..1000] : message, DateTime.UtcNow);
            }
        }
        return RedirectToPage();
    }
}

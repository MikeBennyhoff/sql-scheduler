using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SqlScheduler.Core.Data;
using SqlScheduler.Core.Execution;
using SqlScheduler.Core.Security;

namespace SqlScheduler.Web.Pages.Settings;

public class AccountsModel(RunAsAccountRepository accounts, ISqlConnectionRepository connections, ICredentialProtector protector,
    ILogger<AccountsModel> log, IJobRepository jobs) : PageModel
{
    public sealed record Row(RunAsAccount Account, string UserName);

    public IReadOnlyList<Row> Rows { get; private set; } = [];

    [BindProperty] public string? Label { get; set; }
    [BindProperty] public string? UserName { get; set; }
    [BindProperty] public string? Password { get; set; }
    [BindProperty] public bool Replace { get; set; }

    private string Who => User.Identity?.Name ?? "unknown";

    public async Task OnGetAsync() => await LoadAsync();

    public async Task<IActionResult> OnPostSaveAsync()
    {
        var name = Label?.Trim() ?? "";
        if (name.Length is 0 or > 100) return Back(false, "Give the account a short name.");
        if (AccountNames.Split(UserName) is null) return Back(false, @"Type the user name as DOMAIN\name or name@company.com.");
        if (string.IsNullOrEmpty(Password)) return Back(false, "Type the password.");

        var existing = (await accounts.ListAsync()).FirstOrDefault(a => string.Equals(a.Label, name, StringComparison.OrdinalIgnoreCase));
        var affected = existing is null ? [] : (await connections.ListAsync()).Where(c => c.RunAsAccountId == existing.AccountId).Select(c => c.Name).ToList();
        if (existing is not null)
            affected.AddRange((await jobs.ListAllAsync()).Where(j => j.RunAsAccountId == existing.AccountId).Select(j => j.Name));
        if (!await accounts.SaveAsync(name, protector.Protect(UserName!.Trim()), protector.Protect(Password), Who, Replace))
            return Back(false, $"An account named \"{name}\" already exists. Tick \"Replace it\" to change it.");
        log.LogWarning("{Who} saved the Run as account '{Account}'.", Who, name);
        return Back(true, $"Saved \"{name}\". Test it below."
            + (affected.Count > 0 ? " Open and save these again with the new password: " + string.Join(", ", affected) + "." : ""));
    }

    public async Task<IActionResult> OnPostDeleteAsync(int accountId)
    {
        var account = await accounts.GetAsync(accountId);
        if (account is null) return Back(false, "That account no longer exists.");
        var usedBy = (await connections.ListAsync()).Where(c => c.RunAsAccountId == accountId).Select(c => c.Name).ToList();
        usedBy.AddRange((await jobs.ListAllAsync()).Where(j => j.RunAsAccountId == accountId).Select(j => j.Name));
        if (usedBy.Count > 0) return Back(false, "That account is still used by: " + string.Join(", ", usedBy) + ". Change or delete those first.");
        await accounts.DeleteAsync(accountId);
        log.LogWarning("{Who} removed the Run as account '{Account}'.", Who, account.Label);
        return Back(true, $"Removed \"{account.Label}\".");
    }

    public async Task<IActionResult> OnPostTestAsync(int accountId, string? server, bool trustCertificate, string? serverTestPassword)
    {
        if (!OperatingSystem.IsWindows()) return Back(false, "Testing needs Windows.");
        var account = await accounts.GetAsync(accountId);
        if (account is null) return Back(false, "That account no longer exists.");
        var toServer = !string.IsNullOrWhiteSpace(server);
        // INVARIANT: the account's sign-in goes to a server someone typed only when that person also knows the password.
        // Otherwise any web user could point a stored account at their own machine and capture its sign-in.
        if (toServer && string.IsNullOrEmpty(serverTestPassword))
            return Back(false, "To test against a server, type the account's password too.");
        if (server?.Length > 200) return Back(false, "That server name is too long.");

        string userName, password;
        try
        {
            userName = protector.Unprotect(account.EncryptedUserName);
            password = protector.Unprotect(account.EncryptedPassword);
        }
        catch (Exception)
        {
            return Back(false, "This account cannot be read: it was saved by another service account. Save it again.");
        }

        var stopped = $"Testing is stopped for {(int)AccountNames.FailureWindow.TotalMinutes} minutes after {AccountNames.MaxFailedInARow} refused tries, so the account is not locked.";
        if (toServer)
        {
            var guessKey = AccountNames.GuessKey(userName);
            if (!await accounts.TryReserveAttemptAsync(guessKey)) return Back(false, stopped);
            if (!AccountNames.PasswordMatches(serverTestPassword, password))
            {
                await accounts.MarkRefusedAsync(guessKey);   // the try stays counted, so this cannot be used to guess
                return Back(false, "That is not the saved password. Nothing was sent to the server.");
            }
            await accounts.ClearAttemptsAsync(guessKey);
        }
        var userKey = AccountNames.UserKey(userName);
        if (!await accounts.TryReserveAttemptAsync(userKey)) return Back(false, stopped);

        AccountTestResult result;
        {
            try
            {
                var parts = AccountNames.Split(userName)!.Value;
                result = await RunAsTester.TestAsync(parts.User, parts.Domain, password, server, trustCertificate);
            }
            catch (Exception ex)
            {
                result = new AccountTestResult(false, SignInOutcome.NotDecided, "The test could not run: " + ex.Message);
            }
            // Only a test where the person TYPED the right password starts the count again. A test with no server uses the saved
            // password, so it only gives its own try back: otherwise it would wipe the count between guesses.
            if (result.SignIn == SignInOutcome.Accepted && toServer) await accounts.ClearAttemptsAsync(userKey);
            else if (result.SignIn == SignInOutcome.Refused) await accounts.MarkRefusedAsync(userKey);
            else await accounts.ReleaseAttemptAsync(userKey);
        }
        await accounts.RecordTestAsync(accountId, result.Ok, toServer ? $"[{server!.Trim()}] {result.Message}" : result.Message, Who);
        log.LogWarning("{Who} tested the Run as account '{Account}': {Result}.", Who, account.Label, result.Ok ? "passed" : "failed");
        return Back(result.Ok, $"{account.Label}: {result.Message}");
    }

    private RedirectToPageResult Back(bool ok, string message)
    {
        TempData["FlashOk"] = ok;
        TempData["Flash"] = message;
        return RedirectToPage();
    }

    private async Task LoadAsync()
    {
        var rows = new List<Row>();
        foreach (var account in await accounts.ListAsync())
        {
            string userName;
            try { userName = protector.Unprotect(account.EncryptedUserName); }
            catch (Exception) { userName = "(cannot be read: saved by another service account, type it again)"; }
            rows.Add(new Row(account, userName));
        }
        Rows = rows;
    }
}

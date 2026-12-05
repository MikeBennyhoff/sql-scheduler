using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SqlScheduler.Core.Data;
using SqlScheduler.Core.Execution;
using SqlScheduler.Core.Models;
using SqlScheduler.Core.Security;

namespace SqlScheduler.Web.Pages.Connections;

public class EditModel : PageModel
{
    private readonly ISqlConnectionRepository _connections;
    private readonly ICredentialProtector _protector;

    private readonly RunAsAccountRepository _accounts;

    public EditModel(ISqlConnectionRepository connections, ICredentialProtector protector, RunAsAccountRepository accounts)
    {
        _connections = connections;
        _protector = protector;
        _accounts = accounts;
    }

    public IReadOnlyList<RunAsAccount> Accounts { get; private set; } = [];

    [BindProperty]
    public ConnectionInput Input { get; set; } = new();

    public bool IsNew => Input.ConnectionId == 0;

    public async Task OnGetAsync(int? connectionId)
    {
        Accounts = await _accounts.ListAsync();
        // a new connection starts on Windows account when one is saved: it is what is almost always wanted
        if (connectionId is null && Accounts.Count > 0)
        {
            Input.AuthMode = SqlAuthMode.WindowsAccount;
            if (Accounts.Count == 1) Input.RunAsAccountId = Accounts[0].AccountId;
        }
        if (connectionId is int id)
        {
            var profile = await _connections.GetAsync(id);
            if (profile is not null)
            {
                Input = new ConnectionInput
                {
                    ConnectionId = profile.ConnectionId,
                    Name = profile.Name,
                    ServerInstance = profile.ServerInstance,
                    Database = profile.Database,
                    AuthMode = profile.AuthMode,
                    UserName = profile.UserName,
                    RunAsAccountId = profile.RunAsAccountId,
                    TrustServerCertificate = profile.TrustServerCertificate
                };
            }
        }
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (Input.AuthMode == SqlAuthMode.SqlLogin && string.IsNullOrWhiteSpace(Input.UserName))
            ModelState.AddModelError(nameof(Input.UserName), "SQL login requires a username.");
        if (Input.AuthMode == SqlAuthMode.SqlLogin && Input.ConnectionId == 0 && string.IsNullOrWhiteSpace(Input.Password))
            ModelState.AddModelError(nameof(Input.Password), "SQL login requires a password.");

        var stored = Input.ConnectionId != 0 ? await _connections.GetAsync(Input.ConnectionId) : null;
        if (Input.ConnectionId != 0 && Input.AuthMode == SqlAuthMode.SqlLogin && string.IsNullOrWhiteSpace(Input.Password)
            && ConnectionRules.PasswordMustBeRetyped(stored, new SqlConnectionProfile
            {
                Name = Input.Name, ServerInstance = Input.ServerInstance, Database = Input.Database, AuthMode = Input.AuthMode,
                UserName = Input.UserName, TrustServerCertificate = Input.TrustServerCertificate
            }))
            ModelState.AddModelError(nameof(Input.Password), "Type the password again: the server, database, user, sign-in type or certificate setting changed.");

        if (Input.AuthMode == SqlAuthMode.WindowsAccount) await CheckAccountPasswordAsync();

        if (!ModelState.IsValid)
        {
            Accounts = await _accounts.ListAsync();
            return Page();
        }

        var profile = new SqlConnectionProfile
        {
            RunAsAccountId = Input.AuthMode == SqlAuthMode.WindowsAccount ? Input.RunAsAccountId : null,
            ConnectionId = Input.ConnectionId,
            Name = Input.Name,
            ServerInstance = Input.ServerInstance,
            Database = Input.Database,
            AuthMode = Input.AuthMode,
            UserName = Input.AuthMode == SqlAuthMode.SqlLogin ? Input.UserName : null,
            TrustServerCertificate = Input.TrustServerCertificate
        };

        if (Input.AuthMode == SqlAuthMode.SqlLogin && !string.IsNullOrWhiteSpace(Input.Password))
        {
            profile.EncryptedPassword = _protector.Protect(Input.Password);
        }
        else if (Input.AuthMode == SqlAuthMode.SqlLogin && Input.ConnectionId != 0)
        {
            // Editing an existing SQL-login connection without retyping the password — keep the stored one.
            profile.EncryptedPassword = stored?.EncryptedPassword;
        }

        try
        {
            await _connections.SaveAsync(profile);
        }
        catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number is 2627 or 2601)
        {
            // UQ_SqlConnections_Name: show it on the form instead of a generic error page
            ModelState.AddModelError(nameof(Input.Name), "A connection with this name already exists — pick a different name.");
            Accounts = await _accounts.ListAsync();
            return Page();
        }
        catch (Exception ex) when (ex is RunAsAccountGoneException || ex is Microsoft.Data.SqlClient.SqlException { Number: 1205 })
        {
            // the account was replaced (new password, new id) or removed after its password was checked above: fail closed.
            // 1205: SQL Server chose this save as the deadlock victim against an account Replace; nothing was saved.
            ModelState.AddModelError("Input.RunAsAccountId", "That account was changed or removed just now. Choose it again and type its password.");
            Accounts = await _accounts.ListAsync();
            return Page();
        }
        return RedirectToPage("/Connections/Index");
    }

    // INVARIANT: a saved account's sign-in is sent to a server only if whoever set that server up knows the account's password.
    // Asked on EVERY save of such a connection, so nobody can point an account at their own machine.
    private async Task CheckAccountPasswordAsync()
    {
        const string field = "Input.Password";
        if (Input.RunAsAccountId is not int id || await _accounts.GetAsync(id) is not { } account)
        {
            ModelState.AddModelError("Input.RunAsAccountId", "Choose an account. Add one under Settings: Accounts.");
            return;
        }
        if (string.IsNullOrEmpty(Input.Password))
        {
            ModelState.AddModelError(field, "Type that account's password.");
            return;
        }
        string userName, password;
        try
        {
            userName = _protector.Unprotect(account.EncryptedUserName);
            password = _protector.Unprotect(account.EncryptedPassword);
        }
        catch (Exception)
        {
            ModelState.AddModelError("Input.RunAsAccountId", "That account cannot be read. Save it again under Settings: Accounts.");
            return;
        }
        var userKey = AccountNames.GuessKey(userName);
        if (!await _accounts.TryReserveAttemptAsync(userKey))
            ModelState.AddModelError(field, "Too many wrong tries for this account. Wait 30 minutes.");
        else if (!AccountNames.PasswordMatches(Input.Password, password))
        {
            await _accounts.MarkRefusedAsync(userKey);   // the try stays counted
            ModelState.AddModelError(field, "That is not the saved password for this account.");
        }
        else
            await _accounts.ReleaseAttemptAsync(userKey);
    }

    public class ConnectionInput
    {
        public int ConnectionId { get; set; }

        [Required, StringLength(200)]
        public string Name { get; set; } = "";

        [Required, StringLength(400)]
        public string ServerInstance { get; set; } = "";

        [Required, StringLength(200)]
        public string Database { get; set; } = "";

        public SqlAuthMode AuthMode { get; set; } = SqlAuthMode.WindowsIntegrated;
        public string? UserName { get; set; }
        public string? Password { get; set; }
        public int? RunAsAccountId { get; set; }
        public bool TrustServerCertificate { get; set; }
    }
}

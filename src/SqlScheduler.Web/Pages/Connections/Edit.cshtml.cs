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

    public EditModel(ISqlConnectionRepository connections, ICredentialProtector protector)
    {
        _connections = connections;
        _protector = protector;
    }

    [BindProperty]
    public ConnectionInput Input { get; set; } = new();

    public bool IsNew => Input.ConnectionId == 0;

    public async Task OnGetAsync(int? connectionId)
    {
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

        if (!ModelState.IsValid) return Page();

        var profile = new SqlConnectionProfile
        {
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
            return Page();
        }
        return RedirectToPage("/Connections/Index");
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
        public bool TrustServerCertificate { get; set; }
    }
}

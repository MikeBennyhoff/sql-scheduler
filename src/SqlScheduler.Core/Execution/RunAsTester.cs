using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Data.SqlClient;
using Microsoft.Win32.SafeHandles;

namespace SqlScheduler.Core.Execution;

/// <summary>What the sign-in said about the password: it decides whether the try counts toward the limit.</summary>
public enum SignInOutcome { Accepted, Refused, NotDecided }

public sealed record AccountTestResult(bool Ok, SignInOutcome SignIn, string Message);

/// <summary>
/// The Test button: can the scheduler (a local account) sign this account in, start a program as it, and reach a SQL Server
/// as it? The password is used in memory only and never appears in a message.
/// </summary>
[SupportedOSPlatform("windows")]
public static class RunAsTester
{
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LogonUser(string user, string? domain, string password, int type, int provider, out SafeAccessTokenHandle token);

    private const int Interactive = 2;

    /// <summary>False when Windows refuses: read the reason with Marshal.GetLastWin32Error at once.</summary>
    internal static bool TrySignIn(string user, string? domain, string password, out SafeAccessTokenHandle token)
        => LogonUser(user, domain, password, Interactive, 0, out token);

    public static async Task<AccountTestResult> TestAsync(string user, string? domain, string password, string? server, bool trustCertificate)
    {
        if (!LogonUser(user, domain, password, Interactive, 0, out var token))
        {
            var code = Marshal.GetLastWin32Error();
            token.Dispose();
            return new AccountTestResult(false, code is 1326 or 1909 ? SignInOutcome.Refused : SignInOutcome.NotDecided,
                "Windows sign-in failed: " + Reason(code));
        }

        using (token)
        {
            var lines = new List<string> { "Windows accepted the user name and password." };

            var (started, startMessage) = await StartProgramAsync(user, domain, password, token);
            lines.Add(startMessage);
            var ok = started;

            if (!string.IsNullOrWhiteSpace(server))
            {
                try
                {
                    var csb = new SqlConnectionStringBuilder
                    {
                        DataSource = server.Trim(), InitialCatalog = "master", IntegratedSecurity = true,
                        TrustServerCertificate = trustCertificate, ConnectTimeout = 15, Pooling = false
                    };
                    var answer = WindowsIdentity.RunImpersonated(token, () =>
                    {
                        using var conn = new SqlConnection(csb.ConnectionString);
                        conn.Open();
                        using var cmd = new SqlCommand("SELECT CONCAT(SUSER_SNAME(), N' on ', @@SERVERNAME)", conn);
                        return (string)cmd.ExecuteScalar();
                    });
                    lines.Add($"SQL Server {server.Trim()} accepted it: signed in as {answer}.");
                }
                catch (Exception ex)
                {
                    ok = false;
                    lines.Add($"SQL Server {server.Trim()} could not be reached with this account: {ex.Message}");
                }
            }

            return new AccountTestResult(ok, SignInOutcome.Accepted, string.Join(" ", lines));
        }
    }

    /// <summary>Runs whoami as the account and reads what it prints, which is what running a job needs.</summary>
    private static async Task<(bool Ok, string Message)> StartProgramAsync(string user, string? domain, string password, SafeAccessTokenHandle token)
    {
        try
        {
            using var identity = new WindowsIdentity(token.DangerousGetHandle());
            ServiceDesktopAccess.Allow(identity.User!);
        }
        catch (Exception ex)
        {
            return (false, "This account could not be allowed to start programs from the service: " + ex.Message);
        }

        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var psi = new ProcessStartInfo(Path.Combine(system, "whoami.exe"))
        {
            UserName = user, Domain = domain ?? "", PasswordInClearText = password,
            UseShellExecute = false, CreateNoWindow = true, LoadUserProfile = false, WorkingDirectory = system,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        try
        {
            using var process = Process.Start(psi)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try { await process.WaitForExitAsync(limit.Token); }
            catch (OperationCanceledException)
            {
                process.Kill();
                return (false, "A program started as this account did not finish within 60 seconds.");
            }
            var who = (await output).Trim();
            return process.ExitCode == 0 && who.Length > 0
                ? (true, $"A program started on this computer as {who}.")
                : (false, $"A program started as this account failed (exit {process.ExitCode}, 0x{process.ExitCode:X8}): {(await error).Trim()}");
        }
        catch (Win32Exception ex)
        {
            return (false, "This computer would not start a program as this account: " + Reason(ex.NativeErrorCode));
        }
    }

    public static string Reason(int code) => code switch
    {
        5 => "access is denied.",
        1311 => "no domain controller could be reached.",
        1326 => "the user name or password is wrong.",
        1327 => "an account restriction stops this sign-in.",
        1330 => "the password has expired.",
        1331 => "the account is disabled.",
        1385 => "the account is not allowed to sign in this way on this computer.",
        1909 => "the account is locked out.",
        _ => new Win32Exception(code).Message + $" (Windows error {code})"
    };
}

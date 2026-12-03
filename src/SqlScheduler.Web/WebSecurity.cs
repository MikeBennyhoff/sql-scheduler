using System.Security.Principal;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Authorization;
using SqlScheduler.Core.Security;

namespace SqlScheduler.Web;

/// <summary>
/// Windows sign-in for every page and static file, limited to a named list. Configuration section "Access":
/// AllowedGroups (default: "SqlScheduler Admins" and BUILTIN\Administrators) and AllowedUsers. The account the web app runs
/// as is always allowed.
/// </summary>
public static class WebSecurity
{
    private static readonly string[] DefaultGroups = ["SqlScheduler Admins", @"BUILTIN\Administrators"];

    public static void AddWebSecurity(this WebApplicationBuilder builder)
    {
        var groups = builder.Configuration.GetSection("Access:AllowedGroups").Get<string[]>() ?? DefaultGroups;
        var users = builder.Configuration.GetSection("Access:AllowedUsers").Get<string[]>() ?? [];

        var allowed = new HashSet<SecurityIdentifier>();
        var unknown = new List<string>();
        foreach (var name in groups.Concat(users).Where(n => !string.IsNullOrWhiteSpace(n)))
        {
            try { allowed.Add((SecurityIdentifier)new NTAccount(name.Trim()).Translate(typeof(SecurityIdentifier))); }
            catch (Exception ex) when (ex is IdentityNotMappedException or SystemException) { unknown.Add(name); }
        }
        using (var self = WindowsIdentity.GetCurrent())
            if (self.User is not null) allowed.Add(self.User);

        builder.Services.AddSingleton(new UnknownAccessNames(unknown));
        builder.Services.AddAuthentication(NegotiateDefaults.AuthenticationScheme).AddNegotiate();
        builder.Services.AddAuthorization(options =>
        {
            var policy = new AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .RequireAssertion(ctx => ctx.User.Identity is WindowsIdentity id
                    && WebAccessRules.IsAllowed(id.User, id.Groups?.OfType<SecurityIdentifier>() ?? [], allowed))
                .Build();
            options.DefaultPolicy = policy;
            options.FallbackPolicy = policy;   // applies to every endpoint that does not say otherwise
        });
    }

    /// <summary>Call after UseRouting and before anything that does work.</summary>
    public static void UseWebSecurity(this WebApplication app)
    {
        foreach (var name in app.Services.GetRequiredService<UnknownAccessNames>().Names)
            app.Logger.LogWarning("Access list entry '{Name}' is not a known Windows account or group on this computer; it grants nothing.", name);

        app.UseStatusCodePages(async context =>
        {
            var response = context.HttpContext.Response;
            if (response.StatusCode != StatusCodes.Status403Forbidden) return;
            response.ContentType = "text/plain; charset=utf-8";
            await response.WriteAsync("Your Windows account is not allowed to use SqlScheduler. Ask an administrator of this computer to add it to the \"SqlScheduler Admins\" group, then sign out of Windows and back in.");
        });

        app.UseAuthentication();
        app.UseAuthorization();
    }

    /// <summary>Starts the app, then refuses to keep running if it listens in plain http where other machines can reach it.</summary>
    public static async Task RunLocalOnlyAsync(this WebApplication app)
    {
        await app.StartAsync();
        if (WebAccessRules.UnsafeAddress(app.Urls) is { } address)
        {
            await app.StopAsync();
            throw new InvalidOperationException($"Refusing to listen on '{address}': plain http is allowed on localhost only. Use an https address, and set AllowedHosts to the names people will use.");
        }
        await app.WaitForShutdownAsync();
    }

    private sealed record UnknownAccessNames(IReadOnlyList<string> Names);
}

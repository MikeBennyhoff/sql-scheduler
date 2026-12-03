using System.Runtime.Versioning;
using System.Security.Principal;

namespace SqlScheduler.Core.Security;

/// <summary>
/// The web app's access decisions, kept free of ASP.NET so they can be unit-tested. Anyone who can use the web app can run
/// code as the service account (jobs do exactly that), so every rule here fails closed.
/// </summary>
public static class WebAccessRules
{
    /// <summary>Allowed when the signed-in account, or one of its enabled groups, is on the list.</summary>
    [SupportedOSPlatform("windows")]
    public static bool IsAllowed(SecurityIdentifier? user, IEnumerable<SecurityIdentifier> groups, IReadOnlySet<SecurityIdentifier> allowed)
        => user is not null && (allowed.Contains(user) || groups.Any(allowed.Contains));

    /// <summary>The first listen address that is plain http and reachable from other machines, or null. Anything that cannot be read as loopback or https counts as unsafe.</summary>
    public static string? UnsafeAddress(IEnumerable<string> addresses)
        => addresses.FirstOrDefault(a =>
            !(Uri.TryCreate(a, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || (u.Scheme == Uri.UriSchemeHttp && u.IsLoopback))));
}

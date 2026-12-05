using System.Security.Cryptography;
using System.Text;

namespace SqlScheduler.Core.Security;

/// <summary>Rules for Windows accounts that jobs will run as.</summary>
public static class AccountNames
{
    /// <summary>
    /// Tries allowed for one user name within <see cref="FailureWindow"/>, so testing cannot lock a domain account. Counted per user
    /// name, not per saved entry: saving the account again or under another name does not give new tries.
    /// </summary>
    public const int MaxFailedInARow = 3;

    public static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(30);

    /// <summary>What <see cref="TryDecision"/> says about one more try.</summary>
    public enum TryVerdict { StartNewCount, CountIt, Refuse }

    /// <summary>
    /// Whether one more sign-in try may go ahead. <paramref name="lastRefusedUtc"/> is the time of the LAST refused password (or of
    /// a try still being made). A try that works, and a try turned away here, do not move it. The count starts again once
    /// <see cref="FailureWindow"/> has passed since then.
    /// WHY the last refusal and not the first: Active Directory resets its bad-password count that long after the LAST bad
    /// password. Counting from the first let a job that runs every minute try again at minute 30, while AD still counted the
    /// earlier failures, so it could lock the domain account. WHY not any later try: a job that signs in fine every few minutes
    /// would then keep one old failure counted for ever. A sign-in that works gives back only its own try.
    /// </summary>
    public static TryVerdict TryDecision(int failed, DateTime? lastRefusedUtc, DateTime nowUtc)
    {
        if (failed <= 0 || lastRefusedUtc is not DateTime last || nowUtc - last >= FailureWindow) return TryVerdict.StartNewCount;
        return failed < MaxFailedInARow ? TryVerdict.CountIt : TryVerdict.Refuse;
    }

    /// <summary>
    /// What the tries are counted under: the name alone, so DOMAIN\jane, domain.com\jane and jane@domain.com share one count.
    /// Two domains with the same name share it too, which only makes the limit stricter. A hash, so no name is stored in the clear.
    /// </summary>
    public static byte[] UserKey(string userName)
    {
        var name = userName.Trim();
        name = name[(name.LastIndexOf('\\') + 1)..];
        var at = name.IndexOf('@');
        if (at > 0) name = name[..at];
        return SHA256.HashData(Encoding.UTF8.GetBytes(name.ToUpperInvariant()));
    }

    /// <summary>
    /// Passwords typed into a web page and checked against the saved one are counted apart from Windows sign-ins: they never
    /// reach the domain, and wrong guesses must not stop the jobs that use the account.
    /// </summary>
    public static byte[] GuessKey(string userName) => SHA256.HashData([.. "typed:"u8, .. UserKey(userName)]);

    /// <summary>Compared in constant time.</summary>
    public static bool PasswordMatches(string? typed, string stored)
        => typed is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(typed), Encoding.UTF8.GetBytes(stored));

    /// <summary>
    /// <c>DOMAIN\name</c> or <c>name@company.com</c>, as Windows sign-in wants it. Null when it is neither: a bare name would
    /// be read as an account on this computer, which is rarely what was meant.
    /// </summary>
    public static (string User, string? Domain)? Split(string? typed)
    {
        var text = typed?.Trim() ?? "";
        var slash = text.IndexOf('\\');
        if (slash >= 0)
        {
            var domain = text[..slash];
            var user = text[(slash + 1)..];
            return domain.Length > 0 && user.Length > 0 && !user.Contains('\\') ? (user, domain) : null;
        }
        var at = text.IndexOf('@');
        return at > 0 && at < text.Length - 1 && text.IndexOf('@', at + 1) < 0 ? (text, null) : null;
    }
}

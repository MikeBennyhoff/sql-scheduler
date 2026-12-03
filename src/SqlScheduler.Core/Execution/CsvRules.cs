namespace SqlScheduler.Core.Execution;

/// <summary>CSV text that a spreadsheet will not run as a formula, and where CSV files may be written.</summary>
public static class CsvRules
{
    /// <param name="isText">Numbers and dates are left alone, so a negative number stays a number.</param>
    public static string Cell(string s, bool isText = true)
    {
        if (isText && s.Length > 0 && s[0] is '=' or '+' or '-' or '@' or '\t' or '\r') s = "'" + s;
        return s.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }

    /// <summary>
    /// Why CSV files may not be written to this folder, or null. Local fixed drives only; never Windows, Program Files or the
    /// install folder. When <paramref name="allowed"/> has entries the folder must also be inside one of them.
    /// </summary>
    public static string? FolderProblem(string folder, IReadOnlyList<string>? allowed = null, string? installFolder = null)
    {
        folder = folder.Trim();
        if (!Path.IsPathFullyQualified(folder) || folder.Contains(".."))
            return $"CSV folder '{folder}' must be a full path (for example D:\\Results) without '..'.";
        if (folder.StartsWith(@"\\") || folder.StartsWith("//"))
            return "CSV files can only be written to a local drive, not a network share.";
        var full = Path.GetFullPath(folder);
        try
        {
            if (new DriveInfo(Path.GetPathRoot(full)!).DriveType != DriveType.Fixed)
                return "CSV files can only be written to a local fixed drive.";
        }
        catch (ArgumentException) { return $"CSV folder '{folder}' is not on a drive of this computer."; }

        var blocked = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            installFolder
        };
        if (blocked.Any(b => !string.IsNullOrEmpty(b) && IsInside(full, b)))
            return "CSV files cannot be written into Windows, Program Files or the SqlScheduler install folder.";
        if (allowed is { Count: > 0 } && !allowed.Any(a => !string.IsNullOrWhiteSpace(a) && IsInside(full, a)))
            return "CSV folder is not inside one of the allowed folders (Csv:AllowedFolders): " + string.Join(", ", allowed);
        return null;
    }

    private static bool IsInside(string path, string root)
        => (Path.TrimEndingDirectorySeparator(path) + Path.DirectorySeparatorChar)
            .StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>The folder SqlScheduler is installed in: the parent of this application's own folder.</summary>
    public static string? InstallFolder()
    {
        var app = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var name = Path.GetFileName(app);
        return name.Equals("Service", StringComparison.OrdinalIgnoreCase) || name.Equals("Web", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(app) : app;
    }
}

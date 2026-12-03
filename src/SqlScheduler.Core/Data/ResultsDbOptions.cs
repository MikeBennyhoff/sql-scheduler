namespace SqlScheduler.Core.Data;

/// <summary>Where saved T-SQL results go by default: the Results database (not the scheduler's control database, so results can never crowd out job definitions and history).</summary>
public sealed class ResultsDbOptions
{
    /// <summary>Null when not configured; a job that saves results to the default target then fails with a clear message.</summary>
    public string? ConnectionString { get; set; }

    /// <summary>A run is refused when the target database's data files are already this big (SQL Express stops at 10 GB per database).</summary>
    public double MaxDatabaseGb { get; set; } = 8;

    /// <summary>When not empty, CSV files may only be written inside these folders (configuration "Csv:AllowedFolders").</summary>
    public IReadOnlyList<string> CsvAllowedFolders { get; set; } = [];

    /// <summary>Same SQL Server, database "Results", with the scheduler connection's credentials — used when ConnectionStrings:ResultsDb is not set.</summary>
    public static ResultsDbOptions FromSchedulerConnection(string schedulerConnectionString, string? explicitResultsConnectionString)
    {
        if (!string.IsNullOrWhiteSpace(explicitResultsConnectionString)) return new ResultsDbOptions { ConnectionString = explicitResultsConnectionString };
        var b = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(schedulerConnectionString) { InitialCatalog = "Results" };
        return new ResultsDbOptions { ConnectionString = b.ConnectionString };
    }
}

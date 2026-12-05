-- SqlScheduler control database schema.
-- Run once against the SQL Express instance that will host the scheduler's own state
-- (this can be — and usually is — a different instance than the ones jobs run against).

IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = 'dbo')
    EXEC('CREATE SCHEMA dbo');
GO

CREATE TABLE dbo.SqlConnections
(
    ConnectionId        INT IDENTITY(1,1) PRIMARY KEY,
    Name                NVARCHAR(200)   NOT NULL,
    ServerInstance      NVARCHAR(400)   NOT NULL,
    DatabaseName        NVARCHAR(200)   NOT NULL,
    AuthMode            TINYINT         NOT NULL,   -- 0 = WindowsIntegrated, 1 = SqlLogin
    UserName            NVARCHAR(200)   NULL,
    EncryptedPassword   VARBINARY(512)  NULL,       -- DPAPI ciphertext, CurrentUser scope (service account)
    TrustServerCertificate BIT          NOT NULL CONSTRAINT DF_SqlConnections_TrustServerCertificate DEFAULT 0,
    LastTestedUtc       DATETIME2       NULL,
    LastTestSucceeded   BIT             NULL,
    LastTestMessage     NVARCHAR(1000)  NULL,
    CONSTRAINT UQ_SqlConnections_Name UNIQUE (Name)
);
GO

CREATE TABLE dbo.ScheduledJobs
(
    JobId               INT IDENTITY(1,1) PRIMARY KEY,
    Name                NVARCHAR(200)   NOT NULL,
    Enabled             BIT             NOT NULL DEFAULT 1,

    ScheduleType        TINYINT         NOT NULL,   -- 0 = Interval, 1 = DailyTime, 2 = Cron
    ScheduleExpr        NVARCHAR(200)   NOT NULL,

    JobType             TINYINT         NOT NULL,   -- 0 = Tsql, 1 = PowerShell, 2 = Python, 3 = Cmd

    Command             NVARCHAR(MAX)   NOT NULL,
    Arguments           NVARCHAR(MAX)   NULL,
    WorkingDirectory    NVARCHAR(500)   NULL,
    InterpreterPath     NVARCHAR(500)   NULL,       -- required when JobType = Python, else NULL
    ConnectionId        INT             NULL REFERENCES dbo.SqlConnections(ConnectionId),
    RunAsAccountId      INT             NULL,       -- saved Windows account a CMD/PowerShell/Python job runs as

    TimeoutSeconds      INT             NOT NULL DEFAULT 300,
    OverlapPolicy       TINYINT         NOT NULL DEFAULT 0,  -- 0 = Skip, 1 = Queue, 2 = RunAnyway

    IsRunning           BIT             NOT NULL DEFAULT 0,
    LastRunStart        DATETIME2       NULL,
    LastRunEnd          DATETIME2       NULL,
    NextRunTime         DATETIME2       NULL,
    LastStatus          TINYINT         NULL,       -- mirrors JobHistory.Status

    CONSTRAINT UQ_ScheduledJobs_Name UNIQUE (Name),
    CONSTRAINT CK_ScheduledJobs_PythonNeedsInterpreter
        CHECK (JobType <> 2 OR InterpreterPath IS NOT NULL),
    CONSTRAINT CK_ScheduledJobs_TsqlNeedsConnection
        CHECK (JobType <> 0 OR ConnectionId IS NOT NULL)
);
GO

CREATE INDEX IX_ScheduledJobs_DuePoll ON dbo.ScheduledJobs (Enabled, IsRunning, NextRunTime);
GO

CREATE TABLE dbo.JobHistory
(
    HistoryId       BIGINT IDENTITY(1,1) PRIMARY KEY,
    JobId           INT             NOT NULL REFERENCES dbo.ScheduledJobs(JobId),
    StartTime       DATETIME2       NOT NULL,
    EndTime         DATETIME2       NULL,
    Status          TINYINT         NOT NULL,   -- 0 Success, 1 Failed, 2 Running, 3 Disabled, 4 TimedOut
    ExitCode        INT             NULL,
    Output          NVARCHAR(MAX)   NULL,
    ErrorMessage    NVARCHAR(MAX)   NULL
);
GO

CREATE INDEX IX_JobHistory_JobId_StartTime ON dbo.JobHistory (JobId, StartTime DESC);
GO

-- Single-row liveness table. The service upserts JobId=1 every poll tick; a health
-- check (or a human) can detect a silently-dead service by how stale this timestamp is,
-- independent of what Windows itself reports about the service's running state.
CREATE TABLE dbo.SchedulerHeartbeat
(
    Id              INT NOT NULL PRIMARY KEY CHECK (Id = 1),
    LastTickUtc     DATETIME2 NOT NULL
);
GO

INSERT INTO dbo.SchedulerHeartbeat (Id, LastTickUtc) VALUES (1, SYSUTCDATETIME());
GO

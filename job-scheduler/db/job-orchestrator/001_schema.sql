-- job-orchestrator: schema (Job Orchestrator, UC 1.1 snapshot + UC 2.1 runs). Idempotent: safe to re-run.
-- Run on every shard (same schema everywhere).
-- Notes:
--   * READ_COMMITTED_SNAPSHOT (RCSI) is ON by default in Azure SQL Database - do not toggle it here.
--   * All timestamps are UTC (DATETIME2(3)). Enum columns store the C# enum member name exactly.
--   * No cross-database foreign keys (JobScheduleSnapshot is a copy of job-details data, linked by JobId only).
--   * JobRun (by ScheduledFor) and JobRunOutbox (by CreatedAt) are partitioned by UTC day. The primary keys include
--     the partition column, and every index is aligned, so old partitions can be removed with TRUNCATE ... WITH (PARTITIONS).
--   * There is no foreign key from JobRunOutbox to JobRun: a table referenced by a foreign key cannot be truncated,
--     and the two tables have different retention windows. The claim inserts both rows in one transaction.
--   * dbo.usp_MaintainPartitions slides the window (split ahead, truncate expired, merge). It runs at the end of this script,
--     so a re-run on a later day extends the window. Schedule it daily outside the DAL.
SET ANSI_NULLS ON; SET QUOTED_IDENTIFIER ON; SET NOCOUNT ON;
GO

IF OBJECT_ID(N'dbo.JobScheduleSnapshot', N'U') IS NULL
BEGIN
  CREATE TABLE dbo.JobScheduleSnapshot (
    JobId           UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_JobScheduleSnapshot PRIMARY KEY,
    UserId          UNIQUEIDENTIFIER NOT NULL,
    ConcurrencyMode NVARCHAR(20)     NOT NULL CONSTRAINT CK_Snapshot_ConcurrencyMode CHECK (ConcurrencyMode IN (N'Singleton', N'Concurrent')),
    ScheduleType    NVARCHAR(20)     NOT NULL CONSTRAINT CK_Snapshot_ScheduleType CHECK (ScheduleType IN (N'OneTime', N'Recurring')),
    RepeatStepSize  INT              NULL,
    RepeatStepUnit  NVARCHAR(10)     NULL CONSTRAINT CK_Snapshot_RepeatStepUnit CHECK (RepeatStepUnit IN (N'Minute', N'Hour', N'Day', N'Week', N'Month')),
    NextRunAt       DATETIME2(3)     NOT NULL,
    LaunchDetails   NVARCHAR(MAX)    NOT NULL CONSTRAINT CK_Snapshot_LaunchDetails CHECK (ISJSON(LaunchDetails) = 1),
    Status          NVARCHAR(20)     NOT NULL CONSTRAINT CK_Snapshot_Status CHECK (Status IN (N'Active', N'Inactive', N'Deleted')),
    Version         INT              NOT NULL,
    CreatedAt       DATETIME2(3)     NOT NULL CONSTRAINT DF_Snapshot_CreatedAt DEFAULT (SYSUTCDATETIME()),
    CurrentRunId    UNIQUEIDENTIFIER NULL,
    LockedUntil     DATETIME2(3)     NULL
  );
END
GO

-- Added after the table: also applies to databases created before this constraint existed.
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_Snapshot_Repeat' AND parent_object_id = OBJECT_ID(N'dbo.JobScheduleSnapshot'))
BEGIN
  ALTER TABLE dbo.JobScheduleSnapshot ADD CONSTRAINT CK_Snapshot_Repeat CHECK (
       (ScheduleType = N'OneTime'   AND RepeatStepSize IS NULL AND RepeatStepUnit IS NULL)
    OR (ScheduleType = N'Recurring' AND RepeatStepSize > 0    AND RepeatStepUnit IS NOT NULL));
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_JobScheduleSnapshot_Due' AND object_id = OBJECT_ID(N'dbo.JobScheduleSnapshot'))
BEGIN
  CREATE INDEX IX_JobScheduleSnapshot_Due ON dbo.JobScheduleSnapshot (NextRunAt) WHERE Status = N'Active';
END
GO

-- Partition functions. CREATE PARTITION FUNCTION needs literal boundaries, so the list is built with dynamic SQL.
-- The boundaries are fixed here relative to the day of the first run; usp_MaintainPartitions slides them afterwards.
-- RANGE RIGHT: each boundary is the first instant of its partition; partition 1 holds everything below the first boundary.
DECLARE @Today DATE = CAST(SYSUTCDATETIME() AS DATE), @Sql NVARCHAR(MAX);

IF NOT EXISTS (SELECT 1 FROM sys.partition_functions WHERE name = N'pf_JobRun_Day')
BEGIN
  ;WITH d AS (SELECT -90 AS n UNION ALL SELECT n + 1 FROM d WHERE n < 7)
  SELECT @Sql = N'CREATE PARTITION FUNCTION pf_JobRun_Day (DATETIME2(3)) AS RANGE RIGHT FOR VALUES ('
    + CAST(STRING_AGG(CAST(N'''' + CONVERT(NVARCHAR(23), CAST(DATEADD(DAY, n, @Today) AS DATETIME2(3)), 126) + N'''' AS NVARCHAR(MAX)), N', ')
        WITHIN GROUP (ORDER BY n) AS NVARCHAR(MAX)) + N')'
  FROM d OPTION (MAXRECURSION 200);
  EXEC sys.sp_executesql @Sql;
END

IF NOT EXISTS (SELECT 1 FROM sys.partition_functions WHERE name = N'pf_JobRunOutbox_Day')
BEGIN
  ;WITH d AS (SELECT -2 AS n UNION ALL SELECT n + 1 FROM d WHERE n < 7)
  SELECT @Sql = N'CREATE PARTITION FUNCTION pf_JobRunOutbox_Day (DATETIME2(3)) AS RANGE RIGHT FOR VALUES ('
    + CAST(STRING_AGG(CAST(N'''' + CONVERT(NVARCHAR(23), CAST(DATEADD(DAY, n, @Today) AS DATETIME2(3)), 126) + N'''' AS NVARCHAR(MAX)), N', ')
        WITHIN GROUP (ORDER BY n) AS NVARCHAR(MAX)) + N')'
  FROM d OPTION (MAXRECURSION 200);
  EXEC sys.sp_executesql @Sql;
END
GO

-- Azure SQL Database has no user filegroups, so every partition lives on [PRIMARY].
IF NOT EXISTS (SELECT 1 FROM sys.partition_schemes WHERE name = N'ps_JobRun_Day')
  CREATE PARTITION SCHEME ps_JobRun_Day AS PARTITION pf_JobRun_Day ALL TO ([PRIMARY]);

IF NOT EXISTS (SELECT 1 FROM sys.partition_schemes WHERE name = N'ps_JobRunOutbox_Day')
  CREATE PARTITION SCHEME ps_JobRunOutbox_Day AS PARTITION pf_JobRunOutbox_Day ALL TO ([PRIMARY]);
GO

IF OBJECT_ID(N'dbo.JobRun', N'U') IS NULL
BEGIN
  CREATE TABLE dbo.JobRun (
    Id                       UNIQUEIDENTIFIER NOT NULL,
    JobId                    UNIQUEIDENTIFIER NOT NULL CONSTRAINT FK_JobRun_Snapshot REFERENCES dbo.JobScheduleSnapshot (JobId),
    ScheduledFor             DATETIME2(3)     NOT NULL,
    Status                   NVARCHAR(20)     NOT NULL CONSTRAINT CK_JobRun_Status CHECK (Status IN (N'Pending', N'Running', N'Succeeded', N'Failed', N'TimedOut', N'LockFailed', N'Cancelled')),
    ServiceBusSequenceNumber BIGINT           NULL,
    Deadline                 DATETIME2(3)     NULL,
    StartedAt                DATETIME2(3)     NULL,
    FinishedAt               DATETIME2(3)     NULL,
    ErrorSummary             NVARCHAR(1000)   NULL,
    CreatedAt                DATETIME2(3)     NOT NULL CONSTRAINT DF_JobRun_CreatedAt DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT PK_JobRun PRIMARY KEY CLUSTERED (Id, ScheduledFor) ON ps_JobRun_Day (ScheduledFor),
    CONSTRAINT UQ_JobRun_JobId_ScheduledFor UNIQUE (JobId, ScheduledFor) ON ps_JobRun_Day (ScheduledFor)
  ) ON ps_JobRun_Day (ScheduledFor);
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_JobRun_Overdue' AND object_id = OBJECT_ID(N'dbo.JobRun'))
BEGIN
  CREATE INDEX IX_JobRun_Overdue ON dbo.JobRun (Deadline) WHERE Status IN (N'Pending', N'Running') ON ps_JobRun_Day (ScheduledFor);
END
GO

IF OBJECT_ID(N'dbo.JobRunOutbox', N'U') IS NULL
BEGIN
  CREATE TABLE dbo.JobRunOutbox (
    Id                 UNIQUEIDENTIFIER NOT NULL,
    RunId              UNIQUEIDENTIFIER NOT NULL,
    EventType          NVARCHAR(20)     NOT NULL CONSTRAINT CK_JobRunOutbox_EventType CHECK (EventType IN (N'ExecuteJob', N'NotifyFailure')),
    Payload            NVARCHAR(MAX)    NOT NULL CONSTRAINT CK_JobRunOutbox_Payload CHECK (ISJSON(Payload) = 1),
    ScheduledEnqueueAt DATETIME2(3)     NOT NULL,
    CreatedAt          DATETIME2(3)     NOT NULL CONSTRAINT DF_JobRunOutbox_CreatedAt DEFAULT (SYSUTCDATETIME()),
    ProcessedAt        DATETIME2(3)     NULL,
    Attempts           INT              NOT NULL CONSTRAINT DF_JobRunOutbox_Attempts DEFAULT (0),
    CONSTRAINT PK_JobRunOutbox PRIMARY KEY CLUSTERED (Id, CreatedAt) ON ps_JobRunOutbox_Day (CreatedAt)
  ) ON ps_JobRunOutbox_Day (CreatedAt);
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_JobRunOutbox_Pending' AND object_id = OBJECT_ID(N'dbo.JobRunOutbox'))
BEGIN
  CREATE INDEX IX_JobRunOutbox_Pending ON dbo.JobRunOutbox (CreatedAt) WHERE ProcessedAt IS NULL ON ps_JobRunOutbox_Day (CreatedAt);
END
GO

-- Sliding window for both partitioned tables. Safe to call repeatedly: a call with nothing to do returns no rows.
-- Result: one row per action. Boundary is the new boundary for Split, the removed boundary for Merge, and the
-- exclusive upper bound of the partition for Truncate and SkippedPending.
-- JobRunOutbox is never trimmed past a partition that still holds ProcessedAt IS NULL rows: undelivered messages are not dropped.
-- Production would archive JobRun partitions before truncating them (SWITCH the partition to a staging table, then export it).
-- That archive step is out of scope here.
CREATE OR ALTER PROCEDURE dbo.usp_MaintainPartitions
  @UtcToday            DATE = NULL,
  @FutureDays          INT  = 7,
  @RunRetentionDays    INT  = 90,
  @OutboxRetentionDays INT  = 2
AS
BEGIN
  SET NOCOUNT ON;
  SET @UtcToday = ISNULL(@UtcToday, CAST(SYSUTCDATETIME() AS DATE));

  DECLARE @Actions TABLE (Seq INT IDENTITY(1, 1), TableName SYSNAME, Action VARCHAR(20), Boundary DATETIME2(3) NULL, PartitionNumber INT NULL);
  DECLARE @Targets TABLE (TableName SYSNAME, FunctionName SYSNAME, SchemeName SYSNAME, RetentionDays INT);
  INSERT @Targets VALUES
    (N'JobRun',       N'pf_JobRun_Day',       N'ps_JobRun_Day',       @RunRetentionDays),
    (N'JobRunOutbox', N'pf_JobRunOutbox_Day', N'ps_JobRunOutbox_Day', @OutboxRetentionDays);

  DECLARE @Table SYSNAME, @Fn SYSNAME, @Ps SYSNAME, @Retention INT, @FnId INT, @ObjectId INT,
          @SplitTarget DATETIME2(3) = CAST(DATEADD(DAY, @FutureDays, @UtcToday) AS DATETIME2(3)),
          @Cutoff DATETIME2(3), @Highest DATETIME2(3), @Lowest DATETIME2(3), @Second DATETIME2(3),
          @Blocked INT, @UpTo INT, @Sql NVARCHAR(MAX), @Guardrail INT;

  DECLARE targets CURSOR LOCAL FAST_FORWARD FOR SELECT TableName, FunctionName, SchemeName, RetentionDays FROM @Targets;
  OPEN targets;
  FETCH NEXT FROM targets INTO @Table, @Fn, @Ps, @Retention;
  WHILE @@FETCH_STATUS = 0
  BEGIN
    SELECT @FnId = function_id FROM sys.partition_functions WHERE name = @Fn;
    SET @ObjectId = OBJECT_ID(N'dbo.' + QUOTENAME(@Table));
    SET @Cutoff = CAST(DATEADD(DAY, -@Retention, @UtcToday) AS DATETIME2(3));

    -- Split ahead. The top partition is empty while the window is kept up to date, so SPLIT is metadata only.
    SELECT @Highest = MAX(CAST(value AS DATETIME2(3))) FROM sys.partition_range_values WHERE function_id = @FnId;
    SET @Guardrail = 0;
    WHILE @Highest < @SplitTarget AND @Guardrail < 400
    BEGIN
      SET @Highest = DATEADD(DAY, 1, @Highest);
      SET @Sql = N'ALTER PARTITION SCHEME ' + QUOTENAME(@Ps) + N' NEXT USED [PRIMARY]; '
               + N'ALTER PARTITION FUNCTION ' + QUOTENAME(@Fn) + N'() SPLIT RANGE (''' + CONVERT(NVARCHAR(23), @Highest, 126) + N''');';
      EXEC sys.sp_executesql @Sql;
      INSERT @Actions (TableName, Action, Boundary, PartitionNumber)
      SELECT @Table, 'Split', @Highest, boundary_id + 1
      FROM sys.partition_range_values WHERE function_id = @FnId AND CAST(value AS DATETIME2(3)) = @Highest;
      SET @Guardrail += 1;
    END

    -- Trim behind. While partition 2 ends at or before the cutoff, partitions 1 and 2 are fully expired:
    -- truncate both, then merge away the lowest boundary. Partition 1 (rows below the first boundary) is also
    -- truncated alone on every run.
    SET @Guardrail = 0;
    SET @UpTo = 2;
    WHILE @Guardrail < 400
    BEGIN
      SELECT @Lowest = MAX(CASE WHEN boundary_id = 1 THEN CAST(value AS DATETIME2(3)) END),
             @Second = MAX(CASE WHEN boundary_id = 2 THEN CAST(value AS DATETIME2(3)) END)
      FROM sys.partition_range_values WHERE function_id = @FnId;

      SET @UpTo = IIF(@Second IS NOT NULL AND @Second <= @Cutoff, 2, 1);

      IF @Table = N'JobRunOutbox'
      BEGIN
        SELECT @Blocked = MIN($PARTITION.pf_JobRunOutbox_Day(CreatedAt))
        FROM dbo.JobRunOutbox WHERE ProcessedAt IS NULL AND $PARTITION.pf_JobRunOutbox_Day(CreatedAt) <= @UpTo;
        IF @Blocked IS NOT NULL
        BEGIN
          INSERT @Actions (TableName, Action, Boundary, PartitionNumber)
          SELECT @Table, 'SkippedPending', CAST(value AS DATETIME2(3)), @Blocked
          FROM sys.partition_range_values WHERE function_id = @FnId AND boundary_id = @Blocked;
          BREAK;
        END
      END

      INSERT @Actions (TableName, Action, Boundary, PartitionNumber)
      SELECT @Table, 'Truncate', CAST(v.value AS DATETIME2(3)), p.partition_number
      FROM sys.partitions p
      JOIN sys.partition_range_values v ON v.function_id = @FnId AND v.boundary_id = p.partition_number
      WHERE p.object_id = @ObjectId AND p.index_id = 1 AND p.partition_number <= @UpTo AND p.rows > 0;

      IF @@ROWCOUNT > 0
      BEGIN
        SET @Sql = N'TRUNCATE TABLE dbo.' + QUOTENAME(@Table) + N' WITH (PARTITIONS (1' + IIF(@UpTo = 2, N', 2', N'') + N'));';
        EXEC sys.sp_executesql @Sql;
      END

      IF @UpTo = 1 BREAK;

      SET @Sql = N'ALTER PARTITION FUNCTION ' + QUOTENAME(@Fn) + N'() MERGE RANGE (''' + CONVERT(NVARCHAR(23), @Lowest, 126) + N''');';
      EXEC sys.sp_executesql @Sql;
      INSERT @Actions (TableName, Action, Boundary, PartitionNumber) VALUES (@Table, 'Merge', @Lowest, 1);
      SET @Guardrail += 1;
    END

    FETCH NEXT FROM targets INTO @Table, @Fn, @Ps, @Retention;
  END
  CLOSE targets;
  DEALLOCATE targets;

  SELECT TableName, Action, Boundary, PartitionNumber FROM @Actions ORDER BY Seq;
END
GO

EXEC dbo.usp_MaintainPartitions;
GO

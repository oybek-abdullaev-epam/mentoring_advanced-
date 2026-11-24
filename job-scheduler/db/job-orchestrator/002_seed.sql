-- job-orchestrator: shard-aware seed (67 snapshots, 130 finished runs, 66 processed run-outbox rows over both shards).
-- Idempotent: every row is guarded by its fixed id. Run it on every shard with that shard's bucket range, e.g.
--   sqlcmd ... -v FirstBucket=0  LastBucket=31 -i db/job-orchestrator/002_seed.sql   (shard 0)
--   sqlcmd ... -v FirstBucket=32 LastBucket=63 -i db/job-orchestrator/002_seed.sql   (shard 1)
-- A missing -v variable makes sqlcmd fail, which is intended. Needs sqlcmd: it substitutes $(...) and splits on GO.
-- Bucket of a job: CAST(SUBSTRING(CAST(JobId AS BINARY(16)), 16, 1) AS INT) % 64 (the last two hex digits of the id,
-- the same byte as JobId.ToByteArray()[15] in the DAL). A row is inserted only when the bucket of its JobId is in the range.
-- Ids: legacy jobs 1000..0001-3 (buckets 1-3); new jobs 20000000-0000-0000-0000-0000000000<bucket>;
--      new runs 21000000-0000-0000-00<k>-0000000000<bucket>; new outbox rows 41000000-0000-0000-00<k>-0000000000<bucket>.
-- (The outbox prefix is 41, not 40: 40000000-...-0001 is the legacy outbox row of job 1 and would collide with job 1's new row.)
-- Dates are relative to the day the script first runs (D = UTC today) so that maintenance never truncates the rows:
-- new runs are spread over D, D-1, D-2, D-3 at 01:00 UTC, legacy runs sit on D-1. Outbox rows are only on D and D-1.
-- Snapshot NextRunAt is in 2099 so integration-test claims never pick seed rows.
-- Insert order follows FK order: JobScheduleSnapshot -> JobRun -> JobRunOutbox.
-- Snapshot.LaunchDetails = LaunchDetailsPayload JSON; JobRunOutbox.Payload = ExecuteJobPayload JSON
-- (deadline = ScheduledFor + 15 min). headers/payload inside launchDetails are JSON *strings*.
SET ANSI_NULLS ON; SET QUOTED_IDENTIFIER ON; SET NOCOUNT ON;
GO

DECLARE @First INT = $(FirstBucket), @Last INT = $(LastBucket);
IF @First NOT BETWEEN 0 AND 63 OR @Last NOT BETWEEN 0 AND 63 OR @First > @Last
  THROW 50000, N'FirstBucket and LastBucket must satisfy 0 <= FirstBucket <= LastBucket <= 63.', 1;

DECLARE @D DATE = CAST(SYSUTCDATETIME() AS DATE);
DECLARE @Yesterday DATETIME2(3) = CAST(DATEADD(DAY, -1, @D) AS DATETIME2(3));
DECLARE @UserA UNIQUEIDENTIFIER = 'AAAAAAAA-0000-0000-0000-000000000001';
DECLARE @UserB UNIQUEIDENTIFIER = 'BBBBBBBB-0000-0000-0000-000000000002';

-- B is the bucket number of a generated job (NULL for the 3 legacy jobs).
DECLARE @Jobs TABLE (
  JobId UNIQUEIDENTIFIER PRIMARY KEY, B INT NULL, UserId UNIQUEIDENTIFIER, ConcurrencyMode NVARCHAR(20), ScheduleType NVARCHAR(20),
  RepeatStepSize INT NULL, RepeatStepUnit NVARCHAR(10) NULL, NextRunAt DATETIME2(3), LaunchDetails NVARCHAR(MAX));

INSERT @Jobs (JobId, B, UserId, ConcurrencyMode, ScheduleType, RepeatStepSize, RepeatStepUnit, NextRunAt, LaunchDetails) VALUES
  ('10000000-0000-0000-0000-000000000001', NULL, @UserA, N'Concurrent', N'Recurring', 1, N'Day', '2099-01-01T02:00:00',
    N'{"endpoint":"https://example.com/hooks/nightly-report","httpMethod":"POST","headers":"{\"Content-Type\":\"application/json\"}","payload":"{\"format\":\"pdf\"}"}'),
  ('10000000-0000-0000-0000-000000000002', NULL, @UserA, N'Singleton', N'Recurring', 15, N'Minute', '2099-01-01T00:00:00',
    N'{"endpoint":"https://example.com/hooks/sync-crm","httpMethod":"GET","headers":null,"payload":null}'),
  ('10000000-0000-0000-0000-000000000003', NULL, @UserB, N'Singleton', N'OneTime', NULL, NULL, '2099-01-01T05:00:00',
    N'{"endpoint":"https://example.com/hooks/migrate","httpMethod":"PUT","headers":null,"payload":"{\"batch\":42}"}');

;WITH n AS (SELECT 0 AS b UNION ALL SELECT b + 1 FROM n WHERE b < 63)
INSERT @Jobs (JobId, B, UserId, ConcurrencyMode, ScheduleType, RepeatStepSize, RepeatStepUnit, NextRunAt, LaunchDetails)
SELECT CAST('20000000-0000-0000-0000-0000000000' + RIGHT(CONVERT(VARCHAR(8), CONVERT(VARBINARY(4), b), 2), 2) AS UNIQUEIDENTIFIER), b,
       IIF(b % 2 = 0, @UserA, @UserB),
       IIF(b % 2 = 0, N'Concurrent', N'Singleton'),
       IIF(b % 2 = 0, N'Recurring', N'OneTime'),
       IIF(b % 2 = 0, 1, NULL),
       IIF(b % 2 = 0, N'Hour', NULL),
       DATEADD(MINUTE, b, CAST('2099-01-01' AS DATETIME2(3))),
       N'{"endpoint":"https://example.com/hooks/seed-' + CAST(b AS NVARCHAR(3)) + N'","httpMethod":"POST","headers":null,"payload":null}'
FROM n;

-- OutboxId is only used for runs whose day offset is 0 or 1: exactly one run per generated job, and both legacy runs.
DECLARE @Runs TABLE (
  Id UNIQUEIDENTIFIER PRIMARY KEY, JobId UNIQUEIDENTIFIER, ScheduledFor DATETIME2(3), FinishedOffsetSeconds INT, OutboxId UNIQUEIDENTIFIER);

INSERT @Runs (Id, JobId, ScheduledFor, FinishedOffsetSeconds, OutboxId) VALUES
  ('30000000-0000-0000-0000-000000000001', '10000000-0000-0000-0000-000000000001', DATEADD(HOUR, 2, @Yesterday), 30, '40000000-0000-0000-0000-000000000001'),
  ('30000000-0000-0000-0000-000000000002', '10000000-0000-0000-0000-000000000002', DATEADD(MINUTE, 15, @Yesterday), 10, '40000000-0000-0000-0000-000000000002');

INSERT @Runs (Id, JobId, ScheduledFor, FinishedOffsetSeconds, OutboxId)
SELECT CAST('21000000-0000-0000-00' + RIGHT(CONVERT(VARCHAR(8), CONVERT(VARBINARY(4), k.k), 2), 2) + '-0000000000' + RIGHT(CONVERT(VARCHAR(8), CONVERT(VARBINARY(4), j.B), 2), 2) AS UNIQUEIDENTIFIER),
       j.JobId,
       DATEADD(HOUR, 1, CAST(DATEADD(DAY, -((j.B + 2 * k.k) % 4), @D) AS DATETIME2(3))),
       20,
       CAST('41000000-0000-0000-00' + RIGHT(CONVERT(VARCHAR(8), CONVERT(VARBINARY(4), k.k), 2), 2) + '-0000000000' + RIGHT(CONVERT(VARCHAR(8), CONVERT(VARBINARY(4), j.B), 2), 2) AS UNIQUEIDENTIFIER)
FROM @Jobs j CROSS JOIN (VALUES (0), (1)) k(k)
WHERE j.B IS NOT NULL;

-- ---- JobScheduleSnapshot (CurrentRunId/LockedUntil NULL: no lock held) -----------------------
INSERT INTO dbo.JobScheduleSnapshot (JobId, UserId, ConcurrencyMode, ScheduleType, RepeatStepSize, RepeatStepUnit, NextRunAt, LaunchDetails, Status, Version)
SELECT j.JobId, j.UserId, j.ConcurrencyMode, j.ScheduleType, j.RepeatStepSize, j.RepeatStepUnit, j.NextRunAt, j.LaunchDetails, N'Active', 1
FROM @Jobs j
CROSS APPLY (SELECT CAST(SUBSTRING(CAST(j.JobId AS BINARY(16)), 16, 1) AS INT) % 64 AS Bucket) x
WHERE x.Bucket BETWEEN @First AND @Last
  AND NOT EXISTS (SELECT 1 FROM dbo.JobScheduleSnapshot s WHERE s.JobId = j.JobId);

-- ---- JobRun (finished historical runs) -------------------------------------------------------
INSERT INTO dbo.JobRun (Id, JobId, ScheduledFor, Status, Deadline, StartedAt, FinishedAt)
SELECT r.Id, r.JobId, r.ScheduledFor, N'Succeeded', DATEADD(MINUTE, 15, r.ScheduledFor), DATEADD(SECOND, 1, r.ScheduledFor), DATEADD(SECOND, r.FinishedOffsetSeconds, r.ScheduledFor)
FROM @Runs r
CROSS APPLY (SELECT CAST(SUBSTRING(CAST(r.JobId AS BINARY(16)), 16, 1) AS INT) % 64 AS Bucket) x
WHERE x.Bucket BETWEEN @First AND @Last
  AND NOT EXISTS (SELECT 1 FROM dbo.JobRun e WHERE e.Id = r.Id);

-- ---- JobRunOutbox (already processed; CreatedAt = ProcessedAt = ScheduledEnqueueAt = the run's ScheduledFor) ----
INSERT INTO dbo.JobRunOutbox (Id, RunId, EventType, Payload, ScheduledEnqueueAt, CreatedAt, ProcessedAt)
SELECT r.OutboxId, r.Id, N'ExecuteJob',
       N'{"runId":"' + LOWER(CONVERT(VARCHAR(36), r.Id)) + N'","jobId":"' + LOWER(CONVERT(VARCHAR(36), r.JobId))
         + N'","scheduledFor":"' + CONVERT(VARCHAR(19), r.ScheduledFor, 126)
         + N'","deadline":"' + CONVERT(VARCHAR(19), DATEADD(MINUTE, 15, r.ScheduledFor), 126)
         + N'","launchDetails":' + j.LaunchDetails + N'}',
       r.ScheduledFor, r.ScheduledFor, r.ScheduledFor
FROM @Runs r
JOIN @Jobs j ON j.JobId = r.JobId
CROSS APPLY (SELECT CAST(SUBSTRING(CAST(r.JobId AS BINARY(16)), 16, 1) AS INT) % 64 AS Bucket) x
WHERE x.Bucket BETWEEN @First AND @Last
  AND DATEDIFF(DAY, r.ScheduledFor, @D) IN (0, 1)
  AND NOT EXISTS (SELECT 1 FROM dbo.JobRunOutbox e WHERE e.Id = r.OutboxId);
GO

-- Expected for -v FirstBucket=0 LastBucket=31: JobScheduleSnapshot 35, JobRun 66, JobRunOutbox 34
-- Expected for -v FirstBucket=32 LastBucket=63: JobScheduleSnapshot 32, JobRun 64, JobRunOutbox 32
SELECT N'JobScheduleSnapshot' AS TableName, COUNT(*) AS [RowCount] FROM dbo.JobScheduleSnapshot
UNION ALL SELECT N'JobRun',       COUNT(*) FROM dbo.JobRun
UNION ALL SELECT N'JobRunOutbox', COUNT(*) FROM dbo.JobRunOutbox;
GO

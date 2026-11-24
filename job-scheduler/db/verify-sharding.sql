-- Sharding and partitioning check. Run it on a shard primary or its replica (-K ReadOnly), with that shard's bucket range:
--   sqlcmd ... -d job-orchestrator         -v FirstBucket=0  LastBucket=31 -i db/verify-sharding.sql
--   sqlcmd ... -d job-orchestrator-shard-1 -v FirstBucket=32 LastBucket=63 -i db/verify-sharding.sql
-- Read-only: it only reads tables and catalog views (table variables live in tempdb, which replicas allow).
-- Bucket of a job: CAST(SUBSTRING(CAST(JobId AS BINARY(16)), 16, 1) AS INT) % 64.
SET ANSI_NULLS ON; SET QUOTED_IDENTIFIER ON; SET NOCOUNT ON;
GO

DECLARE @First INT = $(FirstBucket), @Last INT = $(LastBucket);

-- 1. Identity
SELECT DB_NAME() AS DatabaseName, @@SERVERNAME AS ServerName,
       CAST(DATABASEPROPERTYEX(DB_NAME(), 'Updateability') AS NVARCHAR(20)) AS Updateability,
       @First AS FirstBucket, @Last AS LastBucket, SYSUTCDATETIME() AS CheckedAtUtc;

-- 2. Misplaced rows: rows whose JobId bucket is outside this shard's range. Expected 0 everywhere.
-- A JobRunOutbox row takes its JobId from its JobRun, or from the payload when the run is gone; no JobId counts as misplaced.
SELECT N'JobScheduleSnapshot' AS TableName, COUNT(*) AS TotalRows, ISNULL(SUM(IIF(x.Bucket BETWEEN @First AND @Last, 0, 1)), 0) AS MisplacedRows
FROM dbo.JobScheduleSnapshot s
CROSS APPLY (SELECT CAST(SUBSTRING(CAST(s.JobId AS BINARY(16)), 16, 1) AS INT) % 64 AS Bucket) x
UNION ALL
SELECT N'JobRun', COUNT(*), ISNULL(SUM(IIF(x.Bucket BETWEEN @First AND @Last, 0, 1)), 0)
FROM dbo.JobRun r
CROSS APPLY (SELECT CAST(SUBSTRING(CAST(r.JobId AS BINARY(16)), 16, 1) AS INT) % 64 AS Bucket) x
UNION ALL
SELECT N'JobRunOutbox', COUNT(*), ISNULL(SUM(IIF(x.Bucket BETWEEN @First AND @Last, 0, 1)), 0)
FROM dbo.JobRunOutbox o
LEFT JOIN dbo.JobRun r ON r.Id = o.RunId
CROSS APPLY (SELECT CAST(SUBSTRING(CAST(COALESCE(r.JobId, TRY_CAST(JSON_VALUE(o.Payload, '$.jobId') AS UNIQUEIDENTIFIER)) AS BINARY(16)), 16, 1) AS INT) % 64 AS Bucket) x;

-- 3. Snapshots per bucket
SELECT CAST(SUBSTRING(CAST(JobId AS BINARY(16)), 16, 1) AS INT) % 64 AS Bucket, COUNT(*) AS Snapshots
FROM dbo.JobScheduleSnapshot
GROUP BY CAST(SUBSTRING(CAST(JobId AS BINARY(16)), 16, 1) AS INT) % 64
ORDER BY Bucket;

-- 4. Partition distribution (only partitions with rows). RANGE RIGHT: partition n = [boundary n-1, boundary n).
-- PartitionNumber 1 has no lower boundary: it holds everything before the first boundary.
;WITH tbl AS (
  SELECT N'JobRun' AS TableName, N'pf_JobRun_Day' AS FunctionName, OBJECT_ID(N'dbo.JobRun') AS ObjectId
  UNION ALL SELECT N'JobRunOutbox', N'pf_JobRunOutbox_Day', OBJECT_ID(N'dbo.JobRunOutbox'))
SELECT t.TableName, p.partition_number AS PartitionNumber,
       CAST(lo.value AS DATETIME2(3)) AS LowerBoundary, CAST(hi.value AS DATETIME2(3)) AS UpperBoundary, p.rows AS [Rows]
FROM tbl t
JOIN sys.partitions p ON p.object_id = t.ObjectId AND p.index_id = 1 AND p.rows > 0
JOIN sys.partition_functions f ON f.name = t.FunctionName
LEFT JOIN sys.partition_range_values lo ON lo.function_id = f.function_id AND lo.boundary_id = p.partition_number - 1
LEFT JOIN sys.partition_range_values hi ON hi.function_id = f.function_id AND hi.boundary_id = p.partition_number
ORDER BY t.TableName, p.partition_number;

SELECT N'JobRun' AS TableName, SUM(p.rows) AS TotalRows, SUM(IIF(p.rows > 0, 1, 0)) AS PartitionsWithRows, COUNT(*) AS Partitions,
       (SELECT COUNT(*) FROM sys.partition_range_values v JOIN sys.partition_functions f ON f.function_id = v.function_id WHERE f.name = N'pf_JobRun_Day') AS Boundaries
FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'dbo.JobRun') AND p.index_id = 1
UNION ALL
SELECT N'JobRunOutbox', SUM(p.rows), SUM(IIF(p.rows > 0, 1, 0)), COUNT(*),
       (SELECT COUNT(*) FROM sys.partition_range_values v JOIN sys.partition_functions f ON f.function_id = v.function_id WHERE f.name = N'pf_JobRunOutbox_Day')
FROM sys.partitions p WHERE p.object_id = OBJECT_ID(N'dbo.JobRunOutbox') AND p.index_id = 1;

-- 5. $PARTITION agrees with where the rows are stored: Match = 1 on every line.
DECLARE @Check TABLE (TableName SYSNAME, PartitionNumber INT, Source VARCHAR(10), [Rows] BIGINT);

INSERT @Check (TableName, PartitionNumber, Source, [Rows])
SELECT N'JobRun', q.PartitionNumber, 'computed', COUNT(*)
FROM (SELECT $PARTITION.pf_JobRun_Day(ScheduledFor) AS PartitionNumber FROM dbo.JobRun) q GROUP BY q.PartitionNumber
UNION ALL
SELECT N'JobRunOutbox', q.PartitionNumber, 'computed', COUNT(*)
FROM (SELECT $PARTITION.pf_JobRunOutbox_Day(CreatedAt) AS PartitionNumber FROM dbo.JobRunOutbox) q GROUP BY q.PartitionNumber
UNION ALL
SELECT IIF(p.object_id = OBJECT_ID(N'dbo.JobRun'), N'JobRun', N'JobRunOutbox'), p.partition_number, 'stored', p.rows
FROM sys.partitions p
WHERE p.object_id IN (OBJECT_ID(N'dbo.JobRun'), OBJECT_ID(N'dbo.JobRunOutbox')) AND p.index_id = 1 AND p.rows > 0;

;WITH compared AS (
  SELECT TableName, PartitionNumber,
         SUM(IIF(Source = 'computed', [Rows], 0)) AS ComputedRows, SUM(IIF(Source = 'stored', [Rows], 0)) AS StoredRows
  FROM @Check GROUP BY TableName, PartitionNumber)
SELECT TableName, PartitionNumber, ComputedRows, StoredRows, IIF(ComputedRows = StoredRows, 1, 0) AS [Match]
FROM compared
ORDER BY TableName, PartitionNumber;

SELECT IIF(EXISTS (SELECT 1 FROM @Check GROUP BY TableName, PartitionNumber
                   HAVING SUM(IIF(Source = 'computed', [Rows], 0)) <> SUM(IIF(Source = 'stored', [Rows], 0))), N'MISMATCH', N'OK') AS PartitionCheck;
GO

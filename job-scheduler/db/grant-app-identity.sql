-- Grants the apps' user-assigned managed identity read/write access to ONE database.
-- Run it on the primary of job-details, job-orchestrator and job-orchestrator-shard-1 (the named replica inherits the user):
--   sqlcmd ... -d <database> -b -v IdentityName=id-jobscheduler-apps -i db/grant-app-identity.sql
-- Idempotent: the user is created only when missing and ALTER ROLE ... ADD MEMBER is a no-op for an existing member.
-- A missing -v variable makes sqlcmd fail, which is intended. Needs sqlcmd: it substitutes $(...) and splits on GO.
-- Must run as the Entra admin of the server: CREATE USER ... FROM EXTERNAL PROVIDER needs it.
-- The user name is the identity's resource name; Azure SQL maps it to the identity's client id.
SET ANSI_NULLS ON; SET QUOTED_IDENTIFIER ON; SET NOCOUNT ON;
GO

IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'$(IdentityName)')
    CREATE USER [$(IdentityName)] FROM EXTERNAL PROVIDER;
GO

ALTER ROLE db_datareader ADD MEMBER [$(IdentityName)];
ALTER ROLE db_datawriter ADD MEMBER [$(IdentityName)];
GO

SELECT DB_NAME() AS DatabaseName, m.name AS UserName, r.name AS RoleName
FROM sys.database_role_members rm
JOIN sys.database_principals r ON r.principal_id = rm.role_principal_id
JOIN sys.database_principals m ON m.principal_id = rm.member_principal_id
WHERE m.name = N'$(IdentityName)'
ORDER BY r.name;
GO

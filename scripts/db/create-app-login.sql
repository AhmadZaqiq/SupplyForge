-- scripts/db/create-app-login.sql
-- Idempotent. Provisions the least-privilege SQL login + database user
-- supplyforge_app:
--   db_datareader, db_datawriter, EXECUTE only -- no DDL (no db_ddladmin).
-- The application runs as supplyforge_app; schema migrations run with a
-- separate privileged connection (not this login).
--
-- Secrets are NEVER in the repo. Supply both via sqlcmd variables:
--   sqlcmd -v DatabaseName="<db>" -v SupplyForgeAppPassword="<password>"
-- Aborts if either variable is empty.

:setvar DatabaseName ""
:setvar SupplyForgeAppPassword ""

IF LEN('$(DatabaseName)') = 0
BEGIN
    THROW 50001, 'sqlcmd variable $(DatabaseName) is required', 1;
END
IF LEN('$(SupplyForgeAppPassword)') = 0
BEGIN
    THROW 50002, 'sqlcmd variable $(SupplyForgeAppPassword) is required', 1;
END

-- Server-level login: create once, idempotent.
USE master;
GO
IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'supplyforge_app')
BEGIN
    CREATE LOGIN [supplyforge_app]
        WITH PASSWORD = N'$(SupplyForgeAppPassword)', CHECK_POLICY = ON;
END
GO

-- Database-level user + least-privilege roles.
USE [$(DatabaseName)];
GO
IF NOT EXISTS (SELECT 1 FROM sys.database_principals
               WHERE name = N'supplyforge_app' AND type = 'S')
BEGIN
    CREATE USER [supplyforge_app] FOR LOGIN [supplyforge_app];
END
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.database_role_members drm
    JOIN sys.database_principals r ON r.principal_id = drm.role_principal_id AND r.name = N'db_datareader'
    JOIN sys.database_principals m ON m.principal_id = drm.member_principal_id AND m.name = N'supplyforge_app')
BEGIN
    ALTER ROLE [db_datareader] ADD MEMBER [supplyforge_app];
END
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.database_role_members drm
    JOIN sys.database_principals r ON r.principal_id = drm.role_principal_id AND r.name = N'db_datawriter'
    JOIN sys.database_principals m ON m.principal_id = drm.member_principal_id AND m.name = N'supplyforge_app')
BEGIN
    ALTER ROLE [db_datawriter] ADD MEMBER [supplyforge_app];
END
GO

-- Database-level EXECUTE (re-granting is harmless and idempotent).
GRANT EXECUTE TO [supplyforge_app];
GO

PRINT N'supplyforge_app login/user provisioned on database ' + N'$(DatabaseName)';
GO

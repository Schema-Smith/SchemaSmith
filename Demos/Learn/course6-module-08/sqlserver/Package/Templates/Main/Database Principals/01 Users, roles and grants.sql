-- Runs in each database on every deploy, before any object. Creates what is missing.
IF NOT EXISTS (SELECT * FROM sys.database_principals WHERE [name] = N'shop_app')
    CREATE USER [shop_app] FOR LOGIN [shop_app];

IF NOT EXISTS (SELECT * FROM sys.database_principals WHERE [name] = N'shop_reader' AND [type] = 'R')
    CREATE ROLE [shop_reader];

IF NOT EXISTS (SELECT * FROM sys.database_role_members m
               JOIN sys.database_principals r ON r.principal_id = m.role_principal_id
               JOIN sys.database_principals p ON p.principal_id = m.member_principal_id
               WHERE r.[name] = N'shop_reader' AND p.[name] = N'shop_app')
    ALTER ROLE [shop_reader] ADD MEMBER [shop_app];

-- A schema-scope grant covers tables that do not exist yet, so it can run before the objects.
GRANT SELECT ON SCHEMA::[dbo] TO [shop_reader];

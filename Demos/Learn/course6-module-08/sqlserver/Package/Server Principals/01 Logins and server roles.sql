-- Runs before every deploy, on the server. Creates what is missing; changes nothing that exists.
IF NOT EXISTS (SELECT * FROM sys.server_principals WHERE [name] = N'shop_app')
    CREATE LOGIN [shop_app] WITH PASSWORD = N'{{AppLoginPassword}}', CHECK_POLICY = ON;

IF NOT EXISTS (SELECT * FROM sys.server_principals WHERE [name] = N'shop_monitor' AND [type] = 'R')
    CREATE SERVER ROLE [shop_monitor];

GRANT VIEW SERVER STATE TO [shop_monitor];

IF NOT EXISTS (SELECT * FROM sys.server_role_members m
               JOIN sys.server_principals r ON r.principal_id = m.role_principal_id
               JOIN sys.server_principals p ON p.principal_id = m.member_principal_id
               WHERE r.[name] = N'shop_monitor' AND p.[name] = N'shop_app')
    ALTER SERVER ROLE [shop_monitor] ADD MEMBER [shop_app];

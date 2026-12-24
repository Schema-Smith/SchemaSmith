-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

IF OBJECT_ID('SchemaSmith.RestoreSetAsidePolicies', 'P') IS NOT NULL DROP PROCEDURE SchemaSmith.RestoreSetAsidePolicies
GO
-- Creates again the security policies a stopped deploy left off (SchemaSmith.SetAsideSecurityPolicies). A deploy holds
-- the application lock SchemaSmith_SecurityPolicyOff, shared, while its policies are off, and the server lets it go when
-- the session ends; while anyone holds it the records are a running deploy's and are left to it.
CREATE PROCEDURE SchemaSmith.RestoreSetAsidePolicies
  @WhatIf BIT = 0
AS
BEGIN
  SET NOCOUNT ON
  IF NOT EXISTS (SELECT 1 FROM SchemaSmith.SetAsideSecurityPolicies) RETURN

  DECLARE @v_Lock INT, @v_Policy NVARCHAR(300), @v_CreateSql NVARCHAR(MAX), @v_Error NVARCHAR(2048)
  EXEC @v_Lock = sp_getapplock @Resource = N'SchemaSmith_SecurityPolicyOff', @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0
  IF @v_Lock < 0 RETURN

  DECLARE policy_cursor CURSOR LOCAL STATIC FOR SELECT [PolicyName], [CreateSql] FROM SchemaSmith.SetAsideSecurityPolicies ORDER BY [PolicyName]
  OPEN policy_cursor
  FETCH NEXT FROM policy_cursor INTO @v_Policy, @v_CreateSql
  WHILE @@FETCH_STATUS = 0
  BEGIN
    BEGIN TRY
      IF OBJECT_ID(@v_Policy) IS NULL
      BEGIN
        RAISERROR('  Create again security policy %s - a stopped deploy left it off', 10, 100, @v_Policy) WITH NOWAIT
        IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_CreateSql ELSE EXEC(@v_CreateSql)
        INSERT SchemaSmith.ChangeAudit ([SessionId], [ObjectType], [ObjectName], [ActionType])
          VALUES (@@SPID, 'securityPolicy', PARSENAME(@v_Policy, 2) + '.' + PARSENAME(@v_Policy, 1), CASE WHEN @WhatIf = 1 THEN 'wouldCreate' ELSE 'created' END)
      END
      IF @WhatIf = 0 DELETE FROM SchemaSmith.SetAsideSecurityPolicies WHERE [PolicyName] = @v_Policy
    END TRY
    BEGIN CATCH
      SET @v_Error = ERROR_MESSAGE()
      RAISERROR('  WARNING: a stopped deploy left security policy %s off, and it could not be created again: %s Create it by hand, or delete its row from SchemaSmith.SetAsideSecurityPolicies if it is no longer wanted.', 10, 100, @v_Policy, @v_Error) WITH NOWAIT
    END CATCH
    FETCH NEXT FROM policy_cursor INTO @v_Policy, @v_CreateSql
  END
  CLOSE policy_cursor
  DEALLOCATE policy_cursor
  EXEC sp_releaseapplock @Resource = N'SchemaSmith_SecurityPolicyOff', @LockOwner = 'Session'
END

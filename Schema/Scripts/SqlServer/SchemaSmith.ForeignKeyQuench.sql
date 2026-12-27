-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

IF OBJECT_ID('SchemaSmith.ForeignKeyQuench', 'P') IS NOT NULL DROP PROCEDURE SchemaSmith.ForeignKeyQuench
GO
CREATE PROCEDURE SchemaSmith.ForeignKeyQuench
    @ProductName NVARCHAR(200),
    @WhatIf BIT = 0,
    -- OnlineApply has no lower-lock form for adding a foreign key, so under Prefer or Require it runs as written and says so.
    @OnlineApply VARCHAR(7) = 'OFF'
AS
DECLARE @v_CallerTransactions INT = @@TRANCOUNT
BEGIN TRY
  DECLARE @v_SQL NVARCHAR(MAX) = ''
  SET NOCOUNT ON

  RAISERROR('Add Missing Foreign Keys', 10, 100) WITH NOWAIT
  -- A declared key that is missing because another deploy's rebuild set it aside, while that deploy is still running, is
  -- that deploy's to put back, as it was: it is not added here, and the restore below names it as waiting. The keys to add
  -- are read once, in one statement, with what the set-aside records say of each: whether a key is missing, whether a
  -- record this run did not write stands for it, and how it was recorded. Whether a deploy that set keys aside is still
  -- running is decided from that read, the same way the restore decides it (see there), and the ADD and the preview's rows
  -- are built from it, without reading the records again. A record committed after the read belongs to a key that was
  -- still on its table at the read, so that key is not among those to add.
  IF OBJECT_ID('tempdb..#SchemaSmithFkToAdd') IS NOT NULL DROP TABLE #SchemaSmithFkToAdd
  SELECT f.*, [TakenOffNotForReplication] = d.[NotForReplication], [SaKeyName] = sa.[KeyName], [SaWasTrusted] = sa.[WasTrusted], [MKeyName] = m.[KeyName], [MWasTrusted] = m.[WasTrusted], [MWasEnabled] = m.[WasEnabled],
         -- Recorded disabled or not trusted by a run that stopped before putting it back, where the package does not declare
         -- that state: the key comes back enabled and trusted, and the run says so.
         [StrongerWarning] = CASE WHEN sa.[KeyName] IS NOT NULL AND m.[KeyName] IS NULL
                                       AND ((sa.[WasEnabled] = 0 AND f.[Enforced] IS NULL) OR (sa.[WasTrusted] = 0 AND f.[Validated] IS NULL))
                                  THEN 'WARNING: Foreign key ' + f.[Schema] + '.' + f.[TableName] + '.' + f.[KeyName] + ' was ' +
                                       CASE WHEN sa.[WasEnabled] = 0 THEN 'disabled' ELSE 'enabled and not trusted' END +
                                       ' when a run that stopped before putting it back set it aside; it is ' + CASE WHEN @WhatIf = 1 THEN 'to be ' ELSE '' END +
                                       'restored enabled and trusted. ' +
                                       CASE WHEN sa.[WasEnabled] = 0 THEN 'To have it disabled again, declare it with Enforced false.'
                                            ELSE 'To have it not trusted again, declare it with Validated false.' END END,
         [OthersRecord] = CAST(CASE WHEN sa.[KeyName] IS NOT NULL AND m.[KeyName] IS NULL THEN 1 ELSE 0 END AS BIT)
    INTO #SchemaSmithFkToAdd
    FROM #ForeignKeys f WITH (NOLOCK)
    LEFT JOIN SchemaSmith.RebuildSetAsideForeignKeys sa ON sa.[ForDelivery] = 0 AND sa.[ChildSchema] = SchemaSmith.fn_StripBracketWrapping(f.[Schema]) COLLATE DATABASE_DEFAULT
                                                      AND sa.[ChildTable] = SchemaSmith.fn_StripBracketWrapping(f.[TableName]) COLLATE DATABASE_DEFAULT
                                                      AND sa.[KeyName] = SchemaSmith.fn_StripBracketWrapping(f.[KeyName]) COLLATE DATABASE_DEFAULT
    LEFT JOIN SchemaSmith.RebuildSetAsideForeignKeys d ON d.[ForDelivery] = 1 AND d.[ChildSchema] = SchemaSmith.fn_StripBracketWrapping(f.[Schema]) COLLATE DATABASE_DEFAULT
                                                     AND d.[ChildTable] = SchemaSmith.fn_StripBracketWrapping(f.[TableName]) COLLATE DATABASE_DEFAULT
                                                     AND d.[KeyName] = SchemaSmith.fn_StripBracketWrapping(f.[KeyName]) COLLATE DATABASE_DEFAULT
    LEFT JOIN #SchemaSmithSetAsideThisRun m ON m.[ChildSchema] = sa.[ChildSchema] AND m.[ChildTable] = sa.[ChildTable] AND m.[KeyName] = sa.[KeyName]
                                          AND m.[ParentSchema] = sa.[ParentSchema] AND m.[ParentTable] = sa.[ParentTable]
    WHERE NOT EXISTS (SELECT *
                        FROM sys.foreign_keys sf
                        WHERE sf.[parent_object_id] = OBJECT_ID(f.[Schema] + '.' + f.[TableName])
                          AND sf.[name] = SchemaSmith.fn_StripBracketWrapping(f.[KeyName]))
       -- Under WhatIf a changed key was not really dropped, but the real run adds it back. The drop passes
       -- spell the name more than one way, so the brackets are not compared.
       OR (@WhatIf = 1 AND EXISTS (SELECT 1 FROM SchemaSmith.ChangeAudit a
                                    WHERE a.SessionId = @@SPID AND a.ActionType = 'wouldDrop' AND a.ObjectType = 'foreignKey'
                                      AND REPLACE(REPLACE(a.ObjectName, '[', ''), ']', '') COLLATE DATABASE_DEFAULT
                                        = REPLACE(REPLACE(f.[Schema] + '.' + f.[TableName] + '.' + f.[KeyName], '[', ''), ']', '') COLLATE DATABASE_DEFAULT))
  DECLARE @v_RsOthersLive BIT = 0, @v_RsLock INT, @v_RsDecided BIT = 0
  IF EXISTS (SELECT 1 FROM #SchemaSmithFkToAdd WHERE [OthersRecord] = 1)
  BEGIN
    SET @v_RsDecided = 1
    IF @WhatIf = 1
      SET @v_RsOthersLive = CASE WHEN APPLOCK_TEST('public', N'SchemaSmith_RebuildSetAside', 'Exclusive', 'Session') = 1 THEN 0 ELSE 1 END
    ELSE
    BEGIN
      EXEC @v_RsLock = sp_getapplock @Resource = N'SchemaSmith_RebuildSetAside', @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0
      IF @v_RsLock < 0 SET @v_RsOthersLive = 1
    END
  END
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Adding foreign key ' + REPLACE(REPLACE(f.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(f.[TableName], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(f.[KeyName], '''', ''''''), '%', '%%') + REPLACE(CASE WHEN RTRIM(ISNULL(f.[VariantName], '')) <> '' THEN ' (variant: ' + REPLACE(RTRIM(f.[VariantName]), '''', '''''') + ')' ELSE '' END, '%', '%%') +
                                  REPLACE(REPLACE(CASE WHEN EXISTS (SELECT 1 FROM #Tables t WITH (NOLOCK) WHERE t.[Schema] = f.[Schema] AND t.[Name] = f.[TableName] AND t.[NewTable] = 0 AND COALESCE(t.[OnlineApply], @OnlineApply) <> 'OFF') THEN ' (not covered by OnlineApply)' ELSE '' END, '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  -- WITH NOCHECK leaves the existing rows unchecked (Validated false); NOT FOR REPLICATION
                                  -- is part of the definition. Enforced is converged afterwards by ConstraintStateQuench. A key a
                                  -- table rebuild in this run set aside keeps the trust and the enabled state it had, where they are
                                  -- not declared; a key from a row this run did not write comes back
                                  -- validated and enabled.
                                  -- A key a rebuild set aside can be restored by another deploy between this look and the ADD;
                                  -- that key is the declared one, so an ADD that finds it already there skips its audit row.
                                  CASE WHEN f.[SaKeyName] IS NOT NULL AND @WhatIf = 0 THEN 'BEGIN TRY' + CHAR(13) + CHAR(10) ELSE '' END +
                                  'ALTER TABLE ' + f.[Schema] + '.' + f.[TableName] + CASE WHEN COALESCE(f.[Validated], f.[MWasTrusted], 1) = 0 THEN ' WITH NOCHECK' ELSE '' END + ' ADD CONSTRAINT ' + f.[KeyName] + ' FOREIGN KEY ' +
                                  '(' + f.[Columns] + ') REFERENCES ' + f.[RelatedTableSchema] + '.' + f.[RelatedTable] + ' (' + f.[RelatedColumns] + ')' +
                                  ' ON DELETE ' + f.[DeleteAction] +
                                  ' ON UPDATE ' + f.[UpdateAction] +
                                  CASE WHEN COALESCE(f.[NotForReplication], f.[TakenOffNotForReplication], 0) = 1 THEN ' NOT FOR REPLICATION' ELSE '' END + ';' + CHAR(13) + CHAR(10) +
                                  CASE WHEN f.[Enforced] IS NULL AND f.[MWasEnabled] = 0
                                       THEN 'ALTER TABLE ' + f.[Schema] + '.' + f.[TableName] + ' NOCHECK CONSTRAINT ' + f.[KeyName] + ';' + CHAR(13) + CHAR(10) ELSE '' END +
                                  CASE WHEN f.[StrongerWarning] IS NOT NULL
                                       THEN 'RAISERROR(''%s'', 10, 100, N''' + REPLACE(f.[StrongerWarning] COLLATE DATABASE_DEFAULT, '''', '''''') + ''') WITH NOWAIT;' + CHAR(13) + CHAR(10) ELSE '' END +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode, Detail) VALUES (@@SPID, ''foreignKey'', N''' + REPLACE((f.[Schema] + '.' + f.[TableName] + '.' + f.[KeyName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''created'', ' +
                                  CASE WHEN EXISTS (SELECT 1 FROM #Tables t WITH (NOLOCK) WHERE t.[Schema] = f.[Schema] AND t.[Name] = f.[TableName] AND t.[NewTable] = 0 AND COALESCE(t.[OnlineApply], @OnlineApply) <> 'OFF') THEN '''notCovered''' ELSE 'NULL' END +
                                  CASE WHEN f.[StrongerWarning] IS NOT NULL THEN ', ''restoredStrongerThanRecorded''' ELSE ', NULL' END + ');' +
                                  CASE WHEN f.[SaKeyName] IS NOT NULL AND @WhatIf = 0
                                       THEN CHAR(13) + CHAR(10) + 'END TRY' + CHAR(13) + CHAR(10) + 'BEGIN CATCH' + CHAR(13) + CHAR(10) +
                                            'SET @v_ss_m = ERROR_MESSAGE();' + CHAR(13) + CHAR(10) +
                                            'IF EXISTS (SELECT 1 FROM sys.foreign_keys sf WHERE sf.[parent_object_id] = OBJECT_ID(N''' + REPLACE(f.[Schema] + '.' + f.[TableName], '''', '''''') + ''') AND sf.[name] = N''' + REPLACE(SchemaSmith.fn_StripBracketWrapping(f.[KeyName]), '''', '''''') + ''')' + CHAR(13) + CHAR(10) +
                                            '  RAISERROR(''    Already in place: another deploy restored it first'', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                            -- Recorded as not trusted by a row this run did not write: added validated, and rows it once
                                            -- tolerated stop it. Say so, with the statement that adds it unvalidated.
                                            CASE WHEN f.[MKeyName] IS NULL AND f.[SaWasTrusted] = 0 AND f.[Validated] IS NULL
                                                 THEN 'ELSE IF ERROR_NUMBER() = 547' + CHAR(13) + CHAR(10) + 'BEGIN' + CHAR(13) + CHAR(10) +
                                                      'SET @v_ss_m = REPLACE(N''' + REPLACE('Foreign key ' + f.[Schema] + '.' + f.[TableName] + '.' + f.[KeyName] +
                                                          ' was not trusted when a run that stopped before putting it back set it aside. It was added trusted, and existing rows violate it. It must be dealt with before any deploy to this database can continue. ' +
                                                          'To add it unvalidated, review and run: ALTER TABLE ' + f.[Schema] + '.' + f.[TableName] + ' WITH NOCHECK ADD CONSTRAINT ' + f.[KeyName] +
                                                          ' FOREIGN KEY (' + f.[Columns] + ') REFERENCES ' + f.[RelatedTableSchema] + '.' + f.[RelatedTable] + ' (' + f.[RelatedColumns] + ')' +
                                                          ' ON DELETE ' + f.[DeleteAction] + ' ON UPDATE ' + f.[UpdateAction] + CASE WHEN ISNULL(f.[NotForReplication], 0) = 1 THEN ' NOT FOR REPLICATION' ELSE '' END +
                                                          '; then delete its row. The engine said: {engine}', '''', '''''') + ''', N''{engine}'', @v_ss_m);' + CHAR(13) + CHAR(10) +
                                                      'RAISERROR(''%s'', 16, 1, @v_ss_m);' + CHAR(13) + CHAR(10) + 'END' + CHAR(13) + CHAR(10)
                                                 ELSE '' END +
                                            'ELSE RAISERROR(''%s'', 16, 1, @v_ss_m);' + CHAR(13) + CHAR(10) + 'END CATCH;'
                                       ELSE '' END AS NVARCHAR(MAX))
                           FROM #SchemaSmithFkToAdd f
                           WHERE NOT (@v_RsOthersLive = 1 AND f.[OthersRecord] = 1)
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF CHARINDEX('@v_ss_m', @v_SQL) > 0 SET @v_SQL = 'DECLARE @v_ss_m NVARCHAR(2048);' + CHAR(13) + CHAR(10) + @v_SQL
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE EXEC(@v_SQL)
  IF @WhatIf = 1
  BEGIN
    DECLARE @v_StrongerPreview NVARCHAR(MAX) = STUFF((SELECT CHAR(13) + CHAR(10) + f.[StrongerWarning] FROM #SchemaSmithFkToAdd f
                                                      WHERE f.[StrongerWarning] IS NOT NULL AND NOT (@v_RsOthersLive = 1 AND f.[OthersRecord] = 1)
                                                      FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
    IF @v_StrongerPreview IS NOT NULL EXEC SchemaSmith.PrintWithNoWait @v_StrongerPreview
  END

  -- #363: WhatIf twin of the embedded 'foreignKey'/'created' audit above; same predicate.
  IF @WhatIf = 1
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode, Detail)
      SELECT @@SPID, 'foreignKey', f.[Schema] + '.' + f.[TableName] + '.' + f.[KeyName], 'wouldCreate',
             CASE WHEN EXISTS (SELECT 1 FROM #Tables t WITH (NOLOCK) WHERE t.[Schema] = f.[Schema] AND t.[Name] = f.[TableName] AND t.[NewTable] = 0 AND COALESCE(t.[OnlineApply], @OnlineApply) <> 'OFF') THEN 'notCovered' END,
             CASE WHEN f.[StrongerWarning] IS NOT NULL THEN 'restoredStrongerThanRecorded' END
        FROM #SchemaSmithFkToAdd f
        WHERE NOT (@v_RsOthersLive = 1 AND f.[OthersRecord] = 1)

  -- A key whose definition changed is replaced here, not dropped by ModifiedTableQuench: the drop and the add run in one
  -- transaction, so stored rows the new key refuses fail the deploy and leave the old key in force. After the add above, so that under WhatIf a key is previewed once.
  RAISERROR('Replace Changed Foreign Keys', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#SchemaSmithFkReplace') IS NOT NULL DROP TABLE #SchemaSmithFkReplace
  CREATE TABLE #SchemaSmithFkReplace ([Schema] NVARCHAR(500) COLLATE DATABASE_DEFAULT NULL, [TableName] NVARCHAR(500) COLLATE DATABASE_DEFAULT NULL, [KeyName] NVARCHAR(500) COLLATE DATABASE_DEFAULT NULL,
                                     [LiveName] NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL, [Validated] BIT NULL, [Covered] BIT NOT NULL, [AddSql] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL)
  EXEC SchemaSmith.ChangedForeignKeys @WhatIf, @OnlineApply
  SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Replacing foreign key ' + REPLACE(REPLACE(r.[Schema] + '.' + r.[TableName] + '.' + r.[KeyName], '''', ''''''), '%', '%%') + ' in one transaction' + REPLACE(REPLACE(CASE WHEN r.[Covered] = 0 THEN ' (not covered by OnlineApply)' ELSE '' END, '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                  'SET XACT_ABORT ON;' + CHAR(13) + CHAR(10) + 'BEGIN TRANSACTION;' + CHAR(13) + CHAR(10) +
                                  'ALTER TABLE ' + r.[Schema] + '.' + r.[TableName] + ' DROP CONSTRAINT ' + QUOTENAME(r.[LiveName]) + ';' + CHAR(13) + CHAR(10) +
                                  r.[AddSql] + CHAR(13) + CHAR(10) +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''foreignKey'', N''' + REPLACE((r.[Schema] + '.' + r.[TableName] + '.' + r.[KeyName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropped'');' + CHAR(13) + CHAR(10) +
                                  'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode) VALUES (@@SPID, ''foreignKey'', N''' + REPLACE((r.[Schema] + '.' + r.[TableName] + '.' + r.[KeyName]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''created'', ' + CASE WHEN r.[Covered] = 0 THEN '''notCovered''' ELSE 'NULL' END + ');' + CHAR(13) + CHAR(10) +
                                  'COMMIT TRANSACTION;' AS NVARCHAR(MAX))
                           FROM #SchemaSmithFkReplace r
                           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @WhatIf = 1 EXEC SchemaSmith.PrintWithNoWait @v_SQL ELSE IF @v_SQL IS NOT NULL EXEC(@v_SQL)
  IF @WhatIf = 1
  BEGIN
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
      SELECT @@SPID, 'foreignKey', r.[Schema] + '.' + r.[TableName] + '.' + r.[KeyName], 'wouldDrop' FROM #SchemaSmithFkReplace r
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode)
      SELECT @@SPID, 'foreignKey', r.[Schema] + '.' + r.[TableName] + '.' + r.[KeyName], 'wouldCreate', CASE WHEN r.[Covered] = 0 THEN 'notCovered' END FROM #SchemaSmithFkReplace r
  END

  -- The inbound keys a table rebuild set aside (RebuildTable). A key back on its table -- declared and added above, or
  -- re-created by hand -- is done with; one whose table is gone cannot come back. Every other one is added again as it
  -- was captured: trusted or not, enabled or not. A key this run set aside comes from this session's own copy; any other
  -- row, left by a run that stopped or written by someone else, is rebuilt only from checked parts -- every name quoted,
  -- each action from a closed list, every column a column of its table -- and one that does not check out is named and
  -- left in place. Nothing stored is run as text. One that fails stays recorded, named in the error, for the next run.
  -- A key taken off for the table data is back as declared by now, so its record is done with.
  IF @WhatIf = 0
    DELETE sa FROM SchemaSmith.RebuildSetAsideForeignKeys sa
     WHERE sa.[ForDelivery] = 1
       AND EXISTS (SELECT 1 FROM sys.foreign_keys sf WHERE sf.[parent_object_id] = OBJECT_ID(QUOTENAME(sa.[ChildSchema]) + '.' + QUOTENAME(sa.[ChildTable])) AND sf.[name] = sa.[KeyName] COLLATE DATABASE_DEFAULT)
  EXEC SchemaSmith.RestoreSetAsideForeignKeys @WhatIf, 0, @v_RsDecided, @v_RsOthersLive

  -- This session's foreign-key pass is over: what it set aside is back, or stays recorded for the next run, so the lock
  -- RebuildTable took for it goes, with any this pass took. Each acquisition counts, so each is released. Also on failure.
  IF @WhatIf = 0
  BEGIN
    DECLARE @v_RsRelease INT = 0
    WHILE APPLOCK_MODE('public', N'SchemaSmith_RebuildSetAside', 'Session') <> 'NoLock' AND @v_RsRelease < 100
    BEGIN
      EXEC sp_releaseapplock @Resource = N'SchemaSmith_RebuildSetAside', @LockOwner = 'Session'
      SET @v_RsRelease += 1
    END
  END
  SET NOCOUNT OFF
END TRY
BEGIN CATCH
  -- A unit opened under XACT_ABORT may leave its transaction doomed; nothing below can run until it is rolled back.
  -- A transaction the caller opened, as a drift check does, is the caller's to end while it can still be used.
  IF XACT_STATE() = -1 OR @@TRANCOUNT > @v_CallerTransactions ROLLBACK TRANSACTION;
  -- SchemaQuench runs the pass again after a deadlock or a lock timeout, the number or its text (DeadlockClassifier). The
  -- deploy's records are still its own until that retry ends the pass, so the lock stays; SchemaQuench releases it when
  -- the work unit ends if the retries run out. Any other error ends the pass, and the lock goes with it.
  IF @WhatIf = 0 AND NOT (ERROR_NUMBER() IN (1205, 1222) OR ERROR_MESSAGE() LIKE N'%deadlock%'
                         OR ERROR_MESSAGE() LIKE N'%Lock request time out period exceeded%')
  BEGIN
    DECLARE @v_RsReleaseOnError INT = 0
    WHILE APPLOCK_MODE('public', N'SchemaSmith_RebuildSetAside', 'Session') <> 'NoLock' AND @v_RsReleaseOnError < 100
    BEGIN
      EXEC sp_releaseapplock @Resource = N'SchemaSmith_RebuildSetAside', @LockOwner = 'Session'
      SET @v_RsReleaseOnError += 1
    END
  END
  DECLARE @v_RethrowMsg NVARCHAR(4000) = CASE WHEN ERROR_NUMBER() = 50000 THEN ERROR_MESSAGE() ELSE N'Msg ' + CAST(ERROR_NUMBER() AS NVARCHAR(10)) + N', Line ' + CAST(ERROR_LINE() AS NVARCHAR(10)) + ISNULL(N', Procedure ' + ERROR_PROCEDURE(), N'') + N': ' + ERROR_MESSAGE() END + SchemaSmith.fn_CaughtErrorHint(ERROR_NUMBER(), N'foreign keys');
  RAISERROR('%s', 16, 1, @v_RethrowMsg);
END CATCH

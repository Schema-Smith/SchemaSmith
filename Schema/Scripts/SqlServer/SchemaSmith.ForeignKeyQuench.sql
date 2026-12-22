-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

IF OBJECT_ID('SchemaSmith.ForeignKeyQuench', 'P') IS NOT NULL DROP PROCEDURE SchemaSmith.ForeignKeyQuench
GO
CREATE PROCEDURE SchemaSmith.ForeignKeyQuench
    @ProductName NVARCHAR(50),
    @WhatIf BIT = 0,
    -- OnlineApply has no lower-lock form for adding a foreign key, so under Prefer or Require it runs as written and says so.
    @OnlineApply VARCHAR(7) = 'OFF'
AS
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
  SELECT f.*, [SaKeyName] = sa.[KeyName], [SaWasTrusted] = sa.[WasTrusted], [MKeyName] = m.[KeyName], [MWasTrusted] = m.[WasTrusted], [MWasEnabled] = m.[WasEnabled],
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
    LEFT JOIN SchemaSmith.RebuildSetAsideForeignKeys sa ON sa.[ChildSchema] = SchemaSmith.fn_StripBracketWrapping(f.[Schema]) COLLATE DATABASE_DEFAULT
                                                      AND sa.[ChildTable] = SchemaSmith.fn_StripBracketWrapping(f.[TableName]) COLLATE DATABASE_DEFAULT
                                                      AND sa.[KeyName] = SchemaSmith.fn_StripBracketWrapping(f.[KeyName]) COLLATE DATABASE_DEFAULT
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
                                  CASE WHEN ISNULL(f.[NotForReplication], 0) = 1 THEN ' NOT FOR REPLICATION' ELSE '' END + ';' + CHAR(13) + CHAR(10) +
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
  -- transaction, so stored rows the new key refuses fail the deploy and leave the old key in force. Changes are found as
  -- ModifiedTableQuench found them. After the add above, so that under WhatIf a key is previewed once.
  RAISERROR('Replace Changed Foreign Keys', 10, 100) WITH NOWAIT
  IF OBJECT_ID('tempdb..#SchemaSmithFkReplace') IS NOT NULL DROP TABLE #SchemaSmithFkReplace
  SELECT f.[Schema], f.[TableName], f.[KeyName], [LiveName] = sf.[name] COLLATE DATABASE_DEFAULT, f.[Validated],
         [Covered] = CAST(CASE WHEN EXISTS (SELECT 1 FROM #Tables t WITH (NOLOCK) WHERE t.[Schema] = f.[Schema] AND t.[Name] = f.[TableName] AND t.[NewTable] = 0 AND COALESCE(t.[OnlineApply], @OnlineApply) <> 'OFF') THEN 0 ELSE 1 END AS BIT),
         [AddSql] = CAST('ALTER TABLE ' + f.[Schema] + '.' + f.[TableName] + CASE WHEN ISNULL(f.[Validated], 1) = 0 THEN ' WITH NOCHECK' ELSE '' END + ' ADD CONSTRAINT ' + f.[KeyName] + ' FOREIGN KEY ' +
                         '(' + f.[Columns] + ') REFERENCES ' + f.[RelatedTableSchema] + '.' + f.[RelatedTable] + ' (' + f.[RelatedColumns] + ')' +
                         ' ON DELETE ' + f.[DeleteAction] + ' ON UPDATE ' + f.[UpdateAction] +
                         CASE WHEN ISNULL(f.[NotForReplication], ek.[NotForReplication]) = 1 THEN ' NOT FOR REPLICATION' ELSE '' END + ';' AS NVARCHAR(MAX))
    INTO #SchemaSmithFkReplace
    FROM #ForeignKeys f WITH (NOLOCK)
    JOIN sys.foreign_keys sf ON sf.[parent_object_id] = OBJECT_ID(f.[Schema] + '.' + f.[TableName])
                            AND sf.[name] = SchemaSmith.fn_StripBracketWrapping(f.[KeyName])
    CROSS APPLY (SELECT [NotForReplication] = CAST(sf.is_not_for_replication AS INT),
                        [Script] = '(' + STUFF((SELECT ',' + QUOTENAME(COL_NAME(fc.[parent_object_id], fc.parent_column_id))
                                                  FROM sys.foreign_key_columns fc WHERE fc.[constraint_object_id] = sf.[object_id]
                                                  ORDER BY fc.constraint_column_id FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, '') + ')' +
                                   ' REFERENCES ' + QUOTENAME(OBJECT_SCHEMA_NAME(sf.referenced_object_id)) + '.' + QUOTENAME(OBJECT_NAME(sf.referenced_object_id)) + ' ' +
                                   '(' + STUFF((SELECT ',' + QUOTENAME(COL_NAME(fc.[referenced_object_id], fc.referenced_column_id))
                                                  FROM sys.foreign_key_columns fc WHERE fc.[constraint_object_id] = sf.[object_id]
                                                  ORDER BY fc.constraint_column_id FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, '') + ')' +
                                   ' ON DELETE ' + REPLACE(sf.delete_referential_action_desc, '_', ' ') COLLATE DATABASE_DEFAULT +
                                   ' ON UPDATE ' + REPLACE(sf.update_referential_action_desc, '_', ' ') COLLATE DATABASE_DEFAULT +
                                   CASE WHEN sf.is_not_for_replication = 1 THEN ' NOT FOR REPLICATION' ELSE '' END) ek
    WHERE ek.[Script] <> '(' + f.[Columns] + ') REFERENCES ' + f.[RelatedTableSchema] + '.' + f.[RelatedTable] + ' (' + f.[RelatedColumns] + ')' +
                         ' ON DELETE ' + f.[DeleteAction] + ' ON UPDATE ' + f.[UpdateAction] +
                         -- An omitted NotForReplication is the live key's, so an older package never re-creates a key for it.
                         CASE WHEN ISNULL(f.[NotForReplication], ek.[NotForReplication]) = 1 THEN ' NOT FOR REPLICATION' ELSE '' END
      -- Under WhatIf a key an earlier pass drops for another reason is still here, and is already previewed.
      AND (@WhatIf = 0 OR NOT EXISTS (SELECT 1 FROM SchemaSmith.ChangeAudit a
                                       WHERE a.SessionId = @@SPID AND a.ActionType = 'wouldDrop' AND a.ObjectType = 'foreignKey'
                                         AND REPLACE(REPLACE(a.ObjectName, '[', ''), ']', '') COLLATE DATABASE_DEFAULT
                                           = REPLACE(REPLACE(f.[Schema] + '.' + f.[TableName] + '.' + f.[KeyName], '[', ''), ']', '') COLLATE DATABASE_DEFAULT))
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
  IF EXISTS (SELECT 1 FROM SchemaSmith.RebuildSetAsideForeignKeys)
  BEGIN
    RAISERROR('Restore Foreign Keys Set Aside By A Table Rebuild', 10, 100) WITH NOWAIT
    DECLARE @v_RsSchema NVARCHAR(128), @v_RsTable NVARCHAR(128), @v_RsKey NVARCHAR(128), @v_RsParentSchema NVARCHAR(128), @v_RsParentTable NVARCHAR(128),
            @v_RsChildNames NVARCHAR(MAX), @v_RsRefNames NVARCHAR(MAX), @v_RsDelete NVARCHAR(60), @v_RsUpdate NVARCHAR(60), @v_RsNfr BIT,
            @v_RsTrusted BIT, @v_RsEnabled BIT, @v_RsChild NVARCHAR(300), @v_RsParent NVARCHAR(300), @v_RsSql NVARCHAR(MAX), @v_RsFailed NVARCHAR(MAX),
            @v_RsThisRun BIT, @v_RsRecordedUntrusted BIT, @v_RsRecordedDisabled BIT, @v_RsStronger NVARCHAR(MAX), @v_RsRecovered NVARCHAR(40), @v_RsProblem NVARCHAR(400), @v_RsChildCols NVARCHAR(MAX), @v_RsRefCols NVARCHAR(MAX), @v_RsLabel NVARCHAR(600)
    DECLARE @v_RsColumns TABLE ([Side] CHAR(1) NOT NULL, [Ordinal] INT NULL, [Name] NVARCHAR(4000) NULL)
    -- A record this run did not write may be another deploy's that is still running: every deploy that sets keys aside holds
    -- a shared lock from before it records them until its own foreign-key pass ends (RebuildTable), and puts them back
    -- itself. Its records cannot be told from a stopped run's, so while any such deploy holds that lock, records this run
    -- did not write are left to it, named, and recorded as waiting. Decided at the first such record in hand (at the declared
    -- add above, or in this loop), not before it: a record another deploy commits after a look taken earlier was written under that deploy's lock, so trying
    -- the lock when the record is in hand is what tells a running deploy's records from a stopped run's. Taken exclusively
    -- and without waiting, so once held no deploy can take the shared lock and record more; either answer holds for the
    -- rest of the loop. A preview only tests it.
    DECLARE restore_cursor CURSOR LOCAL FAST_FORWARD FOR
      SELECT [ChildSchema], [ChildTable], [KeyName], [ParentSchema], [ParentTable], [ChildColumnNames], [ReferencedColumnNames],
             [DeleteAction], [UpdateAction], [NotForReplication], [WasTrusted], [WasEnabled]
        FROM SchemaSmith.RebuildSetAsideForeignKeys
       ORDER BY [ChildSchema], [ChildTable], [KeyName]
    OPEN restore_cursor
    FETCH NEXT FROM restore_cursor INTO @v_RsSchema, @v_RsTable, @v_RsKey, @v_RsParentSchema, @v_RsParentTable, @v_RsChildNames, @v_RsRefNames,
                                        @v_RsDelete, @v_RsUpdate, @v_RsNfr, @v_RsTrusted, @v_RsEnabled
    WHILE @@FETCH_STATUS = 0
    BEGIN
      SET @v_RsChild = QUOTENAME(@v_RsSchema) + '.' + QUOTENAME(@v_RsTable)
      SET @v_RsParent = QUOTENAME(@v_RsParentSchema) + '.' + QUOTENAME(@v_RsParentTable)
      SET @v_RsLabel = ISNULL(@v_RsChild, @v_RsSchema + '.' + @v_RsTable) + '.' + ISNULL(QUOTENAME(@v_RsKey), @v_RsKey)
      SET @v_RsThisRun = 0
      IF OBJECT_ID('tempdb..#SchemaSmithSetAsideThisRun') IS NOT NULL
        SELECT TOP (1) @v_RsThisRun = 1, @v_RsChildNames = m.[ChildColumnNames], @v_RsRefNames = m.[ReferencedColumnNames],
               @v_RsDelete = m.[DeleteAction], @v_RsUpdate = m.[UpdateAction], @v_RsNfr = m.[NotForReplication],
               @v_RsTrusted = m.[WasTrusted], @v_RsEnabled = m.[WasEnabled]
          FROM #SchemaSmithSetAsideThisRun m
         WHERE m.[ChildSchema] = @v_RsSchema AND m.[ChildTable] = @v_RsTable AND m.[KeyName] = @v_RsKey
           AND m.[ParentSchema] = @v_RsParentSchema AND m.[ParentTable] = @v_RsParentTable
      -- A key from a row this run did not write comes back trusted and enabled, whatever the row says.
      SET @v_RsRecordedUntrusted = CASE WHEN @v_RsThisRun = 0 AND @v_RsTrusted = 0 THEN 1 ELSE 0 END
      SET @v_RsRecordedDisabled = CASE WHEN @v_RsThisRun = 0 AND @v_RsEnabled = 0 THEN 1 ELSE 0 END
      IF @v_RsThisRun = 0 SELECT @v_RsTrusted = 1, @v_RsEnabled = 1
      SET @v_RsRecovered = CASE WHEN @v_RsThisRun = 1 THEN N'' ELSE N' (recorded by an earlier run)' END
      IF @v_RsThisRun = 0 AND @v_RsDecided = 0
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
      IF @v_RsThisRun = 0 AND @v_RsOthersLive = 1
      BEGIN
        RAISERROR('  Foreign key %s waits: the deploy that set it aside while rebuilding a table is still running, and puts it back itself; if that deploy stops first, the next deploy does', 10, 100, @v_RsLabel) WITH NOWAIT
        INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
          VALUES (@@SPID, 'foreignKey', @v_RsLabel, 'waiting')
      END
      ELSE IF OBJECT_ID(@v_RsChild, 'U') IS NULL OR EXISTS (SELECT 1 FROM sys.foreign_keys sf WHERE sf.[parent_object_id] = OBJECT_ID(@v_RsChild) AND sf.[name] = @v_RsKey)
      BEGIN
        IF OBJECT_ID(@v_RsChild, 'U') IS NULL
          RAISERROR('  Not restoring foreign key %s on %s: the table no longer exists', 10, 100, @v_RsKey, @v_RsChild) WITH NOWAIT
        IF @WhatIf = 0
          DELETE FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [ChildSchema] = @v_RsSchema AND [ChildTable] = @v_RsTable AND [KeyName] = @v_RsKey
      END
      ELSE
      BEGIN
        -- The parts, checked: the column lists parse, number the same, and name columns of the child and of the table it
        -- references, both in this database; the actions are ones a foreign key can have.
        DELETE FROM @v_RsColumns
        SET @v_RsProblem = NULL
        BEGIN TRY
          INSERT INTO @v_RsColumns ([Side], [Ordinal], [Name])
            SELECT 'C', n.value('@i', 'int'), n.value('.', 'nvarchar(4000)') FROM (SELECT CAST(@v_RsChildNames AS XML) AS x) d CROSS APPLY d.x.nodes('/c') c(n)
          INSERT INTO @v_RsColumns ([Side], [Ordinal], [Name])
            SELECT 'R', n.value('@i', 'int'), n.value('.', 'nvarchar(4000)') FROM (SELECT CAST(@v_RsRefNames AS XML) AS x) d CROSS APPLY d.x.nodes('/c') c(n)
        END TRY
        BEGIN CATCH
          SET @v_RsProblem = 'its column lists are not lists of column names'
        END CATCH
        IF @v_RsProblem IS NULL AND (@v_RsChild IS NULL OR @v_RsParent IS NULL OR QUOTENAME(@v_RsKey) IS NULL)
          SET @v_RsProblem = 'a name in it is longer than a name can be'
        ELSE IF @v_RsProblem IS NULL AND OBJECT_ID(@v_RsParent, 'U') IS NULL
          SET @v_RsProblem = 'the table it references, ' + @v_RsParent + ', is not a table in this database'
        ELSE IF @v_RsProblem IS NULL AND (UPPER(@v_RsDelete) NOT IN ('NO ACTION', 'CASCADE', 'SET NULL', 'SET DEFAULT')
                                          OR UPPER(@v_RsUpdate) NOT IN ('NO ACTION', 'CASCADE', 'SET NULL', 'SET DEFAULT'))
          SET @v_RsProblem = 'its ON DELETE or ON UPDATE action is not one a foreign key can have'
        ELSE IF @v_RsProblem IS NULL AND (
                NOT EXISTS (SELECT 1 FROM @v_RsColumns WHERE [Side] = 'C')
             OR (SELECT COUNT(*) FROM @v_RsColumns WHERE [Side] = 'C') <> (SELECT COUNT(*) FROM @v_RsColumns WHERE [Side] = 'R')
             OR EXISTS (SELECT 1 FROM @v_RsColumns GROUP BY [Side] HAVING COUNT(DISTINCT [Ordinal]) <> COUNT(*) OR MIN([Ordinal]) <> 1 OR MAX([Ordinal]) <> COUNT(*)))
          SET @v_RsProblem = 'its column lists are not matching lists of column names'
        ELSE IF @v_RsProblem IS NULL AND EXISTS (SELECT 1 FROM @v_RsColumns c WHERE c.[Side] = 'C' AND (LEN(c.[Name]) > 128 OR COL_LENGTH(@v_RsChild, c.[Name]) IS NULL))
          SET @v_RsProblem = 'its columns are not columns of ' + @v_RsChild
        ELSE IF @v_RsProblem IS NULL AND EXISTS (SELECT 1 FROM @v_RsColumns c WHERE c.[Side] = 'R' AND (LEN(c.[Name]) > 128 OR COL_LENGTH(@v_RsParent, c.[Name]) IS NULL))
          SET @v_RsProblem = 'its referenced columns are not columns of ' + @v_RsParent
        IF @v_RsProblem IS NULL
        BEGIN
          SET @v_RsChildCols = STUFF((SELECT ',' + QUOTENAME(c.[Name]) FROM @v_RsColumns c WHERE c.[Side] = 'C' ORDER BY c.[Ordinal] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, '')
          SET @v_RsRefCols = STUFF((SELECT ',' + QUOTENAME(c.[Name]) FROM @v_RsColumns c WHERE c.[Side] = 'R' ORDER BY c.[Ordinal] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 1, '')
          SET @v_RsSql = 'ALTER TABLE ' + @v_RsChild + CASE WHEN @v_RsTrusted = 1 THEN ' WITH CHECK' ELSE ' WITH NOCHECK' END +
                         ' ADD CONSTRAINT ' + QUOTENAME(@v_RsKey) + ' FOREIGN KEY (' + @v_RsChildCols + ') REFERENCES ' + @v_RsParent + ' (' + @v_RsRefCols + ')' +
                         ' ON DELETE ' + UPPER(@v_RsDelete) + ' ON UPDATE ' + UPPER(@v_RsUpdate) + CASE WHEN @v_RsNfr = 1 THEN ' NOT FOR REPLICATION' ELSE '' END + ';' +
                         CASE WHEN @v_RsEnabled = 0 THEN ' ALTER TABLE ' + @v_RsChild + ' NOCHECK CONSTRAINT ' + QUOTENAME(@v_RsKey) + ';' ELSE '' END
        END
        -- Recorded disabled or not trusted by a run that stopped before putting it back: it comes back stronger than it was.
        -- Say so, with the state it had, the state it has now, and how to have the state it had again.
        SET @v_RsStronger = CASE WHEN @v_RsProblem IS NULL AND (@v_RsRecordedDisabled = 1 OR @v_RsRecordedUntrusted = 1)
                                 THEN 'WARNING: Foreign key ' + @v_RsLabel + ' was ' + CASE WHEN @v_RsRecordedDisabled = 1 THEN 'disabled' ELSE 'enabled and not trusted' END +
                                      ' when a run that stopped before putting it back set it aside; it is ' + CASE WHEN @WhatIf = 1 THEN 'to be ' ELSE '' END + 'restored enabled and trusted. ' +
                                      CASE WHEN @v_RsRecordedDisabled = 1
                                           THEN 'To disable it again: ALTER TABLE ' + @v_RsChild + ' NOCHECK CONSTRAINT ' + QUOTENAME(@v_RsKey) + ';'
                                           ELSE 'To make it not trusted again: ALTER TABLE ' + @v_RsChild + ' NOCHECK CONSTRAINT ' + QUOTENAME(@v_RsKey) + '; ALTER TABLE ' + @v_RsChild + ' CHECK CONSTRAINT ' + QUOTENAME(@v_RsKey) + ';' END END
        IF @v_RsProblem IS NOT NULL
          RAISERROR('WARNING: Not restoring foreign key %s recorded in SchemaSmith.RebuildSetAsideForeignKeys: %s. Its row is left in place; delete it once reviewed.',
                    10, 100, @v_RsLabel, @v_RsProblem) WITH NOWAIT
        ELSE IF @WhatIf = 1
        BEGIN
          IF @v_RsStronger IS NULL RAISERROR('  Restoring foreign key %s.%s%s', 10, 100, @v_RsChild, @v_RsKey, @v_RsRecovered) WITH NOWAIT
          EXEC SchemaSmith.PrintWithNoWait @v_RsSql
          IF @v_RsStronger IS NOT NULL RAISERROR('%s', 10, 100, @v_RsStronger) WITH NOWAIT
          INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
            VALUES (@@SPID, 'foreignKey', @v_RsChild + '.' + QUOTENAME(@v_RsKey), 'wouldCreate', CASE WHEN @v_RsStronger IS NOT NULL THEN 'restoredStrongerThanRecorded' END)
        END
        ELSE
        BEGIN
          -- XACT_ABORT for the claim and the ADD: a command stopped by the client's timeout then rolls the transaction back,
          -- where without it the transaction stayed open, holding its locks, until the connection closed.
          DECLARE @v_RsXactAbort BIT = CASE WHEN (@@OPTIONS & 16384) = 16384 THEN 1 ELSE 0 END
          SET XACT_ABORT ON
          BEGIN TRY
            -- Claimed before the ADD: the records were read once, and another deploy may have cleared this one since -- a key
            -- its product removed among them. A failed ADD rolls the claim back, so the record stays for the next run.
            BEGIN TRANSACTION
            DELETE FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [ChildSchema] = @v_RsSchema AND [ChildTable] = @v_RsTable AND [KeyName] = @v_RsKey
            IF @@ROWCOUNT > 0
            BEGIN
              IF @v_RsStronger IS NULL RAISERROR('  Restoring foreign key %s.%s%s', 10, 100, @v_RsChild, @v_RsKey, @v_RsRecovered) WITH NOWAIT
              EXEC(@v_RsSql)
              IF @v_RsStronger IS NOT NULL RAISERROR('%s', 10, 100, @v_RsStronger) WITH NOWAIT
              INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
                VALUES (@@SPID, 'foreignKey', @v_RsChild + '.' + QUOTENAME(@v_RsKey), 'created', CASE WHEN @v_RsStronger IS NOT NULL THEN 'restoredStrongerThanRecorded' END)
            END
            COMMIT TRANSACTION
            IF @v_RsXactAbort = 0 SET XACT_ABORT OFF
          END TRY
          BEGIN CATCH
            IF XACT_STATE() <> 0 ROLLBACK TRANSACTION
            IF @v_RsXactAbort = 0 SET XACT_ABORT OFF
            -- The rebuilt table does not have the key this one references yet (1776, often with 1750): the run that set
            -- it aside stopped before its index pass, and this may be another product's deploy. The record waits for the
            -- run that puts that key back.
            IF ERROR_NUMBER() IN (1776, 1750) AND NOT EXISTS (SELECT 1 FROM sys.foreign_keys sf WHERE sf.[parent_object_id] = OBJECT_ID(@v_RsChild) AND sf.[name] = @v_RsKey)
              RAISERROR('  Foreign key %s.%s waits: the table it references has no key for it yet', 10, 100, @v_RsChild, @v_RsKey) WITH NOWAIT
            -- Another deploy in this database can restore the same key, or drop its table, between the look above and the
            -- ADD. Either way there is nothing left to restore, and this deploy does not fail for it.
            ELSE IF OBJECT_ID(@v_RsChild) IS NULL
                 OR EXISTS (SELECT 1 FROM sys.foreign_keys sf WHERE sf.[parent_object_id] = OBJECT_ID(@v_RsChild) AND sf.[name] = @v_RsKey)
              DELETE FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [ChildSchema] = @v_RsSchema AND [ChildTable] = @v_RsTable AND [KeyName] = @v_RsKey
            ELSE IF ERROR_NUMBER() = 547 AND @v_RsRecordedUntrusted = 1
              SET @v_RsFailed = ISNULL(@v_RsFailed + '; ', '') + @v_RsLabel + ' was not trusted when a run that stopped before putting it back set it aside. '
                                + 'It was added trusted, and existing rows violate it. It must be dealt with before any deploy to this database can continue. To add it unvalidated, review and run: '
                                + REPLACE(@v_RsSql, ' WITH CHECK ADD CONSTRAINT ', ' WITH NOCHECK ADD CONSTRAINT ') + ' then delete its row (' + ERROR_MESSAGE() + ')'
            ELSE
              SET @v_RsFailed = ISNULL(@v_RsFailed + '; ', '') + @v_RsChild + '.' + QUOTENAME(@v_RsKey) + ' (' + ERROR_MESSAGE() + ')'
          END CATCH
        END
      END
      FETCH NEXT FROM restore_cursor INTO @v_RsSchema, @v_RsTable, @v_RsKey, @v_RsParentSchema, @v_RsParentTable, @v_RsChildNames, @v_RsRefNames,
                                          @v_RsDelete, @v_RsUpdate, @v_RsNfr, @v_RsTrusted, @v_RsEnabled
    END
    CLOSE restore_cursor
    DEALLOCATE restore_cursor
    IF @v_RsFailed IS NOT NULL
      RAISERROR('Foreign keys set aside by a table rebuild could not be restored, and stay recorded for the next run: %s. To give one up, delete its row from SchemaSmith.RebuildSetAsideForeignKeys.', 16, 1, @v_RsFailed)
  END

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
  IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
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

-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

IF OBJECT_ID('SchemaSmith.RestoreSetAsideForeignKeys', 'P') IS NOT NULL DROP PROCEDURE SchemaSmith.RestoreSetAsideForeignKeys
GO
-- Puts back the foreign keys recorded in SchemaSmith.RebuildSetAsideForeignKeys. ForeignKeyQuench calls it for all of them;
-- SchemaQuench calls it with @AfterFailure = 1 when a deploy fails after taking keys off. @v_RsDecided and
-- @v_RsOthersLive carry in whether the caller has already decided that another deploy which set keys aside is running.
CREATE PROCEDURE SchemaSmith.RestoreSetAsideForeignKeys
    @WhatIf BIT = 0,
    @AfterFailure BIT = 0,
    @v_RsDecided BIT = 0,
    @v_RsOthersLive BIT = 0
AS
BEGIN
  SET NOCOUNT ON
  IF EXISTS (SELECT 1 FROM SchemaSmith.RebuildSetAsideForeignKeys)
  BEGIN
    IF @AfterFailure = 1
      RAISERROR('Put Back Foreign Keys Taken Off Before The Deploy Failed', 10, 100) WITH NOWAIT
    ELSE
      RAISERROR('Restore Foreign Keys Set Aside By A Table Rebuild', 10, 100) WITH NOWAIT
    DECLARE @v_RsSchema NVARCHAR(128), @v_RsTable NVARCHAR(128), @v_RsKey NVARCHAR(128), @v_RsParentSchema NVARCHAR(128), @v_RsParentTable NVARCHAR(128),
            @v_RsChildNames NVARCHAR(MAX), @v_RsRefNames NVARCHAR(MAX), @v_RsDelete NVARCHAR(60), @v_RsUpdate NVARCHAR(60), @v_RsNfr BIT,
            @v_RsTrusted BIT, @v_RsEnabled BIT, @v_RsChild NVARCHAR(300), @v_RsParent NVARCHAR(300), @v_RsSql NVARCHAR(MAX), @v_RsFailed NVARCHAR(MAX),
            @v_RsThisRun BIT, @v_RsRecordedUntrusted BIT, @v_RsRecordedDisabled BIT, @v_RsStronger NVARCHAR(MAX), @v_RsRecovered NVARCHAR(40), @v_RsProblem NVARCHAR(400), @v_RsChildCols NVARCHAR(MAX), @v_RsRefCols NVARCHAR(MAX), @v_RsLabel NVARCHAR(600), @v_RsForDelivery BIT,
            @v_RsLock INT, @v_RsNotValidated NVARCHAR(MAX), @v_RsFrom NVARCHAR(MAX), @v_RsBreaks INT, @v_RsDeclared BIT, @v_RsAdded BIT, @v_RsGivenUp BIT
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
             [DeleteAction], [UpdateAction], [NotForReplication], [WasTrusted], [WasEnabled], [ForDelivery]
        FROM SchemaSmith.RebuildSetAsideForeignKeys
       ORDER BY [ChildSchema], [ChildTable], [KeyName]
    OPEN restore_cursor
    FETCH NEXT FROM restore_cursor INTO @v_RsSchema, @v_RsTable, @v_RsKey, @v_RsParentSchema, @v_RsParentTable, @v_RsChildNames, @v_RsRefNames,
                                        @v_RsDelete, @v_RsUpdate, @v_RsNfr, @v_RsTrusted, @v_RsEnabled, @v_RsForDelivery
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
      -- The deploy forgets these in ModifiedTableQuench; a preview has them listed there.
      SET @v_RsGivenUp = 0
      IF @WhatIf = 1 AND OBJECT_ID('tempdb..#SchemaSmithSetAsideGivenUp') IS NOT NULL
        SELECT @v_RsGivenUp = 1 FROM #SchemaSmithSetAsideGivenUp g WHERE g.[ChildSchema] = @v_RsSchema AND g.[ChildTable] = @v_RsTable AND g.[KeyName] = @v_RsKey
      IF @v_RsGivenUp = 1
        RAISERROR('  Not restoring foreign key %s, which the package does not declare', 10, 100, @v_RsLabel) WITH NOWAIT
      ELSE IF @v_RsThisRun = 0 AND @v_RsOthersLive = 1
      BEGIN
        DECLARE @v_RsWhile NVARCHAR(40)
        SET @v_RsWhile = CASE WHEN @v_RsForDelivery = 1 THEN 'writing table data' ELSE 'rebuilding a table' END
        RAISERROR('  Foreign key %s waits: the deploy that set it aside while %s is still running, and puts it back itself; if that deploy stops first, the next deploy does', 10, 100, @v_RsLabel, @v_RsWhile) WITH NOWAIT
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
        -- This deploy took the key off for a change and removed a column it uses: it is gone with the column.
        IF @v_RsThisRun = 1 AND @AfterFailure = 0 AND @WhatIf = 0 AND @v_RsProblem LIKE '%columns are not columns of %'
        BEGIN
          RAISERROR('  Foreign key %s is gone with a column of it that this deploy removed', 10, 100, @v_RsLabel) WITH NOWAIT
          DELETE FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [ChildSchema] = @v_RsSchema AND [ChildTable] = @v_RsTable AND [KeyName] = @v_RsKey
        END
        ELSE IF @v_RsProblem IS NOT NULL
          RAISERROR('WARNING: Not restoring foreign key %s recorded in SchemaSmith.RebuildSetAsideForeignKeys: %s. Its row is left in place; delete it once reviewed.',
                    10, 100, @v_RsLabel, @v_RsProblem) WITH NOWAIT
        ELSE IF @WhatIf = 1
        BEGIN
          IF @v_RsStronger IS NULL RAISERROR('  Restoring foreign key %s.%s%s', 10, 100, @v_RsChild, @v_RsKey, @v_RsRecovered) WITH NOWAIT
          EXEC SchemaSmith.PrintWithNoWait @v_RsSql
          IF @v_RsStronger IS NOT NULL RAISERROR('%s', 10, 100, @v_RsStronger) WITH NOWAIT
          INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
            VALUES (@@SPID, 'foreignKey', @v_RsChild + '.' + QUOTENAME(@v_RsKey), 'wouldCreate', CASE WHEN @v_RsStronger IS NOT NULL THEN 'restoredStrongerThanRecorded' END)
          -- The deploy adds the key with its rows checked, so the preview looks at them. Not for a key declared as not
          -- validated, nor for one the package declares over other columns, which is not this one.
          SELECT @v_RsDeclared = 0, @v_RsAdded = 0
          SELECT @v_RsDeclared = 1,
                 @v_RsAdded = CASE WHEN COALESCE(f.[Validated], 1) = 1
                                    AND OBJECT_ID(f.[RelatedTableSchema] + '.' + f.[RelatedTable]) = OBJECT_ID(@v_RsParent)
                                    AND REPLACE(REPLACE(REPLACE(f.[Columns], '[', ''), ']', ''), ' ', '') = REPLACE(REPLACE(REPLACE(@v_RsChildCols, '[', ''), ']', ''), ' ', '') COLLATE DATABASE_DEFAULT
                                    AND REPLACE(REPLACE(REPLACE(f.[RelatedColumns], '[', ''), ']', ''), ' ', '') = REPLACE(REPLACE(REPLACE(@v_RsRefCols, '[', ''), ']', ''), ' ', '') COLLATE DATABASE_DEFAULT
                                   THEN 1 ELSE 0 END
            FROM #ForeignKeys f
           WHERE SchemaSmith.fn_StripBracketWrapping(f.[Schema]) = @v_RsSchema COLLATE DATABASE_DEFAULT AND SchemaSmith.fn_StripBracketWrapping(f.[TableName]) = @v_RsTable COLLATE DATABASE_DEFAULT
             AND SchemaSmith.fn_StripBracketWrapping(f.[KeyName]) = @v_RsKey COLLATE DATABASE_DEFAULT
          IF @v_RsDeclared = 0 OR @v_RsAdded = 1
          BEGIN
            SET @v_RsFrom = ' FROM ' + @v_RsChild + ' c WHERE ' +
                            STUFF((SELECT ' AND c.' + QUOTENAME(c.[Name]) + ' IS NOT NULL' FROM @v_RsColumns c WHERE c.[Side] = 'C' ORDER BY c.[Ordinal] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 5, '') +
                            ' AND NOT EXISTS (SELECT 1 FROM ' + @v_RsParent + ' p WHERE ' +
                            STUFF((SELECT ' AND p.' + QUOTENAME(r.[Name]) + ' = c.' + QUOTENAME(c.[Name]) FROM @v_RsColumns c JOIN @v_RsColumns r ON r.[Side] = 'R' AND r.[Ordinal] = c.[Ordinal]
                                    WHERE c.[Side] = 'C' ORDER BY c.[Ordinal] FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 5, '') + ')'
            SET @v_RsBreaks = 2
            SET @v_RsSql = 'SELECT @breaks = CASE WHEN EXISTS (SELECT 1' + @v_RsFrom + ') THEN 1 ELSE 0 END'
            BEGIN TRY
              EXEC sp_executesql @v_RsSql, N'@breaks INT OUTPUT', @breaks = @v_RsBreaks OUTPUT
            END TRY
            BEGIN CATCH
              SET @v_RsBreaks = 2
            END CATCH
            SET @v_RsNotValidated = CASE WHEN @v_RsBreaks = 2 THEN 'WARNING: The stored rows of foreign key ' + @v_RsLabel + ' could not be read. To find rows it would refuse: '
                                         WHEN @v_RsBreaks = 0 THEN NULL
                                         WHEN @v_RsDeclared = 0 AND @v_RsForDelivery = 1
                                         THEN 'WARNING: The deploy would put back foreign key ' + @v_RsLabel + ', not validated, over stored rows that have no matching row in ' + @v_RsParent + '. Correct them. To find them: '
                                         ELSE 'WARNING: The deploy would fail. Foreign key ' + @v_RsLabel + ' cannot go back over stored rows that have no matching row in ' + @v_RsParent + '. Correct them. To find them: ' END
                                    + 'SELECT c.*' + @v_RsFrom + ';'
            IF @v_RsNotValidated IS NOT NULL RAISERROR('%s', 10, 100, @v_RsNotValidated) WITH NOWAIT
            IF @v_RsBreaks = 1 AND NOT (@v_RsDeclared = 0 AND @v_RsForDelivery = 1)
              INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
              VALUES (@@SPID, 'foreignKey', @v_RsChild + '.' + QUOTENAME(@v_RsKey), 'wouldFail', LEFT('Stored rows have no matching row in ' + @v_RsParent, 400))
          END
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
            BEGIN
              IF @AfterFailure = 1
                RAISERROR('WARNING: Foreign key %s.%s is off until a later deploy reaches its foreign-key step, which puts it back: the deploy failed while the table it references has no key for it', 10, 100, @v_RsChild, @v_RsKey) WITH NOWAIT
              ELSE
                RAISERROR('WARNING: Foreign key %s.%s is off, because the table it references has no key for it. The next deploy after it has one adds it; to give it up, delete its row from SchemaSmith.RebuildSetAsideForeignKeys', 10, 100, @v_RsChild, @v_RsKey) WITH NOWAIT
            END
            -- Another deploy in this database can restore the same key, or drop its table, between the look above and the
            -- ADD. Either way there is nothing left to restore, and this deploy does not fail for it.
            ELSE IF OBJECT_ID(@v_RsChild) IS NULL
                 OR EXISTS (SELECT 1 FROM sys.foreign_keys sf WHERE sf.[parent_object_id] = OBJECT_ID(@v_RsChild) AND sf.[name] = @v_RsKey)
              DELETE FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [ChildSchema] = @v_RsSchema AND [ChildTable] = @v_RsTable AND [KeyName] = @v_RsKey
            -- Rows written before the deploy failed break it: it comes back without a check of the rows, as it still guards
            -- every row written from now on, and the run says so. Noted in ExpressionMap, so the next deploy validates it
            -- (ConstraintStateQuench); not a NOT FOR REPLICATION key, which the engine never trusts.
            ELSE IF ERROR_NUMBER() = 547 AND (@v_RsForDelivery = 1 OR @AfterFailure = 1)
            BEGIN
              BEGIN TRY
                SET XACT_ABORT ON
                BEGIN TRANSACTION
                DELETE FROM SchemaSmith.RebuildSetAsideForeignKeys WHERE [ChildSchema] = @v_RsSchema AND [ChildTable] = @v_RsTable AND [KeyName] = @v_RsKey
                SET @v_RsSql = REPLACE(@v_RsSql, ' WITH CHECK ADD CONSTRAINT ', ' WITH NOCHECK ADD CONSTRAINT ')
                EXEC(@v_RsSql)
                IF @v_RsNfr = 0
                BEGIN
                  DELETE FROM SchemaSmith.ExpressionMap
                   WHERE [ObjectSchema] = @v_RsSchema AND [ObjectTable] = @v_RsTable AND [ObjectKind] = 'CONSTRAINT' AND [ObjectName] = @v_RsKey AND [Slot] = 'validation'
                  INSERT INTO SchemaSmith.ExpressionMap ([ObjectSchema], [ObjectTable], [ObjectKind], [ObjectName], [Slot], [AuthoredText], [CanonicalText], [PlatformName], [EngineVersion], [UpdatedUtc])
                    VALUES (@v_RsSchema, @v_RsTable, 'CONSTRAINT', @v_RsKey, 'validation', 'pending', '', 'SqlServer', CONVERT(VARCHAR(50), SERVERPROPERTY('ProductVersion')), SYSUTCDATETIME())
                END
                INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
                  VALUES (@@SPID, 'foreignKey', @v_RsChild + '.' + QUOTENAME(@v_RsKey), 'created', 'restoredNotValidated')
                COMMIT TRANSACTION
                IF @v_RsXactAbort = 0 SET XACT_ABORT OFF
                SET @v_RsNotValidated = 'WARNING: Foreign key ' + @v_RsLabel + ' is back as it was before this deploy, and not validated: stored rows break it' + CASE WHEN @v_RsNfr = 0
                                        THEN ', and every deploy that declares this key fails until they fit. Once they do, the next deploy validates it, or run: ALTER TABLE '
                                        ELSE '. Once they fit, check them with: ALTER TABLE ' END
                                        + @v_RsChild + ' WITH CHECK CHECK CONSTRAINT ' + QUOTENAME(@v_RsKey) + ';'
                RAISERROR('%s', 10, 100, @v_RsNotValidated) WITH NOWAIT
              END TRY
              BEGIN CATCH
                IF XACT_STATE() <> 0 ROLLBACK TRANSACTION
                IF @v_RsXactAbort = 0 SET XACT_ABORT OFF
                SET @v_RsFailed = ISNULL(@v_RsFailed + '; ', '') + @v_RsLabel + ' (' + ERROR_MESSAGE() + ')'
              END CATCH
            END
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
                                          @v_RsDelete, @v_RsUpdate, @v_RsNfr, @v_RsTrusted, @v_RsEnabled, @v_RsForDelivery
    END
    CLOSE restore_cursor
    DEALLOCATE restore_cursor
    IF @v_RsFailed IS NOT NULL
      RAISERROR('Foreign keys set aside by a table rebuild or for the table data could not be restored, and stay recorded for the next run: %s. To give one up, delete its row from SchemaSmith.RebuildSetAsideForeignKeys.', 16, 1, @v_RsFailed)
  END
END

-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

IF OBJECT_ID('SchemaSmith.SetAsideForeignKeysForDelivery', 'P') IS NOT NULL DROP PROCEDURE SchemaSmith.SetAsideForeignKeysForDelivery
GO
-- A package's rows fit its foreign keys as declared, and a key whose definition changed can refuse them until ForeignKeyQuench
-- replaces it, after the table data. So such a key comes off here, recorded for a deploy that fails to put back
-- (RestoreSetAsideForeignKeys), and ForeignKeyQuench adds it as declared.
-- @Delivered names the tables that take rows, as <r><t s="schema" n="table"/></r>: a key between two others keeps its place.
-- NULL when scripts write rows too, as nothing says which tables they touch.
CREATE PROCEDURE SchemaSmith.SetAsideForeignKeysForDelivery
    @WhatIf BIT = 0,
    @OnlineApply VARCHAR(7) = 'OFF',
    @Delivered NVARCHAR(MAX) = NULL
AS
DECLARE @v_CallerTransactions INT = @@TRANCOUNT
BEGIN TRY
  SET NOCOUNT ON
  DECLARE @v_SQL NVARCHAR(MAX), @v_Tables XML = CAST(@Delivered AS XML), @v_Lock INT
  IF OBJECT_ID('tempdb..#SchemaSmithFkReplace') IS NOT NULL DROP TABLE #SchemaSmithFkReplace
  CREATE TABLE #SchemaSmithFkReplace ([Schema] NVARCHAR(500) COLLATE DATABASE_DEFAULT NULL, [TableName] NVARCHAR(500) COLLATE DATABASE_DEFAULT NULL, [KeyName] NVARCHAR(500) COLLATE DATABASE_DEFAULT NULL,
                                     [LiveName] NVARCHAR(128) COLLATE DATABASE_DEFAULT NOT NULL, [Validated] BIT NULL, [Covered] BIT NOT NULL, [AddSql] NVARCHAR(MAX) COLLATE DATABASE_DEFAULT NULL)
  EXEC SchemaSmith.ChangedForeignKeys @WhatIf, @OnlineApply

  IF OBJECT_ID('tempdb..#DeliverySetAsideKeys') IS NOT NULL DROP TABLE #DeliverySetAsideKeys
  SELECT [ChildSchema] = OBJECT_SCHEMA_NAME(fk.parent_object_id) COLLATE DATABASE_DEFAULT, [ChildTable] = OBJECT_NAME(fk.parent_object_id) COLLATE DATABASE_DEFAULT,
         [KeyName] = fk.[name] COLLATE DATABASE_DEFAULT,
         [ParentSchema] = OBJECT_SCHEMA_NAME(fk.referenced_object_id) COLLATE DATABASE_DEFAULT, [ParentTable] = OBJECT_NAME(fk.referenced_object_id) COLLATE DATABASE_DEFAULT,
         [ChildColumnNames] = CAST((SELECT fkc.constraint_column_id AS [@i], COL_NAME(fkc.parent_object_id, fkc.parent_column_id) AS [text()]
                                      FROM sys.foreign_key_columns fkc WHERE fkc.constraint_object_id = fk.[object_id]
                                     ORDER BY fkc.constraint_column_id FOR XML PATH('c')) AS NVARCHAR(MAX)),
         [ReferencedColumnNames] = CAST((SELECT fkc.constraint_column_id AS [@i], COL_NAME(fkc.referenced_object_id, fkc.referenced_column_id) AS [text()]
                                           FROM sys.foreign_key_columns fkc WHERE fkc.constraint_object_id = fk.[object_id]
                                          ORDER BY fkc.constraint_column_id FOR XML PATH('c')) AS NVARCHAR(MAX)),
         [DeleteAction] = CAST(REPLACE(fk.delete_referential_action_desc, '_', ' ') AS NVARCHAR(60)) COLLATE DATABASE_DEFAULT,
         [UpdateAction] = CAST(REPLACE(fk.update_referential_action_desc, '_', ' ') AS NVARCHAR(60)) COLLATE DATABASE_DEFAULT,
         [NotForReplication] = CAST(fk.is_not_for_replication AS BIT),
         [WasTrusted] = CAST(CASE WHEN fk.is_not_trusted = 1 THEN 0 ELSE 1 END AS BIT),
         [WasEnabled] = CAST(CASE WHEN fk.is_disabled = 1 THEN 0 ELSE 1 END AS BIT),
         [Audited] = r.[Schema] + '.' + r.[TableName] + '.' + r.[KeyName]
    INTO #DeliverySetAsideKeys
    FROM #SchemaSmithFkReplace r
    JOIN sys.foreign_keys fk ON fk.parent_object_id = OBJECT_ID(r.[Schema] + '.' + r.[TableName]) AND fk.[name] = r.[LiveName] COLLATE DATABASE_DEFAULT
   WHERE @Delivered IS NULL
      OR EXISTS (SELECT 1 FROM @v_Tables.nodes('/r/t') x(t)
                  WHERE (x.t.value('@s', 'NVARCHAR(128)') COLLATE DATABASE_DEFAULT = OBJECT_SCHEMA_NAME(fk.parent_object_id) COLLATE DATABASE_DEFAULT
                         AND x.t.value('@n', 'NVARCHAR(128)') COLLATE DATABASE_DEFAULT = OBJECT_NAME(fk.parent_object_id) COLLATE DATABASE_DEFAULT)
                     OR (x.t.value('@s', 'NVARCHAR(128)') COLLATE DATABASE_DEFAULT = OBJECT_SCHEMA_NAME(fk.referenced_object_id) COLLATE DATABASE_DEFAULT
                         AND x.t.value('@n', 'NVARCHAR(128)') COLLATE DATABASE_DEFAULT = OBJECT_NAME(fk.referenced_object_id) COLLATE DATABASE_DEFAULT))

  IF EXISTS (SELECT 1 FROM #DeliverySetAsideKeys)
  BEGIN
    RAISERROR('Take Changed Foreign Keys Off For The Table Data', 10, 100) WITH NOWAIT
    SELECT @v_SQL = STUFF((SELECT CHAR(13) + CHAR(10) + CAST('RAISERROR(''  Taking foreign key ' + REPLACE(REPLACE(k.[Audited], '''', ''''''), '%', '%%') +
                                    ' off until the table data is in; it is then added as declared'', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
                                    'ALTER TABLE ' + QUOTENAME(k.[ChildSchema]) + '.' + QUOTENAME(k.[ChildTable]) + ' DROP CONSTRAINT ' + QUOTENAME(k.[KeyName]) + ';' + CHAR(13) + CHAR(10) +
                                    'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail) VALUES (@@SPID, ''foreignKey'', N''' +
                                    REPLACE(k.[Audited], '''', '''''') + ''', ''dropped'', ''forTableData'');' AS NVARCHAR(MAX))
                             FROM #DeliverySetAsideKeys k
                             FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
    IF @WhatIf = 1
    BEGIN
      EXEC SchemaSmith.PrintWithNoWait @v_SQL
      INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
        SELECT @@SPID, 'foreignKey', k.[Audited], 'wouldDrop', 'forTableData' FROM #DeliverySetAsideKeys k
    END
    ELSE
    BEGIN
      -- Held until the foreign-key pass ends, as a table rebuild holds it: it tells another deploy that these records are a
      -- running deploy's.
      IF APPLOCK_MODE('public', N'SchemaSmith_RebuildSetAside', 'Session') = 'NoLock'
      BEGIN
        EXEC @v_Lock = sp_getapplock @Resource = N'SchemaSmith_RebuildSetAside', @LockMode = 'Shared', @LockOwner = 'Session'
        IF @v_Lock < 0
          RAISERROR('The deploy stopped before the table data: it waited for another deploy in this database that was putting back foreign keys it had set aside, until the lock timeout ran out. Run again once that deploy finishes.', 16, 1)
      END
      SET XACT_ABORT ON
      BEGIN TRANSACTION
      DELETE s FROM SchemaSmith.RebuildSetAsideForeignKeys s
       WHERE EXISTS (SELECT 1 FROM #DeliverySetAsideKeys k WHERE k.[ChildSchema] = s.[ChildSchema] AND k.[ChildTable] = s.[ChildTable] AND k.[KeyName] = s.[KeyName])
      INSERT INTO SchemaSmith.RebuildSetAsideForeignKeys ([ChildSchema], [ChildTable], [KeyName], [ParentSchema], [ParentTable], [ChildColumnNames],
                                                          [ReferencedColumnNames], [DeleteAction], [UpdateAction], [NotForReplication], [WasTrusted], [WasEnabled], [Declared], [ForDelivery])
        SELECT [ChildSchema], [ChildTable], [KeyName], [ParentSchema], [ParentTable], [ChildColumnNames],
               [ReferencedColumnNames], [DeleteAction], [UpdateAction], [NotForReplication], [WasTrusted], [WasEnabled], 1, 1
          FROM #DeliverySetAsideKeys
      DELETE m FROM #SchemaSmithSetAsideThisRun m
       WHERE EXISTS (SELECT 1 FROM #DeliverySetAsideKeys k WHERE k.[ChildSchema] = m.[ChildSchema] AND k.[ChildTable] = m.[ChildTable] AND k.[KeyName] = m.[KeyName])
      INSERT INTO #SchemaSmithSetAsideThisRun ([ChildSchema], [ChildTable], [KeyName], [ParentSchema], [ParentTable], [ChildColumnNames],
                                               [ReferencedColumnNames], [DeleteAction], [UpdateAction], [NotForReplication], [WasTrusted], [WasEnabled])
        SELECT [ChildSchema], [ChildTable], [KeyName], [ParentSchema], [ParentTable], [ChildColumnNames],
               [ReferencedColumnNames], [DeleteAction], [UpdateAction], [NotForReplication], [WasTrusted], [WasEnabled]
          FROM #DeliverySetAsideKeys
      EXEC(@v_SQL)
      COMMIT TRANSACTION
      SET XACT_ABORT OFF
    END
  END
  SET NOCOUNT OFF
END TRY
BEGIN CATCH
  -- A transaction the caller opened, as a drift check does, is the caller's to end while it can still be used.
  IF XACT_STATE() = -1 OR @@TRANCOUNT > @v_CallerTransactions ROLLBACK TRANSACTION;
  SET XACT_ABORT OFF
  DECLARE @v_RethrowMsg NVARCHAR(4000) = CASE WHEN ERROR_NUMBER() = 50000 THEN ERROR_MESSAGE() ELSE N'Msg ' + CAST(ERROR_NUMBER() AS NVARCHAR(10)) + N', Line ' + CAST(ERROR_LINE() AS NVARCHAR(10)) + ISNULL(N', Procedure ' + ERROR_PROCEDURE(), N'') + N': ' + ERROR_MESSAGE() END + SchemaSmith.fn_CaughtErrorHint(ERROR_NUMBER(), N'taking foreign keys off for the table data')
  RAISERROR('%s', 16, 1, @v_RethrowMsg);
END CATCH

-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

IF OBJECT_ID('SchemaSmith.RecordForeignKeysComingOff', 'P') IS NOT NULL DROP PROCEDURE SchemaSmith.RecordForeignKeysComingOff
GO
-- Records the foreign keys the caller is about to drop for a column or index change (#SchemaSmithKeysComingOff, by object id)
-- in SchemaSmith.RebuildSetAsideForeignKeys, under the lock a table rebuild takes for the same records. ForeignKeyQuench puts
-- them back; when the deploy fails before it, RestoreSetAsideForeignKeys does. A key the package declares is recorded
-- ForDelivery: it is added as declared, and its old form comes back only if that fails.
CREATE PROCEDURE SchemaSmith.RecordForeignKeysComingOff
AS
BEGIN
  SET NOCOUNT ON
  IF NOT EXISTS (SELECT 1 FROM #SchemaSmithKeysComingOff) RETURN
  IF OBJECT_ID('tempdb..#ChangeSetAsideKeys') IS NOT NULL DROP TABLE #ChangeSetAsideKeys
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
         [Declared] = CAST(CASE WHEN EXISTS (SELECT 1 FROM #ForeignKeys f WITH (NOLOCK)
                                              WHERE SchemaSmith.fn_StripBracketWrapping(f.[Schema]) = OBJECT_SCHEMA_NAME(fk.parent_object_id) COLLATE DATABASE_DEFAULT
                                                AND SchemaSmith.fn_StripBracketWrapping(f.[TableName]) = OBJECT_NAME(fk.parent_object_id) COLLATE DATABASE_DEFAULT
                                                AND SchemaSmith.fn_StripBracketWrapping(f.[KeyName]) = fk.[name] COLLATE DATABASE_DEFAULT) THEN 1 ELSE 0 END AS BIT)
    INTO #ChangeSetAsideKeys
    FROM #SchemaSmithKeysComingOff k
    JOIN sys.foreign_keys fk ON fk.[object_id] = k.[KeyId]
  IF APPLOCK_MODE('public', N'SchemaSmith_RebuildSetAside', 'Session') = 'NoLock'
  BEGIN
    DECLARE @v_ChangeSetAsideLock INT
    EXEC @v_ChangeSetAsideLock = sp_getapplock @Resource = N'SchemaSmith_RebuildSetAside', @LockMode = 'Shared', @LockOwner = 'Session'
    IF @v_ChangeSetAsideLock < 0
    BEGIN
      RAISERROR('The column changes stopped before their keys came off: they waited for another deploy in this database that was putting back foreign keys a table rebuild had set aside, until the lock timeout ran out. Run again once that deploy finishes.', 16, 1)
      RETURN
    END
  END
  DELETE s FROM SchemaSmith.RebuildSetAsideForeignKeys s
   WHERE EXISTS (SELECT 1 FROM #ChangeSetAsideKeys k WHERE k.[ChildSchema] = s.[ChildSchema] AND k.[ChildTable] = s.[ChildTable] AND k.[KeyName] = s.[KeyName])
  INSERT INTO SchemaSmith.RebuildSetAsideForeignKeys ([ChildSchema], [ChildTable], [KeyName], [ParentSchema], [ParentTable], [ChildColumnNames],
                                                      [ReferencedColumnNames], [DeleteAction], [UpdateAction], [NotForReplication], [WasTrusted], [WasEnabled], [Declared], [ForDelivery])
    SELECT [ChildSchema], [ChildTable], [KeyName], [ParentSchema], [ParentTable], [ChildColumnNames],
           [ReferencedColumnNames], [DeleteAction], [UpdateAction], [NotForReplication], [WasTrusted], [WasEnabled], [Declared], [Declared]
      FROM #ChangeSetAsideKeys
  IF OBJECT_ID('tempdb..#ColumnPassForeignKeys') IS NOT NULL
    INSERT #ColumnPassForeignKeys ([ChildSchema], [ChildTable], [KeyName]) SELECT [ChildSchema], [ChildTable], [KeyName] FROM #ChangeSetAsideKeys
  IF OBJECT_ID('tempdb..#SchemaSmithSetAsideThisRun') IS NOT NULL
  BEGIN
    DELETE m FROM #SchemaSmithSetAsideThisRun m
     WHERE EXISTS (SELECT 1 FROM #ChangeSetAsideKeys k WHERE k.[ChildSchema] = m.[ChildSchema] AND k.[ChildTable] = m.[ChildTable] AND k.[KeyName] = m.[KeyName])
    INSERT INTO #SchemaSmithSetAsideThisRun ([ChildSchema], [ChildTable], [KeyName], [ParentSchema], [ParentTable], [ChildColumnNames],
                                             [ReferencedColumnNames], [DeleteAction], [UpdateAction], [NotForReplication], [WasTrusted], [WasEnabled])
      SELECT [ChildSchema], [ChildTable], [KeyName], [ParentSchema], [ParentTable], [ChildColumnNames],
             [ReferencedColumnNames], [DeleteAction], [UpdateAction], [NotForReplication], [WasTrusted], [WasEnabled]
        FROM #ChangeSetAsideKeys
  END
END

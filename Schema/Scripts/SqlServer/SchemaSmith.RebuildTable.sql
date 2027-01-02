-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- Replaces one table with a table built to the DECLARED definition, carrying its rows across:
-- refuse-if-blocked, capture the identity counter, set inbound foreign keys aside, create a shadow, copy,
-- reseed, swap, drop the old one. Nothing in here decides WHEN a rebuild should happen -- the caller
-- decides that and calls this; the procedure is also directly callable, which is what makes it testable
-- before any decision path exists.
--
-- The new table gets the keys, checks and own foreign keys of the old one as they are (ScriptKeysForRebuild), so no row
-- that breaks one gets in before the later steps. What the package declares differently, and every other index and named
-- default, is theirs to make.
--
-- Reads the declared definition from #Columns / #Tables, so it MUST be called after
-- ParseTableJsonIntoTempTables has run in the caller's scope -- the same contract every quench
-- procedure already has. Called with no parse in scope it refuses rather than reading a stale or absent
-- working set.
--
-- Everything destructive runs inside ONE transaction with XACT_ABORT ON. See the transaction comment
-- below for exactly what a mid-flight failure leaves behind.
IF OBJECT_ID('SchemaSmith.RebuildTable', 'P') IS NOT NULL DROP PROCEDURE SchemaSmith.RebuildTable
GO
CREATE PROCEDURE SchemaSmith.RebuildTable
  @p_Schema NVARCHAR(128),
  @p_Table NVARCHAR(128),
  @p_WhatIf BIT = 0,
  @p_DropUndeclaredKeys BIT = 0,
  @p_DropUnknownIndexes BIT = 0,
  @p_DropIndexesRemovedFromProduct BIT = 1,
  @p_DropUndeclaredChecks BIT = 1,
  @p_DropUndeclaredStatistics BIT = 1
AS
BEGIN
  SET NOCOUNT ON

  DECLARE @v_CrLf NCHAR(2) = CHAR(13) + CHAR(10)

  -- Callers pass names in either form ('dbo' from a catalog read, '[dbo]' from #Tables), so normalize
  -- once: strip to the raw name for sp_rename / catalog lookups, and bracket-wrap for emitted DDL.
  DECLARE @v_SchemaRaw NVARCHAR(128) = SchemaSmith.fn_StripBracketWrapping(LTRIM(RTRIM(ISNULL(@p_Schema, '')))),
          @v_TableRaw NVARCHAR(128) = SchemaSmith.fn_StripBracketWrapping(LTRIM(RTRIM(ISNULL(@p_Table, ''))))
  DECLARE @v_SchemaBr NVARCHAR(300) = SchemaSmith.fn_SafeBracketWrap(@v_SchemaRaw),
          @v_TableBr NVARCHAR(300) = SchemaSmith.fn_SafeBracketWrap(@v_TableRaw)
  DECLARE @v_Qualified NVARCHAR(600) = @v_SchemaBr + '.' + @v_TableBr
  DECLARE @v_ObjectId INT = OBJECT_ID(@v_Qualified, 'U')

  ----------------------------------------------------------------------------------------------------
  -- 1. REFUSE WHEN BLOCKED -- before any DDL, and in WhatIf too.
  --
  -- fn_RebuildBlockedReason names the live state a shadow copy would silently destroy (temporal history,
  -- a CDC capture instance, a replication article's identity, a Change Tracking baseline). A WhatIf
  -- preview that hid the refusal would tell the operator a rebuild is available on a table where it can
  -- never be, so the refusal fires in both modes. Shape mirrors the Always Encrypted refusal in
  -- ModifiedTableQuench.sql: name the table, name the state, point at Before/After migration scripts.
  ----------------------------------------------------------------------------------------------------
  DECLARE @v_BlockedReason NVARCHAR(4000) = SchemaSmith.fn_RebuildBlockedReason(@v_SchemaRaw, @v_TableRaw)
  IF @v_BlockedReason IS NOT NULL
  BEGIN
    -- These three are declared in the package; what the copy cannot do is build them.
    IF @v_BlockedReason IN ('the table is memory-optimized', 'the table is a graph node table', 'the table is a graph edge table', 'the table stores FILESTREAM data')
      RAISERROR('Table rebuild refused for %s.%s: %s. A rebuild replaces the table with a shadow copy built as an ordinary disk table, which cannot carry that -- the copy would discard it and no re-deploy could put it back. Move this table with Before/After migration scripts.', 16, 1, @v_SchemaBr, @v_TableBr, @v_BlockedReason)
    -- The package can switch these two on again; what is gone for good is what they recorded.
    ELSE IF @v_BlockedReason IN ('Change Data Capture is enabled', 'Change Tracking is enabled')
    BEGIN
      DECLARE @v_Setting NVARCHAR(30) = CASE WHEN @v_BlockedReason = 'Change Tracking is enabled' THEN 'EnableChangeTracking' ELSE 'EnableCDC' END
      RAISERROR('Table rebuild refused for %s.%s: %s. A rebuild replaces the table with a shadow copy, and the changes it has recorded live outside the schema package -- the copy discards them and no re-deploy can put them back. Switch it off in a Before script if they may go: where the package sets %s to true, the same deploy switches it on again. Or move this table with Before/After migration scripts.', 16, 1, @v_SchemaBr, @v_TableBr, @v_BlockedReason, @v_Setting)
    END
    ELSE
      RAISERROR('Table rebuild refused for %s.%s: %s. A rebuild replaces the table with a shadow copy, and that state lives outside the schema package -- the copy discards it and no re-deploy can put it back. Move this table with Before/After migration scripts, or clear the blocking state first and re-run.', 16, 1, @v_SchemaBr, @v_TableBr, @v_BlockedReason)
    RETURN
  END

  ----------------------------------------------------------------------------------------------------
  -- 2. CONTRACT AND SAFETY REFUSALS -- all before any DDL, all in both modes.
  ----------------------------------------------------------------------------------------------------

  -- No parsed working set in scope. Reaching the copy without one would build a shadow from nothing.
  IF OBJECT_ID('tempdb..#Columns') IS NULL OR OBJECT_ID('tempdb..#Tables') IS NULL
  BEGIN
    RAISERROR('Table rebuild refused for %s.%s: SchemaSmith.RebuildTable was called with no parsed table definition in scope. It reads the declared column set from the #Columns / #Tables temp tables that ParseTableJsonIntoTempTables populates, so it must be called from a scope where that parse has already run.', 16, 1, @v_SchemaBr, @v_TableBr)
    RETURN
  END

  IF @v_ObjectId IS NULL
  BEGIN
    RAISERROR('Table rebuild refused: %s does not exist as a table. There is nothing to rebuild. If this table is mid-rename, the rename pass has to land before a rebuild can be considered.', 16, 1, @v_Qualified)
    RETURN
  END

  IF NOT EXISTS (SELECT 1 FROM #Tables t WITH (NOLOCK) WHERE t.[Schema] = @v_SchemaBr AND t.[Name] = @v_TableBr)
  BEGIN
    RAISERROR('Table rebuild refused for %s: the parsed working set carries no declaration for this table. Rebuilding to a definition that is not in the package would replace the table with an empty one.', 16, 1, @v_Qualified)
    RETURN
  END

  -- An UNAPPLIED TABLE RENAME. The package renames [OldName] -> [Name]; if BOTH names resolve to live
  -- tables the rename has not happened (or has been re-declared), and rebuilding the destination would
  -- act on the wrong table while the source still holds rows. Refuse rather than pick one.
  IF EXISTS (SELECT 1 FROM #Tables t WITH (NOLOCK)
               WHERE t.[Schema] = @v_SchemaBr AND t.[Name] = @v_TableBr
                 AND RTRIM(ISNULL(t.[OldName], '')) NOT IN ('', '[]')
                 AND OBJECT_ID(@v_SchemaBr + '.' + t.[OldName], 'U') IS NOT NULL
                 -- Declared again, the old name is another table's now.
                 AND NOT EXISTS (SELECT 1 FROM #Tables o WITH (NOLOCK) WHERE o.[Schema] = t.[Schema] AND o.[Name] = t.[OldName]))
  BEGIN
    RAISERROR('Table rebuild refused for %s: the package declares an OldName that still resolves to a live table, so a table rename is pending. Let the rename land first -- rebuilding now would copy from the wrong table.', 16, 1, @v_Qualified)
    RETURN
  END

  -- An UNAPPLIED COLUMN RENAME. The copy matches columns BY CURRENT NAME. A column declared under its
  -- new name whose data still lives under [OldName] would match nothing, and the rebuild would drop that
  -- column's data with no error at all. This is the quietest data-loss shape in the whole procedure, so
  -- it is refused outright rather than guessed at.
  IF EXISTS (SELECT 1 FROM #Columns c WITH (NOLOCK)
               WHERE c.[Schema] = @v_SchemaBr AND c.[TableName] = @v_TableBr
                 AND RTRIM(ISNULL(c.[OldName], '')) NOT IN ('', '[]')
                 AND COLUMNPROPERTY(@v_ObjectId, SchemaSmith.fn_StripBracketWrapping(c.[OldName]), 'ColumnId') IS NOT NULL
                 AND COLUMNPROPERTY(@v_ObjectId, SchemaSmith.fn_StripBracketWrapping(c.[ColumnName]), 'ColumnId') IS NULL)
  BEGIN
    RAISERROR('Table rebuild refused for %s: a declared column carries an OldName that still exists on the live table under that old name, so a column rename is pending. The copy matches columns by their current name and would silently discard that column''s data. Let the rename land first.', 16, 1, @v_Qualified)
    RETURN
  END

  -- ALWAYS ENCRYPTED. The server holds no Column Master Key, so it cannot re-encrypt; a server-side
  -- INSERT ... SELECT across encrypted columns is not something this procedure can guarantee, and the
  -- failure mode of guessing wrong is ciphertext written under the wrong scheme. Refuse, matching the
  -- ModifiedTableQuench refusal, and send the operator to a client-side copy.
  IF EXISTS (SELECT 1 FROM #Columns c WITH (NOLOCK)
               WHERE c.[Schema] = @v_SchemaBr AND c.[TableName] = @v_TableBr
                 AND RTRIM(ISNULL(c.[EncryptionType], 'NONE')) <> 'NONE')
  BEGIN
    RAISERROR('Table rebuild refused for %s: the declared definition contains Always Encrypted columns, and a shadow copy would have to move ciphertext server-side on a standard (non-enclave) server. Use Before/After migration scripts to rebuild this table and copy the data client-side over a Column Encryption Setting=Enabled connection.', 16, 1, @v_Qualified)
    RETURN
  END

  -- INBOUND FOREIGN KEYS. Every key another table holds against this one comes off before the swap (step 6 says why)
  -- and is set aside in SchemaSmith.RebuildSetAsideForeignKeys, which ForeignKeyQuench reads to put each one back in the
  -- state it was in. A key this package declares comes back from its declaration. One it does not declare -- another
  -- product's, or one a DBA added -- comes back from what was captured here, which needs the rebuilt table to still
  -- have what it references: the columns, unchanged, under a declared primary key or unique constraint over exactly
  -- those columns. When it would not, the rebuild is refused here, naming the key, before anything is dropped.
  -- A key of the table to itself that the new table gets is not one of them.
  IF OBJECT_ID('tempdb..#RebuildCarriedForeignKeys') IS NOT NULL DROP TABLE #RebuildCarriedForeignKeys
  CREATE TABLE #RebuildCarriedForeignKeys ([ObjectId] INT NOT NULL PRIMARY KEY)
  DECLARE @v_KeysSql NVARCHAR(MAX)
  EXEC SchemaSmith.ScriptKeysForRebuild @ObjectId = @v_ObjectId, @SchemaBr = @v_SchemaBr, @TableBr = @v_TableBr, @Script = @v_KeysSql OUTPUT
  IF OBJECT_ID('tempdb..#RebuildInboundKeys') IS NOT NULL DROP TABLE #RebuildInboundKeys
  SELECT [ChildSchema] = OBJECT_SCHEMA_NAME(fk.parent_object_id) COLLATE DATABASE_DEFAULT,
         [ChildTable] = OBJECT_NAME(fk.parent_object_id) COLLATE DATABASE_DEFAULT,
         [KeyName] = fk.[name] COLLATE DATABASE_DEFAULT,
         -- The key as its parts, read from the catalog: column names as <c i="n">name</c>, each action as the catalog
         -- names it. The restore quotes every name and takes the actions from a closed list, so nothing stored is run as text.
         [ChildColumnNames] = CAST((SELECT fkc.constraint_column_id AS [@i], COL_NAME(fkc.parent_object_id, fkc.parent_column_id) AS [text()]
                                      FROM sys.foreign_key_columns fkc WHERE fkc.constraint_object_id = fk.[object_id]
                                     ORDER BY fkc.constraint_column_id FOR XML PATH('c')) AS NVARCHAR(MAX)),
         [ReferencedColumnNames] = CAST((SELECT fkc.constraint_column_id AS [@i], COL_NAME(fkc.referenced_object_id, fkc.referenced_column_id) AS [text()]
                                           FROM sys.foreign_key_columns fkc WHERE fkc.constraint_object_id = fk.[object_id]
                                          ORDER BY fkc.constraint_column_id FOR XML PATH('c')) AS NVARCHAR(MAX)),
         [DeleteAction] = CAST(REPLACE(fk.delete_referential_action_desc, '_', ' ') AS NVARCHAR(60)) COLLATE DATABASE_DEFAULT,
         [UpdateAction] = CAST(REPLACE(fk.update_referential_action_desc, '_', ' ') AS NVARCHAR(60)) COLLATE DATABASE_DEFAULT,
         [NotForReplication] = CAST(fk.is_not_for_replication AS BIT),
         [ReferencedColumns] = CAST(STUFF((SELECT ', ' + QUOTENAME(COL_NAME(fkc.referenced_object_id, fkc.referenced_column_id))
                                             FROM sys.foreign_key_columns fkc WHERE fkc.constraint_object_id = fk.[object_id]
                                            ORDER BY fkc.constraint_column_id FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '') AS NVARCHAR(MAX)),
         [WasTrusted] = CAST(CASE WHEN fk.is_not_trusted = 1 THEN 0 ELSE 1 END AS BIT),
         [WasEnabled] = CAST(CASE WHEN fk.is_disabled = 1 THEN 0 ELSE 1 END AS BIT),
         [Declared] = CAST(0 AS BIT),
         [Need] = CAST(NULL AS NVARCHAR(400))
    INTO #RebuildInboundKeys
    FROM sys.foreign_keys fk
    WHERE fk.referenced_object_id = @v_ObjectId AND NOT EXISTS (SELECT 1 FROM #RebuildCarriedForeignKeys r WHERE r.[ObjectId] = fk.[object_id])

  IF EXISTS (SELECT 1 FROM #RebuildInboundKeys)
  BEGIN
    IF OBJECT_ID('tempdb..#ForeignKeys') IS NOT NULL
      UPDATE k SET [Declared] = 1
        FROM #RebuildInboundKeys k
       WHERE EXISTS (SELECT 1 FROM #ForeignKeys f WITH (NOLOCK)
                      WHERE SchemaSmith.fn_StripBracketWrapping(f.[Schema]) = k.[ChildSchema]
                        AND SchemaSmith.fn_StripBracketWrapping(f.[TableName]) = k.[ChildTable]
                        AND SchemaSmith.fn_StripBracketWrapping(f.[KeyName]) = k.[KeyName])

    -- A key the rest of this step drops anyway is not one to put back: one on a table the step drops for leaving the
    -- package, and one the package does not declare on a table it does (ModifiedTableQuench drops those after the rebuilds).
    -- The rebuild still drops it with the others; it is neither refused for nor set aside.
    IF OBJECT_ID('tempdb..#TablesRemovedFromProduct') IS NOT NULL
      DELETE k FROM #RebuildInboundKeys k
       WHERE k.[Declared] = 0
         AND EXISTS (SELECT 1 FROM #TablesRemovedFromProduct r WITH (NOLOCK)
                      WHERE SchemaSmith.fn_StripBracketWrapping(r.[Schema]) = k.[ChildSchema]
                        AND SchemaSmith.fn_StripBracketWrapping(r.[TableName]) = k.[ChildTable])
    IF @p_DropUndeclaredKeys = 1 AND OBJECT_ID('tempdb..#Tables') IS NOT NULL
      DELETE k FROM #RebuildInboundKeys k
       WHERE k.[Declared] = 0
         AND EXISTS (SELECT 1 FROM #Tables t WITH (NOLOCK)
                      WHERE SchemaSmith.fn_StripBracketWrapping(t.[Schema]) = k.[ChildSchema]
                        AND SchemaSmith.fn_StripBracketWrapping(t.[Name]) = k.[ChildTable]
                        AND ISNULL(t.[DropForeignKeysRemovedFromProduct], 1) = 1)

    IF OBJECT_ID('tempdb..#RebuildInboundKeyColumns') IS NOT NULL DROP TABLE #RebuildInboundKeyColumns
    SELECT [ChildSchema] = OBJECT_SCHEMA_NAME(fk.parent_object_id) COLLATE DATABASE_DEFAULT,
           [ChildTable] = OBJECT_NAME(fk.parent_object_id) COLLATE DATABASE_DEFAULT,
           [KeyName] = fk.[name] COLLATE DATABASE_DEFAULT,
           [ColumnName] = COL_NAME(fkc.referenced_object_id, fkc.referenced_column_id) COLLATE DATABASE_DEFAULT
      INTO #RebuildInboundKeyColumns
      FROM sys.foreign_keys fk
      JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.[object_id]
     WHERE fk.referenced_object_id = @v_ObjectId

    -- The declared keys the rebuilt table will have, as column sets: the primary key and the unfiltered unique ones.
    IF OBJECT_ID('tempdb..#RebuildDeclaredKeyColumns') IS NOT NULL DROP TABLE #RebuildDeclaredKeyColumns
    CREATE TABLE #RebuildDeclaredKeyColumns ([IndexName] NVARCHAR(500) COLLATE DATABASE_DEFAULT, [ColumnName] NVARCHAR(500) COLLATE DATABASE_DEFAULT)
    IF OBJECT_ID('tempdb..#Indexes') IS NOT NULL
      INSERT INTO #RebuildDeclaredKeyColumns ([IndexName], [ColumnName])
        SELECT i.[IndexName],
               SchemaSmith.fn_StripBracketWrapping(CASE WHEN UPPER(v.[Item] COLLATE Latin1_General_BIN2) LIKE '% DESC' THEN RTRIM(LEFT(v.[Item], LEN(v.[Item]) - 5))
                                                        WHEN UPPER(v.[Item] COLLATE Latin1_General_BIN2) LIKE '% ASC' THEN RTRIM(LEFT(v.[Item], LEN(v.[Item]) - 4))
                                                        ELSE v.[Item] END)
          FROM #Indexes i WITH (NOLOCK)
          CROSS APPLY SchemaSmith.fn_SplitList(i.[IndexColumns], ',') l
          CROSS APPLY (SELECT [Item] = LTRIM(RTRIM(l.[value]))) v
         WHERE i.[Schema] = @v_SchemaBr AND i.[TableName] = @v_TableBr
           AND (ISNULL(i.[PrimaryKey], 0) = 1 OR ISNULL(i.[Unique], 0) = 1 OR ISNULL(i.[UniqueConstraint], 0) = 1)
           AND RTRIM(ISNULL(i.[FilterExpression], '')) = ''

    UPDATE k SET [Need] = 'every referenced column to stay declared'
      FROM #RebuildInboundKeys k
     WHERE k.[Declared] = 0
       AND EXISTS (SELECT 1 FROM #RebuildInboundKeyColumns kc
                    WHERE kc.[ChildSchema] = k.[ChildSchema] AND kc.[ChildTable] = k.[ChildTable] AND kc.[KeyName] = k.[KeyName]
                      AND NOT EXISTS (SELECT 1 FROM #Columns c WITH (NOLOCK)
                                       WHERE c.[Schema] = @v_SchemaBr AND c.[TableName] = @v_TableBr
                                         AND SchemaSmith.fn_StripBracketWrapping(c.[ColumnName]) = kc.[ColumnName]))

    UPDATE k SET [Need] = 'a declared primary key or unique constraint over exactly (' + k.[ReferencedColumns] + ')'
      FROM #RebuildInboundKeys k
     WHERE k.[Declared] = 0 AND k.[Need] IS NULL
       AND NOT EXISTS (SELECT 1 FROM (SELECT DISTINCT [IndexName] FROM #RebuildDeclaredKeyColumns) d
                        WHERE (SELECT COUNT(*) FROM #RebuildDeclaredKeyColumns dc WHERE dc.[IndexName] = d.[IndexName])
                            = (SELECT COUNT(*) FROM #RebuildInboundKeyColumns kc
                                WHERE kc.[ChildSchema] = k.[ChildSchema] AND kc.[ChildTable] = k.[ChildTable] AND kc.[KeyName] = k.[KeyName])
                          AND NOT EXISTS (SELECT 1 FROM #RebuildInboundKeyColumns kc
                                           WHERE kc.[ChildSchema] = k.[ChildSchema] AND kc.[ChildTable] = k.[ChildTable] AND kc.[KeyName] = k.[KeyName]
                                             AND NOT EXISTS (SELECT 1 FROM #RebuildDeclaredKeyColumns dc
                                                              WHERE dc.[IndexName] = d.[IndexName] AND dc.[ColumnName] = kc.[ColumnName])))

    IF OBJECT_ID('tempdb..#ColumnChanges') IS NOT NULL
      UPDATE k SET [Need] = 'the referenced columns to keep their current definition'
        FROM #RebuildInboundKeys k
       WHERE k.[Declared] = 0 AND k.[Need] IS NULL
         AND EXISTS (SELECT 1 FROM #RebuildInboundKeyColumns kc
                      JOIN #ColumnChanges cc WITH (NOLOCK) ON cc.[Schema] = @v_SchemaBr AND cc.[TableName] = @v_TableBr
                                                          AND SchemaSmith.fn_StripBracketWrapping(cc.[ColumnName]) = kc.[ColumnName]
                                                          AND cc.[DefinitionChanged] = 1
                      -- A column that only becomes an identity keeps its type, so the key fits it as before.
                      JOIN #Columns dc WITH (NOLOCK) ON dc.[Schema] = cc.[Schema] AND dc.[TableName] = cc.[TableName] AND dc.[ColumnName] = cc.[ColumnName]
                      JOIN sys.columns lc ON lc.[object_id] = @v_ObjectId AND lc.[name] COLLATE DATABASE_DEFAULT = kc.[ColumnName]
                      CROSS APPLY SchemaSmith.fn_DeclaredColumnOptions(dc.[DataType]) op
                      WHERE NOT (op.[IsIdentity] = 1 AND lc.is_identity = 0 AND lc.is_computed = 0
                                 -- A case-sensitive database knows a system type by its lower-case name only.
                                 AND COALESCE(TYPE_ID(op.[TypeOnly]), TYPE_ID(LOWER(op.[TypeOnly] COLLATE Latin1_General_BIN2)), 0) = lc.user_type_id)
                        AND kc.[ChildSchema] = k.[ChildSchema] AND kc.[ChildTable] = k.[ChildTable] AND kc.[KeyName] = k.[KeyName])

    DECLARE @v_UnrestorableKey NVARCHAR(300), @v_UnrestorableChild NVARCHAR(600), @v_UnrestorableNeed NVARCHAR(400)
    SELECT TOP 1 @v_UnrestorableKey = QUOTENAME(k.[KeyName]), @v_UnrestorableChild = QUOTENAME(k.[ChildSchema]) + '.' + QUOTENAME(k.[ChildTable]), @v_UnrestorableNeed = k.[Need]
      FROM #RebuildInboundKeys k
     WHERE k.[Need] IS NOT NULL
     ORDER BY k.[ChildSchema], k.[ChildTable], k.[KeyName]
    IF @v_UnrestorableKey IS NOT NULL
    BEGIN
      RAISERROR('Table rebuild refused for %s: foreign key %s on %s references it and is not declared in this package. A rebuild sets such keys aside and restores them afterwards, which needs %s. Declare the key in the package that owns %s, or drop the key in a Before script and create it again in an After script.', 16, 1, @v_Qualified, @v_UnrestorableKey, @v_UnrestorableChild, @v_UnrestorableNeed, @v_UnrestorableChild)
      RETURN
    END
  END

  -- A DECLARED FILESTREAM COLUMN. The create path withholds one until its ROWGUIDCOL unique key exists
  -- (FileStreamColumnQuench); a shadow created with it fails, so the rebuild is refused before it starts.
  IF EXISTS (SELECT 1 FROM #Columns c WITH (NOLOCK)
               WHERE c.[Schema] = @v_SchemaBr AND c.[TableName] = @v_TableBr AND ISNULL(c.[FileStream], 0) = 1)
  BEGIN
    RAISERROR('Table rebuild refused for %s: the declared definition has a FILESTREAM column. The shadow copy cannot be created with one -- SQL Server needs the ROWGUIDCOL unique key to exist first. Change this table with Before/After migration scripts.', 16, 1, @v_Qualified)
    RETURN
  END

  -- AN INDEX THE PACKAGE DOES NOT DECLARE (Paul, 2026-11-10). The shadow gets the declared indexes only, so one the deploy
  -- keeps -- an unknown index with DropUnknownIndexes off, or one the product no longer declares with
  -- DropIndexesRemovedFromProduct off -- would be lost. Re-creating it could put it over a column the rebuild changes or
  -- drops, so the rebuild is refused by name instead of losing it.
  IF OBJECT_ID('tempdb..#RebuildDeclaredIndexNames') IS NOT NULL DROP TABLE #RebuildDeclaredIndexNames
  CREATE TABLE #RebuildDeclaredIndexNames ([Name] NVARCHAR(500) COLLATE DATABASE_DEFAULT)
  IF OBJECT_ID('tempdb..#Indexes') IS NOT NULL
    INSERT INTO #RebuildDeclaredIndexNames SELECT SchemaSmith.fn_StripBracketWrapping([IndexName]) FROM #Indexes WITH (NOLOCK) WHERE [Schema] = @v_SchemaBr AND [TableName] = @v_TableBr
  IF OBJECT_ID('tempdb..#XmlIndexes') IS NOT NULL
    INSERT INTO #RebuildDeclaredIndexNames SELECT SchemaSmith.fn_StripBracketWrapping([IndexName]) FROM #XmlIndexes WITH (NOLOCK) WHERE [Schema] = @v_SchemaBr AND [TableName] = @v_TableBr
  IF OBJECT_ID('tempdb..#SpatialIndexes') IS NOT NULL
    INSERT INTO #RebuildDeclaredIndexNames SELECT SchemaSmith.fn_StripBracketWrapping([IndexName]) FROM #SpatialIndexes WITH (NOLOCK) WHERE [Schema] = @v_SchemaBr AND [TableName] = @v_TableBr
  IF OBJECT_ID('tempdb..#JsonIndexes') IS NOT NULL
    INSERT INTO #RebuildDeclaredIndexNames SELECT SchemaSmith.fn_StripBracketWrapping([IndexName]) FROM #JsonIndexes WITH (NOLOCK) WHERE [Schema] = @v_SchemaBr AND [TableName] = @v_TableBr
  IF OBJECT_ID('tempdb..#RebuildRemovedIndexNames') IS NOT NULL DROP TABLE #RebuildRemovedIndexNames
  CREATE TABLE #RebuildRemovedIndexNames ([Name] NVARCHAR(500) COLLATE DATABASE_DEFAULT)
  IF OBJECT_ID('tempdb..#IndexesRemovedFromProduct') IS NOT NULL
    INSERT INTO #RebuildRemovedIndexNames SELECT SchemaSmith.fn_StripBracketWrapping([IndexName]) FROM #IndexesRemovedFromProduct WITH (NOLOCK)
     WHERE SchemaSmith.fn_StripBracketWrapping([Schema]) = @v_SchemaRaw AND SchemaSmith.fn_StripBracketWrapping([TableName]) = @v_TableRaw
  -- Recorded for another spelling of the product name: kept, whatever the settings say.
  IF OBJECT_ID('tempdb..#RebuildOtherSpelling') IS NOT NULL DROP TABLE #RebuildOtherSpelling
  CREATE TABLE #RebuildOtherSpelling ([Name] NVARCHAR(500) COLLATE DATABASE_DEFAULT)
  IF OBJECT_ID('tempdb..#IndexesOfAnotherSpelling') IS NOT NULL
    INSERT INTO #RebuildOtherSpelling SELECT [IndexName] FROM #IndexesOfAnotherSpelling WITH (NOLOCK)
     WHERE SchemaSmith.fn_StripBracketWrapping([Schema]) = @v_SchemaRaw AND SchemaSmith.fn_StripBracketWrapping([TableName]) = @v_TableRaw
  -- A primary key the package leaves out is kept too.
  IF OBJECT_ID('tempdb..#KeptPrimaryKeys') IS NOT NULL
    INSERT INTO #RebuildOtherSpelling SELECT [IndexName] FROM #KeptPrimaryKeys WITH (NOLOCK)
     WHERE SchemaSmith.fn_StripBracketWrapping([Schema]) = @v_SchemaRaw AND SchemaSmith.fn_StripBracketWrapping([TableName]) = @v_TableRaw
  DECLARE @v_DropRemovedIndexes BIT = @p_DropIndexesRemovedFromProduct
  IF OBJECT_ID('tempdb..#Tables') IS NOT NULL
     AND EXISTS (SELECT 1 FROM #Tables t WITH (NOLOCK) WHERE t.[Schema] = @v_SchemaBr AND t.[Name] = @v_TableBr AND t.[DropIndexesRemovedFromProduct] = 0)
    SET @v_DropRemovedIndexes = 0
  DECLARE @v_KeptUndeclared NVARCHAR(MAX)
  IF OBJECT_ID('tempdb..#KeptPrimaryKeys') IS NOT NULL
    SELECT @v_KeptUndeclared = QUOTENAME(MAX([IndexName])) FROM #KeptPrimaryKeys WITH (NOLOCK)
     WHERE SchemaSmith.fn_StripBracketWrapping([Schema]) = @v_SchemaRaw AND SchemaSmith.fn_StripBracketWrapping([TableName]) = @v_TableRaw
  IF @v_KeptUndeclared IS NOT NULL
  BEGIN
    RAISERROR('Table rebuild refused for %s: the package does not declare its primary key %s, which the deploy keeps, and a rebuild would lose. Declare it, or change this table with Before/After migration scripts.', 16, 1, @v_Qualified, @v_KeptUndeclared)
    RETURN
  END
  SELECT @v_KeptUndeclared = STUFF((
    SELECT ', ' + QUOTENAME(si.[name])
      FROM sys.indexes si
     WHERE si.[object_id] = @v_ObjectId AND si.index_id > 0 AND si.[name] IS NOT NULL AND si.is_hypothetical = 0
       AND NOT EXISTS (SELECT 1 FROM #RebuildDeclaredIndexNames d WHERE d.[Name] = si.[name] COLLATE DATABASE_DEFAULT)
       AND CASE WHEN EXISTS (SELECT 1 FROM #RebuildOtherSpelling o WHERE o.[Name] = si.[name] COLLATE DATABASE_DEFAULT) THEN 0
                WHEN EXISTS (SELECT 1 FROM #RebuildRemovedIndexNames r WHERE r.[Name] = si.[name] COLLATE DATABASE_DEFAULT)
                THEN @v_DropRemovedIndexes ELSE @p_DropUnknownIndexes END = 0
     ORDER BY si.[name]
       FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @v_KeptUndeclared IS NOT NULL
  BEGIN
    RAISERROR('Table rebuild refused for %s: the package does not declare %s, which the deploy keeps, and a rebuild would lose. Declare them, turn on DropUnknownIndexes (DropIndexesRemovedFromProduct for one the product no longer declares), or change this table with Before/After migration scripts.', 16, 1, @v_Qualified, @v_KeptUndeclared)
    RETURN
  END

  -- A TRIGGER NOTHING IN THIS DEPLOY CREATES AGAIN. The old table takes its triggers with it, and only SchemaQuench knows
  -- which ones a later script creates (#TriggersCreatedLater). Without that list none is known to come back.
  IF OBJECT_ID('tempdb..#RebuildTriggersBack') IS NOT NULL DROP TABLE #RebuildTriggersBack
  CREATE TABLE #RebuildTriggersBack ([Name] NVARCHAR(128) COLLATE DATABASE_DEFAULT)
  IF OBJECT_ID('tempdb..#TriggersCreatedLater') IS NOT NULL
    INSERT INTO #RebuildTriggersBack SELECT [Name] FROM #TriggersCreatedLater WITH (NOLOCK) WHERE [Schema] = @v_SchemaRaw
  DECLARE @v_LostTriggers NVARCHAR(MAX)
  SELECT @v_LostTriggers = STUFF((
    SELECT ', ' + QUOTENAME(tr.[name])
      FROM sys.triggers tr
     WHERE tr.parent_id = @v_ObjectId AND tr.is_ms_shipped = 0
       AND NOT EXISTS (SELECT 1 FROM #RebuildTriggersBack b WHERE b.[Name] = tr.[name] COLLATE DATABASE_DEFAULT)
     ORDER BY tr.[name]
       FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @v_LostTriggers IS NOT NULL
  BEGIN
    RAISERROR('Table rebuild refused for %s: a rebuild would lose trigger %s, because no script of this deploy creates it again afterwards. Put its script in the Triggers folder of the template that declares the table, or of one later in TemplateOrder, or set RebuildPolicy to NEVER on this table.', 16, 1, @v_Qualified, @v_LostTriggers)
    RETURN
  END

  -- A CHECK, FOREIGN KEY OR STATISTICS OBJECT THE PACKAGE DOES NOT DECLARE, kept by its drop setting: refused by name for
  -- the same reason. A check SQL Server named on a column that declares one is that column's, whatever it says now.
  DECLARE @v_KeptObjects NVARCHAR(MAX), @v_KeepChecks BIT, @v_KeepKeys BIT, @v_KeepStatistics BIT
  SELECT @v_KeepChecks = CASE WHEN @p_DropUndeclaredChecks = 1 AND ISNULL(t.[DropCheckConstraintsRemovedFromProduct], 1) = 1 THEN 0 ELSE 1 END,
         @v_KeepKeys = CASE WHEN @p_DropUndeclaredKeys = 1 AND ISNULL(t.[DropForeignKeysRemovedFromProduct], 1) = 1 THEN 0 ELSE 1 END,
         @v_KeepStatistics = CASE WHEN @p_DropUndeclaredStatistics = 1 AND ISNULL(t.[DropStatisticsRemovedFromProduct], 1) = 1 THEN 0 ELSE 1 END
    FROM #Tables t WITH (NOLOCK)
   WHERE t.[Schema] = @v_SchemaBr AND t.[Name] = @v_TableBr
  IF OBJECT_ID('tempdb..#RebuildDeclaredObjects') IS NOT NULL DROP TABLE #RebuildDeclaredObjects
  CREATE TABLE #RebuildDeclaredObjects ([Kind] CHAR(1) COLLATE DATABASE_DEFAULT, [Name] NVARCHAR(500) COLLATE DATABASE_DEFAULT)
  IF OBJECT_ID('tempdb..#CheckConstraints') IS NOT NULL
    INSERT INTO #RebuildDeclaredObjects SELECT 'C', SchemaSmith.fn_StripBracketWrapping([ConstraintName]) FROM #CheckConstraints WITH (NOLOCK) WHERE [Schema] = @v_SchemaBr AND [TableName] = @v_TableBr
  IF OBJECT_ID('tempdb..#ForeignKeys') IS NOT NULL
    INSERT INTO #RebuildDeclaredObjects SELECT 'F', SchemaSmith.fn_StripBracketWrapping([KeyName]) FROM #ForeignKeys WITH (NOLOCK) WHERE [Schema] = @v_SchemaBr AND [TableName] = @v_TableBr
  IF OBJECT_ID('tempdb..#Statistics') IS NOT NULL
    INSERT INTO #RebuildDeclaredObjects SELECT 'S', SchemaSmith.fn_StripBracketWrapping([StatisticName]) FROM #Statistics WITH (NOLOCK) WHERE [Schema] = @v_SchemaBr AND [TableName] = @v_TableBr
  SELECT @v_KeptObjects = STUFF((
    SELECT ', ' + k.[Kind] + ' ' + QUOTENAME(k.[Name])
      FROM (SELECT [Kind] = 'check constraint', [Name] = ck.[name] COLLATE DATABASE_DEFAULT
              FROM sys.check_constraints ck
             WHERE ck.parent_object_id = @v_ObjectId AND @v_KeepChecks = 1
               AND NOT EXISTS (SELECT 1 FROM #RebuildDeclaredObjects d WHERE d.[Kind] = 'C' AND d.[Name] = ck.[name] COLLATE DATABASE_DEFAULT)
               AND NOT EXISTS (SELECT 1 FROM #Columns c WITH (NOLOCK)
                                WHERE c.[Schema] = @v_SchemaBr AND c.[TableName] = @v_TableBr AND ck.parent_column_id <> 0
                                  AND SchemaSmith.fn_StripBracketWrapping(c.[ColumnName]) = COL_NAME(ck.parent_object_id, ck.parent_column_id) COLLATE DATABASE_DEFAULT
                                  AND RTRIM(ISNULL(c.[CheckExpression], '')) <> ''
                                  AND (ck.is_system_named = 1
                                       OR SchemaSmith.fn_NormalizeCheckExpression(ck.[definition]) = SchemaSmith.fn_NormalizeCheckExpression(c.[CheckExpression])
                                       OR SchemaSmith.fn_ExpressionMapUnchanged(c.[Schema], c.[TableName], 'CHECK', ck.[name], 'expression', c.[CheckExpression], ck.[definition]) = 1))
            UNION ALL
            SELECT 'foreign key', fk.[name] COLLATE DATABASE_DEFAULT
              FROM sys.foreign_keys fk
             WHERE fk.parent_object_id = @v_ObjectId AND @v_KeepKeys = 1
               AND NOT EXISTS (SELECT 1 FROM #RebuildDeclaredObjects d WHERE d.[Kind] = 'F' AND d.[Name] = fk.[name] COLLATE DATABASE_DEFAULT)
            UNION ALL
            SELECT 'statistics', st.[name] COLLATE DATABASE_DEFAULT
              FROM sys.stats st
             WHERE st.[object_id] = @v_ObjectId AND st.user_created = 1 AND @v_KeepStatistics = 1
               AND NOT EXISTS (SELECT 1 FROM #RebuildDeclaredObjects d WHERE d.[Kind] = 'S' AND d.[Name] = st.[name] COLLATE DATABASE_DEFAULT)) k
     ORDER BY k.[Kind], k.[Name]
       FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')
  IF @v_KeptObjects IS NOT NULL
  BEGIN
    RAISERROR('Table rebuild refused for %s: the package does not declare %s, which the deploy keeps, and a rebuild would lose. Declare them, turn on the setting that drops them (DropCheckConstraintsRemovedFromProduct, DropForeignKeysRemovedFromProduct, DropStatisticsRemovedFromProduct), or change this table with Before/After migration scripts.', 16, 1, @v_Qualified, @v_KeptObjects)
    RETURN
  END

  -- AN INDEX PLACED APART FROM ITS TABLE. The rebuild re-creates indexes from the package, so one on another filegroup
  -- whose FileGroup the package does not declare would come back beside the table.
  IF OBJECT_ID('tempdb..#Indexes') IS NOT NULL
  BEGIN
    DECLARE @v_ApartIndex NVARCHAR(300), @v_ApartSpace NVARCHAR(300)
    SELECT TOP 1 @v_ApartIndex = QUOTENAME(si.[name]), @v_ApartSpace = QUOTENAME(ds.[name])
      FROM sys.indexes si
      JOIN sys.data_spaces ds ON ds.data_space_id = si.data_space_id
      JOIN #Indexes i WITH (NOLOCK) ON i.[Schema] = @v_SchemaBr AND i.[TableName] = @v_TableBr
                                   AND SchemaSmith.fn_StripBracketWrapping(i.[IndexName]) = si.[name] COLLATE DATABASE_DEFAULT
     WHERE si.[object_id] = @v_ObjectId AND si.index_id > 1
       AND si.data_space_id <> (SELECT h.data_space_id FROM sys.indexes h WHERE h.[object_id] = @v_ObjectId AND h.index_id < 2)
       AND RTRIM(ISNULL(i.[FileGroup], '')) = ''
     ORDER BY si.[name]
    IF @v_ApartIndex IS NOT NULL
    BEGIN
      RAISERROR('Table rebuild refused for %s: index %s lives on %s, apart from the table, and the package does not declare its FileGroup. The rebuild re-creates indexes from the package, so that index would move to the table''s filegroup. Declare the index''s FileGroup, or change this table with Before/After migration scripts.', 16, 1, @v_Qualified, @v_ApartIndex, @v_ApartSpace)
      RETURN
    END
  END

  ----------------------------------------------------------------------------------------------------
  -- 3. NAMES FOR THE SHADOW AND THE RENAMED-OUT ORIGINAL.
  --
  -- sysname caps at 128, so the base name is truncated before the suffix is appended rather than
  -- producing a name the engine rejects. Both names are refused if already taken -- a leftover from a
  -- previous run is an operator decision, not something to overwrite.
  ----------------------------------------------------------------------------------------------------
  DECLARE @v_ShadowRaw NVARCHAR(128) = LEFT(@v_TableRaw, 108) + '_SchemaSmithRebuild',
          @v_OldRaw NVARCHAR(128) = LEFT(@v_TableRaw, 108) + '_SchemaSmithOld'
  DECLARE @v_ShadowQualified NVARCHAR(600) = @v_SchemaBr + '.' + SchemaSmith.fn_SafeBracketWrap(@v_ShadowRaw),
          @v_OldQualified NVARCHAR(600) = @v_SchemaBr + '.' + SchemaSmith.fn_SafeBracketWrap(@v_OldRaw)

  IF OBJECT_ID(@v_ShadowQualified) IS NOT NULL OR OBJECT_ID(@v_OldQualified) IS NOT NULL
  BEGIN
    RAISERROR('Table rebuild refused for %s: the working names %s / %s are already in use. That is normally a leftover from an interrupted rebuild -- inspect it and drop it deliberately rather than having this run overwrite it.', 16, 1, @v_Qualified, @v_ShadowQualified, @v_OldQualified)
    RETURN
  END

  ----------------------------------------------------------------------------------------------------
  -- 4. IDENTITY -- capture the counter BEFORE anything is created or copied.
  --
  -- Identity is expressed INSIDE the DataType string in this codebase ("INT IDENTITY(1,1)"), never as a
  -- separate JSON property, so the declared side is read by fn_DeclaredColumnOptions, which does not take the
  -- word inside a user-defined type's name for the option.
  --
  -- The captured value is IDENT_CURRENT on the ORIGINAL table -- the last value the table ever HANDED
  -- OUT, which is not the same as the largest value it still holds. With ids 1-3 and id 3 deleted,
  -- IDENT_CURRENT is 3 while max(id) is 2; reseeding to the copied max makes the next insert re-issue
  -- 3, a value already given to a row that existed. Anything that recorded the old id then aliases two
  -- different entities, and nothing errors. So: capture first, reseed to the capture, never to max().
  -- (It is also the only form that survives a NEGATIVE increment, where the counter is the LOWEST value
  -- issued and max() points the wrong way entirely.)
  --
  -- sys.identity_columns.last_value is NULL until the counter has actually issued something, which
  -- distinguishes "never inserted" from "seeded at 1". Reseeding a never-used counter would burn its
  -- seed value for no reason, so that case skips the reseed and lets the shadow keep its declared seed.
  ----------------------------------------------------------------------------------------------------
  DECLARE @v_DeclaredIdentityColumn NVARCHAR(300)
  SELECT TOP 1 @v_DeclaredIdentityColumn = c.[ColumnName]
    FROM #Columns c WITH (NOLOCK)
    CROSS APPLY SchemaSmith.fn_DeclaredColumnOptions(c.[DataType]) op
    WHERE c.[Schema] = @v_SchemaBr AND c.[TableName] = @v_TableBr
      AND op.[IsIdentity] = 1
    ORDER BY c.[_RowId]

  DECLARE @v_CapturedIdentity DECIMAL(38, 0) = NULL
  IF EXISTS (SELECT 1 FROM sys.identity_columns WHERE [object_id] = @v_ObjectId AND last_value IS NOT NULL)
    SET @v_CapturedIdentity = CONVERT(DECIMAL(38, 0), IDENT_CURRENT(@v_Qualified))

  -- IDENTITY_INSERT is only needed when the declared identity column ALSO exists on the live table, i.e.
  -- when its values are actually being carried across. A brand-new identity column is not in the copy
  -- list at all, so the engine generates its values -- and a captured counter from the old table would
  -- then be meaningless (possibly lower than what the shadow just generated), which is why the reseed
  -- below is gated on the same flag.
  DECLARE @v_IdentityInCopy BIT = 0
  IF @v_DeclaredIdentityColumn IS NOT NULL
     AND COLUMNPROPERTY(@v_ObjectId, SchemaSmith.fn_StripBracketWrapping(@v_DeclaredIdentityColumn), 'ColumnId') IS NOT NULL
    SET @v_IdentityInCopy = 1

  ----------------------------------------------------------------------------------------------------
  -- 5. COLUMN LISTS.
  --
  -- The shadow's CREATE takes the WHOLE declared column set, ordered by [_RowId] -- the order the
  -- columns appear in the package file. Computed columns are included here (they are part of the
  -- declared definition, and nothing downstream re-adds a computed column that was silently dropped).
  --
  -- The COPY moves only the INTERSECTION of declared and live, which is what makes the three cases fall
  -- out without special-casing: a column declared but not live is new (it takes its DEFAULT or NULL and
  -- must not appear in the SELECT), a column live but not declared is being removed (it appears in
  -- neither list), and a column on both sides carries its data.
  --
  -- Three kinds of column are excluded from the copy even when they are on both sides, because INSERT
  -- cannot target them at all:
  --   * computed / persisted -- the shadow derives them, and inserting into one is an error;
  --   * TIMESTAMP / ROWVERSION -- the engine owns the value ("Cannot insert an explicit value into a
  --     timestamp column"); the row version is per-row-version state, not user data;
  --   * a COLUMN_SET -- it aggregates the sparse columns that are ALSO in the list, and writing both the
  --     set and its members in one INSERT is rejected. Copying the sparse columns individually carries
  --     the same data.
  -- The insert list and the select list are ONE string by construction: same columns, same order, so
  -- they cannot drift apart into a positional mismatch that would write data into the wrong column.
  ----------------------------------------------------------------------------------------------------
  DECLARE @v_ShadowColumnList NVARCHAR(MAX), @v_CopyColumnList NVARCHAR(MAX)

  SELECT @v_ShadowColumnList = STUFF((SELECT ', ' + CAST(c.[ColumnScript] AS NVARCHAR(MAX))
                                        FROM #Columns c WITH (NOLOCK)
                                        WHERE c.[Schema] = @v_SchemaBr AND c.[TableName] = @v_TableBr
                                        ORDER BY c.[_RowId]
                                        FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')

  SELECT @v_CopyColumnList = STUFF((SELECT ', ' + CAST(SchemaSmith.fn_SafeBracketWrap(c.[ColumnName]) AS NVARCHAR(MAX))
                                      FROM #Columns c WITH (NOLOCK)
                                      WHERE c.[Schema] = @v_SchemaBr AND c.[TableName] = @v_TableBr
                                        AND RTRIM(ISNULL(c.[ComputedExpression], '')) = ''
                                        AND ISNULL(c.[IsColumnSet], 0) = 0
                                        AND UPPER(LTRIM(RTRIM(c.[DataType])) COLLATE Latin1_General_BIN2) <> 'TIMESTAMP'
                                        AND COLUMNPROPERTY(@v_ObjectId, SchemaSmith.fn_StripBracketWrapping(c.[ColumnName]), 'ColumnId') IS NOT NULL
                                      ORDER BY c.[_RowId]
                                      FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')

  IF RTRIM(ISNULL(@v_ShadowColumnList, '')) = ''
  BEGIN
    RAISERROR('Table rebuild refused for %s: the declared definition produced no columns to build the replacement from.', 16, 1, @v_Qualified)
    RETURN
  END

  -- Nothing to copy AND rows to lose. Every live column is being removed, so the rows would survive only
  -- as empty shells -- and manufacturing those is a guess about intent, not a data-preserving rebuild.
  IF @v_CopyColumnList IS NULL
  BEGIN
    DECLARE @v_HasRows BIT = 0
    DECLARE @v_ProbeSql NVARCHAR(MAX) = N'IF EXISTS (SELECT 1 FROM ' + @v_Qualified + N') SET @p_Has = 1'
    EXEC sp_executesql @v_ProbeSql, N'@p_Has BIT OUTPUT', @p_Has = @v_HasRows OUTPUT
    IF @v_HasRows = 1
    BEGIN
      RAISERROR('Table rebuild refused for %s: no declared column also exists on the live table, so there is nothing to copy, and the table is not empty. Rebuilding would destroy every row. Use Before/After migration scripts if the rows are meant to survive a full column replacement.', 16, 1, @v_Qualified)
      RETURN
    END
  END

  -- An account without UNMASK reads a masked column's masked values, and the copy would store them.
  IF SchemaSmith.fn_ServerMajorVersion() >= 13
  BEGIN
    DECLARE @v_MaskedCopies NVARCHAR(MAX)
    EXEC sp_executesql N'
      SELECT @p_Copies = STUFF((SELECT '', '' + QUOTENAME(mc.[name])
                                  FROM sys.masked_columns mc
                                 WHERE mc.[object_id] = @p_Table
                                   AND EXISTS (SELECT 1 FROM #Columns c WITH (NOLOCK)
                                                WHERE c.[Schema] = @p_SchemaBr AND c.[TableName] = @p_TableBr
                                                  AND RTRIM(ISNULL(c.[ComputedExpression], '''')) = ''''
                                                  AND SchemaSmith.fn_StripBracketWrapping(c.[ColumnName]) = mc.[name] COLLATE DATABASE_DEFAULT)
                                   AND ISNULL(CASE WHEN EXISTS (SELECT 1 FROM sys.fn_builtin_permissions(''OBJECT'') WHERE [permission_name] = ''UNMASK'')
                                        THEN HAS_PERMS_BY_NAME(QUOTENAME(OBJECT_SCHEMA_NAME(mc.[object_id])) + ''.'' + QUOTENAME(OBJECT_NAME(mc.[object_id])), ''OBJECT'', ''UNMASK'', QUOTENAME(mc.[name]), ''COLUMN'')
                                        ELSE HAS_PERMS_BY_NAME(QUOTENAME(DB_NAME()), ''DATABASE'', ''UNMASK'') END, 0) = 0
                                 ORDER BY mc.column_id FOR XML PATH(''''), TYPE).value(''.'', ''NVARCHAR(MAX)''), 1, 2, '''')',
      N'@p_Table INT, @p_SchemaBr NVARCHAR(500), @p_TableBr NVARCHAR(500), @p_Copies NVARCHAR(MAX) OUTPUT',
      @p_Table = @v_ObjectId, @p_SchemaBr = @v_SchemaBr, @p_TableBr = @v_TableBr, @p_Copies = @v_MaskedCopies OUTPUT
    IF @v_MaskedCopies IS NOT NULL
    BEGIN
      RAISERROR('Table rebuild refused for %s: this account lacks UNMASK on column(s) %s, so the copy would store masked values in place of the real ones. Grant UNMASK to the deploy account.', 16, 1, @v_Qualified, @v_MaskedCopies)
      RETURN
    END
  END

  ----------------------------------------------------------------------------------------------------
  -- 6. BUILD EVERY STATEMENT UP FRONT.
  --
  -- Built before anything executes so WhatIf can print exactly what a real run would do, from exactly
  -- the same source -- a preview assembled by a second code path is a preview of something else.
  ----------------------------------------------------------------------------------------------------

  -- Inbound foreign keys: OTHER tables pointing AT this one. These must go before the swap, and the
  -- reason is NOT that they block the DROP.
  --
  -- Proven live on all four engines: sp_rename of the old table SUCCEEDS and the inbound FK FOLLOWS the
  -- rename onto the renamed-away table. After a swap the child would be constrained against the table
  -- that was moved aside instead of the one that replaced it. The DROP failing afterwards is merely what
  -- makes that visible -- if the drop were ever permitted (a CASCADE convenience, a future engine), the
  -- rebuild would silently sever the child's referential integrity instead of failing loudly.
  --
  -- They are not re-added here: the other table may still have to change. They are set aside instead (step 2), and
  -- ForeignKeyQuench puts each one back.
  DECLARE @v_DropInboundFkSql NVARCHAR(MAX)
  SELECT @v_DropInboundFkSql = STUFF((SELECT @v_CrLf + CAST(
             'RAISERROR(''  Dropping inbound foreign key ' + REPLACE(REPLACE(QUOTENAME(OBJECT_SCHEMA_NAME(fk.parent_object_id)), '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(QUOTENAME(OBJECT_NAME(fk.parent_object_id)), '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(QUOTENAME(fk.[name]), '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + @v_CrLf +
             'ALTER TABLE ' + QUOTENAME(OBJECT_SCHEMA_NAME(fk.parent_object_id)) + '.' + QUOTENAME(OBJECT_NAME(fk.parent_object_id)) + ' DROP CONSTRAINT ' + QUOTENAME(fk.[name]) + ';' + @v_CrLf +
             'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''foreignKey'', N''' + REPLACE((QUOTENAME(OBJECT_SCHEMA_NAME(fk.parent_object_id)) + '.' + QUOTENAME(OBJECT_NAME(fk.parent_object_id)) + '.' + QUOTENAME(fk.[name])) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropped'');'
             AS NVARCHAR(MAX))
           FROM sys.foreign_keys fk
           WHERE fk.referenced_object_id = @v_ObjectId AND NOT EXISTS (SELECT 1 FROM #RebuildCarriedForeignKeys r WHERE r.[ObjectId] = fk.[object_id])
           FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')

  -- ANSI_PADDING is fixed when a column is created, and every ALTER COLUMN pads, so the shadow is created the way a
  -- new table is: under SET ANSI_PADDING OFF when a column is declared unpadded, with the padded character columns
  -- created alongside it padded again by an ALTER COLUMN that changes nothing else. Without this a rebuild padded
  -- every column, and the next deploy swapped the unpadded ones to the end of the table to put that right.
  DECLARE @v_HasPaddingOff BIT = CASE WHEN EXISTS (SELECT 1 FROM #Columns c WITH (NOLOCK)
                                                    WHERE c.[Schema] = @v_SchemaBr AND c.[TableName] = @v_TableBr
                                                      AND c.[PaddingApplies] = 1 AND c.[AnsiPadding] = 0) THEN 1 ELSE 0 END
  DECLARE @v_RepadSql NVARCHAR(MAX)
  IF @v_HasPaddingOff = 1
    SELECT @v_RepadSql = STUFF((SELECT '; ALTER TABLE ' + @v_ShadowQualified + ' ALTER COLUMN ' + c.[ColumnName] + ' ' + SchemaSmith.fn_NormalizeDataType(c.[DataType]) +
                                       CASE WHEN RTRIM(ISNULL(c.[Collation], '')) NOT IN ('IGNORE', '') THEN ' COLLATE ' + c.[Collation] ELSE '' END +
                                       CASE WHEN ISNULL(c.[Sparse], 0) = 1 THEN ' SPARSE' ELSE '' END +
                                       CASE WHEN ISNULL(c.[Nullable], 0) = 1 THEN ' NULL' ELSE ' NOT NULL' END
                                  FROM #Columns c WITH (NOLOCK)
                                 WHERE c.[Schema] = @v_SchemaBr AND c.[TableName] = @v_TableBr
                                   AND c.[PaddingApplies] = 1 AND ISNULL(c.[AnsiPadding], 1) = 1
                                 ORDER BY c.[_RowId]
                                 FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, '')

  -- The shadow goes where the table is, compressed as it is to be: the declared filegroup, or the live one when none is
  -- declared (an undeclared placement is the user's, and a rebuild must not move it); the same for large-object data,
  -- named only when a declared column is one (TEXTIMAGE_ON without one is error 1709). Created on the default filegroup
  -- instead, a declared placement failed every later deploy's placement check, and the compression fixup rewrote the
  -- table a second time. Indexes created later with no ON clause follow the table.
  DECLARE @v_ShadowOn NVARCHAR(300), @v_ShadowTextImage NVARCHAR(300), @v_ShadowWith NVARCHAR(200)
  SELECT @v_ShadowOn = COALESCE(t.[FileGroup], (SELECT QUOTENAME(ds.[name]) FROM sys.indexes h JOIN sys.data_spaces ds ON ds.data_space_id = h.data_space_id
                                                 WHERE h.[object_id] = @v_ObjectId AND h.index_id < 2 AND ds.[type] = 'FG')),
         @v_ShadowTextImage = CASE WHEN EXISTS (SELECT 1 FROM #Columns c WITH (NOLOCK)
                                                 WHERE c.[Schema] = @v_SchemaBr AND c.[TableName] = @v_TableBr AND ISNULL(c.[FileStream], 0) = 0
                                                   AND (UPPER(REPLACE(c.[DataType], ' ', '') COLLATE Latin1_General_BIN2) LIKE '%(MAX)%'
                                                        OR UPPER(c.[DataType] COLLATE Latin1_General_BIN2) IN ('TEXT', 'NTEXT', 'IMAGE', 'XML') OR UPPER(c.[DataType] COLLATE Latin1_General_BIN2) LIKE 'XML(%'))
                                   THEN COALESCE(t.[TextImageFileGroup], (SELECT QUOTENAME(ds.[name]) FROM sys.tables st JOIN sys.data_spaces ds ON ds.data_space_id = st.lob_data_space_id
                                                                           WHERE st.[object_id] = @v_ObjectId AND st.lob_data_space_id <> 0
                                                                             AND st.lob_data_space_id <> (SELECT h.data_space_id FROM sys.indexes h WHERE h.[object_id] = @v_ObjectId AND h.index_id < 2))) END,
         @v_ShadowWith = CASE WHEN t.[CompressionType] IN ('ROW', 'PAGE')
                                   AND NOT EXISTS (SELECT 1 FROM #Columns c WITH (NOLOCK)
                                                    WHERE c.[Schema] = @v_SchemaBr AND c.[TableName] = @v_TableBr
                                                      AND (ISNULL(c.[Sparse], 0) = 1 OR ISNULL(c.[IsColumnSet], 0) = 1))
                              THEN ' WITH (DATA_COMPRESSION = ' + t.[CompressionType] + ')' END
    FROM #Tables t WITH (NOLOCK)
    WHERE t.[Schema] = @v_SchemaBr AND t.[Name] = @v_TableBr

  DECLARE @v_CreateShadowSql NVARCHAR(MAX) =
    CASE WHEN @v_HasPaddingOff = 1 THEN 'SET ANSI_PADDING OFF; ' ELSE '' END +
    'CREATE TABLE ' + @v_ShadowQualified + ' (' + @v_ShadowColumnList + ')' + ISNULL(' ON ' + @v_ShadowOn, '') +
    ISNULL(' TEXTIMAGE_ON ' + @v_ShadowTextImage, '') + ISNULL(@v_ShadowWith, '') + ';' +
    CASE WHEN @v_HasPaddingOff = 1 THEN ' SET ANSI_PADDING ON;' + ISNULL(' ' + @v_RepadSql + ';', '') ELSE '' END

  -- TABLOCKX on the source, held for the life of the transaction: without it a row inserted by another
  -- session AFTER the copy scan and BEFORE the rename is copied nowhere and then dropped with the old
  -- table -- a silent loss with no error on either side.
  DECLARE @v_CopySql NVARCHAR(MAX) =
    CASE WHEN @v_CopyColumnList IS NULL THEN NULL
         ELSE CASE WHEN @v_IdentityInCopy = 1 THEN 'SET IDENTITY_INSERT ' + @v_ShadowQualified + ' ON;' + @v_CrLf ELSE '' END +
              'INSERT INTO ' + @v_ShadowQualified + ' (' + @v_CopyColumnList + ')' + @v_CrLf +
              '  SELECT ' + @v_CopyColumnList + ' FROM ' + @v_Qualified + ' WITH (TABLOCKX);' +
              CASE WHEN @v_IdentityInCopy = 1 THEN @v_CrLf + 'SET IDENTITY_INSERT ' + @v_ShadowQualified + ' OFF;' ELSE '' END
    END

  -- The reseed applies the CAPTURED counter, never a value derived from the rows that were just copied. On a table that
  -- has never held a row SQL Server hands out the reseed value itself, not the one after it, so an empty copy gets the next.
  DECLARE @v_ReseedHead NVARCHAR(MAX) = 'DECLARE @v_Reseed DECIMAL(38, 0) = ',
          @v_ReseedTail NVARCHAR(MAX) = ' + CASE WHEN EXISTS (SELECT 1 FROM sys.identity_columns WHERE [object_id] = OBJECT_ID(N''' + REPLACE(@v_ShadowQualified, '''', '''''') + ''') AND last_value IS NOT NULL) THEN 0 ELSE IDENT_INCR(N''' + REPLACE(@v_ShadowQualified, '''', '''''') + ''') END;' + @v_CrLf +
                                        'DBCC CHECKIDENT(N''' + REPLACE(@v_ShadowQualified, '''', '''''') + ''', RESEED, @v_Reseed) WITH NO_INFOMSGS;'
  DECLARE @v_ReseedSql NVARCHAR(MAX) =
    CASE WHEN @v_IdentityInCopy = 1 AND @v_CapturedIdentity IS NOT NULL
         THEN @v_ReseedHead + CONVERT(NVARCHAR(40), @v_CapturedIdentity) + @v_ReseedTail
    END

  -- sp_rename's second argument is a bare name -- bracket-wrapping it would make the brackets part of
  -- the stored name.
  DECLARE @v_SwapSql NVARCHAR(MAX) =
    'EXEC sp_rename N''' + REPLACE(@v_Qualified, '''', '''''') + ''', N''' + REPLACE(@v_OldRaw, '''', '''''') + ''', ''OBJECT'';' + @v_CrLf +
    'EXEC sp_rename N''' + REPLACE(@v_ShadowQualified, '''', '''''') + ''', N''' + REPLACE(@v_TableRaw, '''', '''''') + ''', ''OBJECT'';'

  DECLARE @v_DropOldSql NVARCHAR(MAX) = 'DROP TABLE ' + @v_OldQualified + ';'

  -- What the swap strips: permissions, an owner and extended properties sit on the object, and the object renamed
  -- out is the one that has them. Captured now, put back on the replacement after the swap.
  DECLARE @v_PreserveSql NVARCHAR(MAX)
  EXEC SchemaSmith.CapturePermissions @Schema = @v_SchemaRaw, @Name = @v_TableRaw, @Script = @v_PreserveSql OUTPUT

  ----------------------------------------------------------------------------------------------------
  -- 7. WHATIF -- print, execute nothing.
  ----------------------------------------------------------------------------------------------------
  IF @p_WhatIf = 1
  BEGIN
    RAISERROR('  Would rebuild table %s', 10, 100, @v_Qualified) WITH NOWAIT
    EXEC SchemaSmith.PrintWithNoWait @v_DropInboundFkSql
    EXEC SchemaSmith.PrintWithNoWait @v_CreateShadowSql
    EXEC SchemaSmith.PrintWithNoWait @v_CopySql
    EXEC SchemaSmith.PrintWithNoWait @v_ReseedSql
    EXEC SchemaSmith.PrintWithNoWait @v_SwapSql
    EXEC SchemaSmith.PrintWithNoWait @v_DropOldSql
    EXEC SchemaSmith.PrintWithNoWait @v_KeysSql
    EXEC SchemaSmith.ReapplyPermissions @Script = @v_PreserveSql, @ObjectType = 'table', @ObjectName = @v_Qualified, @WhatIf = 1

    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
      VALUES (@@SPID, 'table', @v_Qualified, 'wouldRebuild')

    -- WhatIf twin of the 'foreignKey'/'dropped' rows embedded in the drop batch above (that batch is
    -- printed, not executed, under WhatIf). Same source, same ObjectName shape as ModifiedTableQuench,
    -- so a preview's manifest lists the inbound keys a real run would take out.
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
      SELECT @@SPID, 'foreignKey', '' + QUOTENAME(OBJECT_SCHEMA_NAME(fk.parent_object_id)) + '.' + QUOTENAME(OBJECT_NAME(fk.parent_object_id)) + '.' + QUOTENAME(fk.[name]) + '', 'wouldDrop'
        FROM sys.foreign_keys fk
        WHERE fk.referenced_object_id = @v_ObjectId AND NOT EXISTS (SELECT 1 FROM #RebuildCarriedForeignKeys r WHERE r.[ObjectId] = fk.[object_id])
    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
      SELECT @@SPID, 'foreignKey', QUOTENAME(k.[ChildSchema]) + '.' + QUOTENAME(k.[ChildTable]) + '.' + QUOTENAME(k.[KeyName]), 'wouldCreate'
        FROM #RebuildInboundKeys k
        WHERE k.[Declared] = 0
    RETURN
  END

  ----------------------------------------------------------------------------------------------------
  -- 8. THE DESTRUCTIVE SEQUENCE -- one transaction, XACT_ABORT ON.
  --
  -- The window this closes is the one between the two renames: a failure there leaves the original moved
  -- aside under _SchemaSmithOld with nothing standing in its place, and the table the application reads
  -- simply does not exist any more. Every step from the first FK drop through the final DROP TABLE is
  -- therefore in ONE transaction, so a failure at ANY point rolls the whole thing back: the inbound
  -- foreign keys are restored, the shadow never existed, and the original table is untouched under its
  -- original name with all of its rows. The same holds if the session dies -- the transaction is rolled
  -- back on connection reset. XACT_ABORT ON makes that automatic for the statement-level errors (a
  -- constraint violation on the copy, a rename collision) that would otherwise merely fail the statement
  -- and let the batch carry on into the swap.
  --
  -- DBCC CHECKIDENT's reseed is itself not transactional, which does not matter here: it only ever
  -- targets the shadow, and a rollback drops the shadow entirely.
  --
  -- The ROLLBACK below takes an outer transaction with it. The one caller that has one, ModifiedTableQuench with a
  -- security policy off for the rebuild, wants that: the policy comes back with the old table.
  ----------------------------------------------------------------------------------------------------
  SET XACT_ABORT ON

  -- Taken before the keys are recorded and held until this session's foreign-key pass ends (ForeignKeyQuench releases it):
  -- while it is held, another deploy's foreign-key pass leaves the records to this one, which it could not otherwise tell
  -- from records a stopped run left. A deploy putting back a stopped run's records holds it exclusively while it does;
  -- this waits for that, up to the session's lock timeout, and is refused past it before anything changes.
  IF EXISTS (SELECT 1 FROM #RebuildInboundKeys) AND APPLOCK_MODE('public', N'SchemaSmith_RebuildSetAside', 'Session') = 'NoLock'
  BEGIN
    DECLARE @v_SetAsideLock INT
    EXEC @v_SetAsideLock = sp_getapplock @Resource = N'SchemaSmith_RebuildSetAside', @LockMode = 'Shared', @LockOwner = 'Session'
    IF @v_SetAsideLock < 0
    BEGIN
      RAISERROR('Rebuild of %s stopped before anything changed: it waited for another deploy in this database that was putting back foreign keys a table rebuild had set aside, until its lock timeout ran out. Run again once that deploy has finished.', 16, 1, @v_Qualified)
      RETURN
    END
  END

  BEGIN TRY
    BEGIN TRANSACTION

    RAISERROR('  Rebuilding table %s', 10, 100, @v_Qualified) WITH NOWAIT

    -- Counted under the same TABLOCKX the copy takes, so the before/after comparison below is a real
    -- invariant and not a race. This is the one operation in SchemaSmith that destroys user data, so it
    -- pays for a verification scan rather than trusting that INSERT ... SELECT moved everything.
    DECLARE @v_RowsBefore BIGINT, @v_RowsAfter BIGINT, @v_CountSql NVARCHAR(MAX)
    SET @v_CountSql = N'SELECT @p_Count = COUNT_BIG(*) FROM ' + @v_Qualified + N' WITH (TABLOCKX)'
    EXEC sp_executesql @v_CountSql, N'@p_Count BIGINT OUTPUT', @p_Count = @v_RowsBefore OUTPUT

    -- The counter again, now that the table is locked: a row another session inserted after the first read and
    -- before the lock is copied across, and a reseed to the earlier value would hand its identity out again.
    IF @v_IdentityInCopy = 1 AND EXISTS (SELECT 1 FROM sys.identity_columns WHERE [object_id] = @v_ObjectId AND last_value IS NOT NULL)
    BEGIN
      SET @v_CapturedIdentity = CONVERT(DECIMAL(38, 0), IDENT_CURRENT(@v_Qualified))
      SET @v_ReseedSql = @v_ReseedHead + CONVERT(NVARCHAR(40), @v_CapturedIdentity) + @v_ReseedTail
    END

    -- Recorded in this transaction, so a rollback takes the record with the keys it would have restored.
    DELETE s FROM SchemaSmith.RebuildSetAsideForeignKeys s
     WHERE EXISTS (SELECT 1 FROM #RebuildInboundKeys k
                    WHERE k.[ChildSchema] = s.[ChildSchema] AND k.[ChildTable] = s.[ChildTable] AND k.[KeyName] = s.[KeyName])
    INSERT INTO SchemaSmith.RebuildSetAsideForeignKeys ([ChildSchema], [ChildTable], [KeyName], [ParentSchema], [ParentTable], [ChildColumnNames],
                                                        [ReferencedColumnNames], [DeleteAction], [UpdateAction], [NotForReplication], [WasTrusted], [WasEnabled], [Declared])
      SELECT k.[ChildSchema], k.[ChildTable], k.[KeyName], @v_SchemaRaw, @v_TableRaw, k.[ChildColumnNames],
             k.[ReferencedColumnNames], k.[DeleteAction], k.[UpdateAction], k.[NotForReplication], k.[WasTrusted], k.[WasEnabled], k.[Declared]
        FROM #RebuildInboundKeys k
    -- This session's own copy, created by the parse that started this run: the foreign-key pass restores these from it, and
    -- checks any other row in the table before it restores it.
    IF OBJECT_ID('tempdb..#SchemaSmithSetAsideThisRun') IS NOT NULL
    BEGIN
      DELETE m FROM #SchemaSmithSetAsideThisRun m
       WHERE EXISTS (SELECT 1 FROM #RebuildInboundKeys k
                      WHERE k.[ChildSchema] = m.[ChildSchema] AND k.[ChildTable] = m.[ChildTable] AND k.[KeyName] = m.[KeyName])
      INSERT INTO #SchemaSmithSetAsideThisRun ([ChildSchema], [ChildTable], [KeyName], [ParentSchema], [ParentTable], [ChildColumnNames],
                                               [ReferencedColumnNames], [DeleteAction], [UpdateAction], [NotForReplication], [WasTrusted], [WasEnabled])
        SELECT k.[ChildSchema], k.[ChildTable], k.[KeyName], @v_SchemaRaw, @v_TableRaw, k.[ChildColumnNames],
               k.[ReferencedColumnNames], k.[DeleteAction], k.[UpdateAction], k.[NotForReplication], k.[WasTrusted], k.[WasEnabled]
          FROM #RebuildInboundKeys k
    END

    IF @v_DropInboundFkSql IS NOT NULL EXEC(@v_DropInboundFkSql)

    EXEC(@v_CreateShadowSql)

    IF @v_CopySql IS NOT NULL
    BEGIN
      EXEC(@v_CopySql)

      SET @v_CountSql = N'SELECT @p_Count = COUNT_BIG(*) FROM ' + @v_ShadowQualified
      EXEC sp_executesql @v_CountSql, N'@p_Count BIGINT OUTPUT', @p_Count = @v_RowsAfter OUTPUT

      IF ISNULL(@v_RowsAfter, -1) <> @v_RowsBefore
      BEGIN
        DECLARE @v_BeforeText NVARCHAR(40) = CONVERT(NVARCHAR(40), @v_RowsBefore),
                @v_AfterText NVARCHAR(40) = CONVERT(NVARCHAR(40), ISNULL(@v_RowsAfter, -1))
        RAISERROR('Table rebuild aborted for %s: the replacement holds %s rows but the original holds %s. Nothing has been changed -- the whole rebuild is rolled back.', 16, 1, @v_Qualified, @v_AfterText, @v_BeforeText)
      END
    END

    IF @v_ReseedSql IS NOT NULL EXEC(@v_ReseedSql)

    EXEC(@v_SwapSql)
    EXEC(@v_DropOldSql)
    -- After the drop: a constraint's name is the schema's, so the old table has to give it up first.
    IF @v_KeysSql IS NOT NULL
    BEGIN
      RAISERROR('  Put back the keys, checks and foreign keys of %s', 10, 100, @v_Qualified) WITH NOWAIT
      EXEC(@v_KeysSql)
      -- SQL Server gives a check added without a name a new one. What is recorded of its text follows it, or the next step
      -- would read the check as changed.
      UPDATE em SET [ObjectName] = n.[name]
        FROM (SELECT m.[ObjectName], m.[CanonicalText], [Nth] = ROW_NUMBER() OVER (PARTITION BY m.[CanonicalText] ORDER BY m.[ObjectName])
                FROM SchemaSmith.ExpressionMap m
               WHERE m.[ObjectSchema] = @v_SchemaRaw AND m.[ObjectTable] = @v_TableRaw AND m.[ObjectKind] = 'CHECK' AND m.[Slot] = 'expression'
                 AND NOT EXISTS (SELECT 1 FROM sys.check_constraints c WHERE c.parent_object_id = OBJECT_ID(@v_Qualified) AND c.[name] = m.[ObjectName] COLLATE DATABASE_DEFAULT)) em
        JOIN (SELECT c.[name], [Definition] = c.[definition] COLLATE DATABASE_DEFAULT, [Nth] = ROW_NUMBER() OVER (PARTITION BY c.[definition] ORDER BY c.[name])
                FROM sys.check_constraints c
               WHERE c.parent_object_id = OBJECT_ID(@v_Qualified) AND c.is_system_named = 1
                 AND NOT EXISTS (SELECT 1 FROM SchemaSmith.ExpressionMap m
                                  WHERE m.[ObjectSchema] = @v_SchemaRaw AND m.[ObjectTable] = @v_TableRaw AND m.[ObjectKind] = 'CHECK' AND m.[ObjectName] = c.[name] COLLATE DATABASE_DEFAULT)) n
          ON n.[Definition] = em.[CanonicalText] COLLATE DATABASE_DEFAULT AND n.[Nth] = em.[Nth]
    END
    EXEC SchemaSmith.ReapplyPermissions @Script = @v_PreserveSql, @ObjectType = 'table', @ObjectName = @v_Qualified, @WhatIf = 0

    INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
      VALUES (@@SPID, 'table', @v_Qualified, 'rebuilt')

    COMMIT TRANSACTION
  END TRY
  BEGIN CATCH
    IF XACT_STATE() <> 0 ROLLBACK TRANSACTION
    DECLARE @v_RethrowMsg NVARCHAR(4000) = CASE WHEN ERROR_NUMBER() = 50000 THEN ERROR_MESSAGE() ELSE N'Msg ' + CAST(ERROR_NUMBER() AS NVARCHAR(10)) + N', Line ' + CAST(ERROR_LINE() AS NVARCHAR(10)) + ISNULL(N', Procedure ' + ERROR_PROCEDURE(), N'') + N': ' + ERROR_MESSAGE() END + SchemaSmith.fn_CaughtErrorHint(ERROR_NUMBER(), N'a table rebuild')
    RAISERROR('%s', 16, 1, @v_RethrowMsg)
  END CATCH
END

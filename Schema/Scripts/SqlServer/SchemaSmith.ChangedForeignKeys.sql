-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

IF OBJECT_ID('SchemaSmith.ChangedForeignKeys', 'P') IS NOT NULL DROP PROCEDURE SchemaSmith.ChangedForeignKeys
GO
-- Fills the caller's #SchemaSmithFkReplace with the declared foreign keys whose live definition differs, and the statement
-- that adds each as declared. ForeignKeyQuench replaces them; SetAsideForeignKeysForDelivery takes them off before table data.
CREATE PROCEDURE SchemaSmith.ChangedForeignKeys
    @WhatIf BIT = 0,
    @OnlineApply VARCHAR(7) = 'OFF'
AS
BEGIN
  SET NOCOUNT ON
  INSERT INTO #SchemaSmithFkReplace ([Schema], [TableName], [KeyName], [LiveName], [Validated], [Covered], [AddSql])
  SELECT f.[Schema], f.[TableName], f.[KeyName], [LiveName] = sf.[name] COLLATE DATABASE_DEFAULT, f.[Validated],
         [Covered] = CAST(CASE WHEN EXISTS (SELECT 1 FROM #Tables t WITH (NOLOCK) WHERE t.[Schema] = f.[Schema] AND t.[Name] = f.[TableName] AND t.[NewTable] = 0 AND COALESCE(t.[OnlineApply], @OnlineApply) <> 'OFF') THEN 0 ELSE 1 END AS BIT),
         [AddSql] = CAST('ALTER TABLE ' + f.[Schema] + '.' + f.[TableName] + CASE WHEN ISNULL(f.[Validated], 1) = 0 THEN ' WITH NOCHECK' ELSE '' END + ' ADD CONSTRAINT ' + f.[KeyName] + ' FOREIGN KEY ' +
                         '(' + f.[Columns] + ') REFERENCES ' + f.[RelatedTableSchema] + '.' + f.[RelatedTable] + ' (' + f.[RelatedColumns] + ')' +
                         ' ON DELETE ' + f.[DeleteAction] + ' ON UPDATE ' + f.[UpdateAction] +
                         CASE WHEN ISNULL(f.[NotForReplication], ek.[NotForReplication]) = 1 THEN ' NOT FOR REPLICATION' ELSE '' END + ';' AS NVARCHAR(MAX))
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
END

-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

IF OBJECT_ID('SchemaSmith.ScriptPoliciesOverColumns', 'P') IS NOT NULL DROP PROCEDURE SchemaSmith.ScriptPoliciesOverColumns
GO
-- Returns the name and the CREATE of each schema-bound security policy whose predicates read a column in #PolicyColumns
-- ([ObjectId], [ColumnName] in brackets). 2016 catalogs, so dynamic SQL.
CREATE PROCEDURE SchemaSmith.ScriptPoliciesOverColumns
AS
BEGIN
  SET NOCOUNT ON
  IF SchemaSmith.fn_ServerMajorVersion() >= 13
    EXEC sp_executesql N'
      SELECT QUOTENAME(SCHEMA_NAME(sp.[schema_id])) + ''.'' + QUOTENAME(sp.[name]),
             ''CREATE SECURITY POLICY '' + QUOTENAME(SCHEMA_NAME(sp.[schema_id])) + ''.'' + QUOTENAME(sp.[name]) + '' ''
             -- predicate_definition carries outer parentheses that ADD ... PREDICATE does not accept.
             + STUFF((SELECT '', ADD '' + p.predicate_type_desc COLLATE DATABASE_DEFAULT + '' PREDICATE ''
                           + SUBSTRING(p.predicate_definition, 2, LEN(p.predicate_definition) - 2) COLLATE DATABASE_DEFAULT + '' ON ''
                           + QUOTENAME(OBJECT_SCHEMA_NAME(p.target_object_id)) + ''.'' + QUOTENAME(OBJECT_NAME(p.target_object_id))
                           + ISNULL('' '' + p.operation_desc COLLATE DATABASE_DEFAULT, '''')
                        FROM sys.security_predicates p WHERE p.[object_id] = sp.[object_id]
                       ORDER BY p.security_predicate_id FOR XML PATH(''''), TYPE).value(''.'', ''NVARCHAR(MAX)''), 1, 2, '''')
             + '' WITH (STATE = '' + CASE WHEN sp.is_enabled = 1 THEN ''ON'' ELSE ''OFF'' END + '', SCHEMABINDING = ON)''
             + CASE WHEN sp.is_not_for_replication = 1 THEN '' NOT FOR REPLICATION'' ELSE '''' END
        FROM sys.security_policies sp
       WHERE sp.is_schema_bound = 1
         AND EXISTS (SELECT 1 FROM #PolicyColumns pc WITH (NOLOCK)
                       JOIN sys.sql_expression_dependencies d
                         ON d.referencing_id = sp.[object_id]
                        AND d.referenced_id = pc.[ObjectId]
                        AND d.referenced_minor_id = COLUMNPROPERTY(d.referenced_id, SchemaSmith.fn_StripBracketWrapping(pc.[ColumnName]), ''ColumnId''))'
END

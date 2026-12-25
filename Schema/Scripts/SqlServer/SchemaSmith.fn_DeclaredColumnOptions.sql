-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

IF OBJECT_ID('SchemaSmith.fn_DeclaredColumnOptions', 'IF') IS NOT NULL DROP FUNCTION SchemaSmith.fn_DeclaredColumnOptions
GO
CREATE FUNCTION SchemaSmith.fn_DeclaredColumnOptions(@DataType NVARCHAR(MAX))
RETURNS TABLE
AS
  -- The column options a DataType declares after its type: INT IDENTITY(1, 1) NOT FOR REPLICATION. An option is a whole word
  -- after the type's name, so the word inside a name (dbo.IdentityCode, [Row Identity], XML(CONTENT IdentityDocs)) is not one:
  -- it dropped and re-added the column, and its values with it (#924). Inline, so the change detection pays no call per row.
  RETURN
  SELECT [IsIdentity] = CAST(SIGN(p.[IdentityAt]) AS BIT),
         [IsRowGuidCol] = CAST(SIGN(p.[RowGuidAt]) AS BIT),
         [IsNotForReplication] = CAST(SIGN(p.[ReplicationAt]) AS BIT),
         -- Each position is that of the character before the word, the type's last one or white space. A tab or a line break
         -- there is not part of the type, and RTRIM takes only spaces.
         [TypeOnly] = LEFT(d.[Declared], n.[AfterName] - 1)
                      + RTRIM(REPLACE(REPLACE(REPLACE(SUBSTRING(d.[Declared], n.[AfterName],
                              ISNULL((SELECT MIN(v.[At]) FROM (VALUES (NULLIF(p.[IdentityAt], 0)), (NULLIF(p.[RowGuidAt], 0)), (NULLIF(p.[ReplicationAt], 0))) v([At])), LEN(d.[Declared]))),
                              CHAR(9), ' '), CHAR(10), ' '), CHAR(13), ' '))
    FROM (SELECT [Declared] = RTRIM(@DataType)) d
    CROSS APPLY (SELECT [AfterName] = CASE WHEN CHARINDEX(']', d.[Declared]) = 0 THEN 1 ELSE LEN(d.[Declared]) - CHARINDEX(']', REVERSE(d.[Declared])) + 1 END) n
    -- One character for one, so a position here is a position in the declaration.
    CROSS APPLY (SELECT [Text] = REPLACE(REPLACE(REPLACE(REPLACE(UPPER(SUBSTRING(d.[Declared], n.[AfterName], LEN(d.[Declared])) COLLATE Latin1_General_BIN2),
                                                                 ']', ' '), CHAR(9), ' '), CHAR(10), ' '), CHAR(13), ' ') + ' ') o
    CROSS APPLY (SELECT [IdentityAt] = ISNULL(PATINDEX('%[ )]IDENTITY[ (]%', o.[Text]), 0),
                        [RowGuidAt] = ISNULL(PATINDEX('%[ )]ROWGUIDCOL %', o.[Text]), 0),
                        [ReplicationAt] = ISNULL(PATINDEX('%[ )]NOT FOR REPLICATION %', o.[Text]), 0)) p
GO

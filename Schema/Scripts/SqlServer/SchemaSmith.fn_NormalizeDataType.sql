-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

IF OBJECT_ID('SchemaSmith.fn_NormalizeDataType') IS NOT NULL DROP FUNCTION SchemaSmith.fn_NormalizeDataType
GO
-- Maps a declared data type onto the spelling the catalog reports back, so a package that authors a
-- SYNONYM does not read as a type change on every quench (parity -- PostgreSQL has had this
-- in its parse step for some time; SQL Server had only ROWVERSION, inline, in three separate places).
--
-- ONE PLACE TO ADD THE NEXT SYNONYM. The three scattered REPLACE(..., 'ROWVERSION', 'TIMESTAMP')
-- calls -- two in the JSON parse, one in the XML twin -- are folded in here. Three copies of a
-- mapping is three chances to update two of them.
--
-- MEASURED, NOT ASSUMED. Every row below is what sys.types reports for a column declared with the
-- synonym, probed on SQL Server 2022:
--
--     INTEGER            -> int          DEC                -> decimal
--     CHARACTER VARYING  -> varchar      NATIONAL CHARACTER -> nchar
--     BINARY VARYING     -> varbinary    DOUBLE PRECISION   -> float
--     ROWVERSION         -> timestamp
--
-- TWO THAT THE SURVEY EXPECTED AND THE ENGINE DISAGREED WITH, so they are deliberately absent:
-- NUMERIC stays numeric (it is NOT folded to decimal here, unlike MySQL), and SYSNAME stays sysname
-- -- it is its own type in sys.types, not an alias resolved away. Mapping either would invent a
-- difference rather than remove one.
--
-- Only the leading keyword is rewritten; the parenthesised part is carried through untouched. The
-- longer forms are tested first -- NATIONAL CHARACTER VARYING before NATIONAL CHARACTER before
-- CHARACTER VARYING before CHARACTER -- because a prefix match on the shorter one would otherwise
-- eat the longer.
CREATE FUNCTION SchemaSmith.fn_NormalizeDataType(@p_DataType NVARCHAR(MAX))
  RETURNS NVARCHAR(MAX)
AS
BEGIN
  IF @p_DataType IS NULL RETURN NULL

  DECLARE @trimmed NVARCHAR(MAX) = LTRIM(RTRIM(@p_DataType))
  -- Extraction before 2026.12 upper-cased a system type's name under the database collation, so a package extracted
  -- from a Turkish database holds İNT and DATETİME. Where the name with its dotted and dotless I read as I is a system
  -- type, that is the type; an alias type keeps its own spelling.
  DECLARE @word NVARCHAR(128) = LEFT(@trimmed, PATINDEX(N'%[^A-Za-z0-9_' + NCHAR(304) + NCHAR(305) + N']%', @trimmed COLLATE Latin1_General_BIN2 + N' ') - 1)
  DECLARE @asciiWord NVARCHAR(128) = REPLACE(REPLACE(@word COLLATE Latin1_General_BIN2, NCHAR(304), N'I'), NCHAR(305), N'I')
  IF @asciiWord <> @word COLLATE Latin1_General_BIN2
     AND EXISTS (SELECT 1 FROM sys.types WHERE is_user_defined = 0 AND UPPER(name COLLATE Latin1_General_BIN2) = UPPER(@asciiWord COLLATE Latin1_General_BIN2))
  BEGIN
    SET @trimmed = @asciiWord + SUBSTRING(@trimmed, LEN(@word) + 1, LEN(@trimmed))
    SET @p_DataType = @trimmed
  END
  DECLARE @upper NVARCHAR(MAX) = UPPER(@trimmed COLLATE Latin1_General_BIN2)
  -- A computed column declared in DataType is an expression, not a type: its column names must keep their case.
  IF @upper LIKE 'AS[ (]%' RETURN @trimmed
  DECLARE @t NVARCHAR(MAX)

  SET @t = CASE
    -- INTEGER followed by anything (INTEGER IDENTITY(1, 1)) as well as alone: only the bare word was folded, so the
    -- column read as changed on every deploy, and with it the primary key and every foreign key that references it.
    WHEN @upper = 'INTEGER' OR @upper LIKE 'INTEGER[ (]%' THEN 'INT' + SUBSTRING(@trimmed, LEN('INTEGER') + 1, LEN(@trimmed))
    WHEN @upper = 'ROWVERSION' OR @upper LIKE 'ROWVERSION[ (]%' THEN 'TIMESTAMP' + SUBSTRING(@trimmed, LEN('ROWVERSION') + 1, LEN(@trimmed))
    WHEN @upper = 'DOUBLE PRECISION' THEN 'FLOAT'
    WHEN @upper LIKE 'NATIONAL CHARACTER VARYING%'
         THEN 'NVARCHAR' + SUBSTRING(@trimmed, LEN('NATIONAL CHARACTER VARYING') + 1, LEN(@trimmed))
    WHEN @upper LIKE 'NATIONAL CHARACTER%'
         THEN 'NCHAR' + SUBSTRING(@trimmed, LEN('NATIONAL CHARACTER') + 1, LEN(@trimmed))
    WHEN @upper LIKE 'NATIONAL CHAR VARYING%'
         THEN 'NVARCHAR' + SUBSTRING(@trimmed, LEN('NATIONAL CHAR VARYING') + 1, LEN(@trimmed))
    WHEN @upper LIKE 'NATIONAL CHAR%'
         THEN 'NCHAR' + SUBSTRING(@trimmed, LEN('NATIONAL CHAR') + 1, LEN(@trimmed))
    WHEN @upper = 'NATIONAL TEXT' THEN 'NTEXT'
    WHEN @upper LIKE 'NCHAR VARYING%'
         THEN 'NVARCHAR' + SUBSTRING(@trimmed, LEN('NCHAR VARYING') + 1, LEN(@trimmed))
    WHEN @upper LIKE 'CHAR VARYING%'
         THEN 'VARCHAR' + SUBSTRING(@trimmed, LEN('CHAR VARYING') + 1, LEN(@trimmed))
    WHEN @upper LIKE 'CHARACTER VARYING%'
         THEN 'VARCHAR' + SUBSTRING(@trimmed, LEN('CHARACTER VARYING') + 1, LEN(@trimmed))
    WHEN @upper = 'CHARACTER' OR @upper LIKE 'CHARACTER[ (]%'
         THEN 'CHAR' + SUBSTRING(@trimmed, LEN('CHARACTER') + 1, LEN(@trimmed))
    WHEN @upper LIKE 'BINARY VARYING%'
         THEN 'VARBINARY' + SUBSTRING(@trimmed, LEN('BINARY VARYING') + 1, LEN(@trimmed))
    WHEN @upper LIKE 'DEC(%' OR @upper = 'DEC'
         THEN 'DECIMAL' + SUBSTRING(@trimmed, LEN('DEC') + 1, LEN(@trimmed))
    -- Anything else keeps its spelling: a synonym inside a longer name (dbo.RowVersionKey) is part of an alias type's name.
    ELSE @p_DataType
  END

  -- A length, precision or scale left to its default is reported spelled out, so it is spelled out here: the bare
  -- character types are length 1, DECIMAL/NUMERIC are (18,0) and (p) is (p,0), and FLOAT(n) is stored as real up to
  -- n = 24 and as float above. Each is the same column in DDL, so this changes nothing the engine creates. Whatever
  -- follows the type (IDENTITY, ROWGUIDCOL) is carried through.
  DECLARE @name NVARCHAR(128) = LEFT(@t, PATINDEX('%[^A-Za-z]%', @t + ' ') - 1)
  -- A name that runs on past its letters (Varchar50, Char_YN) is an alias type, not a system type with arguments.
  IF SUBSTRING(@t, LEN(@name) + 1, 1) NOT IN ('', ' ', '(') SET @name = ''
  DECLARE @rest NVARCHAR(MAX) = LTRIM(SUBSTRING(@t, LEN(@name) + 1, LEN(@t)))
  DECLARE @args NVARCHAR(MAX) = CASE WHEN LEFT(@rest, 1) = '(' AND CHARINDEX(')', @rest) > 0
                                     THEN LTRIM(RTRIM(SUBSTRING(@rest, 2, CHARINDEX(')', @rest) - 2))) END
  DECLARE @after NVARCHAR(MAX) = CASE WHEN @args IS NULL THEN @rest ELSE SUBSTRING(@rest, CHARINDEX(')', @rest) + 1, LEN(@rest)) END
  SET @after = CASE WHEN @after = '' THEN '' ELSE ' ' + LTRIM(@after) END

  -- IDENTITY as the catalog reports it: IDENTITY(seed, increment). A bare IDENTITY is (1, 1), and the arguments are
  -- spaced as the live side writes them, so INT IDENTITY and INT IDENTITY(1,1) compare equal to the deployed column.
  IF UPPER(@after COLLATE Latin1_General_BIN2) LIKE ' IDENTITY' OR UPPER(@after COLLATE Latin1_General_BIN2) LIKE ' IDENTITY[ (]%'
  BEGIN
    DECLARE @identityRest NVARCHAR(MAX) = LTRIM(SUBSTRING(@after, LEN(' IDENTITY') + 1, LEN(@after)))
    IF LEFT(@identityRest, 1) = '(' AND CHARINDEX(')', @identityRest) > 0
      SET @after = ' IDENTITY(' + REPLACE(REPLACE(SUBSTRING(@identityRest, 2, CHARINDEX(')', @identityRest) - 2), ' ', ''), ',', ', ') + ')'
                   + SUBSTRING(@identityRest, CHARINDEX(')', @identityRest) + 1, LEN(@identityRest))
    ELSE
      SET @after = ' IDENTITY(1, 1)' + CASE WHEN @identityRest = '' THEN '' ELSE ' ' + @identityRest END
    -- The branches below rebuild only the types they change; every other type is @t, so it takes the clause here.
    IF @name <> '' SET @t = @name + ISNULL('(' + @args + ')', '') + @after
  END

  DECLARE @r NVARCHAR(MAX) = CASE
    WHEN UPPER(@name COLLATE Latin1_General_BIN2) IN ('CHAR', 'VARCHAR', 'NCHAR', 'NVARCHAR', 'BINARY', 'VARBINARY') AND @args IS NULL
         THEN @name + '(1)' + @after
    WHEN UPPER(@name COLLATE Latin1_General_BIN2) IN ('DECIMAL', 'NUMERIC') AND @args IS NULL
         THEN @name + '(18, 0)' + @after
    WHEN UPPER(@name COLLATE Latin1_General_BIN2) IN ('DECIMAL', 'NUMERIC') AND @args NOT LIKE '%,%'
         THEN @name + '(' + @args + ', 0)' + @after
    WHEN UPPER(@name COLLATE Latin1_General_BIN2) = 'FLOAT' AND @args <> '' AND @args NOT LIKE '%[^0-9]%' AND LEN(@args) <= 2
         THEN CASE WHEN CONVERT(INT, @args) BETWEEN 1 AND 24 THEN 'REAL' + @after
                   WHEN CONVERT(INT, @args) BETWEEN 25 AND 53 THEN 'FLOAT' + @after
                   ELSE @t END
    ELSE @t
  END

  -- System type names are keywords and match in any case, but an alias type or an XML schema collection is an object,
  -- which a case-sensitive database finds only as it was created. So only system types are upper-cased. The name ends at
  -- the first ( or space after its last ], since a bracketed name may hold either ([dbo].[Code (eu)]).
  DECLARE @from INT = CASE WHEN CHARINDEX(']', @r) = 0 THEN 1 ELSE LEN(@r) - CHARINDEX(']', REVERSE(@r)) + 2 END
  DECLARE @typeName NVARCHAR(MAX) = LEFT(@r, @from - 1 + PATINDEX('%[( ]%', SUBSTRING(@r, @from, LEN(@r)) + ' ') - 1)
  RETURN CASE WHEN UPPER(@name COLLATE Latin1_General_BIN2) = 'XML' THEN 'XML' + SUBSTRING(@r, 4, LEN(@r))
              WHEN EXISTS (SELECT 1 FROM sys.types
                            WHERE is_user_defined = 1 AND user_type_id = TYPE_ID(@typeName))
                   THEN @r
              ELSE UPPER(@r COLLATE Latin1_General_BIN2) END
END
GO

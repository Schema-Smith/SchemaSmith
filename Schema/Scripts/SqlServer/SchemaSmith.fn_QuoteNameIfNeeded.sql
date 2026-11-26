-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

IF OBJECT_ID('[SchemaSmith].[fn_QuoteNameIfNeeded]') IS NOT NULL DROP FUNCTION [SchemaSmith].[fn_QuoteNameIfNeeded]
GO
-- One part of a name, bracketed only when DDL cannot take it bare: a character a regular identifier cannot hold (a space,
-- a dot, a parenthesis), a first character it cannot start with, or a reserved keyword. Extraction writes an alias type's
-- name with it, so an ordinary name reads as it always has and one like [My Code] or [Order] can be created from the file.
-- The ranges are compared in a binary collation, where [A-Z] means only those letters; a letter outside them is bracketed,
-- which is never wrong. The keywords are compared in a fixed case-insensitive one: under a Turkish collation UPPER('index')
-- is INDEX with a dotted I, which no keyword matches.
CREATE FUNCTION [SchemaSmith].[fn_QuoteNameIfNeeded](@p_Name NVARCHAR(128))
  RETURNS NVARCHAR(258)
AS
BEGIN
  IF @p_Name COLLATE Latin1_General_BIN2 LIKE N'%[^A-Za-z0-9_@$#]%'
     OR LEFT(@p_Name, 1) COLLATE Latin1_General_BIN2 NOT LIKE N'[A-Za-z_]'
     OR @p_Name COLLATE Latin1_General_CI_AS IN (
       N'ADD', N'ALL', N'ALTER', N'AND', N'ANY', N'AS', N'ASC', N'AUTHORIZATION', N'BACKUP', N'BEGIN', N'BETWEEN', N'BREAK',
       N'BROWSE', N'BULK', N'BY', N'CASCADE', N'CASE', N'CHECK', N'CHECKPOINT', N'CLOSE', N'CLUSTERED', N'COALESCE', N'COLLATE',
       N'COLUMN', N'COMMIT', N'COMPUTE', N'CONSTRAINT', N'CONTAINS', N'CONTAINSTABLE', N'CONTINUE', N'CONVERT', N'CREATE',
       N'CROSS', N'CURRENT', N'CURRENT_DATE', N'CURRENT_TIME', N'CURRENT_TIMESTAMP', N'CURRENT_USER', N'CURSOR', N'DATABASE',
       N'DBCC', N'DEALLOCATE', N'DECLARE', N'DEFAULT', N'DELETE', N'DENY', N'DESC', N'DISK', N'DISTINCT', N'DISTRIBUTED',
       N'DOUBLE', N'DROP', N'DUMP', N'ELSE', N'END', N'ERRLVL', N'ESCAPE', N'EXCEPT', N'EXEC', N'EXECUTE', N'EXISTS', N'EXIT',
       N'EXTERNAL', N'FETCH', N'FILE', N'FILLFACTOR', N'FOR', N'FOREIGN', N'FREETEXT', N'FREETEXTTABLE', N'FROM', N'FULL',
       N'FUNCTION', N'GOTO', N'GRANT', N'GROUP', N'HAVING', N'HOLDLOCK', N'IDENTITY', N'IDENTITY_INSERT', N'IDENTITYCOL', N'IF',
       N'IN', N'INDEX', N'INNER', N'INSERT', N'INTERSECT', N'INTO', N'IS', N'JOIN', N'KEY', N'KILL', N'LEFT', N'LIKE', N'LINENO',
       N'LOAD', N'MERGE', N'NATIONAL', N'NOCHECK', N'NONCLUSTERED', N'NOT', N'NULL', N'NULLIF', N'OF', N'OFF', N'OFFSETS', N'ON',
       N'OPEN', N'OPENDATASOURCE', N'OPENQUERY', N'OPENROWSET', N'OPENXML', N'OPTION', N'OR', N'ORDER', N'OUTER', N'OVER',
       N'PERCENT', N'PIVOT', N'PLAN', N'PRECISION', N'PRIMARY', N'PRINT', N'PROC', N'PROCEDURE', N'PUBLIC', N'RAISERROR', N'READ',
       N'READTEXT', N'RECONFIGURE', N'REFERENCES', N'REPLICATION', N'RESTORE', N'RESTRICT', N'RETURN', N'REVERT', N'REVOKE',
       N'RIGHT', N'ROLLBACK', N'ROWCOUNT', N'ROWGUIDCOL', N'RULE', N'SAVE', N'SCHEMA', N'SECURITYAUDIT', N'SELECT',
       N'SEMANTICKEYPHRASETABLE', N'SEMANTICSIMILARITYDETAILSTABLE', N'SEMANTICSIMILARITYTABLE', N'SESSION_USER', N'SET',
       N'SETUSER', N'SHUTDOWN', N'SOME', N'STATISTICS', N'SYSTEM_USER', N'TABLE', N'TABLESAMPLE', N'TEXTSIZE', N'THEN', N'TO',
       N'TOP', N'TRAN', N'TRANSACTION', N'TRIGGER', N'TRUNCATE', N'TRY_CONVERT', N'TSEQUAL', N'UNION', N'UNIQUE', N'UNPIVOT',
       N'UPDATE', N'UPDATETEXT', N'USE', N'USER', N'VALUES', N'VARYING', N'VIEW', N'WAITFOR', N'WHEN', N'WHERE', N'WHILE',
       N'WITH', N'WITHIN', N'WRITETEXT')
    RETURN QUOTENAME(@p_Name)
  RETURN @p_Name
END

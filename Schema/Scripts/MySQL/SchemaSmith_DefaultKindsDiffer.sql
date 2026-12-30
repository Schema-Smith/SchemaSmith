-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.
DELIMITER //
DROP FUNCTION IF EXISTS SchemaSmith_DefaultKindsDiffer//
CREATE FUNCTION SchemaSmith_DefaultKindsDiffer(
    p_LiveDefault TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    p_Extra VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    p_Declared TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci
) RETURNS TINYINT
DETERMINISTIC
NO SQL
SQL SECURITY DEFINER
BEGIN
    -- Is one default a string and the other an expression? Their texts can be the same: 'uuid()' and (uuid()).
    IF p_LiveDefault IS NULL OR p_Declared IS NULL THEN RETURN 0; END IF;
    IF LEFT(TRIM(p_Declared), 1) IN ('''', '"') THEN RETURN SchemaSmith_IsExpressionDefault(p_LiveDefault, p_Extra); END IF;
    -- MariaDB quotes a string, so there the texts differ. MySQL shows it bare, and only a flag marks an expression. A string
    -- with parentheses of its own is let be: a package extracted before its quotes were written holds '(1+1)' as (1+1).
    RETURN IF(VERSION() NOT LIKE '%MariaDB%' AND SchemaSmith_SupportsDefaultExpression() = 1 AND LEFT(TRIM(p_Declared), 1) = '('
              AND IFNULL(p_Extra, '') NOT LIKE '%DEFAULT_GENERATED%' AND CAST(TRIM(p_Declared) AS BINARY) <> CAST(p_LiveDefault AS BINARY), 1, 0);
END //
DELIMITER ;

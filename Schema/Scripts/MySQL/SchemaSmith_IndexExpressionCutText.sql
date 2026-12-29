-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

DROP FUNCTION IF EXISTS `SchemaSmith_IndexExpressionCutText`;

DELIMITER //

-- TRANSITIONAL (packages extracted by 2026.12.0 or earlier): how those releases wrote a functional index's expression. The
-- pattern that removed a character set's introducer also removed a word before any literal's closing quote, so
-- '$.first_name' became '$.first'. SchemaSmith_KeepCutIndexes finds such a package's index by it. MySQL 8.0.13+ only.
CREATE FUNCTION `SchemaSmith_IndexExpressionCutText`(p_Expression LONGTEXT CHARACTER SET utf8mb4)
RETURNS LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci
DETERMINISTIC
NO SQL
SQL SECURITY INVOKER
BEGIN
    RETURN REGEXP_REPLACE(REPLACE(p_Expression, CONCAT(CHAR(92), CHAR(39)), CHAR(39)), '_[A-Za-z0-9]+''', '''');
END //

DELIMITER ;

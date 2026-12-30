-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

DELIMITER //

DROP FUNCTION IF EXISTS SchemaSmith_CheckClauseText//

-- The SQL of a live check. MySQL shows a check as it shows an expression default: quotes and backslashes escaped, bytes
-- one character each, every literal behind its character set. MariaDB shows it as written.
CREATE FUNCTION SchemaSmith_CheckClauseText(
    p_Clause TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci
) RETURNS TEXT CHARSET utf8mb4 COLLATE utf8mb4_unicode_ci
DETERMINISTIC
NO SQL
SQL SECURITY DEFINER
BEGIN
    RETURN SchemaSmith_ExpressionDefaultText(p_Clause);
END //

DELIMITER ;

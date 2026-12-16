-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

DROP FUNCTION IF EXISTS `SchemaSmith_TableColumnCount`;

DELIMITER //

-- How many columns a table in this database has, read with the definer's rights so that a table the caller holds no
-- privilege on, or one on only some of its columns, is counted in full. The deploy compares it with what the caller's own
-- catalog shows, to name a declared table the caller cannot fully see before anything is compared. It reads only the
-- database it is installed in (DATABASE() inside a routine), and returns a count, never a definition.
CREATE FUNCTION `SchemaSmith_TableColumnCount`(p_TableName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci)
RETURNS INT
READS SQL DATA
SQL SECURITY DEFINER
BEGIN
    RETURN (SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS c
             WHERE c.TABLE_SCHEMA = DATABASE() AND (@ss_exempt_held IS NULL OR c.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(c.TABLE_NAME AS BINARY), @ss_exempt_held) = 0)
               AND CAST(SchemaSmith_IdentifierKey(c.TABLE_NAME) AS BINARY) = CAST(SchemaSmith_IdentifierKey(p_TableName) AS BINARY)
               -- A name MariaDB can look up, so it opens this table only and not every table in the database.
               /*M! AND (@@lower_case_table_names = 2 OR c.TABLE_NAME = CONVERT(SchemaSmith_IdentifierKey(p_TableName) USING utf8mb3)) */);
END //

DELIMITER ;

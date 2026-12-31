-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

DELIMITER //

DROP PROCEDURE IF EXISTS SchemaSmith_RowsBreakingForeignKey//

-- Whether stored rows of a table have no matching row for one of its foreign keys, read from the key as it stands: 1 yes,
-- 0 no, 2 when the key or the rows could not be read. p_Query finds those rows. A row with a NULL in the key is fine.
CREATE PROCEDURE SchemaSmith_RowsBreakingForeignKey(
    IN p_Schema VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_Table VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_Key VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    OUT p_Break TINYINT,
    OUT p_Query TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci
)
SQL SECURITY INVOKER
BEGIN
    DECLARE v_SchemaCi VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci DEFAULT p_Schema;
    DECLARE v_From TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;

    SET p_Break = 2;
    SELECT CONCAT(' FROM ', SchemaSmith_SafeBacktickWrap(p_Schema), '.', SchemaSmith_SafeBacktickWrap(p_Table), ' c WHERE ',
                  GROUP_CONCAT('c.', SchemaSmith_SafeBacktickWrap(k.COLUMN_NAME), ' IS NOT NULL' ORDER BY k.ORDINAL_POSITION SEPARATOR ' AND '),
                  ' AND NOT EXISTS (SELECT 1 FROM ', SchemaSmith_SafeBacktickWrap(MAX(k.REFERENCED_TABLE_SCHEMA)), '.', SchemaSmith_SafeBacktickWrap(MAX(k.REFERENCED_TABLE_NAME)), ' p WHERE ',
                  GROUP_CONCAT('p.', SchemaSmith_SafeBacktickWrap(k.REFERENCED_COLUMN_NAME), ' = c.', SchemaSmith_SafeBacktickWrap(k.COLUMN_NAME) ORDER BY k.ORDINAL_POSITION SEPARATOR ' AND '), ')')
      INTO v_From
      FROM INFORMATION_SCHEMA.KEY_COLUMN_USAGE k
     WHERE k.TABLE_SCHEMA = v_SchemaCi AND SchemaSmith_IdentifierKey(k.TABLE_SCHEMA) = SchemaSmith_IdentifierKey(p_Schema) /*M! AND (@@lower_case_table_names = 2 OR k.TABLE_SCHEMA = CONVERT(IF(@@lower_case_table_names = 0, p_Schema, LOWER(p_Schema)) USING utf8mb3)) */
       AND SchemaSmith_IdentifierKey(k.TABLE_NAME) = SchemaSmith_IdentifierKey(p_Table) /*M! AND (@@lower_case_table_names = 2 OR k.TABLE_NAME = CONVERT(IF(@@lower_case_table_names = 0, p_Table, LOWER(p_Table)) USING utf8mb3)) */
       AND SchemaSmith_NameKeyCI(k.CONSTRAINT_NAME) = SchemaSmith_NameKeyCI(p_Key)
       AND k.REFERENCED_TABLE_NAME IS NOT NULL;
    SET p_Query = COALESCE(CONCAT('SELECT c.*', v_From), CONCAT('SHOW CREATE TABLE ', SchemaSmith_SafeBacktickWrap(p_Schema), '.', SchemaSmith_SafeBacktickWrap(p_Table)));
    IF v_From IS NOT NULL THEN
        BEGIN
            DECLARE EXIT HANDLER FOR SQLEXCEPTION SET p_Break = 2;
            SET @ss_rows_break = 0;
            SET @exec_sql = CONCAT('SELECT EXISTS (SELECT 1', v_From, ') INTO @ss_rows_break');
            PREPARE stmt FROM @exec_sql;
            EXECUTE stmt;
            DEALLOCATE PREPARE stmt;
            SET p_Break = @ss_rows_break;
        END;
    END IF;
END//

DELIMITER ;

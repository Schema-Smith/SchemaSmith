-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

DELIMITER //

DROP PROCEDURE IF EXISTS SchemaSmith_RowsBreakingForeignKey//

-- Whether stored rows of a table have no matching row for one of its foreign keys: 1 yes, 0 no, 2 when the key or the rows
-- could not be read. p_Query finds those rows. A row with a NULL in the key is fine. The key is read as it stands, or, while
-- it is off, from p_ChildNames and p_RefNames, JSON lists of its columns, and the table it references.
CREATE PROCEDURE SchemaSmith_RowsBreakingForeignKey(
    IN p_Schema VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_Table VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_Key VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_ParentSchema VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_ParentTable VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_ChildNames TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_bin,
    IN p_RefNames TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_bin,
    OUT p_Break TINYINT,
    OUT p_Query TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci
)
SQL SECURITY INVOKER
BEGIN
    DECLARE v_SchemaCi VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci DEFAULT p_Schema;
    DECLARE v_From TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_NotNull TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci DEFAULT NULL;
    DECLARE v_Match TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci DEFAULT NULL;
    DECLARE v_Column VARCHAR(300) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_At INT DEFAULT 0;

    SET p_Break = 2;
    IF p_ChildNames IS NOT NULL THEN
        WHILE v_At < JSON_LENGTH(p_ChildNames) DO
            SET v_Column = CONCAT('c.', SchemaSmith_SafeBacktickWrap(JSON_UNQUOTE(JSON_EXTRACT(p_ChildNames, CONCAT('$[', v_At, ']')))));
            SET v_NotNull = CONCAT_WS(' AND ', v_NotNull, CONCAT(v_Column, ' IS NOT NULL'));
            SET v_Match = CONCAT_WS(' AND ', v_Match, CONCAT('p.', SchemaSmith_SafeBacktickWrap(JSON_UNQUOTE(JSON_EXTRACT(p_RefNames, CONCAT('$[', v_At, ']')))), ' = ', v_Column));
            SET v_At = v_At + 1;
        END WHILE;
        SET v_From = CONCAT(' FROM ', SchemaSmith_SafeBacktickWrap(p_Schema), '.', SchemaSmith_SafeBacktickWrap(p_Table), ' c WHERE ', v_NotNull,
                            ' AND NOT EXISTS (SELECT 1 FROM ', SchemaSmith_SafeBacktickWrap(p_ParentSchema), '.', SchemaSmith_SafeBacktickWrap(p_ParentTable), ' p WHERE ', v_Match, ')');
    ELSE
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
    END IF;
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

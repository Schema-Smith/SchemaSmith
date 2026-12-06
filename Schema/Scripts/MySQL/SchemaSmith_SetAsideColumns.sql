-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

DROP FUNCTION IF EXISTS `SchemaSmith_SetAsideColumns`;

DELIMITER //

-- A set-aside foreign key's column list, stored as a JSON array of names, as the quoted list an ALTER TABLE takes. Each
-- name is quoted here, so nothing stored is ever run as text. NULL unless the list is an array of 1 to 64 non-empty names
-- of at most 64 characters, and, when a table is given, every name is a column of that table. Read with the caller's
-- rights: the deploy checks what it is about to restore against what it can see.
CREATE FUNCTION `SchemaSmith_SetAsideColumns`(p_Names TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_bin,
                                              p_Schema VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
                                              p_Table VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci)
RETURNS TEXT CHARSET utf8mb4 COLLATE utf8mb4_unicode_ci
NOT DETERMINISTIC
READS SQL DATA
SQL SECURITY INVOKER
BEGIN
    DECLARE v_Count INT;
    DECLARE v_I INT DEFAULT 0;
    DECLARE v_Element TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
    DECLARE v_Name TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_SchemaCi VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci;
    DECLARE v_List TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci DEFAULT NULL;

    IF p_Names IS NULL OR JSON_VALID(p_Names) = 0 THEN
        RETURN NULL;
    END IF;
    IF JSON_TYPE(p_Names) <> 'ARRAY' THEN
        RETURN NULL;
    END IF;
    SET v_Count = JSON_LENGTH(p_Names);
    IF v_Count < 1 OR v_Count > 64 THEN
        RETURN NULL;
    END IF;
    SET v_SchemaCi = p_Schema;
    WHILE v_I < v_Count DO
        SET v_Element = JSON_EXTRACT(p_Names, CONCAT('$[', v_I, ']'));
        IF JSON_TYPE(v_Element) <> 'STRING' THEN
            RETURN NULL;
        END IF;
        SET v_Name = JSON_UNQUOTE(v_Element);
        IF v_Name = '' OR CHAR_LENGTH(v_Name) > 64 THEN
            RETURN NULL;
        END IF;
        IF p_Table IS NOT NULL AND NOT EXISTS (
            SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS c
             WHERE c.TABLE_SCHEMA = v_SchemaCi AND SchemaSmith_IdentifierKey(c.TABLE_SCHEMA) = SchemaSmith_IdentifierKey(p_Schema) /*M! AND (@@lower_case_table_names = 2 OR c.TABLE_SCHEMA = CONVERT(IF(@@lower_case_table_names = 0, p_Schema, LOWER(p_Schema)) USING utf8mb3)) */
               AND SchemaSmith_IdentifierKey(c.TABLE_NAME) = SchemaSmith_IdentifierKey(p_Table) /*M! AND (@@lower_case_table_names = 2 OR c.TABLE_NAME = CONVERT(IF(@@lower_case_table_names = 0, p_Table, LOWER(p_Table)) USING utf8mb3)) */
               AND SchemaSmith_NameKeyCI(c.COLUMN_NAME) = SchemaSmith_NameKeyCI(v_Name)) THEN
            RETURN NULL;
        END IF;
        SET v_List = CONCAT_WS(',', v_List, SchemaSmith_QuoteIdentifier(v_Name));
        SET v_I = v_I + 1;
    END WHILE;
    RETURN v_List;
END //

DELIMITER ;

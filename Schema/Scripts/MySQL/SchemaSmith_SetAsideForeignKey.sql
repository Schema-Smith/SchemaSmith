-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

DELIMITER //

DROP PROCEDURE IF EXISTS SchemaSmith_SetAsideForeignKey//

-- Drops one foreign key a column change needs gone, recorded in SchemaSmith_RebuildSetAsideForeignKeys first, so the foreign-key
-- step, or a deploy that fails before it, puts the key back. Recorded and dropped under the lock SchemaSmith_RebuildTable takes for
-- the same records: another deploy's foreign-key pass would otherwise see the key still there and clear the record.
CREATE PROCEDURE SchemaSmith_SetAsideForeignKey(
    IN p_Schema VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_Table VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin,
    IN p_Key VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin,
    IN p_DropSql TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci
)
SQL SECURITY INVOKER
BEGIN
    DECLARE v_DbCi VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci DEFAULT p_Schema;
    DECLARE v_DbKey VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT SchemaSmith_IdentifierKey(p_Schema);
    DECLARE v_TableKey VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT SchemaSmith_IdentifierKey(p_Table);
    DECLARE v_NameKey VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT SchemaSmith_NameKeyCI(p_Key);
    DECLARE v_Lock VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;

    SET SESSION group_concat_max_len = 1000000;
    -- Same definition as in SchemaSmith_RebuildTable.
    CREATE TEMPORARY TABLE IF NOT EXISTS _SchemaSmith_SetAsideThisRun (
        ChildSchema VARCHAR(64) COLLATE utf8mb4_bin NOT NULL,
        ChildTable VARCHAR(64) COLLATE utf8mb4_bin NOT NULL,
        KeyName VARCHAR(64) COLLATE utf8mb4_bin NOT NULL,
        ParentSchema VARCHAR(64) COLLATE utf8mb4_bin NOT NULL,
        ParentTable VARCHAR(64) COLLATE utf8mb4_bin NOT NULL,
        ChildColumnNames TEXT COLLATE utf8mb4_bin NOT NULL,
        ReferencedColumnNames TEXT COLLATE utf8mb4_bin NOT NULL,
        DeleteRule VARCHAR(64) NOT NULL,
        UpdateRule VARCHAR(64) NOT NULL,
        PRIMARY KEY (ChildSchema, ChildTable, KeyName)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    -- MySQL below 8.0.14 gives a foreign key's referenced column in lowercase; its table's own column list keeps the declared spelling.
    REPLACE INTO _SchemaSmith_SetAsideThisRun (ChildSchema, ChildTable, KeyName, ParentSchema, ParentTable, ChildColumnNames, ReferencedColumnNames, DeleteRule, UpdateRule)
    SELECT kcu.TABLE_SCHEMA, kcu.TABLE_NAME, kcu.CONSTRAINT_NAME, MAX(kcu.REFERENCED_TABLE_SCHEMA), MAX(kcu.REFERENCED_TABLE_NAME),
           CONCAT('[', GROUP_CONCAT(JSON_QUOTE(kcu.COLUMN_NAME) ORDER BY kcu.ORDINAL_POSITION SEPARATOR ','), ']'),
           CONCAT('[', GROUP_CONCAT(JSON_QUOTE(COALESCE(CASE WHEN SchemaSmith_ServerVersionPatchNum() BETWEEN 80000 AND 80013 THEN (SELECT c.COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS c WHERE c.TABLE_SCHEMA = kcu.REFERENCED_TABLE_SCHEMA AND c.TABLE_NAME = kcu.REFERENCED_TABLE_NAME AND c.COLUMN_NAME = kcu.REFERENCED_COLUMN_NAME LIMIT 1) END, kcu.REFERENCED_COLUMN_NAME)) ORDER BY kcu.ORDINAL_POSITION SEPARATOR ','), ']'),
           MAX(rc.DELETE_RULE), MAX(rc.UPDATE_RULE)
      FROM INFORMATION_SCHEMA.KEY_COLUMN_USAGE kcu
      JOIN INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS rc
        ON rc.CONSTRAINT_SCHEMA = kcu.CONSTRAINT_SCHEMA AND rc.TABLE_NAME = kcu.TABLE_NAME AND rc.CONSTRAINT_NAME = kcu.CONSTRAINT_NAME
     WHERE kcu.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR kcu.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(kcu.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(kcu.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR kcu.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
       AND SchemaSmith_IdentifierKey(kcu.TABLE_NAME) = v_TableKey /*M! AND (@@lower_case_table_names = 2 OR kcu.TABLE_NAME = CONVERT(v_TableKey USING utf8mb3)) */
       AND SchemaSmith_NameKeyCI(kcu.CONSTRAINT_NAME) = v_NameKey
       AND kcu.REFERENCED_TABLE_NAME IS NOT NULL
     GROUP BY kcu.TABLE_SCHEMA, kcu.TABLE_NAME, kcu.CONSTRAINT_NAME;

    SELECT (SELECT CONCAT('ss_rbfk_', LEFT(SHA2(CONCAT(m.ParentSchema, '.', m.ParentTable), 256), 32)) FROM _SchemaSmith_SetAsideThisRun m
             WHERE SchemaSmith_IdentifierKey(m.ChildTable) = v_TableKey AND SchemaSmith_NameKeyCI(m.KeyName) = v_NameKey LIMIT 1) INTO v_Lock;
    IF v_Lock IS NULL THEN
        SET @ss_msg = LEFT(CONCAT('Foreign key ', p_Table, '.', p_Key, ' could not be read, so it was not dropped'), 128);
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
    END IF;
    IF COALESCE(GET_LOCK(v_Lock, 60), 0) <> 1 THEN
        SET @ss_msg = LEFT(CONCAT('Column change on ', p_Table, ' stopped: another deploy holds the lock of key ', p_Key), 128);
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
    END IF;
    BEGIN
        DECLARE EXIT HANDLER FOR SQLEXCEPTION
        BEGIN
            DO RELEASE_LOCK(v_Lock);
            RESIGNAL;
        END;
        -- Held until this deploy's foreign-key pass ends, so another deploy's pass leaves the keys to it (SchemaSmith_SetAsideRunIsLive).
        IF COALESCE(IS_USED_LOCK(CONCAT('ss_rbrun_', CONNECTION_ID())), 0) <> CONNECTION_ID() THEN
            DO GET_LOCK(CONCAT('ss_rbrun_', CONNECTION_ID()), 0);
        END IF;
        REPLACE INTO SchemaSmith_RebuildSetAsideForeignKeys (ChildSchema, ChildTable, KeyName, ParentSchema, ParentTable,
                                                             ChildColumnNames, ReferencedColumnNames, DeleteRule, UpdateRule, Declared, SessionId)
        SELECT m.ChildSchema, m.ChildTable, m.KeyName, m.ParentSchema, m.ParentTable, m.ChildColumnNames, m.ReferencedColumnNames, m.DeleteRule, m.UpdateRule, 1, CONNECTION_ID()
          FROM _SchemaSmith_SetAsideThisRun m
         WHERE SchemaSmith_IdentifierKey(m.ChildTable) = v_TableKey AND SchemaSmith_NameKeyCI(m.KeyName) = v_NameKey;
        SET @exec_sql = p_DropSql;
        PREPARE stmt FROM @exec_sql;
        EXECUTE stmt;
        DEALLOCATE PREPARE stmt;
    END;
    DO RELEASE_LOCK(v_Lock);
END//

DELIMITER ;

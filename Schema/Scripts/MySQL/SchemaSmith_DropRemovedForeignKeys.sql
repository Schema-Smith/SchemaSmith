-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

DELIMITER //

-- Drops the foreign keys on the package's tables that it does not declare. The table step calls it, so that a row such a key
-- references can leave in the data delivery of the same deploy, as on SQL Server and PostgreSQL; the foreign-key step calls it
-- again. The callers decide whether DropForeignKeysRemovedFromProduct is on for the run.
DROP PROCEDURE IF EXISTS SchemaSmith_DropRemovedForeignKeys//

CREATE PROCEDURE SchemaSmith_DropRemovedForeignKeys(
    IN p_ProductName VARCHAR(100) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_WhatIf TINYINT
)
SQL SECURITY INVOKER
BEGIN
    DECLARE v_DbCi VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci DEFAULT p_DatabaseName;
    DECLARE v_DbKey VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT SchemaSmith_IdentifierKey(p_DatabaseName);

    SET SESSION group_concat_max_len = 1000000;

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_LiveForeignKeys;
    CREATE TEMPORARY TABLE _SchemaSmith_LiveForeignKeys (
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        ConstraintKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        ConstraintName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        PRIMARY KEY (TableKey, ConstraintKey)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    INSERT IGNORE INTO _SchemaSmith_LiveForeignKeys (TableKey, ConstraintKey, TableName, ConstraintName)
    SELECT SchemaSmith_IdentifierKey(tc.TABLE_NAME), SchemaSmith_NameKeyCI(tc.CONSTRAINT_NAME),
           CONVERT(tc.TABLE_NAME USING utf8mb4), CONVERT(tc.CONSTRAINT_NAME USING utf8mb4)
      FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
     WHERE tc.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR tc.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(tc.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(tc.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
       AND tc.CONSTRAINT_TYPE = 'FOREIGN KEY';

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FKsToDrop;
    CREATE TEMPORARY TABLE _SchemaSmith_FKsToDrop (
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        ConstraintName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        PRIMARY KEY (TableName, ConstraintName)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    INSERT IGNORE INTO _SchemaSmith_FKsToDrop (TableName, ConstraintName)
    SELECT fe.TableName, fe.ConstraintName
    FROM _SchemaSmith_LiveForeignKeys fe
    -- Any key on a table the package declares, whoever made it, as on SQL Server and PostgreSQL; a table it does not
    -- declare is not its to change.
    WHERE EXISTS (SELECT 1 FROM _SchemaSmith_Tables t
                   WHERE t.TableKey = fe.TableKey AND COALESCE(t.DropForeignKeysRemovedFromProduct, 1) = 1)
      -- Not in current definition
      AND NOT EXISTS (
          SELECT 1 FROM _SchemaSmith_ForeignKeys f
          WHERE f.TableKey = fe.TableKey AND f.KeyNameKey = fe.ConstraintKey
      );

    IF p_WhatIf = 1 THEN
        -- WhatIf drops nothing, so a key the table step would drop is still in the catalog here; preview it once.
        DELETE f FROM _SchemaSmith_FKsToDrop f
         WHERE EXISTS (SELECT 1 FROM SchemaSmith_ChangeAudit a
                  WHERE a.SessionId = CONNECTION_ID() AND a.ObjectType = 'foreignKey' AND a.ActionType = 'wouldDrop'
                    AND CONVERT(a.ObjectName USING utf8mb4) COLLATE utf8mb4_bin = CONVERT(CONCAT(f.TableName, '.', f.ConstraintName) USING utf8mb4) COLLATE utf8mb4_bin);
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), 'Drop unknown foreign keys' FROM DUAL WHERE EXISTS (SELECT 1 FROM _SchemaSmith_FKsToDrop);
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName),
                      '` DROP FOREIGN KEY `', SchemaSmith_EscapeBackticks(ConstraintName), '`')
        FROM _SchemaSmith_FKsToDrop;

        -- #363: WhatIf twin of the ELSE-branch 'foreignKey'/'dropped' audit; same source, wouldDrop.
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'foreignKey', CONCAT(TableName, '.', ConstraintName), 'wouldDrop'
        FROM _SchemaSmith_FKsToDrop;
    ELSE
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), 'Drop unknown foreign keys' FROM DUAL WHERE EXISTS (SELECT 1 FROM _SchemaSmith_FKsToDrop);
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  Drop unknown FK: ', TableName, '.', ConstraintName)
        FROM _SchemaSmith_FKsToDrop;

        -- The keys of one table go in one statement, then the indexes the server made for them.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FKDropStmts;
        CREATE TEMPORARY TABLE _SchemaSmith_FKDropStmts (RowId INT AUTO_INCREMENT PRIMARY KEY, Stmt TEXT, IndexName VARCHAR(512) NULL)
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        -- Two separate INSERTs (MySQL TEMPORARY table can't be referenced twice per statement);
        -- FK drops inserted first get lower RowIds than the index drops.
        INSERT INTO _SchemaSmith_FKDropStmts (Stmt)
        SELECT CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(TableName), '` ',
                      GROUP_CONCAT(CONCAT('DROP FOREIGN KEY `', SchemaSmith_EscapeBackticks(ConstraintName), '`') ORDER BY ConstraintName SEPARATOR ', '))
        FROM _SchemaSmith_FKsToDrop
        GROUP BY TableName;
        -- One index to a statement: another key can need the index, and the rest of the table's drops still run.
        INSERT INTO _SchemaSmith_FKDropStmts (Stmt, IndexName)
        SELECT CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`', SchemaSmith_EscapeBackticks(d.TableName), '` ',
                      'DROP INDEX `', SchemaSmith_EscapeBackticks(d.ConstraintName), '`'),
               CONCAT(d.TableName, '.', d.ConstraintName)
        FROM _SchemaSmith_FKsToDrop d
        JOIN INFORMATION_SCHEMA.STATISTICS s
            ON s.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR s.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(s.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(s.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
            AND SchemaSmith_IdentifierKey(s.TABLE_NAME) = SchemaSmith_IdentifierKey(d.TableName)
            AND SchemaSmith_NameKeyCI(s.INDEX_NAME) = SchemaSmith_NameKeyCI(d.ConstraintName)
            AND s.SEQ_IN_INDEX = 1
        WHERE NOT EXISTS (SELECT 1 FROM _SchemaSmith_Indexes i
                           WHERE i.TableKey = SchemaSmith_IdentifierKey(d.TableName)
                             AND i.IndexKey = SchemaSmith_NameKeyCI(d.ConstraintName));

        -- Object-change audit (#243 E5): one row per FK about to be dropped. Set-based over the
        -- computed _SchemaSmith_FKsToDrop temp (no INFORMATION_SCHEMA — not the #337 shape); the
        -- drop below folds a table's FKs into one ALTER, so per-FK audit is captured here.
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'foreignKey', CONCAT(TableName, '.', ConstraintName), 'dropped'
        FROM _SchemaSmith_FKsToDrop;

        SELECT (SELECT MIN(RowId) FROM _SchemaSmith_FKDropStmts) INTO @v_fkdrop_id;
        WHILE @v_fkdrop_id IS NOT NULL DO
            SELECT Stmt, IndexName INTO @exec_sql, @ss_fk_index FROM _SchemaSmith_FKDropStmts WHERE RowId = @v_fkdrop_id;
            PREPARE stmt FROM @exec_sql;
            SET @ss_fk_needs_index := 0;
            BEGIN
                -- A key the package does not own can use the dropped key's index; the index stays while it does.
                DECLARE CONTINUE HANDLER FOR 1553 SET @ss_fk_needs_index := 1;
                EXECUTE stmt;
            END;
            DEALLOCATE PREPARE stmt;
            IF @ss_fk_needs_index = 1 THEN
                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                VALUES (CONNECTION_ID(), CONCAT('  Kept index ', @ss_fk_index, ': a foreign key needs it'));
            END IF;
            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_FKDropStmts WHERE RowId > @v_fkdrop_id) INTO @v_fkdrop_id;
        END WHILE;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FKDropStmts;

        -- Remove dropped FKs from ProductOwnership
        DELETE po FROM SchemaSmith_ProductOwnership po
        INNER JOIN _SchemaSmith_FKsToDrop ftd
            ON SchemaSmith_OwnedNameMatches(po.ObjectName, ftd.TableName, ftd.ConstraintName) = 1
        WHERE po.ProductName COLLATE utf8mb4_unicode_ci = CONVERT(p_ProductName USING utf8mb4) COLLATE utf8mb4_unicode_ci
          AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_DatabaseName)
          AND po.ObjectType COLLATE utf8mb4_unicode_ci = _utf8mb4'FOREIGN KEY' COLLATE utf8mb4_unicode_ci;
    END IF;

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FKsToDrop;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_LiveForeignKeys;
END//

DELIMITER ;

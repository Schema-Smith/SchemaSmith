-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

DROP PROCEDURE IF EXISTS `SchemaSmith_FreeForeignKeyNames`;

DELIMITER //

-- The engine names the index it makes for a foreign key after the key, and other keys use it too. When the first moves to
-- other columns, that index has to stay but holds the name the key's new index needs (1061). SchemaSmith_ForeignKeyQuench runs
-- this, over its snapshots of the live keys, before it drops a key; a key it cannot make room for is marked refused.
CREATE PROCEDURE `SchemaSmith_FreeForeignKeyNames`(IN p_ProductName VARCHAR(100) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
                                                   IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
                                                   IN p_WhatIf TINYINT)
SQL SECURITY INVOKER
free_names: BEGIN
    DECLARE v_DbCi VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci DEFAULT p_DatabaseName;
    DECLARE v_DbKey VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT SchemaSmith_IdentifierKey(p_DatabaseName);
    DECLARE v_Id INT;
    DECLARE v_TableName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
    DECLARE v_IndexName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
    DECLARE v_NewName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
    DECLARE v_TableKey VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
    DECLARE v_IndexKey VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
    DECLARE v_IndexColumns TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
    DECLARE v_NewColumns TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
    DECLARE v_DeclaredColumns TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
    DECLARE v_DeclaredName VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
    DECLARE v_AuditName VARCHAR(300) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
    DECLARE v_HeldStmt TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
    DECLARE v_HeldSwap, v_Missing, v_Serves, v_IsUnique, v_DeclaredUnique, v_Declared, v_Needed, v_KeyOwned, v_IndexOwned, v_StillNeeded INT DEFAULT 0;
    DECLARE v_HeldMode VARCHAR(8) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_Form VARCHAR(16) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;

    SET SESSION group_concat_max_len = 1000000;

    -- The keys about to be added: changed ones, and ones a table step or an earlier failed deploy left missing.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FKNameWanted;
    CREATE TEMPORARY TABLE _SchemaSmith_FKNameWanted (
        RowId INT AUTO_INCREMENT PRIMARY KEY,
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        IndexKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        AuditName VARCHAR(300) COLLATE utf8mb4_bin NOT NULL,
        NewColumns TEXT COLLATE utf8mb4_bin,
        Missing TINYINT NOT NULL,
        KEY ix_key (TableKey, IndexKey)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    INSERT INTO _SchemaSmith_FKNameWanted (TableKey, IndexKey, AuditName, NewColumns, Missing)
    SELECT f.TableKey, f.KeyNameKey,
           CONCAT(SchemaSmith_StripBacktickWrapping(f.TableName), '.', SchemaSmith_StripBacktickWrapping(f.KeyName)),
           LOWER(SchemaSmith_NormalizeIndexColumns(f.Columns)), e.ConstraintName IS NULL
      FROM _SchemaSmith_ForeignKeys f
      JOIN _SchemaSmith_Tables t ON t.TableKey = f.TableKey AND COALESCE(t.NewTable, 0) = 0
      LEFT JOIN _SchemaSmith_ExistingFKs e ON e.TableKey = f.TableKey AND e.ConstraintKey = f.KeyNameKey
      LEFT JOIN _SchemaSmith_ModifiedFKs m
        ON SchemaSmith_IdentifierKey(m.TableName) = e.TableKey AND m.ConstraintName = e.ConstraintName AND m.Refused = 0
     WHERE e.ConstraintName IS NULL OR m.ConstraintName IS NOT NULL
     ORDER BY f.TableKey, f.KeyNameKey;
    IF NOT EXISTS (SELECT 1 FROM _SchemaSmith_FKNameWanted) THEN
        DROP TEMPORARY TABLE _SchemaSmith_FKNameWanted;
        LEAVE free_names;
    END IF;

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FKNameIndexes;
    CREATE TEMPORARY TABLE _SchemaSmith_FKNameIndexes (
        RowId INT AUTO_INCREMENT PRIMARY KEY,
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        IndexName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        IndexKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        IndexColumns TEXT COLLATE utf8mb4_bin,
        IsUnique TINYINT NOT NULL,
        -- Whether a foreign key can use it: a prefix, an expression, a descending part or another kind of index serves none.
        Serves TINYINT NOT NULL,
        KeyNamed TINYINT NOT NULL DEFAULT 0,
        KEY ix_key (TableKey, IndexKey)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    INSERT INTO _SchemaSmith_FKNameIndexes (TableName, IndexName, TableKey, IndexKey, IndexColumns, IsUnique, Serves)
    SELECT s.TABLE_NAME, s.INDEX_NAME, SchemaSmith_IdentifierKey(s.TABLE_NAME), SchemaSmith_NameKeyCI(s.INDEX_NAME),
           LOWER(GROUP_CONCAT(CONCAT('`', SchemaSmith_EscapeBackticks(s.COLUMN_NAME), '`') ORDER BY s.SEQ_IN_INDEX SEPARATOR ',')),
           MAX(s.NON_UNIQUE) = 0,
           COUNT(*) = SUM(s.INDEX_TYPE = 'BTREE' AND s.SUB_PART IS NULL AND s.COLUMN_NAME IS NOT NULL AND IFNULL(s.COLLATION, '') = 'A')
      FROM INFORMATION_SCHEMA.STATISTICS s
     WHERE s.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR s.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(s.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(s.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
       AND SchemaSmith_IdentifierKey(s.TABLE_NAME) IN (SELECT w.TableKey FROM _SchemaSmith_FKNameWanted w)
     GROUP BY s.TABLE_NAME, s.INDEX_NAME;
    UPDATE _SchemaSmith_FKNameIndexes x
      JOIN _SchemaSmith_FKNameWanted w ON w.TableKey = x.TableKey AND w.IndexKey = x.IndexKey
       SET x.KeyNamed = 1;

    -- Only a key whose name an index already has, and whose new columns no index serves: the engine makes none for it then.
    -- An index named after another key being added does not count, as it can go in this same step.
    DELETE w FROM _SchemaSmith_FKNameWanted w
      LEFT JOIN _SchemaSmith_FKNameIndexes x ON x.TableKey = w.TableKey AND x.IndexKey = w.IndexKey
     WHERE x.IndexKey IS NULL
        OR (x.Serves = 1 AND LEFT(CONCAT(x.IndexColumns, ','), CHAR_LENGTH(w.NewColumns) + 1) = CONCAT(w.NewColumns, ','));
    DELETE w FROM _SchemaSmith_FKNameWanted w
      JOIN _SchemaSmith_FKNameIndexes x
        ON x.TableKey = w.TableKey AND x.KeyNamed = 0 AND x.Serves = 1
       AND LEFT(CONCAT(x.IndexColumns, ','), CHAR_LENGTH(w.NewColumns) + 1) = CONCAT(w.NewColumns, ',');
    IF p_WhatIf = 1 THEN
        -- A preview built no index, so one the package declares counts as built.
        DELETE w FROM _SchemaSmith_FKNameWanted w
          JOIN _SchemaSmith_Indexes i
            ON i.TableKey = w.TableKey AND i.IndexKey <> w.IndexKey
           AND CAST(LEFT(CONCAT(LOWER(SchemaSmith_NormalizeIndexColumns(i.CompareColumns)), ','), CHAR_LENGTH(w.NewColumns) + 1) AS BINARY)
               = CAST(CONCAT(w.NewColumns, ',') AS BINARY);
    END IF;

    -- What the other keys need an index on: each live key that stays as it is, on its own table and on the one it
    -- references, and each key a table step set aside, which comes back later in this deploy.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FKNameNeeds;
    CREATE TEMPORARY TABLE _SchemaSmith_FKNameNeeds (
        RowId INT AUTO_INCREMENT PRIMARY KEY,
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        KeyName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        OwnTable TINYINT NOT NULL,
        NeedColumns TEXT COLLATE utf8mb4_bin,
        ThisIndex TINYINT NOT NULL DEFAULT 0,
        KEY ix_table (TableKey)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    IF EXISTS (SELECT 1 FROM _SchemaSmith_FKNameWanted) THEN
        INSERT INTO _SchemaSmith_FKNameNeeds (TableKey, KeyName, OwnTable, NeedColumns)
        SELECT e.TableKey, e.ConstraintName, 1, LOWER(c.FkColumns)
          FROM _SchemaSmith_ExistingFKs e
          JOIN _SchemaSmith_ExistingFKCols c ON c.TableName = e.TableName AND c.ConstraintName = e.ConstraintName
         WHERE NOT EXISTS (SELECT 1 FROM _SchemaSmith_ModifiedFKs m
                            WHERE SchemaSmith_IdentifierKey(m.TableName) = e.TableKey AND m.ConstraintName = e.ConstraintName AND m.Refused = 0);
        INSERT INTO _SchemaSmith_FKNameNeeds (TableKey, KeyName, OwnTable, NeedColumns)
        SELECT e.ReferencedTableKey, e.ConstraintName, 0, LOWER(c.RefColumns)
          FROM _SchemaSmith_ExistingFKs e
          JOIN _SchemaSmith_ExistingFKCols c ON c.TableName = e.TableName AND c.ConstraintName = e.ConstraintName
         WHERE e.ReferencedSchemaKey = v_DbKey
           AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_ModifiedFKs m
                            WHERE SchemaSmith_IdentifierKey(m.TableName) = e.TableKey AND m.ConstraintName = e.ConstraintName AND m.Refused = 0);
        INSERT INTO _SchemaSmith_FKNameNeeds (TableKey, KeyName, OwnTable, NeedColumns)
        SELECT SchemaSmith_IdentifierKey(sa.ChildTable), sa.KeyName, 1, LOWER(SchemaSmith_SetAsideColumns(sa.ChildColumnNames, NULL, NULL))
          FROM SchemaSmith_RebuildSetAsideForeignKeys sa
         WHERE SchemaSmith_IdentifierKey(sa.ChildSchema) = v_DbKey
           AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_FKNameWanted w
                            WHERE w.TableKey = SchemaSmith_IdentifierKey(sa.ChildTable) AND w.IndexKey = SchemaSmith_NameKeyCI(sa.KeyName));
        INSERT INTO _SchemaSmith_FKNameNeeds (TableKey, KeyName, OwnTable, NeedColumns)
        SELECT SchemaSmith_IdentifierKey(sa.ParentTable), sa.KeyName, 0, LOWER(SchemaSmith_SetAsideColumns(sa.ReferencedColumnNames, NULL, NULL))
          FROM SchemaSmith_RebuildSetAsideForeignKeys sa
         WHERE SchemaSmith_IdentifierKey(sa.ParentSchema) = v_DbKey
           AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_FKNameWanted w
                            WHERE w.TableKey = SchemaSmith_IdentifierKey(sa.ChildTable) AND w.IndexKey = SchemaSmith_NameKeyCI(sa.KeyName));
    END IF;

    -- One at a time: what happens to one index decides whether the next is the only one left for a key.
    SET v_Id = (SELECT MIN(RowId) FROM _SchemaSmith_FKNameWanted);
    WHILE v_Id IS NOT NULL DO
        SELECT w.TableKey, w.IndexKey, w.AuditName, w.NewColumns, w.Missing, x.TableName, x.IndexName, x.IndexColumns, x.IsUnique, x.Serves
          INTO v_TableKey, v_IndexKey, v_AuditName, v_NewColumns, v_Missing, v_TableName, v_IndexName, v_IndexColumns, v_IsUnique, v_Serves
          FROM _SchemaSmith_FKNameWanted w
          JOIN _SchemaSmith_FKNameIndexes x ON x.TableKey = w.TableKey AND x.IndexKey = w.IndexKey
         WHERE w.RowId = v_Id LIMIT 1;
        SELECT COUNT(*), MAX(i.IndexName), MAX(i.IsUnique), LOWER(SchemaSmith_NormalizeIndexColumns(MAX(i.CompareColumns)))
          INTO v_Declared, v_DeclaredName, v_DeclaredUnique, v_DeclaredColumns
          FROM _SchemaSmith_Indexes i WHERE i.TableKey = v_TableKey AND i.IndexKey = v_IndexKey;
        SELECT MAX(h.Stmt), MAX(h.IsSwap), MAX(h.OnlineMode) INTO v_HeldStmt, v_HeldSwap, v_HeldMode
          FROM _SchemaSmith_HeldIndexSwaps h WHERE h.DbKey = v_DbKey AND h.TableKey = v_TableKey AND h.IndexKey = v_IndexKey;

        UPDATE _SchemaSmith_FKNameNeeds n
           SET n.ThisIndex = (v_Serves = 1 AND n.TableKey = v_TableKey
                              AND LEFT(CONCAT(v_IndexColumns, ','), CHAR_LENGTH(n.NeedColumns) + 1) = CONCAT(n.NeedColumns, ',')
                              AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_FKNameIndexes x
                                               WHERE x.TableKey = v_TableKey AND x.IndexKey <> v_IndexKey AND x.Serves = 1
                                                 AND LEFT(CONCAT(x.IndexColumns, ','), CHAR_LENGTH(n.NeedColumns) + 1) = CONCAT(n.NeedColumns, ',')))
         WHERE n.NeedColumns IS NOT NULL;
        SET v_Needed = (SELECT COUNT(*) FROM _SchemaSmith_FKNameNeeds WHERE ThisIndex = 1);
        SET v_NewName = NULL;

        IF v_Needed > 0 AND v_Declared > 0
           AND (LEFT(CONCAT(v_DeclaredColumns, ','), CHAR_LENGTH(v_NewColumns) + 1) <> CONCAT(v_NewColumns, ',')
                OR (p_WhatIf = 0 AND v_HeldStmt IS NULL)) THEN
            -- The package gives the name to an index the key cannot use, so there is no name for the one it needs.
            IF v_Missing = 0 THEN
                SET @ss_fk_refused := @ss_fk_refused + 1;
                UPDATE _SchemaSmith_ModifiedFKs SET Refused = 1
                 WHERE SchemaSmith_IdentifierKey(TableName) = v_TableKey AND SchemaSmith_NameKeyCI(ConstraintName) = v_IndexKey;
            END IF;
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            VALUES (CONNECTION_ID(), CONCAT(IF(p_WhatIf = 1, '  WARNING: Would refuse foreign key ', '  Foreign key '), v_AuditName, ' as declared: index ', v_IndexName,
                                            ' has its name, the package declares that index on other columns, and another foreign key uses it. Declare an index that begins with (',
                                            v_NewColumns, ')', IF(v_Missing = 0, '; the key as it is stays', '')));
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
            SELECT CONNECTION_ID(), 'foreignKey', v_AuditName, 'wouldRefuse', CONCAT('index ', v_IndexName, ' has its name, and the package declares that index on columns the key cannot use')
              FROM (SELECT 1) one WHERE p_WhatIf = 1;
        ELSEIF v_Needed > 0 THEN
            -- The name of a key that uses it, as the engine would have named it for that key; a key only of another table's
            -- has no name on this one.
            SET v_NewName = (SELECT n.KeyName FROM _SchemaSmith_FKNameNeeds n
                              WHERE n.ThisIndex = 1 AND n.OwnTable = 1
                                AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_FKNameIndexes x WHERE x.TableKey = v_TableKey AND x.IndexKey = SchemaSmith_NameKeyCI(n.KeyName))
                                AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_Indexes i WHERE i.TableKey = v_TableKey AND i.IndexKey = SchemaSmith_NameKeyCI(n.KeyName))
                              ORDER BY EXISTS (SELECT 1 FROM _SchemaSmith_ForeignKeys f WHERE f.TableKey = v_TableKey AND f.KeyNameKey = SchemaSmith_NameKeyCI(n.KeyName)) DESC, n.KeyName
                              LIMIT 1);
            CALL SchemaSmith_MoveForeignKeyIndex(p_ProductName, p_DatabaseName, v_TableName, v_IndexName, p_WhatIf, v_NewName);
            UPDATE _SchemaSmith_FKNameIndexes SET IndexKey = SchemaSmith_NameKeyCI(v_NewName), IndexName = v_NewName, KeyNamed = 0
             WHERE TableKey = v_TableKey AND IndexKey = v_IndexKey;
            IF v_HeldStmt IS NOT NULL THEN
                -- The index step could not replace this index while the other key used it. Its old form has another name now,
                -- so only the half of the swap that builds the new one is left.
                SET v_HeldStmt = REPLACE(v_HeldStmt, CONCAT(' DROP INDEX ', v_DeclaredName, ', ADD '), ' ADD ');
                CALL SchemaSmith_ExecuteOnline(v_HeldStmt, v_HeldMode, 0, IF(v_HeldSwap = 2, 2, 0), p_DatabaseName, v_TableName, v_Form);
                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), CONCAT('  Created index ', v_TableName, '.', v_IndexName, ' as declared'));
                INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Mode)
                VALUES (CONNECTION_ID(), 'index', CONCAT(v_TableName, '.', v_IndexName), 'created', v_Form);
                DELETE FROM _SchemaSmith_HeldIndexSwaps WHERE DbKey = v_DbKey AND TableKey = v_TableKey AND IndexKey = v_IndexKey;
            END IF;
        ELSEIF v_Missing = 0 THEN
            -- Dropped with the key's old form, below in SchemaSmith_ForeignKeyQuench, and made again for the new one: a swap
            -- held for the same index as the engine then makes is done with.
            IF v_DeclaredUnique = 0 AND v_DeclaredColumns = v_NewColumns THEN
                DELETE FROM _SchemaSmith_HeldIndexSwaps WHERE DbKey = v_DbKey AND TableKey = v_TableKey AND IndexKey = v_IndexKey;
            END IF;
            DELETE FROM _SchemaSmith_FKNameIndexes WHERE TableKey = v_TableKey AND IndexKey = v_IndexKey;
        ELSEIF v_Declared = 0 THEN
            -- The key is gone and its index stayed. It goes too when this product owned the key and the index was only the
            -- key's; any other index is someone's own, and only gives up the name.
            SELECT COALESCE(SUM(po.ObjectType COLLATE utf8mb4_unicode_ci = _utf8mb4'FOREIGN KEY' COLLATE utf8mb4_unicode_ci), 0),
                   COALESCE(SUM(po.ObjectType COLLATE utf8mb4_unicode_ci = _utf8mb4'INDEX' COLLATE utf8mb4_unicode_ci), 0)
              INTO v_KeyOwned, v_IndexOwned
              FROM SchemaSmith_ProductOwnership po
             WHERE CAST(CONVERT(po.ProductName USING utf8mb4) AS BINARY) = CAST(CONVERT(p_ProductName USING utf8mb4) AS BINARY)
               AND SchemaSmith_IdentifierKey(po.ObjectSchema) = v_DbKey
               AND SchemaSmith_OwnedNameMatches(po.ObjectName, v_TableName, v_IndexName) = 1;
            SET v_StillNeeded = 1;
            IF v_KeyOwned > 0 AND v_IndexOwned = 0 AND v_IsUnique = 0 THEN
                SET v_StillNeeded = 0;
                SET @exec_sql = CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`',
                                       SchemaSmith_EscapeBackticks(v_TableName), '` DROP INDEX `', SchemaSmith_EscapeBackticks(v_IndexName), '`');
                IF p_WhatIf = 1 THEN
                    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), @exec_sql);
                ELSE
                    BEGIN
                        DECLARE CONTINUE HANDLER FOR 1553 SET v_StillNeeded = 1;
                        PREPARE stmt FROM @exec_sql;
                        EXECUTE stmt;
                        DEALLOCATE PREPARE stmt;
                    END;
                END IF;
                IF v_StillNeeded = 0 THEN
                    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                    VALUES (CONNECTION_ID(), CONCAT('  Drop index: ', v_TableName, '.', v_IndexName, ' (left from the foreign key on its old columns)'));
                    INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
                    VALUES (CONNECTION_ID(), 'index', CONCAT(v_TableName, '.', v_IndexName), IF(p_WhatIf = 1, 'wouldDrop', 'dropped'));
                    DELETE FROM _SchemaSmith_FKNameIndexes WHERE TableKey = v_TableKey AND IndexKey = v_IndexKey;
                END IF;
            END IF;
            IF v_StillNeeded = 1 THEN
                CALL SchemaSmith_MoveForeignKeyIndex(p_ProductName, p_DatabaseName, v_TableName, v_IndexName, p_WhatIf, v_NewName);
                UPDATE _SchemaSmith_FKNameIndexes SET IndexKey = SchemaSmith_NameKeyCI(v_NewName), IndexName = v_NewName, KeyNamed = 0
                 WHERE TableKey = v_TableKey AND IndexKey = v_IndexKey;
            END IF;
        END IF;
        SET v_Id = (SELECT MIN(RowId) FROM _SchemaSmith_FKNameWanted WHERE RowId > v_Id);
    END WHILE;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FKNameWanted;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FKNameIndexes;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FKNameNeeds;
END //

DELIMITER ;

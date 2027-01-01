-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

DELIMITER //

DROP PROCEDURE IF EXISTS SchemaSmith_RestoreSetAsideForeignKeys//

-- Puts back the foreign keys recorded in SchemaSmith_RebuildSetAsideForeignKeys. SchemaSmith_ForeignKeyQuench calls it once the
-- declared keys are added; SchemaQuench calls it with p_AfterFailure when a deploy fails after taking keys off.
-- A key goes back whatever the rows hold, so that it refuses the next bad row, and these engines keep no mark that it was not
-- checked. One that stored rows break keeps its record: PutBack is 1 while the key goes back and 2 once it is there over such
-- rows. Later deploys look at the rows again, and one that declares the key fails while they are there.
CREATE PROCEDURE SchemaSmith_RestoreSetAsideForeignKeys(
    IN p_ProductName VARCHAR(100) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_WhatIf TINYINT,
    IN p_DropForeignKeysRemovedFromProduct TINYINT,
    IN p_AfterFailure TINYINT
)
SQL SECURITY INVOKER
BEGIN
    DECLARE v_DbKey VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT SchemaSmith_IdentifierKey(p_DatabaseName);
    DECLARE v_SaId INT;
    DECLARE v_SaChildSchema VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_SaChildTable VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_SaKeyName VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_SaParentSchema VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_SaParentTable VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_SaChildCi VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci;
    DECLARE v_SaParentCi VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci;
    DECLARE v_SaRefColumns TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_SaChildColumns TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_SaChildNames TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
    DECLARE v_SaRefNames TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
    DECLARE v_SaDeleteRule VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_SaUpdateRule VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_SaStatement TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_SaProblem VARCHAR(300) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_SaThisRun INT DEFAULT 0;
    DECLARE v_SaSession BIGINT;
    DECLARE v_SaUnreadable VARCHAR(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_SaLabel VARCHAR(200) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_SaError VARCHAR(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_SaFailed TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci DEFAULT NULL;
    DECLARE v_SaChildExists INT DEFAULT 0;
    DECLARE v_SaParentExists INT DEFAULT 0;
    DECLARE v_SaKeyExists INT DEFAULT 0;
    DECLARE v_SaParentReady INT DEFAULT 0;
    DECLARE v_SaRemoved TINYINT DEFAULT 0;
    DECLARE v_SaRowsBreak TINYINT DEFAULT 0;
    DECLARE v_SaPutBack TINYINT DEFAULT 0;
    DECLARE v_SaDeclared TINYINT DEFAULT 0;
    DECLARE v_SaQuery TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_SaHelp TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_SaBroken VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci DEFAULT NULL;
    DECLARE v_SaBrokenCount INT DEFAULT 0;
    DECLARE v_SaRecorded INT DEFAULT 0;
    DECLARE v_SaThisFailed TINYINT DEFAULT 0;
    DECLARE v_SavedChecks INT DEFAULT 1;
    DECLARE v_SaLock VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;

    SET SESSION group_concat_max_len = 1000000;

    IF EXISTS (SELECT 1 FROM SchemaSmith_RebuildSetAsideForeignKeys) THEN
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 
                IF(p_AfterFailure = 1, 'Put back foreign keys taken off before the deploy failed', 'Restore foreign keys set aside by a table rebuild'));
        -- Same definition as in SchemaSmith_RebuildTable, which fills it; empty when this session set no key aside.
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
        SET v_SavedChecks = @@SESSION.foreign_key_checks;
        SET v_SaId = (SELECT MIN(Id) FROM SchemaSmith_RebuildSetAsideForeignKeys);
        WHILE v_SaId IS NOT NULL DO
            SELECT ChildSchema, ChildTable, KeyName, ParentSchema, ParentTable, ChildColumnNames, ReferencedColumnNames, DeleteRule, UpdateRule, SessionId, PutBack
              INTO v_SaChildSchema, v_SaChildTable, v_SaKeyName, v_SaParentSchema, v_SaParentTable, v_SaChildNames, v_SaRefNames,
                   v_SaDeleteRule, v_SaUpdateRule, v_SaSession, v_SaPutBack
              FROM SchemaSmith_RebuildSetAsideForeignKeys WHERE Id = v_SaId;
            -- A key this run set aside is restored from this session's own copy, read from the catalog. Any other row -- left
            -- by a run that stopped, or written by someone else -- is only ever rebuilt from checked parts, below.
            SELECT COUNT(*) INTO v_SaThisRun FROM _SchemaSmith_SetAsideThisRun m
             WHERE CAST(m.ChildSchema AS BINARY) = CAST(v_SaChildSchema AS BINARY) AND CAST(m.ChildTable AS BINARY) = CAST(v_SaChildTable AS BINARY)
               AND CAST(m.KeyName AS BINARY) = CAST(v_SaKeyName AS BINARY) AND CAST(m.ParentSchema AS BINARY) = CAST(v_SaParentSchema AS BINARY)
               AND CAST(m.ParentTable AS BINARY) = CAST(v_SaParentTable AS BINARY);
            IF v_SaThisRun > 0 THEN
                SELECT m.ChildColumnNames, m.ReferencedColumnNames, m.DeleteRule, m.UpdateRule
                  INTO v_SaChildNames, v_SaRefNames, v_SaDeleteRule, v_SaUpdateRule
                  FROM _SchemaSmith_SetAsideThisRun m
                 WHERE CAST(m.ChildSchema AS BINARY) = CAST(v_SaChildSchema AS BINARY) AND CAST(m.ChildTable AS BINARY) = CAST(v_SaChildTable AS BINARY)
                   AND CAST(m.KeyName AS BINARY) = CAST(v_SaKeyName AS BINARY);
            END IF;
            SET v_SaChildCi = v_SaChildSchema;
            SET v_SaParentCi = v_SaParentSchema;
            SET v_SaLabel = CONCAT(v_SaChildSchema, '.', v_SaChildTable, '.', v_SaKeyName);

            -- Taken before the key is looked for, and held until it is restored or cleared: a rebuild records its keys and
            -- drops them under this lock, so a key read as still there by a pass that only checked the lock afterwards had
            -- been dropped in between, and clearing its record lost it. Another pass holds it only for one key, so it waits.
            SET v_SaLock = CONCAT('ss_rbfk_', LEFT(SHA2(CONCAT(v_SaParentSchema, '.', v_SaParentTable), 256), 32));
            IF v_SaThisRun = 0 AND SchemaSmith_SetAsideRunIsLive(v_SaSession) = 1 THEN
                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                VALUES (CONNECTION_ID(), CONCAT('  Foreign key ', v_SaLabel, ' waits: the deploy that set it aside is still running, and puts it back itself; if that deploy stops first, the next deploy does'));
                INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
                VALUES (CONNECTION_ID(), 'foreignKey', CONCAT(v_SaChildTable, '.', v_SaKeyName), 'waiting');
            ELSEIF COALESCE(GET_LOCK(v_SaLock, 10), 0) <> 1 THEN
                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                VALUES (CONNECTION_ID(), CONCAT('  Foreign key ', v_SaLabel, ' waits: another deploy is still rebuilding ', v_SaParentSchema, '.', v_SaParentTable));
            ELSE
            BEGIN
            DECLARE EXIT HANDLER FOR SQLEXCEPTION
            BEGIN
                DO RELEASE_LOCK(v_SaLock);
                RESIGNAL;
            END;
            -- Read before the lock, so the deploy that held it may have cleared it since, a key its product removed among them.
            SELECT COUNT(*) INTO v_SaRecorded FROM SchemaSmith_RebuildSetAsideForeignKeys WHERE Id = v_SaId;
            -- A row can name a table in a database that is gone, or one this account may not read: the first is a table that
            -- no longer exists; the second is named and left, and neither stops the restore of the others.
            SET v_SaUnreadable = NULL;
            BEGIN
                DECLARE EXIT HANDLER FOR 1049 SET v_SaChildExists = 0;
                DECLARE EXIT HANDLER FOR 1044, 1142, 1143
                BEGIN
                    GET DIAGNOSTICS CONDITION 1 v_SaUnreadable = MESSAGE_TEXT;
                    SET v_SaChildExists = 1;
                END;
                CALL SchemaSmith_BaseTableExists(v_SaChildSchema, v_SaChildTable, v_SaChildExists);
            END;
            SELECT COUNT(*) INTO v_SaKeyExists FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
             WHERE tc.TABLE_SCHEMA = v_SaChildCi AND SchemaSmith_IdentifierKey(tc.TABLE_SCHEMA) = SchemaSmith_IdentifierKey(v_SaChildSchema) /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_SCHEMA = CONVERT(IF(@@lower_case_table_names = 0, v_SaChildSchema, LOWER(v_SaChildSchema)) USING utf8mb3)) */
               AND SchemaSmith_IdentifierKey(tc.TABLE_NAME) = SchemaSmith_IdentifierKey(v_SaChildTable) /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_NAME = CONVERT(IF(@@lower_case_table_names = 0, v_SaChildTable, LOWER(v_SaChildTable)) USING utf8mb3)) */
               AND tc.CONSTRAINT_TYPE = 'FOREIGN KEY' AND SchemaSmith_NameKeyCI(tc.CONSTRAINT_NAME) = SchemaSmith_NameKeyCI(v_SaKeyName);
            -- The referenced table too, when it is in this database: one another session's DDL holds reads as having no
            -- columns, so its existence check raises the skip (the deploy waits and runs the step again) before its columns
            -- are read, rather than the key being reported as naming columns its table does not have.
            IF SchemaSmith_IdentifierKey(v_SaParentSchema) = v_DbKey THEN
                BEGIN
                    DECLARE EXIT HANDLER FOR 1049, 1044, 1142, 1143 SET v_SaParentExists = 0;
                    CALL SchemaSmith_BaseTableExists(v_SaParentSchema, v_SaParentTable, v_SaParentExists);
                END;
            END IF;
            -- Checked once the child is known to be there and readable: a catalog read of a table another session's DDL holds
            -- is raised by the existence check above, not read here as a list of columns that do not exist.
            SET v_SaChildColumns = SchemaSmith_SetAsideColumns(v_SaChildNames, v_SaChildSchema, v_SaChildTable);
            SET v_SaRefColumns = SchemaSmith_SetAsideColumns(v_SaRefNames, v_SaParentSchema, v_SaParentTable);
            SET v_SaProblem = CASE
                WHEN SchemaSmith_IdentifierKey(v_SaParentSchema) <> v_DbKey THEN 'it names a referenced table outside this database'
                WHEN v_SaParentExists = 0 THEN CONCAT('its referenced table ', v_SaParentSchema, '.', v_SaParentTable, ' no longer exists')
                WHEN UPPER(v_SaDeleteRule) NOT IN ('RESTRICT', 'CASCADE', 'SET NULL', 'NO ACTION', 'SET DEFAULT')
                  OR UPPER(v_SaUpdateRule) NOT IN ('RESTRICT', 'CASCADE', 'SET NULL', 'NO ACTION', 'SET DEFAULT')
                    THEN 'its ON DELETE or ON UPDATE action is not one a foreign key can have'
                WHEN v_SaRefColumns IS NULL THEN CONCAT('its referenced columns are not columns of ', v_SaParentSchema, '.', v_SaParentTable)
                WHEN v_SaChildColumns IS NULL THEN CONCAT('its columns are not columns of ', v_SaChildSchema, '.', v_SaChildTable)
                WHEN JSON_LENGTH(v_SaChildNames) <> JSON_LENGTH(v_SaRefNames) THEN 'it has a different number of columns and referenced columns'
                ELSE NULL END;
            SET v_SaStatement = IF(v_SaChildColumns IS NULL OR v_SaRefColumns IS NULL OR v_SaProblem LIKE 'its ON DELETE%', NULL,
                CONCAT('ALTER TABLE ', SchemaSmith_SafeBacktickWrap(v_SaChildSchema), '.', SchemaSmith_SafeBacktickWrap(v_SaChildTable),
                       ' ADD CONSTRAINT ', SchemaSmith_SafeBacktickWrap(v_SaKeyName), ' FOREIGN KEY (', v_SaChildColumns, ') REFERENCES ',
                       SchemaSmith_SafeBacktickWrap(v_SaParentSchema), '.', SchemaSmith_SafeBacktickWrap(v_SaParentTable), ' (', v_SaRefColumns,
                       ') ON DELETE ', UPPER(v_SaDeleteRule), ' ON UPDATE ', UPPER(v_SaUpdateRule)));
            SET v_SaRemoved = 0;
            -- After a failure every key comes back as it was; the next deploy drops one the package removed.
            IF p_AfterFailure = 0 AND p_DropForeignKeysRemovedFromProduct = 1 AND SchemaSmith_IdentifierKey(v_SaChildSchema) = v_DbKey
               AND EXISTS (SELECT 1 FROM SchemaSmith_ProductOwnership po
                            WHERE SchemaSmith_OwnedNameMatches(po.ObjectName, v_SaChildTable, v_SaKeyName) = 1
                              AND CAST(CONVERT(po.ProductName USING utf8mb4) AS BINARY) = CAST(CONVERT(p_ProductName USING utf8mb4) AS BINARY)
                              AND SchemaSmith_IdentifierKey(po.ObjectSchema) = v_DbKey
                              AND po.ObjectType COLLATE utf8mb4_unicode_ci = _utf8mb4'FOREIGN KEY' COLLATE utf8mb4_unicode_ci)
               AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_ForeignKeys f
                                WHERE f.TableKey = SchemaSmith_IdentifierKey(v_SaChildTable) AND f.KeyNameKey = SchemaSmith_NameKeyCI(v_SaKeyName))
               AND COALESCE((SELECT t.DropForeignKeysRemovedFromProduct FROM _SchemaSmith_Tables t
                              WHERE t.TableKey = SchemaSmith_IdentifierKey(v_SaChildTable) LIMIT 1), 1) = 1 THEN
                SET v_SaRemoved = 1;
            END IF;

            -- The referenced table, with an index whose leading columns are the key's, in order: what the engine needs.
            SELECT COUNT(*) INTO v_SaParentReady
              FROM (SELECT GROUP_CONCAT(CONCAT('`', SchemaSmith_EscapeBackticks(s.COLUMN_NAME), '`') ORDER BY s.SEQ_IN_INDEX SEPARATOR ',') AS Cols
                      FROM INFORMATION_SCHEMA.STATISTICS s
                     WHERE s.TABLE_SCHEMA = v_SaParentCi AND SchemaSmith_IdentifierKey(s.TABLE_SCHEMA) = SchemaSmith_IdentifierKey(v_SaParentSchema) /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_SCHEMA = CONVERT(IF(@@lower_case_table_names = 0, v_SaParentSchema, LOWER(v_SaParentSchema)) USING utf8mb3)) */
                       AND SchemaSmith_IdentifierKey(s.TABLE_NAME) = SchemaSmith_IdentifierKey(v_SaParentTable) /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_NAME = CONVERT(IF(@@lower_case_table_names = 0, v_SaParentTable, LOWER(v_SaParentTable)) USING utf8mb3)) */
                       AND s.INDEX_TYPE NOT IN ('FULLTEXT', 'SPATIAL')
                     GROUP BY s.INDEX_NAME) x
             WHERE CAST(LOWER(LEFT(x.Cols, CHAR_LENGTH(v_SaRefColumns))) AS BINARY) = CAST(LOWER(v_SaRefColumns) AS BINARY)
               AND (CHAR_LENGTH(x.Cols) = CHAR_LENGTH(v_SaRefColumns)
                    OR CAST(SUBSTRING(x.Cols, CHAR_LENGTH(v_SaRefColumns) + 1, 1) AS BINARY) = CAST(',' AS BINARY));

            SET v_SaHelp = CONCAT(' To accept them: DELETE FROM ', SchemaSmith_SafeBacktickWrap(p_DatabaseName), '.SchemaSmith_RebuildSetAsideForeignKeys WHERE ChildSchema = ', QUOTE(v_SaChildSchema),
                                  ' AND ChildTable = ', QUOTE(v_SaChildTable), ' AND KeyName = ', QUOTE(v_SaKeyName), ';');
            IF v_SaRecorded > 0 AND v_SaChildExists > 0 AND v_SaKeyExists > 0 AND v_SaPutBack > 0 AND v_SaRemoved = 0 THEN
                -- After a failure the record is left for the next deploy: this one has failed already.
                IF p_AfterFailure = 0 THEN
                    CALL SchemaSmith_RowsBreakingForeignKey(v_SaChildSchema, v_SaChildTable, v_SaKeyName, NULL, NULL, NULL, NULL, v_SaRowsBreak, v_SaQuery);
                    SELECT COUNT(*) > 0 INTO v_SaDeclared FROM _SchemaSmith_ForeignKeys f
                     WHERE SchemaSmith_IdentifierKey(v_SaChildSchema) = v_DbKey AND f.TableKey = SchemaSmith_IdentifierKey(v_SaChildTable) AND f.KeyNameKey = SchemaSmith_NameKeyCI(v_SaKeyName);
                    IF v_SaRowsBreak = 0 THEN
                        IF p_WhatIf = 0 THEN
                            DELETE FROM SchemaSmith_RebuildSetAsideForeignKeys WHERE Id = v_SaId;
                        END IF;
                    ELSEIF v_SaRowsBreak = 2 THEN
                        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                        VALUES (CONNECTION_ID(), CONCAT('WARNING: Foreign key ', v_SaLabel, ' was put back by an earlier deploy without a check of the stored rows, and they could not be read now. To find rows it would refuse: ',
                                v_SaQuery, ';', v_SaHelp));
                    ELSE
                        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                        VALUES (CONNECTION_ID(), CONCAT(CASE WHEN v_SaDeclared = 0 THEN 'WARNING: ' WHEN p_WhatIf = 1 THEN 'WARNING: The deploy would fail. ' ELSE '  ' END,
                                'Foreign key ', v_SaLabel, ' was put back by an earlier deploy over stored rows that have no matching row in ',
                                v_SaParentSchema, '.', v_SaParentTable, ', and they are still there. Correct them. To find them: ', v_SaQuery, ';', v_SaHelp));
                        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
                        SELECT CONNECTION_ID(), 'foreignKey', CONCAT(v_SaChildTable, '.', v_SaKeyName), 'wouldFail', CONCAT('Stored rows have no matching row in ', v_SaParentSchema, '.', v_SaParentTable)
                          FROM (SELECT 1) one WHERE p_WhatIf = 1 AND v_SaDeclared > 0;
                        IF v_SaDeclared = 1 AND p_WhatIf = 0 THEN
                            SET v_SaBroken = COALESCE(v_SaBroken, v_SaKeyName);
                            SET v_SaBrokenCount = v_SaBrokenCount + 1;
                        END IF;
                    END IF;
                END IF;
            -- A key put back once and gone since was dropped on purpose, so it is not added again.
            ELSEIF v_SaRecorded = 0 OR v_SaChildExists = 0 OR v_SaKeyExists > 0 OR v_SaRemoved = 1 OR v_SaPutBack = 2 THEN
                IF v_SaChildExists = 0 THEN
                    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                    VALUES (CONNECTION_ID(), CONCAT('  Not restoring foreign key ', v_SaLabel, ': the table no longer exists'));
                END IF;
                IF p_WhatIf = 0 THEN
                    DELETE FROM SchemaSmith_RebuildSetAsideForeignKeys WHERE Id = v_SaId;
                END IF;
            ELSEIF v_SaUnreadable IS NOT NULL THEN
                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                VALUES (CONNECTION_ID(), CONCAT('WARNING: Not restoring foreign key ', v_SaLabel, ' recorded in SchemaSmith_RebuildSetAsideForeignKeys: ',
                        'this account cannot read its table (', v_SaUnreadable, '). Its row is left in place.'));
            ELSEIF v_SaProblem IS NOT NULL THEN
                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                VALUES (CONNECTION_ID(), CONCAT('WARNING: Not restoring foreign key ', v_SaLabel, ' recorded in SchemaSmith_RebuildSetAsideForeignKeys: ',
                        v_SaProblem, '. Its row is left in place; delete it once reviewed.'));
            ELSEIF v_SaThisRun = 0 AND SchemaSmith_IdentifierKey(v_SaChildSchema) <> v_DbKey THEN
                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                VALUES (CONNECTION_ID(), CONCAT('WARNING: Not restoring foreign key ', v_SaLabel, ' recorded in SchemaSmith_RebuildSetAsideForeignKeys by an earlier run: ',
                        'its table is in another database, so a person should review it. To restore it, run: ', v_SaStatement,
                        ' -- then delete its row. Its row is left in place.'));
            ELSEIF v_SaParentReady = 0 THEN
                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                VALUES (CONNECTION_ID(), IF(p_AfterFailure = 1,
                        CONCAT('WARNING: Foreign key ', v_SaLabel, ' is off until a later deploy reaches its foreign-key step, which puts it back: the deploy failed while ', v_SaParentSchema, '.', v_SaParentTable,
                               ' has no index for it to reference'),
                        CONCAT('WARNING: Foreign key ', v_SaLabel, ' is off, because ', v_SaParentSchema, '.', v_SaParentTable, ' has no index for it to reference. The next deploy after it has one adds it; to give it up, delete its row from SchemaSmith_RebuildSetAsideForeignKeys')));
            ELSE
                SET @exec_sql = v_SaStatement;
                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                VALUES (CONNECTION_ID(), CONCAT('  Restoring foreign key ', v_SaLabel, IF(v_SaThisRun > 0, '', ' (recorded by an earlier run)')));
                IF p_WhatIf = 1 THEN
                    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), @exec_sql);
                    INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
                    VALUES (CONNECTION_ID(), 'foreignKey', CONCAT(v_SaChildTable, '.', v_SaKeyName), 'wouldCreate');
                    -- The deploy adds a declared key with its rows checked, and puts any other back over them. A key the package
                    -- declares over other columns is not this one, and is left out.
                    SELECT COUNT(*) INTO v_SaDeclared FROM _SchemaSmith_ForeignKeys f
                     WHERE SchemaSmith_IdentifierKey(v_SaChildSchema) = v_DbKey AND f.TableKey = SchemaSmith_IdentifierKey(v_SaChildTable) AND f.KeyNameKey = SchemaSmith_NameKeyCI(v_SaKeyName);
                    IF v_SaDeclared = 0 OR EXISTS (SELECT 1 FROM _SchemaSmith_ForeignKeys f
                                                    WHERE f.TableKey = SchemaSmith_IdentifierKey(v_SaChildTable) AND f.KeyNameKey = SchemaSmith_NameKeyCI(v_SaKeyName)
                                                      AND f.RelatedTableKey = SchemaSmith_IdentifierKey(v_SaParentTable)
                                                      AND LOWER(REPLACE(REPLACE(f.Columns, '`', ''), ' ', '')) = LOWER(REPLACE(REPLACE(v_SaChildColumns, '`', ''), ' ', ''))
                                                      AND LOWER(REPLACE(REPLACE(f.RelatedColumns, '`', ''), ' ', '')) = LOWER(REPLACE(REPLACE(v_SaRefColumns, '`', ''), ' ', ''))) THEN
                        CALL SchemaSmith_RowsBreakingForeignKey(v_SaChildSchema, v_SaChildTable, v_SaKeyName, v_SaParentSchema, v_SaParentTable, v_SaChildNames, v_SaRefNames, v_SaRowsBreak, v_SaQuery);
                        IF v_SaRowsBreak = 1 THEN
                            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                            VALUES (CONNECTION_ID(), CONCAT('WARNING: ', IF(v_SaDeclared > 0, 'The deploy would fail. Foreign key ', 'The deploy would put back foreign key '), v_SaLabel,
                                    IF(v_SaDeclared > 0, ' cannot go back over stored rows that have no matching row in ', ' over stored rows that have no matching row in '),
                                    v_SaParentSchema, '.', v_SaParentTable, '. Correct them. To find them: ', v_SaQuery, ';'));
                            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
                            SELECT CONNECTION_ID(), 'foreignKey', CONCAT(v_SaChildTable, '.', v_SaKeyName), 'wouldFail', CONCAT('Stored rows have no matching row in ', v_SaParentSchema, '.', v_SaParentTable)
                              FROM (SELECT 1) one WHERE v_SaDeclared > 0;
                        ELSEIF v_SaRowsBreak = 2 THEN
                            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                            VALUES (CONNECTION_ID(), CONCAT('WARNING: The stored rows of foreign key ', v_SaLabel, ' could not be read. To find rows it would refuse: ', v_SaQuery, ';'));
                        END IF;
                    END IF;
                ELSE
                    SET v_SaThisFailed = 0;
                    BEGIN
                        DECLARE EXIT HANDLER FOR SQLEXCEPTION
                        BEGIN
                            GET DIAGNOSTICS CONDITION 1 v_SaError = MESSAGE_TEXT;
                            SET SESSION foreign_key_checks = v_SavedChecks;
                            SET v_SaThisFailed = 1;
                        END;
                        -- Marked first, so a deploy killed in between leaves the look at the rows to the next one.
                        REPLACE INTO SchemaSmith_RebuildSetAsideForeignKeys (Id, ChildSchema, ChildTable, KeyName, ParentSchema, ParentTable, ChildColumnNames, ReferencedColumnNames, DeleteRule, UpdateRule, Declared, CapturedAt, SessionId, PutBack)
                        SELECT Id, ChildSchema, ChildTable, KeyName, ParentSchema, ParentTable, ChildColumnNames, ReferencedColumnNames, DeleteRule, UpdateRule, Declared, CapturedAt, NULL, 1 FROM SchemaSmith_RebuildSetAsideForeignKeys WHERE Id = v_SaId;
                        SET SESSION foreign_key_checks = 0;
                        PREPARE stmt FROM @exec_sql;
                        EXECUTE stmt;
                        DEALLOCATE PREPARE stmt;
                        SET SESSION foreign_key_checks = v_SavedChecks;
                        -- Looked at with the key in force, when no more such rows can come.
                        CALL SchemaSmith_RowsBreakingForeignKey(v_SaChildSchema, v_SaChildTable, v_SaKeyName, NULL, NULL, NULL, NULL, v_SaRowsBreak, v_SaQuery);
                        IF v_SaRowsBreak = 0 THEN
                            DELETE FROM SchemaSmith_RebuildSetAsideForeignKeys WHERE Id = v_SaId;
                        ELSE
                            REPLACE INTO SchemaSmith_RebuildSetAsideForeignKeys (Id, ChildSchema, ChildTable, KeyName, ParentSchema, ParentTable, ChildColumnNames, ReferencedColumnNames, DeleteRule, UpdateRule, Declared, CapturedAt, SessionId, PutBack)
                            SELECT Id, ChildSchema, ChildTable, KeyName, ParentSchema, ParentTable, ChildColumnNames, ReferencedColumnNames, DeleteRule, UpdateRule, Declared, CapturedAt, NULL, 2 FROM SchemaSmith_RebuildSetAsideForeignKeys WHERE Id = v_SaId;
                            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                            VALUES (CONNECTION_ID(), IF(v_SaRowsBreak = 2,
                                    CONCAT('WARNING: Foreign key ', v_SaLabel, ' is back as it was before this deploy, without a check of the stored rows, which could not be read. To find rows it would refuse: ', v_SaQuery, ';', v_SaHelp),
                                    CONCAT('WARNING: Foreign key ', v_SaLabel, ' is back as it was before this deploy, over stored rows that have no matching row in ',
                                           v_SaParentSchema, '.', v_SaParentTable, '. It refuses such a row from now on. Correct the stored ones: until then a deploy that declares the key fails. To find them: ', v_SaQuery, ';', v_SaHelp)));
                        END IF;
                        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
                        VALUES (CONNECTION_ID(), 'foreignKey', CONCAT(v_SaChildTable, '.', v_SaKeyName), 'created');
                        DELETE FROM _SchemaSmith_SetAsideThisRun
                         WHERE CAST(ChildSchema AS BINARY) = CAST(v_SaChildSchema AS BINARY) AND CAST(ChildTable AS BINARY) = CAST(v_SaChildTable AS BINARY)
                           AND CAST(KeyName AS BINARY) = CAST(v_SaKeyName AS BINARY);
                    END;
                    -- Another deploy in this database can restore the same key, or drop its table, between the look above
                    -- and the ADD. Either way there is nothing left to restore, and this deploy does not fail for it.
                    IF v_SaThisFailed = 1 THEN
                        CALL SchemaSmith_BaseTableExists(v_SaChildSchema, v_SaChildTable, v_SaChildExists);
                        SELECT COUNT(*) INTO v_SaKeyExists FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
                         WHERE tc.TABLE_SCHEMA = v_SaChildCi AND SchemaSmith_IdentifierKey(tc.TABLE_SCHEMA) = SchemaSmith_IdentifierKey(v_SaChildSchema) /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_SCHEMA = CONVERT(IF(@@lower_case_table_names = 0, v_SaChildSchema, LOWER(v_SaChildSchema)) USING utf8mb3)) */
                           AND SchemaSmith_IdentifierKey(tc.TABLE_NAME) = SchemaSmith_IdentifierKey(v_SaChildTable) /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_NAME = CONVERT(IF(@@lower_case_table_names = 0, v_SaChildTable, LOWER(v_SaChildTable)) USING utf8mb3)) */
                           AND tc.CONSTRAINT_TYPE = 'FOREIGN KEY' AND SchemaSmith_NameKeyCI(tc.CONSTRAINT_NAME) = SchemaSmith_NameKeyCI(v_SaKeyName);
                        IF v_SaChildExists = 0 OR v_SaKeyExists > 0 THEN
                            DELETE FROM SchemaSmith_RebuildSetAsideForeignKeys WHERE Id = v_SaId;
                        ELSE
                            SET v_SaFailed = CONCAT_WS('; ', v_SaFailed, CONCAT(v_SaLabel, ' (', v_SaError, ')'));
                        END IF;
                    END IF;
                END IF;
            END IF;
            DO RELEASE_LOCK(v_SaLock);
            END;
            END IF;
            SET v_SaId = (SELECT MIN(Id) FROM SchemaSmith_RebuildSetAsideForeignKeys WHERE Id > v_SaId);
        END WHILE;
        IF p_WhatIf = 0 THEN
            DO RELEASE_LOCK(CONCAT('ss_rbrun_', CONNECTION_ID()));
        END IF;
        IF v_SaFailed IS NOT NULL THEN
            INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            VALUES (CONNECTION_ID(), CONCAT('  Foreign keys set aside by a table rebuild could not be restored, and stay recorded for the next run: ', v_SaFailed,
                    '. To give one up, delete its row from SchemaSmith_RebuildSetAsideForeignKeys.'));
            SET @ss_msg = CONCAT('Foreign keys set aside by a table rebuild could not be restored: ', v_SaFailed);
            IF CHAR_LENGTH(@ss_msg) > 128 THEN
                SET @ss_msg = 'Foreign keys set aside by a table rebuild could not be restored. See the deploy log.';
            END IF;
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
        END IF;
        IF v_SaBroken IS NOT NULL THEN
            SET @ss_msg = CONCAT('Stored rows break foreign key ', v_SaBroken, IF(v_SaBrokenCount > 1, CONCAT(' and ', v_SaBrokenCount - 1, ' more'), ''), '. See the deploy log.');
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
        END IF;
    END IF;
END//

DELIMITER ;

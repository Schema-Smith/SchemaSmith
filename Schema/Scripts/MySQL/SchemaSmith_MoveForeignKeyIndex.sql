-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

DROP PROCEDURE IF EXISTS `SchemaSmith_MoveForeignKeyIndex`;

DELIMITER //

-- Renames an index that has a foreign key's name while another key uses it, so the key's own index can take the name.
-- p_NewName is the name to give it, or NULL to take a free one made from the old; it comes back as the name given.
CREATE PROCEDURE `SchemaSmith_MoveForeignKeyIndex`(IN p_ProductName VARCHAR(100) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
                                                   IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
                                                   IN p_TableName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin,
                                                   IN p_IndexName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin,
                                                   IN p_WhatIf TINYINT,
                                                   INOUT p_NewName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin)
SQL SECURITY INVOKER
BEGIN
    DECLARE v_DbCi VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci DEFAULT p_DatabaseName;
    DECLARE v_DbKey VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT SchemaSmith_IdentifierKey(p_DatabaseName);
    DECLARE v_TableKey VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT SchemaSmith_IdentifierKey(p_TableName);
    DECLARE v_IndexKey VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT SchemaSmith_NameKeyCI(p_IndexName);
    DECLARE v_KeyNamed TINYINT DEFAULT IF(p_NewName IS NULL, 0, 1);
    DECLARE v_Columns TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_Comment VARCHAR(1024) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_NonUnique INT;
    DECLARE v_Suffix INT DEFAULT 1;
    DECLARE v_Taken INT DEFAULT 1;
    DECLARE v_Mode VARCHAR(8) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_Form VARCHAR(16) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_Stmt TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;

    WHILE v_KeyNamed = 0 AND v_Taken > 0 DO
        SET p_NewName = CONCAT(LEFT(p_IndexName, 55), '_kept', IF(v_Suffix = 1, '', v_Suffix));
        SET v_Suffix = v_Suffix + 1;
        SET v_Taken = (SELECT COUNT(*) FROM INFORMATION_SCHEMA.STATISTICS s
                        WHERE s.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR s.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(s.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(s.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
                          AND SchemaSmith_IdentifierKey(s.TABLE_NAME) = v_TableKey /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_NAME = CONVERT(v_TableKey USING utf8mb3)) */
                          AND SchemaSmith_NameKeyCI(s.INDEX_NAME) = SchemaSmith_NameKeyCI(p_NewName))
                    + (SELECT COUNT(*) FROM _SchemaSmith_Indexes i WHERE i.TableKey = v_TableKey AND i.IndexKey = SchemaSmith_NameKeyCI(p_NewName))
                    + (SELECT COUNT(*) FROM _SchemaSmith_FullTextIndexes ft WHERE ft.TableKey = v_TableKey AND ft.IndexKey = SchemaSmith_NameKeyCI(p_NewName))
                    + (SELECT COUNT(*) FROM _SchemaSmith_ForeignKeys f WHERE f.TableKey = v_TableKey AND f.KeyNameKey = SchemaSmith_NameKeyCI(p_NewName));
    END WHILE;

    IF SchemaSmith_SupportsRenameIndex() = 1 THEN
        SET v_Stmt = CONCAT('RENAME INDEX `', SchemaSmith_EscapeBackticks(p_IndexName), '` TO `', SchemaSmith_EscapeBackticks(p_NewName), '`');
    ELSE
        -- One statement, so the key that uses the index is never without one.
        SELECT GROUP_CONCAT(CONCAT('`', SchemaSmith_EscapeBackticks(s.COLUMN_NAME), '`', IF(s.SUB_PART IS NULL, '', CONCAT('(', s.SUB_PART, ')'))) ORDER BY s.SEQ_IN_INDEX SEPARATOR ','),
               MAX(s.NON_UNIQUE), MAX(s.INDEX_COMMENT)
          INTO v_Columns, v_NonUnique, v_Comment
          FROM INFORMATION_SCHEMA.STATISTICS s
         WHERE s.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR s.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(s.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(s.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
           AND SchemaSmith_IdentifierKey(s.TABLE_NAME) = v_TableKey /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_NAME = CONVERT(v_TableKey USING utf8mb3)) */
           AND SchemaSmith_NameKeyCI(s.INDEX_NAME) = v_IndexKey;
        SET v_Stmt = CONCAT('DROP INDEX `', SchemaSmith_EscapeBackticks(p_IndexName), '`, ADD ', IF(v_NonUnique = 0, 'UNIQUE ', ''), 'INDEX `',
                            SchemaSmith_EscapeBackticks(p_NewName), '` (', v_Columns, ')', IF(COALESCE(v_Comment, '') = '', '', CONCAT(' COMMENT ', QUOTE(v_Comment))));
    END IF;
    SET v_Stmt = CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.`',
                        SchemaSmith_EscapeBackticks(p_TableName), '` ', v_Stmt);

    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
    VALUES (CONNECTION_ID(), CONCAT('  Rename index: ', p_TableName, '.', p_IndexName, ' -> ', p_NewName, ' (foreign key ', p_IndexName, ' needs the name for its own index)'));
    IF p_WhatIf = 1 THEN
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), v_Stmt);
        -- The index step previews a drop the engine would refuse; the index is renamed instead.
        DELETE FROM SchemaSmith_ChangeAudit
         WHERE SessionId = CONNECTION_ID() AND ObjectType = 'index' AND ActionType = 'wouldDrop'
           AND CONVERT(LOWER(ObjectName) USING utf8mb4) COLLATE utf8mb4_bin = CONVERT(LOWER(CONCAT(p_TableName, '.', p_IndexName)) USING utf8mb4) COLLATE utf8mb4_bin;
    ELSE
        SET v_Mode = COALESCE((SELECT MAX(t.OnlineMode) FROM _SchemaSmith_Tables t WHERE t.TableKey = v_TableKey), 'OFF');
        CALL SchemaSmith_ExecuteOnline(v_Stmt, v_Mode, 0, 0, p_DatabaseName, p_TableName, v_Form);
        -- An index the package does not declare keeps its record only under a name of its own: under a foreign key's name it
        -- is that key's index, as the engine would have made it, and goes with the key.
        IF NOT EXISTS (SELECT 1 FROM _SchemaSmith_Indexes i WHERE i.TableKey = v_TableKey AND i.IndexKey = v_IndexKey) THEN
            IF v_KeyNamed = 0 THEN
                UPDATE IGNORE SchemaSmith_ProductOwnership po
                   SET po.ObjectName = CONCAT(p_TableName, '.', p_NewName)
                 WHERE CAST(CONVERT(po.ProductName USING utf8mb4) AS BINARY) = CAST(CONVERT(p_ProductName USING utf8mb4) AS BINARY)
                   AND SchemaSmith_IdentifierKey(po.ObjectSchema) = v_DbKey
                   AND po.ObjectType COLLATE utf8mb4_unicode_ci = _utf8mb4'INDEX' COLLATE utf8mb4_unicode_ci
                   AND SchemaSmith_OwnedNameMatches(po.ObjectName, p_TableName, p_IndexName) = 1;
            END IF;
            DELETE FROM SchemaSmith_ProductOwnership
             WHERE CAST(CONVERT(ProductName USING utf8mb4) AS BINARY) = CAST(CONVERT(p_ProductName USING utf8mb4) AS BINARY)
               AND SchemaSmith_IdentifierKey(ObjectSchema) = v_DbKey
               AND ObjectType COLLATE utf8mb4_unicode_ci = _utf8mb4'INDEX' COLLATE utf8mb4_unicode_ci
               AND SchemaSmith_OwnedNameMatches(ObjectName, p_TableName, p_IndexName) = 1;
        END IF;
    END IF;
    INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType, Detail)
    VALUES (CONNECTION_ID(), 'index', CONCAT(p_TableName, '.', p_NewName), IF(p_WhatIf = 1, 'wouldRename', 'renamed'), CONCAT(p_TableName, '.', p_IndexName));
END //

DELIMITER ;

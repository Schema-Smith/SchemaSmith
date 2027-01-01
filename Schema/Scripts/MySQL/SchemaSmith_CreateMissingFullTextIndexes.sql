-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

DELIMITER //

DROP PROCEDURE IF EXISTS SchemaSmith_CreateMissingFullTextIndexes//

-- #530. Creates the declared FULLTEXT indexes (_SchemaSmith_FullTextIndexes) that do not exist, and records them in
-- ProductOwnership. Called by IndexOnlyQuench and by MissingIndexesAndConstraintsQuench: a table's FullTextIndexes
-- used to be created only by an index-only quench, so a normal deploy left every one of them out.
CREATE PROCEDURE SchemaSmith_CreateMissingFullTextIndexes(
    IN p_ProductName VARCHAR(100) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_WhatIf TINYINT
)
SQL SECURITY INVOKER
BEGIN
    DECLARE v_DbCi VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci DEFAULT p_DatabaseName;
    DECLARE v_DbKey VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT SchemaSmith_IdentifierKey(p_DatabaseName);

    -- One whose columns or comment changed, or that is an ordinary index so far, counts as missing and is replaced in the statement that creates it, so one the
    -- server refuses leaves the old index instead of none.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FTLive;
    CREATE TEMPORARY TABLE _SchemaSmith_FTLive (
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        IndexName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        IndexKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        ColumnList TEXT COLLATE utf8mb4_bin,
        IndexComment TEXT COLLATE utf8mb4_bin,
        IsFullText TINYINT NOT NULL,
        PRIMARY KEY (TableName, IndexName)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    INSERT INTO _SchemaSmith_FTLive (TableName, IndexName, TableKey, IndexKey, ColumnList, IndexComment, IsFullText)
    SELECT CONVERT(s.TABLE_NAME USING utf8mb4), CONVERT(s.INDEX_NAME USING utf8mb4),
           SchemaSmith_IdentifierKey(s.TABLE_NAME), SchemaSmith_NameKeyCI(s.INDEX_NAME),
           CONVERT(GROUP_CONCAT(CONCAT('`', SchemaSmith_EscapeBackticks(LOWER(s.COLUMN_NAME)), '`') ORDER BY s.SEQ_IN_INDEX SEPARATOR ',') USING utf8mb4),
           CONVERT(MAX(s.INDEX_COMMENT) USING utf8mb4),
           MAX(s.INDEX_TYPE = 'FULLTEXT')
    FROM INFORMATION_SCHEMA.STATISTICS s
    WHERE s.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR s.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(s.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(s.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
    GROUP BY CAST(s.TABLE_NAME AS BINARY), CAST(s.INDEX_NAME AS BINARY), s.TABLE_NAME, s.INDEX_NAME;

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FTModified;
    CREATE TEMPORARY TABLE _SchemaSmith_FTModified (
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        IndexKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        IndexName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        ObjectType VARCHAR(20) NOT NULL,
        PRIMARY KEY (TableKey, IndexKey)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    INSERT IGNORE INTO _SchemaSmith_FTModified (TableKey, IndexKey, TableName, IndexName, ObjectType)
    SELECT l.TableKey, l.IndexKey, l.TableName, l.IndexName, IF(l.IsFullText = 1, 'fullTextIndex', 'index')
    FROM _SchemaSmith_FullTextIndexes ft
    JOIN _SchemaSmith_FTLive l ON l.TableKey = ft.TableKey AND l.IndexKey = ft.IndexKey
    WHERE l.IsFullText = 0
       OR CAST(LOWER(SchemaSmith_NormalizeIndexColumns(ft.Columns)) AS BINARY) != CAST(l.ColumnList AS BINARY)
       OR CAST(COALESCE(ft.Comment, '') AS BINARY) != CAST(COALESCE(l.IndexComment, '') AS BINARY);
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FTLive;
    CALL SchemaSmith_SnapshotIndexExistence(p_DatabaseName);
    DELETE s FROM _SchemaSmith_IdxExist s
      JOIN _SchemaSmith_FTModified m ON m.TableKey = s.TableKey AND m.IndexKey = s.IndexKey;

    IF p_WhatIf = 1 THEN
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Create missing fulltext indexes');
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT(
                      'ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', ft.TableName,
                      IF(m.IndexName IS NULL, '', CONCAT(' DROP INDEX `', SchemaSmith_EscapeBackticks(m.IndexName), '`,')),
                      ' ADD FULLTEXT INDEX ', ft.IndexName,
                      ' (', ft.Columns, ')',
                      CASE WHEN ft.Comment IS NOT NULL AND ft.Comment != ''
                           THEN CONCAT(' COMMENT ', QUOTE(ft.Comment), '')
                           ELSE '' END,
                      CASE WHEN ft.Parser IS NOT NULL AND ft.Parser != ''
                           THEN CONCAT(' WITH PARSER ', ft.Parser)
                           ELSE '' END)
        FROM _SchemaSmith_FullTextIndexes ft
        LEFT JOIN _SchemaSmith_FTModified m ON m.TableKey = ft.TableKey AND m.IndexKey = ft.IndexKey
        WHERE NOT EXISTS (
            SELECT 1 FROM _SchemaSmith_IdxExist s
            WHERE s.TableKey = ft.TableKey
              AND s.IndexKey = ft.IndexKey
              AND s.IndexType = 'FULLTEXT'
        );

        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), CASE WHEN ObjectType = 'index' THEN 'index' ELSE 'fullTextIndex' END, CONCAT(TableName, '.', IndexName), 'wouldDrop' FROM _SchemaSmith_FTModified;
        -- #363: WhatIf twin of the ELSE-branch 'fullTextIndex'/'created' audit; same predicate.
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
        SELECT CONNECTION_ID(), 'fullTextIndex',
               CONCAT(SchemaSmith_StripBacktickWrapping(ft.TableName), '.', SchemaSmith_StripBacktickWrapping(ft.IndexName)), 'wouldCreate'
        FROM _SchemaSmith_FullTextIndexes ft
        WHERE NOT EXISTS (
            SELECT 1 FROM _SchemaSmith_IdxExist s
            WHERE s.TableKey = ft.TableKey
              AND s.IndexKey = ft.IndexKey
              AND s.IndexType = 'FULLTEXT'
        );
    ELSE
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), 'Create missing fulltext indexes');
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT(IF(ObjectType = 'index', '  Drop index a fulltext index replaces: `', '  Drop modified fulltext index: `'), SchemaSmith_EscapeBackticks(TableName), '`.`', SchemaSmith_EscapeBackticks(IndexName), '` (in the statement that creates it again)')
        FROM _SchemaSmith_FTModified;
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  Create fulltext index: ', ft.TableName, '.', ft.IndexName,
            CASE WHEN COALESCE(ft.VariantName, '') <> '' THEN CONCAT(' (variant: ', ft.VariantName, ')') ELSE '' END)
        FROM _SchemaSmith_FullTextIndexes ft
        WHERE NOT EXISTS (
            SELECT 1 FROM _SchemaSmith_IdxExist s
            WHERE s.TableKey = ft.TableKey
              AND s.IndexKey = ft.IndexKey
              AND s.IndexType = 'FULLTEXT'
        );

        -- NOTE: InnoDB only supports adding one FULLTEXT index per ALTER TABLE statement, so unlike
        -- the other loops in this file these do NOT fold multiple rows into one multi-clause ALTER —
        -- each row materializes as its own standalone ALTER TABLE ... ADD FULLTEXT INDEX statement.
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FTCreateStmts;
        CREATE TEMPORARY TABLE _SchemaSmith_FTCreateStmts (RowId INT AUTO_INCREMENT PRIMARY KEY, Stmt TEXT, AuditName VARCHAR(257), TableRef TEXT, DisplayName TEXT, Replaced VARCHAR(257), ReplacedType VARCHAR(20))
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_FTCreateStmts (Stmt, AuditName, TableRef, DisplayName, Replaced, ReplacedType)
        SELECT CONCAT('ALTER TABLE `', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', ft.TableName,
                      IF(m.IndexName IS NULL, '', CONCAT(' DROP INDEX `', SchemaSmith_EscapeBackticks(m.IndexName), '`,')),
                      ' ADD FULLTEXT INDEX ', ft.IndexName,
                      ' (', ft.Columns, ')',
                      CASE WHEN ft.Comment IS NOT NULL AND ft.Comment != ''
                           THEN CONCAT(' COMMENT ', QUOTE(ft.Comment), '')
                           ELSE '' END,
                      CASE WHEN ft.Parser IS NOT NULL AND ft.Parser != ''
                           THEN CONCAT(' WITH PARSER ', ft.Parser)
                           ELSE '' END),
               CONCAT(SchemaSmith_StripBacktickWrapping(ft.TableName), '.', SchemaSmith_StripBacktickWrapping(ft.IndexName)),
               CONCAT('`', SchemaSmith_EscapeBackticks(CONVERT(p_DatabaseName USING utf8mb4)) COLLATE utf8mb4_unicode_ci, '`.', ft.TableName),
               CONCAT(ft.TableName, '.', ft.IndexName),
               CONCAT(m.TableName, '.', m.IndexName),
               m.ObjectType
        FROM _SchemaSmith_FullTextIndexes ft
        LEFT JOIN _SchemaSmith_FTModified m ON m.TableKey = ft.TableKey AND m.IndexKey = ft.IndexKey
        WHERE NOT EXISTS (
            SELECT 1 FROM _SchemaSmith_IdxExist s
            WHERE s.TableKey = ft.TableKey
              AND s.IndexKey = ft.IndexKey
              AND s.IndexType = 'FULLTEXT'
        )
        ORDER BY ft.RowId;

        SELECT (SELECT MIN(RowId) FROM _SchemaSmith_FTCreateStmts) INTO @v_ftcreate_id;
        WHILE @v_ftcreate_id IS NOT NULL DO
            SELECT Stmt, AuditName, TableRef, DisplayName, Replaced, ReplacedType INTO @exec_sql, @ss_auditname, @ss_ft_table, @ss_ft_display, @ss_ft_replaced, @ss_ft_replaced_type FROM _SchemaSmith_FTCreateStmts WHERE RowId = @v_ftcreate_id;
            -- MariaDB 10.4 and later leave the rows already in an InnoDB table out of a full-text index added to it in
            -- place once the table has (or had) one, so a search misses them until the table is rebuilt. Copying the
            -- table builds the index over every row; an empty table has nothing to miss and keeps the cheaper build.
            IF VERSION() LIKE '%MariaDB%' AND SchemaSmith_ServerVersionNum() >= 1004 THEN
                SET @ss_ft_rows = 0;
                SET @ss_ft_check = CONCAT('SELECT EXISTS (SELECT 1 FROM ', @ss_ft_table, ') INTO @ss_ft_rows');
                PREPARE ft_check FROM @ss_ft_check;
                EXECUTE ft_check;
                DEALLOCATE PREPARE ft_check;
                IF @ss_ft_rows = 1 THEN
                    SET @exec_sql = CONCAT(@exec_sql, ', ALGORITHM=COPY');
                    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                    VALUES (CONNECTION_ID(), CONCAT('  Building fulltext index ', @ss_ft_display, ' by copying the table, so it covers the rows already in it'));
                END IF;
            END IF;
            PREPARE stmt FROM @exec_sql;
            EXECUTE stmt;
            IF @ss_ft_replaced IS NOT NULL THEN
                INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (CONNECTION_ID(), CASE WHEN @ss_ft_replaced_type = 'index' THEN 'index' ELSE 'fullTextIndex' END, @ss_ft_replaced, 'dropped');
            END IF;
            -- Object-change audit (#243 E5): after EXECUTE, before DEALLOCATE (crash-safe #337 point).
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (CONNECTION_ID(), 'fullTextIndex', @ss_auditname, 'created');
            DEALLOCATE PREPARE stmt;
            SELECT (SELECT MIN(RowId) FROM _SchemaSmith_FTCreateStmts WHERE RowId > @v_ftcreate_id) INTO @v_ftcreate_id;
        END WHILE;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FTCreateStmts;

        -- Track fulltext indexes in ProductOwnership. Rebuild the existence snapshot to the post-ftcreate
        -- state so ownership is written only for fulltext indexes that now exist.
        CALL SchemaSmith_SnapshotIndexExistence(p_DatabaseName);
        INSERT IGNORE INTO SchemaSmith_ProductOwnership (ProductName, TemplateName, ObjectSchema, ObjectType, ObjectName)
        SELECT p_ProductName, '', p_DatabaseName, 'INDEX',
               CONCAT(SchemaSmith_StripBacktickWrapping(ft.TableName), '.', SchemaSmith_StripBacktickWrapping(ft.IndexName))
        FROM _SchemaSmith_FullTextIndexes ft
        WHERE EXISTS (
            SELECT 1 FROM _SchemaSmith_IdxExist s
            WHERE s.TableKey = ft.TableKey
              AND s.IndexKey = ft.IndexKey
        )
        -- One recorded for this product under another spelling of its name goes on under this one.
        ON DUPLICATE KEY UPDATE ProductName = IF(SchemaSmith_ProductOwnership.ProductName COLLATE utf8mb4_unicode_ci = CONVERT(p_ProductName USING utf8mb4) COLLATE utf8mb4_unicode_ci,
                                                 p_ProductName, SchemaSmith_ProductOwnership.ProductName);
    END IF;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_FTModified;
END//

DELIMITER ;

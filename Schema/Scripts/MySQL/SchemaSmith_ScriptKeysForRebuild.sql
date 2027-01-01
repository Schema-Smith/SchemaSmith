-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

DELIMITER //

DROP PROCEDURE IF EXISTS SchemaSmith_ScriptKeysForRebuild//

-- Writes the statements that give the table a rebuild puts in place the rules the old one has: its unique indexes, checks
-- and own foreign keys, each as it is now. The later steps then find them there, and a declared change or removal of one is
-- theirs to make. The primary key is in the working copy's CREATE already. A foreign key that comes along is listed in
-- _SchemaSmith_RebuildRules.
-- One is left out when a column it reads goes, or when such a column changes and the package does not declare the rule as it
-- is: the old rule could refuse the new values. A foreign key is left out when any of its columns changes, because the other
-- end may not have changed yet.
-- A foreign key's name, and on MySQL a check's, is one per database, and the old table has it until it is dropped. So these
-- go on the working copy under a name of their own, and p_NameForeignKeys and p_NameChecks give them their real names afterwards.
CREATE PROCEDURE SchemaSmith_ScriptKeysForRebuild(
    IN p_Schema VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_Table VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_Shadow VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_Engine VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_Collation VARCHAR(100) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    -- The key clause the CREATE has for an AUTO_INCREMENT column.
    IN p_KeyClause TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    OUT p_CheckClauses LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    OUT p_AddIndexes LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    OUT p_AddForeignKeys LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    OUT p_NameForeignKeys LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    OUT p_NameChecks LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci
)
SQL SECURITY INVOKER
BEGIN
    DECLARE v_Live VARCHAR(200) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci DEFAULT CONCAT(SchemaSmith_SafeBacktickWrap(p_Schema), '.', SchemaSmith_SafeBacktickWrap(p_Table));
    DECLARE v_Shadow VARCHAR(200) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci DEFAULT CONCAT(SchemaSmith_SafeBacktickWrap(p_Schema), '.', SchemaSmith_SafeBacktickWrap(p_Shadow));
    DECLARE v_DbCi VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci DEFAULT p_Schema;
    DECLARE v_DbKey VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT SchemaSmith_IdentifierKey(p_Schema);
    DECLARE v_TableKey VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT SchemaSmith_IdentifierKey(p_Table);
    DECLARE v_Working VARCHAR(40) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci DEFAULT CONCAT('ss_', LEFT(SHA2(CONCAT(p_Schema, '.', p_Table, UUID()), 256), 12), '_');
    DECLARE v_PrimaryKey TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;

    -- The live columns: Gone is not on the new table, Changed is there with another definition.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_RebuildKeyColumns;
    CREATE TEMPORARY TABLE _SchemaSmith_RebuildKeyColumns (
        RowId INT AUTO_INCREMENT NOT NULL PRIMARY KEY,
        ColumnName VARCHAR(64) NOT NULL,
        ColumnKey VARCHAR(260) COLLATE utf8mb4_bin,
        Quoted VARCHAR(140),
        ColumnType LONGTEXT,
        CharacterSetName VARCHAR(64),
        CollationName VARCHAR(64),
        GenerationExpression LONGTEXT,
        Gone TINYINT NOT NULL DEFAULT 1,
        Changed TINYINT NOT NULL DEFAULT 0
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    INSERT INTO _SchemaSmith_RebuildKeyColumns (ColumnName, ColumnType, CharacterSetName, CollationName, GenerationExpression)
    SELECT isc.COLUMN_NAME, isc.COLUMN_TYPE, isc.CHARACTER_SET_NAME, isc.COLLATION_NAME, isc.GENERATION_EXPRESSION
      FROM INFORMATION_SCHEMA.COLUMNS isc
     WHERE isc.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR isc.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(isc.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(isc.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR isc.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
       AND SchemaSmith_IdentifierKey(isc.TABLE_NAME) = v_TableKey /*M! AND (@@lower_case_table_names = 2 OR isc.TABLE_NAME = CONVERT(v_TableKey USING utf8mb3)) */;
    UPDATE _SchemaSmith_RebuildKeyColumns
       SET ColumnKey = SchemaSmith_NameKeyCI(ColumnName), Quoted = CONCAT('`', SchemaSmith_EscapeBackticks(ColumnName), '`');
    UPDATE _SchemaSmith_RebuildKeyColumns k
       SET k.Gone = 0
     WHERE EXISTS (SELECT 1 FROM _SchemaSmith_Columns c WHERE c.TableKey = v_TableKey AND c.ColumnKey = k.ColumnKey);
    -- A text column that declares neither a collation nor a character set takes the table's.
    UPDATE _SchemaSmith_RebuildKeyColumns k
       SET k.Changed = 1
     WHERE EXISTS (SELECT 1 FROM _SchemaSmith_Columns c
                    WHERE c.TableKey = v_TableKey AND c.ColumnKey = k.ColumnKey
                      AND (SchemaSmith_ColumnTypeDiffers(k.ColumnType, c.CompareDataType) = 1
                           OR (COALESCE(TRIM(c.Collation), '') <> '' AND CAST(k.CollationName AS BINARY) <> CAST(c.Collation AS BINARY))
                           OR (COALESCE(TRIM(c.CharacterSet), '') <> '' AND k.CharacterSetName IS NOT NULL
                               AND CAST(IF(LOWER(k.CharacterSetName) = 'utf8', 'utf8mb3', LOWER(k.CharacterSetName)) AS BINARY)
                                   <> CAST(IF(LOWER(TRIM(c.CharacterSet)) = 'utf8', 'utf8mb3', LOWER(TRIM(c.CharacterSet))) AS BINARY))
                           OR (COALESCE(TRIM(c.Collation), '') = '' AND COALESCE(TRIM(c.CharacterSet), '') = '' AND COALESCE(TRIM(p_Collation), '') <> ''
                               AND CAST(k.CollationName AS BINARY) <> CAST(p_Collation AS BINARY))
                           OR (COALESCE(k.GenerationExpression, '') <> '') <> (COALESCE(TRIM(c.GeneratedExpression), '') <> '')
                           OR (COALESCE(k.GenerationExpression, '') <> ''
                               AND CAST(TRIM(k.GenerationExpression) AS BINARY) <> CAST(TRIM(c.GeneratedExpression) AS BINARY)
                               AND CAST(TRIM(SchemaSmith_ExpressionDefaultText(k.GenerationExpression)) AS BINARY) <> CAST(TRIM(c.GeneratedExpression) AS BINARY)
                               AND SchemaSmith_ExpressionMapUnchanged(p_Schema, p_Table, 'COLUMN', k.ColumnName, 'generated', c.GeneratedExpression, k.GenerationExpression) = 0)));

    -- RuleText is the rule without its name: an index's columns, a check's expression, a foreign key's columns.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_RebuildRules;
    CREATE TEMPORARY TABLE _SchemaSmith_RebuildRules (
        RowId INT AUTO_INCREMENT NOT NULL PRIMARY KEY,
        Kind CHAR(1) NOT NULL,
        RuleName VARCHAR(64) COLLATE utf8mb4_bin NOT NULL,
        RuleText LONGTEXT,
        IndexType VARCHAR(64),
        IndexComment VARCHAR(1024),
        NotEnforced TINYINT NOT NULL DEFAULT 0,
        ParentSchema VARCHAR(64),
        ParentTable VARCHAR(64),
        ParentColumns TEXT,
        DeleteRule VARCHAR(64),
        UpdateRule VARCHAR(64),
        IsSelf TINYINT NOT NULL DEFAULT 0,
        Changed TINYINT NOT NULL DEFAULT 0
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    -- STATISTICS.EXPRESSION is MySQL 8.0.13, and the branch that does not run is never resolved.
    IF SchemaSmith_SupportsFunctionalIndex() = 1 THEN
        INSERT INTO _SchemaSmith_RebuildRules (Kind, RuleName, RuleText, IndexType, IndexComment)
        SELECT 'i', CONVERT(s.INDEX_NAME USING utf8mb4),
               GROUP_CONCAT(CASE WHEN s.COLUMN_NAME IS NOT NULL THEN
                        CONCAT('`', SchemaSmith_EscapeBackticks(s.COLUMN_NAME), '`',
                               IF(s.SUB_PART IS NOT NULL AND s.INDEX_TYPE != 'SPATIAL' AND NOT (s.SUB_PART = 25 AND EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS pc WHERE pc.TABLE_SCHEMA = s.TABLE_SCHEMA AND pc.TABLE_NAME = s.TABLE_NAME AND pc.COLUMN_NAME = s.COLUMN_NAME AND pc.DATA_TYPE = 'point')), CONCAT('(', s.SUB_PART, ')'), ''),
                               CASE WHEN CAST(s.COLLATION AS BINARY) = CAST('D' AS BINARY) THEN ' DESC' ELSE '' END)
                        ELSE CONCAT('(', SchemaSmith_ExpressionDefaultText(s.EXPRESSION), ')', CASE WHEN CAST(s.COLLATION AS BINARY) = CAST('D' AS BINARY) THEN ' DESC' ELSE '' END) END
                            ORDER BY s.SEQ_IN_INDEX SEPARATOR ','),
               CONVERT(MAX(s.INDEX_TYPE) USING utf8mb4), CONVERT(MAX(s.INDEX_COMMENT) USING utf8mb4)
          FROM INFORMATION_SCHEMA.STATISTICS s
         WHERE s.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR s.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(s.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(s.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
       AND SchemaSmith_IdentifierKey(s.TABLE_NAME) = v_TableKey /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_NAME = CONVERT(v_TableKey USING utf8mb3)) */
           AND s.NON_UNIQUE = 0 AND s.INDEX_NAME <> 'PRIMARY'
         GROUP BY s.INDEX_NAME;
    ELSE
        INSERT INTO _SchemaSmith_RebuildRules (Kind, RuleName, RuleText, IndexType, IndexComment)
        SELECT 'i', CONVERT(s.INDEX_NAME USING utf8mb4),
               GROUP_CONCAT(CONCAT('`', SchemaSmith_EscapeBackticks(s.COLUMN_NAME), '`',
                               IF(s.SUB_PART IS NOT NULL AND s.INDEX_TYPE != 'SPATIAL' AND NOT (s.SUB_PART = 25 AND EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS pc WHERE pc.TABLE_SCHEMA = s.TABLE_SCHEMA AND pc.TABLE_NAME = s.TABLE_NAME AND pc.COLUMN_NAME = s.COLUMN_NAME AND pc.DATA_TYPE = 'point')), CONCAT('(', s.SUB_PART, ')'), ''),
                               CASE WHEN CAST(s.COLLATION AS BINARY) = CAST('D' AS BINARY) THEN ' DESC' ELSE '' END)
                            ORDER BY s.SEQ_IN_INDEX SEPARATOR ','),
               CONVERT(MAX(s.INDEX_TYPE) USING utf8mb4), CONVERT(MAX(s.INDEX_COMMENT) USING utf8mb4)
          FROM INFORMATION_SCHEMA.STATISTICS s
         WHERE s.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR s.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(s.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(s.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
       AND SchemaSmith_IdentifierKey(s.TABLE_NAME) = v_TableKey /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_NAME = CONVERT(v_TableKey USING utf8mb3)) */
           AND s.NON_UNIQUE = 0 AND s.INDEX_NAME <> 'PRIMARY'
         GROUP BY s.INDEX_NAME;
    END IF;

    -- Dynamic because MySQL 5.7 has no CHECK_CONSTRAINTS. On MariaDB a check named like a column is that column's own, which
    -- the column is created with.
    IF SchemaSmith_SupportsCheckConstraints() = 1 THEN
        SET @v_srDbCi = v_DbCi, @v_srDbKey = v_DbKey, @v_srTableKey = v_TableKey;
        SET @exec_sql = CONCAT('INSERT INTO _SchemaSmith_RebuildRules (Kind, RuleName, RuleText, NotEnforced)
SELECT ''c'', CONVERT(tc.CONSTRAINT_NAME USING utf8mb4), SchemaSmith_CheckClauseText(CONVERT(cc.CHECK_CLAUSE USING utf8mb4)), ', IF(VERSION() LIKE '%MariaDB%', '0', 'IF(tc.ENFORCED = ''NO'', 1, 0)'), '
  FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
  JOIN INFORMATION_SCHEMA.CHECK_CONSTRAINTS cc
    ON cc.CONSTRAINT_SCHEMA = @v_srDbCi AND SchemaSmith_IdentifierKey(cc.CONSTRAINT_SCHEMA) = @v_srDbKey
    /*M! AND (@ss_exempt_held IS NULL OR cc.CONSTRAINT_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(cc.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) */
   AND cc.CONSTRAINT_NAME = tc.CONSTRAINT_NAME', SchemaSmith_CheckTableJoin(), '
 WHERE tc.TABLE_SCHEMA = @v_srDbCi AND SchemaSmith_IdentifierKey(tc.TABLE_SCHEMA) = @v_srDbKey /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_SCHEMA = CONVERT(@v_srDbKey USING utf8mb3)) */
   AND (@ss_exempt_held IS NULL OR tc.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(tc.TABLE_NAME AS BINARY), @ss_exempt_held) = 0)
   AND SchemaSmith_IdentifierKey(tc.TABLE_NAME) = @v_srTableKey /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_NAME = CONVERT(@v_srTableKey USING utf8mb3)) */ AND tc.CONSTRAINT_TYPE = ''CHECK''');
        PREPARE stmt FROM @exec_sql;
        EXECUTE stmt;
        DEALLOCATE PREPARE stmt;
        IF VERSION() LIKE '%MariaDB%' THEN
            DELETE FROM _SchemaSmith_RebuildRules
             WHERE Kind = 'c' AND EXISTS (SELECT 1 FROM _SchemaSmith_RebuildKeyColumns k WHERE k.ColumnKey = SchemaSmith_NameKeyCI(RuleName));
            DELETE FROM _SchemaSmith_RebuildRules
             WHERE Kind = 'c' AND EXISTS (SELECT 1 FROM _SchemaSmith_Columns c WHERE c.TableKey = v_TableKey AND c.ColumnKey = SchemaSmith_NameKeyCI(RuleName));
        END IF;
    END IF;

    -- Only InnoDB keeps a foreign key.
    IF COALESCE(p_Engine, 'InnoDB') = 'InnoDB' THEN
        INSERT INTO _SchemaSmith_RebuildRules (Kind, RuleName, RuleText, ParentSchema, ParentTable, ParentColumns, DeleteRule, UpdateRule)
        SELECT 'f', CONVERT(kcu.CONSTRAINT_NAME USING utf8mb4),
               GROUP_CONCAT(CONCAT('`', SchemaSmith_EscapeBackticks(kcu.COLUMN_NAME), '`') ORDER BY kcu.ORDINAL_POSITION SEPARATOR ','),
               MAX(kcu.REFERENCED_TABLE_SCHEMA), MAX(kcu.REFERENCED_TABLE_NAME),
               GROUP_CONCAT(CONCAT('`', SchemaSmith_EscapeBackticks(COALESCE(CASE WHEN SchemaSmith_ServerVersionPatchNum() BETWEEN 80000 AND 80013 THEN (SELECT c.COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS c WHERE c.TABLE_SCHEMA = kcu.REFERENCED_TABLE_SCHEMA AND c.TABLE_NAME = kcu.REFERENCED_TABLE_NAME AND c.COLUMN_NAME = kcu.REFERENCED_COLUMN_NAME LIMIT 1) END, kcu.REFERENCED_COLUMN_NAME)), '`') ORDER BY kcu.ORDINAL_POSITION SEPARATOR ','),
               MAX(rc.DELETE_RULE), MAX(rc.UPDATE_RULE)
          FROM INFORMATION_SCHEMA.KEY_COLUMN_USAGE kcu
          JOIN INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS rc
            ON rc.CONSTRAINT_SCHEMA = kcu.CONSTRAINT_SCHEMA AND rc.TABLE_NAME = kcu.TABLE_NAME AND rc.CONSTRAINT_NAME = kcu.CONSTRAINT_NAME
         WHERE kcu.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR kcu.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(kcu.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(kcu.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR kcu.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
       AND SchemaSmith_IdentifierKey(kcu.TABLE_NAME) = v_TableKey /*M! AND (@@lower_case_table_names = 2 OR kcu.TABLE_NAME = CONVERT(v_TableKey USING utf8mb3)) */
           AND kcu.REFERENCED_TABLE_NAME IS NOT NULL
         GROUP BY kcu.CONSTRAINT_NAME;
        UPDATE _SchemaSmith_RebuildRules
           SET IsSelf = 1
         WHERE Kind = 'f' AND SchemaSmith_IdentifierKey(ParentSchema) = v_DbKey AND SchemaSmith_IdentifierKey(ParentTable) = v_TableKey;
    END IF;

    -- The engine writes every column name in an expression in backticks.
    DELETE FROM _SchemaSmith_RebuildRules
     WHERE EXISTS (SELECT 1 FROM _SchemaSmith_RebuildKeyColumns k
                    WHERE k.Gone = 1 AND LOCATE(CAST(LOWER(k.Quoted) AS BINARY), CAST(LOWER(CONCAT(RuleText, IF(IsSelf = 1, ParentColumns, ''))) AS BINARY)) > 0);
    UPDATE _SchemaSmith_RebuildRules r
       SET r.Changed = 1
     WHERE EXISTS (SELECT 1 FROM _SchemaSmith_RebuildKeyColumns k
                    WHERE k.Changed = 1 AND LOCATE(CAST(LOWER(k.Quoted) AS BINARY), CAST(LOWER(CONCAT(r.RuleText, IF(r.IsSelf = 1, r.ParentColumns, ''))) AS BINARY)) > 0);
    UPDATE _SchemaSmith_RebuildRules r
       SET r.Changed = 0
     WHERE r.Changed = 1 AND r.Kind = 'i'
       AND EXISTS (SELECT 1 FROM _SchemaSmith_Indexes i
                    WHERE i.TableKey = v_TableKey AND i.IndexKey = SchemaSmith_NameKeyCI(r.RuleName) AND i.IsUnique = 1
                      AND CAST(SchemaSmith_NormalizeIndexColumns(i.CompareColumns) AS BINARY) = CAST(r.RuleText AS BINARY));
    UPDATE _SchemaSmith_RebuildRules r
       SET r.Changed = 0
     WHERE r.Changed = 1 AND r.Kind = 'c'
       AND EXISTS (SELECT 1 FROM _SchemaSmith_CheckConstraints c
                    WHERE c.TableKey = v_TableKey AND c.ConstraintKey = SchemaSmith_NameKeyCI(r.RuleName)
                      AND (CAST(SchemaSmith_NormalizeCheckExpression(c.Expression) AS BINARY) = CAST(SchemaSmith_NormalizeCheckExpression(r.RuleText) AS BINARY)
                           OR SchemaSmith_ExpressionMapUnchanged(p_Schema, p_Table, 'CHECK', r.RuleName, 'expression', c.Expression, SchemaSmith_NormalizeCheckExpression(r.RuleText)) = 1));
    DELETE FROM _SchemaSmith_RebuildRules WHERE Changed = 1;

    -- A key that references the table itself needs an index over the columns it references on the new table.
    SELECT MAX(SchemaSmith_NormalizeIndexColumns(i.IndexColumns)) INTO v_PrimaryKey
      FROM _SchemaSmith_Indexes i WHERE i.TableKey = v_TableKey AND i.IsPrimaryKey = 1;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_RebuildKeyLists;
    CREATE TEMPORARY TABLE _SchemaSmith_RebuildKeyLists (RowId INT AUTO_INCREMENT NOT NULL PRIMARY KEY, KeyList LONGTEXT)
        ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    INSERT INTO _SchemaSmith_RebuildKeyLists (KeyList) SELECT CONCAT(RuleText, ',') FROM _SchemaSmith_RebuildRules WHERE Kind = 'i';
    INSERT INTO _SchemaSmith_RebuildKeyLists (KeyList) VALUES (CONCAT(v_PrimaryKey, ','));
    DELETE FROM _SchemaSmith_RebuildRules
     WHERE Kind = 'f' AND IsSelf = 1
       AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_RebuildKeyLists l WHERE LOCATE(CAST(LOWER(CONCAT(ParentColumns, ',')) AS BINARY), CAST(LOWER(l.KeyList) AS BINARY)) = 1);
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_RebuildKeyLists;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_RebuildKeyColumns;

    SELECT GROUP_CONCAT(', CONSTRAINT ', IF(VERSION() LIKE '%MariaDB%', SchemaSmith_SafeBacktickWrap(RuleName), CONCAT('`', v_Working, 'c', RowId, '`')),
                        ' CHECK (', RuleText, ')', IF(NotEnforced = 1, ' NOT ENFORCED', '') ORDER BY RowId SEPARATOR ''),
           IF(VERSION() LIKE '%MariaDB%', NULL, CONCAT('ALTER TABLE ', v_Live, ' ',
              GROUP_CONCAT(SchemaSmith_DropCheckClause(), ' `', v_Working, 'c', RowId, '`, ADD CONSTRAINT ', SchemaSmith_SafeBacktickWrap(RuleName),
                           ' CHECK (', RuleText, ')', IF(NotEnforced = 1, ' NOT ENFORCED', '') ORDER BY RowId SEPARATOR ', ')))
      INTO p_CheckClauses, p_NameChecks
      FROM _SchemaSmith_RebuildRules WHERE Kind = 'c';

    SELECT CONCAT('ALTER TABLE ', v_Shadow, ' ',
                  GROUP_CONCAT('ADD UNIQUE KEY ', SchemaSmith_SafeBacktickWrap(RuleName), ' (', RuleText, ')', IF(UPPER(IndexType) = 'HASH', ' USING HASH', ''),
                               IF(COALESCE(IndexComment, '') <> '', CONCAT(' COMMENT ', QUOTE(IndexComment)), ''),
                               IF(SchemaSmith_IndexIsVisible(p_Schema, p_Table, RuleName) = 0, SchemaSmith_IndexInvisibleClause(), '') ORDER BY RowId SEPARATOR ', '))
      INTO p_AddIndexes
      FROM _SchemaSmith_RebuildRules
     WHERE Kind = 'i' AND LOCATE(CAST(LOWER(CONCAT('KEY ', SchemaSmith_SafeBacktickWrap(RuleName), ' (')) AS BINARY), CAST(LOWER(COALESCE(p_KeyClause, '')) AS BINARY)) = 0
       AND CAST(LOWER(COALESCE(p_KeyClause, '')) AS BINARY) <> CAST(LOWER(CONCAT(', KEY (', SchemaSmith_SafeBacktickWrap(RuleName), ')')) AS BINARY);

    SELECT CONCAT('ALTER TABLE ', v_Shadow, ' ',
                  GROUP_CONCAT('ADD CONSTRAINT `', v_Working, 'f', RowId, '` FOREIGN KEY (', RuleText, ') REFERENCES ',
                               IF(IsSelf = 1, v_Shadow, CONCAT(SchemaSmith_SafeBacktickWrap(ParentSchema), '.', SchemaSmith_SafeBacktickWrap(ParentTable))),
                               ' (', ParentColumns, ') ON DELETE ', DeleteRule, ' ON UPDATE ', UpdateRule ORDER BY RowId SEPARATOR ', ')),
           CONCAT('ALTER TABLE ', v_Live, ' ',
                  GROUP_CONCAT('DROP FOREIGN KEY `', v_Working, 'f', RowId, '`, ADD CONSTRAINT ', SchemaSmith_SafeBacktickWrap(RuleName), ' FOREIGN KEY (', RuleText, ') REFERENCES ',
                               IF(IsSelf = 1, v_Live, CONCAT(SchemaSmith_SafeBacktickWrap(ParentSchema), '.', SchemaSmith_SafeBacktickWrap(ParentTable))),
                               ' (', ParentColumns, ') ON DELETE ', DeleteRule, ' ON UPDATE ', UpdateRule ORDER BY RowId SEPARATOR ', '))
      INTO p_AddForeignKeys, p_NameForeignKeys
      FROM _SchemaSmith_RebuildRules WHERE Kind = 'f';
END //

DELIMITER ;

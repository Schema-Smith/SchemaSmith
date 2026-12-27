-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- GenerateTableJSON: Extracts comprehensive table metadata as JSON
-- Usage: CALL SchemaSmith_GenerateTableJSON('database_name', 'table_name');

DROP PROCEDURE IF EXISTS `SchemaSmith_GenerateTableJSON`;

DELIMITER //

CREATE PROCEDURE `SchemaSmith_GenerateTableJSON`(
    IN p_Schema VARCHAR(200) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_Table VARCHAR(200) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci
)
SQL SECURITY DEFINER
BEGIN
    DECLARE v_json LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_columns LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_indexes LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_foreign_keys LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_check_constraints LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_fulltext_indexes LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_tablespace VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_datadirectory VARCHAR(512) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
    DECLARE v_held INT DEFAULT 0;
    -- A table another session's DDL holds past the lock wait reads short on MySQL 5.7 and MariaDB, with only a warning
    -- (5.7 leaves none for the caller to see), so the read is refused below rather than returned as the whole table.
    -- The handler has its own block so that the refusal, raised outside it, is not caught by it.
    reading: BEGIN
    DECLARE EXIT HANDLER FOR 1205, 1684 SET v_held = 1;
    CALL SchemaSmith_RequireOwnDatabase(p_Schema);

    -- Set session variables for proper GROUP_CONCAT handling
    SET SESSION group_concat_max_len = 1000000;

    -- SchemaSmith_TableTablespace is a PROCEDURE (OUT param), not a function -- it needs dynamic SQL to
    -- keep INFORMATION_SCHEMA.INNODB_TABLES/INNODB_TABLESPACES out of anything bound at CREATE time (see
    -- that script), and MySQL does not allow PREPARE/EXECUTE inside a stored FUNCTION (ERROR 1336). CALLed
    -- once here, ahead of the JSON_OBJECT SELECT below, which references the OUT result by variable.
    CALL SchemaSmith_TableTablespace(p_Schema, p_Table, v_tablespace);

    -- SchemaSmith_TableDataDirectory (F2c), both engines: MySQL's body needs the same PROCEDURE/dynamic-SQL
    -- shape as SchemaSmith_TableTablespace above (INNODB_DATAFILES is 8.0+ and MySQL disallows PREPARE
    -- inside a FUNCTION), so it is CALLed the same way -- once here, ahead of the JSON_OBJECT SELECT.
    CALL SchemaSmith_TableDataDirectory(p_Schema, p_Table, v_datadirectory);

    -- NULLIF(x, '') is NOT used inside JSON_OBJECT here. On MySQL 5.7 it collapses to a BOOLEAN --
    -- JSON_OBJECT emits `false` in place of the value -- so a table/column/index comment and a
    -- generated column's expression all extracted as `false` at the floor while 8.0 was correct.
    -- The CASE form evaluates identically on both. Verified live against 5.7 and 8.0.
    -- AUTO_INCREMENT comes from the statistics cache on MySQL 8+, which can be a day stale, so the seed read here
    -- would lag the table.
    CALL SchemaSmith_BypassStatisticsCache();
    -- Get table metadata
    SELECT JSON_OBJECT(
        'Name', SchemaSmith_QuoteIdentifier(t.TABLE_NAME),
        'Engine', t.ENGINE,
        'RowFormat', t.ROW_FORMAT,
        'CharacterSet', SUBSTRING_INDEX(t.TABLE_COLLATION, '_', 1),
        'Collation', t.TABLE_COLLATION,
        'Description', CASE WHEN t.TABLE_COMMENT = '' THEN NULL ELSE t.TABLE_COMMENT END,
        'AutoIncrementValue', t.AUTO_INCREMENT,
        -- These four live ONLY in CREATE_OPTIONS, a single free-text blob, which is why they share one
        -- parser and are read together. NULL (stripped by the JSON_REMOVE pass) when absent, so a table
        -- declaring none extracts exactly as it did before this shipped. #scope-boundary
        'Compression', CASE WHEN VERSION() LIKE '%MariaDB%' THEN NULL
                            ELSE SchemaSmith_CreateOption(t.CREATE_OPTIONS, 'COMPRESSION') END,
        'KeyBlockSize', SchemaSmith_CreateOption(t.CREATE_OPTIONS, 'KEY_BLOCK_SIZE'),
        -- MariaDB only, like IsSystemVersioned below.
        --
        -- These two compare a FUNCTION'S RETURN against a string literal, which is the one shape in
        -- this block that can raise 'Illegal mix of collations'. Both sides are COERCIBLE, so neither
        -- outranks the other, and they only agree because SchemaSmith_CreateOption declares
        -- CHARACTER SET utf8mb4 on its RETURNS -- see that script for what happened when it did not.
        -- A catalog COLUMN against a literal is safe whatever the collations, because the column is
        -- IMPLICIT and wins, which is why nothing else here needs anything.
        -- MariaDB accepts and reports PAGE_COMPRESSED=1, ='ON' and =YES alike.
        'PageCompressed', CASE WHEN UPPER(SchemaSmith_CreateOption(t.CREATE_OPTIONS, 'PAGE_COMPRESSED')) IN ('1', 'ON', 'YES')
                               THEN TRUE ELSE NULL END,
        'PageCompressionLevel', SchemaSmith_CreateOption(t.CREATE_OPTIONS, 'PAGE_COMPRESSION_LEVEL'),
        -- At-rest encryption, same CREATE_OPTIONS family as the compression four above. MySQL records
        -- ENCRYPTION in CREATE_OPTIONS only when ='Y' -- ='N'/default is ABSENT -- so absent means
        -- unencrypted default, same convention as every other property in this block. MySQL only,
        -- like Compression above.
        'Encryption', CASE WHEN VERSION() LIKE '%MariaDB%' THEN NULL
                           ELSE SchemaSmith_CreateOption(t.CREATE_OPTIONS, 'ENCRYPTION') END,
        -- MariaDB only, like PageCompressed above. Verified live 2026-09-04: ENCRYPTED=YES surfaces as
        -- `ENCRYPTED`=YES in CREATE_OPTIONS.
        'Encrypted', CASE WHEN SchemaSmith_CreateOption(t.CREATE_OPTIONS, 'ENCRYPTED') = 'YES'
                          THEN TRUE ELSE NULL END,
        'EncryptionKeyId', SchemaSmith_CreateOption(t.CREATE_OPTIONS, 'ENCRYPTION_KEY_ID'),
        -- The InnoDB general tablespace this table is placed in (F2b), MySQL only. NOT in CREATE_OPTIONS
        -- (unlike the block above) -- read via the per-engine SchemaSmith_TableTablespace CALL above (a
        -- PROCEDURE, not a function -- see its script for why), whose MySQL body reads
        -- INFORMATION_SCHEMA.INNODB_TABLES/INNODB_TABLESPACES through dynamic SQL and whose MariaDb
        -- override always sets NULL, keeping this shared proc kindle-safe on MariaDB (no bare reference to
        -- either MySQL-only view here). NULL for a table in the implicit per-table tablespace -- the
        -- overwhelming majority -- so it needs the same JSON_REMOVE strip below as the CREATE_OPTIONS four.
        'Tablespace', v_tablespace,
        -- The filesystem directory this table's InnoDB data file is placed in (F2c), both engines. NULL
        -- for the overwhelming majority of tables (no declared placement), so it needs the same
        -- JSON_REMOVE strip below as Tablespace above -- a table in no directory extracts exactly as it
        -- did before this shipped.
        'DataDirectory', v_datadirectory,
        -- MariaDB only, and NULL (stripped by the JSON_REMOVE pass) everywhere else, so a MySQL package
        -- never carries a property its schema does not declare.
        'IsSystemVersioned', CASE WHEN t.TABLE_TYPE = 'SYSTEM VERSIONED' THEN TRUE ELSE NULL END,
        -- Emit the sticky drop-protection marker first-class. Emitted as NULL when unset and stripped by the
        -- JSON_REMOVE pass below, so only protected tables carry "PreventDrop": true. Read from ProductOwnership. #270
        'PreventDrop', CASE WHEN EXISTS (SELECT 1 FROM SchemaSmith_ProductOwnership po
                                          WHERE po.ObjectType = 'TABLE'
                                            AND SchemaSmith_IdentifierKey(po.ObjectSchema) = SchemaSmith_IdentifierKey(p_Schema)
                                            AND SchemaSmith_IdentifierKey(po.ObjectName) = SchemaSmith_IdentifierKey(p_Table)
                                            AND COALESCE(po.PreventDrop, 0) = 1)
                            THEN TRUE ELSE NULL END
    ) INTO v_json
    FROM INFORMATION_SCHEMA.TABLES t
    WHERE t.TABLE_SCHEMA = p_Schema AND SchemaSmith_IdentifierKey(t.TABLE_SCHEMA) = SchemaSmith_IdentifierKey(p_Schema) /*M! AND (@@lower_case_table_names = 2 OR t.TABLE_SCHEMA = CONVERT(IF(@@lower_case_table_names = 0, p_Schema, LOWER(p_Schema)) USING utf8mb3)) */ AND (@ss_exempt_held IS NULL OR t.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(t.TABLE_NAME AS BINARY), @ss_exempt_held) = 0)
      AND t.TABLE_NAME = p_Table AND SchemaSmith_IdentifierKey(t.TABLE_NAME) = SchemaSmith_IdentifierKey(p_Table) /*M! AND (@@lower_case_table_names = 2 OR t.TABLE_NAME = CONVERT(IF(@@lower_case_table_names = 0, p_Table, LOWER(p_Table)) USING utf8mb3)) */
      -- MariaDB reports a system-versioned table as 'SYSTEM VERSIONED', not 'BASE TABLE'. Filtering on
      -- BASE TABLE alone silently omitted such a table from the extracted package -- no error, no warning,
      -- and the deploy-side twin of this filter was fixed separately. MySQL never reports this type.
      AND t.TABLE_TYPE IN ('BASE TABLE', 'SYSTEM VERSIONED');
    CALL SchemaSmith_RestoreStatisticsCache();

    -- Get columns
    SELECT CONCAT('[', GROUP_CONCAT(
        -- JSON_REMOVE wrapper: WithoutSystemVersioning is stripped unless the column actually carries
        -- the exclusion. The table-level strip pass at the end of this procedure operates on the
        -- top-level object only and cannot reach inside a column, and leaving the key as null would be
        -- worse than noisy -- it is a NON-NULLABLE bool, so it fails deserialisation outright, the same
        -- trap IsSystemVersioned documents in that pass. It also keeps a MariaDB-only property out of
        -- every MySQL package, whose schema does not declare it and would reject it. #408
        JSON_REMOVE(JSON_OBJECT(
            'Name', SchemaSmith_QuoteIdentifier(c.COLUMN_NAME),
            -- Without MariaDB's /* mariadb-5.3 */ storage-format note, which is not part of the type. MariaDB renders a
            -- JSON column as longtext utf8mb4_bin with a json_valid check named after the column; that shape is the
            -- package's JSON, with no check, character set or collation of its own (never on MySQL, whose JSON column
            -- reports json, and never below MariaDB 10.4.3, where there is no check to recognise it by).
            'DataType', CASE WHEN SchemaSmith_IsJsonAliasColumn(p_Schema, p_Table, c.COLUMN_NAME) = 1 THEN 'JSON'
                             ELSE TRIM(REPLACE(c.COLUMN_TYPE, ' /* mariadb-5.3 */', '')) END,
            'Nullable', CASE WHEN c.IS_NULLABLE = 'YES' THEN TRUE ELSE FALSE END,
            -- SchemaSmith_NormalizeColumnDefault folds MariaDB's divergent COLUMN_DEFAULT reporting
            -- (literal 'NULL' marker, quoted string values, current_timestamp() with parens) to the
            -- MySQL form so extraction output — and thus a round-tripped product — matches MySQL and
            -- does not phantom-churn on re-quench. It is an identity on MySQL. Shape detection
            -- (parens, function-call, binary/hex) runs on the RAW value so it isn't disturbed.
            -- Every branch is CONVERT(... USING utf8mb4) so the CASE has a single collation: the
            -- SchemaSmith_NormalizeColumnDefault result carries utf8mb4_unicode_ci while raw
            -- COLUMN_DEFAULT / string literals carry the information_schema/connection collation, and
            -- MariaDB refuses to aggregate the mix without an explicit coercion.
            'Default', CASE
                WHEN SchemaSmith_NormalizeColumnDefault(c.COLUMN_DEFAULT) IS NULL THEN NULL
                -- An expression default, by the catalog's own flag (#520): written wrapped, as the engine reports it
                -- with MySQL's client-charset introducers removed and its escapes undone. The engine already wraps an
                -- operator expression once, so that pair is kept rather than doubled. A temporal keyword is not an
                -- expression here (SchemaSmith_IsExpressionDefault says no) and stays bare, below.
                WHEN SchemaSmith_IsExpressionDefault(c.COLUMN_DEFAULT, c.EXTRA) = 1
                     THEN CONVERT(CASE WHEN CONVERT(TRIM(SchemaSmith_ExpressionDefaultText(c.COLUMN_DEFAULT)) USING utf8mb4) LIKE CONVERT('(%)' USING utf8mb4)
                                       THEN TRIM(SchemaSmith_ExpressionDefaultText(c.COLUMN_DEFAULT))
                                       ELSE CONCAT('(', TRIM(SchemaSmith_ExpressionDefaultText(c.COLUMN_DEFAULT)), ')') END USING utf8mb4)
                -- Numeric types: value is always a valid literal
                WHEN c.DATA_TYPE IN ('tinyint', 'smallint', 'mediumint', 'int', 'integer', 'bigint',
                                     'float', 'double', 'decimal', 'numeric', 'bit', 'year') THEN CONVERT(c.COLUMN_DEFAULT USING utf8mb4)
                -- Expression defaults (MySQL 8.0.13+): wrapped in parentheses
                WHEN c.COLUMN_DEFAULT LIKE '(%' THEN CONVERT(c.COLUMN_DEFAULT USING utf8mb4)
                -- Function/keyword defaults (CURRENT_TIMESTAMP, CURRENT_DATE, etc.): normalize so
                -- MariaDB's current_timestamp() folds to the MySQL CURRENT_TIMESTAMP form.
                WHEN UPPER(TRIM(c.COLUMN_DEFAULT)) LIKE 'CURRENT\_%' ESCAPE '\\' THEN CONVERT(SchemaSmith_NormalizeColumnDefault(c.COLUMN_DEFAULT) USING utf8mb4)
                -- Function calls like NOW(), UUID()
                WHEN UPPER(TRIM(c.COLUMN_DEFAULT)) LIKE '%()' THEN CONVERT(c.COLUMN_DEFAULT USING utf8mb4)
                -- Binary/hex literals
                WHEN c.COLUMN_DEFAULT LIKE 'b''%' THEN CONVERT(c.COLUMN_DEFAULT USING utf8mb4)
                WHEN c.COLUMN_DEFAULT LIKE '0x%' THEN CONVERT(c.COLUMN_DEFAULT USING utf8mb4)
                -- String literals: normalize (strips MariaDB's outer quotes) then wrap consistently
                -- The value written back as a literal: quotes doubled, the established form in a package, and backslashes
                -- doubled too, or a deploy reads them as escapes.
                ELSE CONVERT(CONCAT('''', REPLACE(REPLACE(CONVERT(SchemaSmith_NormalizeColumnDefault(c.COLUMN_DEFAULT) USING utf8mb4), '\\', '\\\\'), '''', ''''''), '''') USING utf8mb4)
            END,
            -- ON UPDATE CURRENT_TIMESTAMP[(n)] -- deliberately independent of Default above: a column's
            -- DEFAULT CURRENT_TIMESTAMP governs INSERT-time initialization, this governs UPDATE-time
            -- refresh, and a column can carry either, both, or neither. Predates both engines' hard
            -- floors (MySQL 5.6.5; MariaDB inherited it), unlike Invisible/Srid below, so no
            -- SchemaSmith_Supports... gate is needed here or anywhere else in this feature.
            -- SchemaSmith_ColumnOnUpdateClause isolates the EXTRA parsing (EXTRA can carry several flags
            -- at once, e.g. 'DEFAULT_GENERATED on update CURRENT_TIMESTAMP') and preserves a declared
            -- precision (CURRENT_TIMESTAMP(3)) rather than collapsing it to the bare form.
            'OnUpdateCurrentTimestamp', SchemaSmith_ColumnOnUpdateClause(c.EXTRA),
            'AutoIncrement', CASE WHEN c.EXTRA LIKE '%auto_increment%' THEN TRUE ELSE FALSE END,
            -- EXTRA is a single column shared by both engines and predates the invisible-column feature,
            -- so (unlike SchemaSmith_IndexIsVisible's IS_VISIBLE/IGNORED divergence, which required a
            -- per-engine wrapper to avoid binding a column that doesn't exist below its floor) reading it
            -- here is safe on every version: below MySQL 8.0.23 / MariaDB 10.3 the INVISIBLE marker simply
            -- never appears, so the LIKE is always false there -- no version gate needed at extraction time.
            'Invisible', CASE WHEN c.EXTRA LIKE '%INVISIBLE%' THEN TRUE ELSE FALSE END,
            -- MariaDB only, and NULL (stripped by the JSON_REMOVE pass) everywhere else, so a MySQL
            -- package never carries a property its schema does not declare -- the IsSystemVersioned
            -- convention above. EXTRA is safe to read at every supported floor; below MariaDB 10.3 the
            -- marker simply never appears. #408
            'WithoutSystemVersioning', CASE WHEN c.EXTRA LIKE '%WITHOUT SYSTEM VERSIONING%' THEN TRUE ELSE NULL END,
            -- SRS_ID does not exist on MariaDB's INFORMATION_SCHEMA.COLUMNS at all (unlike EXTRA above,
            -- which both engines carry), so it cannot be read as a plain c.SRS_ID here without breaking
            -- extraction for every table on MariaDB (ER_BAD_FIELD_ERROR). SchemaSmith_ColumnSrid isolates
            -- the divergence: its MySQL body reads SRS_ID (gated below MySQL 8.0.3), its MariaDb override
            -- (Scripts/MariaDb/SchemaSmith_ColumnSrid.sql) always returns NULL. See
            -- SchemaSmith_SupportsColumnSrid for the full per-engine rationale.
            'Srid', SchemaSmith_ColumnSrid(p_Schema, p_Table, c.COLUMN_NAME),
            -- MariaDB only (NULL on MySQL, and stripped below so a MySQL package never carries a key its model rejects).
            'CheckExpression', CASE WHEN SchemaSmith_IsJsonAliasColumn(p_Schema, p_Table, c.COLUMN_NAME) = 1 THEN NULL
                                    ELSE SchemaSmith_ColumnLevelCheck(p_Schema, p_Table, c.COLUMN_NAME) END,
            'GeneratedAlways', CASE SchemaSmith_SystemTimePeriodRole(p_Schema, p_Table, c.COLUMN_NAME) WHEN 1 THEN 'RowStart' WHEN 2 THEN 'RowEnd' END,
            'Generated', CASE
                WHEN SchemaSmith_SystemTimePeriodRole(p_Schema, p_Table, c.COLUMN_NAME) > 0 THEN NULL
                WHEN c.EXTRA LIKE '%VIRTUAL GENERATED%' THEN 'VIRTUAL'
                WHEN c.EXTRA LIKE '%STORED GENERATED%' THEN 'STORED'
                ELSE NULL
            END,
            -- As SQL: MySQL's catalog text has every quote escaped and each literal's introducer, as a default's has.
            'GenerationExpression', CASE WHEN c.GENERATION_EXPRESSION = '' OR c.GENERATION_EXPRESSION IN ('ROW START', 'ROW END') THEN NULL ELSE SchemaSmith_ExpressionDefaultText(c.GENERATION_EXPRESSION) END,
            'CharacterSet', CASE WHEN SchemaSmith_IsJsonAliasColumn(p_Schema, p_Table, c.COLUMN_NAME) = 1 THEN NULL
                                 ELSE c.CHARACTER_SET_NAME END,
            'Collation', CASE
                WHEN SchemaSmith_IsJsonAliasColumn(p_Schema, p_Table, c.COLUMN_NAME) = 1 THEN NULL
                WHEN c.COLLATION_NAME = (SELECT TABLE_COLLATION FROM INFORMATION_SCHEMA.TABLES
                                         WHERE TABLE_SCHEMA = p_Schema AND SchemaSmith_IdentifierKey(TABLE_SCHEMA) = SchemaSmith_IdentifierKey(p_Schema) /*M! AND (@@lower_case_table_names = 2 OR TABLE_SCHEMA = CONVERT(IF(@@lower_case_table_names = 0, p_Schema, LOWER(p_Schema)) USING utf8mb3)) */ AND TABLE_NAME = p_Table AND SchemaSmith_IdentifierKey(TABLE_NAME) = SchemaSmith_IdentifierKey(p_Table) /*M! AND (@@lower_case_table_names = 2 OR TABLE_NAME = CONVERT(IF(@@lower_case_table_names = 0, p_Table, LOWER(p_Table)) USING utf8mb3)) */)
                THEN NULL  -- Don't include if same as table default
                ELSE c.COLLATION_NAME
            END,
            'Description', CASE WHEN c.COLUMN_COMMENT = '' THEN NULL ELSE c.COLUMN_COMMENT END
        ), CASE WHEN c.EXTRA LIKE '%WITHOUT SYSTEM VERSIONING%'
                THEN '$.___dummy___' ELSE '$.WithoutSystemVersioning' END,
           CASE WHEN SchemaSmith_ColumnLevelCheck(p_Schema, p_Table, c.COLUMN_NAME) IS NOT NULL
                 AND SchemaSmith_IsJsonAliasColumn(p_Schema, p_Table, c.COLUMN_NAME) = 0
                THEN '$.___dummy2___' ELSE '$.CheckExpression' END,
           CASE WHEN SchemaSmith_SystemTimePeriodRole(p_Schema, p_Table, c.COLUMN_NAME) > 0
                THEN '$.___dummy3___' ELSE '$.GeneratedAlways' END)
        -- Alphabetical, matching SQL Server and PostgreSQL. Ordinal order made the same table extract
        -- differently depending on which engine it came from, so a package re-extracted elsewhere showed
        -- a whole-file diff that was pure noise. Name order is also stable against a source table whose
        -- ordinal order changes, which is the determinism the sort exists for.
        -- Column sequence: 'Name' (default) or 'Physical', the table's own order. COLUMNS ONLY, and
        -- that is the whole story rather than a layering detail -- indexes, foreign keys, check
        -- constraints and fulltext indexes are ALWAYS emitted in name order below, whatever this says.
        -- Nothing re-sequences the lists after this proc returns. MySQL stored procedures
        -- cannot carry default parameter values, so adding a parameter would break every existing caller --
        -- including the hand-written CALL this proc exists to serve. A session variable keeps those working
        -- unchanged; SQL Server and PostgreSQL take a defaulted parameter instead, which they support.
        --   SET @SchemaSmith_ObjectOrder = 'Physical';
        ORDER BY CASE WHEN LOWER(COALESCE(@SchemaSmith_ObjectOrder, 'Name')) = 'physical'
                      THEN c.ORDINAL_POSITION END,
                 CASE WHEN LOWER(COALESCE(@SchemaSmith_ObjectOrder, 'Name')) = 'physical'
                      THEN NULL ELSE c.COLUMN_NAME END
        SEPARATOR ','
    ), ']') INTO v_columns
    FROM INFORMATION_SCHEMA.COLUMNS c
    WHERE c.TABLE_SCHEMA = p_Schema AND SchemaSmith_IdentifierKey(c.TABLE_SCHEMA) = SchemaSmith_IdentifierKey(p_Schema) /*M! AND (@@lower_case_table_names = 2 OR c.TABLE_SCHEMA = CONVERT(IF(@@lower_case_table_names = 0, p_Schema, LOWER(p_Schema)) USING utf8mb3)) */ AND (@ss_exempt_held IS NULL OR c.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(c.TABLE_NAME AS BINARY), @ss_exempt_held) = 0)
      AND c.TABLE_NAME = p_Table AND SchemaSmith_IdentifierKey(c.TABLE_NAME) = SchemaSmith_IdentifierKey(p_Table) /*M! AND (@@lower_case_table_names = 2 OR c.TABLE_NAME = CONVERT(IF(@@lower_case_table_names = 0, p_Table, LOWER(p_Table)) USING utf8mb3)) */
      -- The key the server generated for a table created without one is the server's, not the package's.
      AND SchemaSmith_IsGeneratedInvisiblePrimaryKey(p_Schema, p_Table, c.COLUMN_NAME) = 0;
      -- A system-versioned table's explicit ROW START / ROW END columns are written with their role (GeneratedAlways);
      -- the implicit pair is not in INFORMATION_SCHEMA.COLUMNS at all, so a table that has it extracts without them.

    -- Get indexes (excluding FULLTEXT which are handled separately). A functional/expression key part
    -- (MySQL 8.0.13+) has NULL COLUMN_NAME and reports its text via EXPRESSION instead; that column does
    -- not exist below the floor or on MariaDB, so the branch that reads it is gated behind
    -- SchemaSmith_SupportsFunctionalIndex() as two whole statements rather than one CASE inside a single
    -- statement -- column resolution is deferred to the execution of whichever statement actually runs (see
    -- SchemaSmith_IndexIsVisible / SchemaSmith_SnapshotIndexVisibility for the same IS_VISIBLE-below-8.0
    -- shape), so the unreached branch's EXPRESSION reference is never bound on an engine that lacks it.
    -- The expression is wrapped in one extra paren pair, matching what MySQL's own SHOW CREATE TABLE
    -- renders for a functional key part -- the form a user hand-authoring the JSON would recognize.
    -- EXPRESSION also carries a charset-introducer prefix (e.g. _latin1'...', _utf8mb4'...' -- it
    -- reflects the connection charset in effect when the index was CREATEd, so it is not a fixed
    -- value) on any string literal -- the same MySQL re-serialization quirk already stripped from
    -- CHECK_CLAUSE below, generalized here to any introducer rather than an enumerated list. AND,
    -- confirmed live (unlike SHOW CREATE TABLE, which does not do this): EXPRESSION additionally
    -- backslash-escapes that literal's quotes, e.g. _latin1\'$.tags\' -- so a two-pass clean is
    -- needed: (1) turn every backslash-escaped quote into a plain quote (a targeted `\'`-to-`'`
    -- substitution via CHAR(92)/CHAR(39), NOT a blanket backslash strip -- a JSON path or literal
    -- may legitimately contain an unrelated backslash, and destroying it would corrupt the compare
    -- more subtly than the bug being fixed here), THEN (2) strip the now-plainly-quoted introducer.
    -- Stripped so a multi-valued key part's mandatory JSON-path literal (CAST(col->'$.path' AS ...
    -- ARRAY) always carries one) round-trips clean instead of leaving internal charset/escaping
    -- noise the user never typed, which would otherwise never match the declared side and rebuild
    -- forever. Applies to any functional index whose expression contains a string literal, not just
    -- a multi-valued one -- lower(`name`) (C1-1's test case) has none, which is why it never surfaced
    -- this. Applied identically at both _SchemaSmith_IdxDetectSnap builds so drift comparison converges.
    -- REGEXP_REPLACE (MySQL 8.0.4+) IS safe here despite the 5.7 floor: this whole branch only
    -- executes when SchemaSmith_SupportsFunctionalIndex() = 1 (8.0.13+), and MySQL stored-routine
    -- bodies are not semantically validated at CREATE time -- function-name resolution, like the
    -- EXPRESSION column reference above, is deferred to the execution of whichever branch actually
    -- runs, so REGEXP_REPLACE compiles fine into an unreached branch on 5.7/MariaDB. This differs
    -- from SchemaSmith_StripLeadingSelect.sql and the CHECK_CLAUSE case in ParseTableJson.sql: both
    -- of those run unconditionally on every target regardless of version, so REGEXP_REPLACE there
    -- would actually be invoked on 5.7 and fail -- an execution-time constraint, not a compile-time
    -- one, and not the situation here.
    -- ORDER BY idx_name -- and the same on the foreign key, check constraint and fulltext aggregations
    -- below -- is the ONLY thing that makes these lists deterministic. INFORMATION_SCHEMA hands rows back
    -- in whatever order the plan produces; without an explicit sort, GROUP_CONCAT concatenates them in
    -- that order and it is not name order and not even stable. MEASURED: MariaDB 11.4 emitted a table's
    -- check constraints in creation order (zzz, mmm, aaa), and MySQL 8.0 emitted the SAME table's two
    -- different ways across two runs. SQL Server and PostgreSQL have always sorted these by name in their
    -- own generators; this is the cross-engine parity gap (#10).
    --
    -- Name order is NOT what Product:ObjectOrder selects here. These are sets, not sequences -- there is
    -- no physical order to preserve -- so they sort by name unconditionally, exactly as the other two
    -- engines do. What the setting orders is Columns, and only Columns.
    IF SchemaSmith_SupportsFunctionalIndex() = 1 THEN
        SELECT CONCAT('[', IFNULL(GROUP_CONCAT(idx_json ORDER BY idx_name SEPARATOR ','), ''), ']') INTO v_indexes
        FROM (
            SELECT JSON_REMOVE(JSON_OBJECT(
                'Name', s.INDEX_NAME,
                -- MariaDB only (NULL elsewhere and stripped below, so a MySQL package never carries a key its schema does
                -- not declare): the key is declared WITHOUT OVERLAPS over the period pj names.
                'WithoutOverlaps', CASE WHEN pj.PeriodJson IS NOT NULL THEN TRUE ELSE NULL END,
                'PrimaryKey', CASE WHEN s.INDEX_NAME = 'PRIMARY' THEN TRUE ELSE FALSE END,
                'Unique', CASE WHEN s.NON_UNIQUE = 0 THEN TRUE ELSE FALSE END,
                'UniqueConstraint', CASE WHEN s.INDEX_NAME = 'PRIMARY' OR s.NON_UNIQUE = 0 THEN TRUE ELSE FALSE END,
                'IndexType', s.INDEX_TYPE,
                'IndexColumns', CONCAT(GROUP_CONCAT(
                    CASE WHEN s.COLUMN_NAME IS NOT NULL AND pj.PeriodJson IS NOT NULL AND s.COLUMN_NAME IN (JSON_UNQUOTE(JSON_EXTRACT(pj.PeriodJson, '$.StartColumn')), JSON_UNQUOTE(JSON_EXTRACT(pj.PeriodJson, '$.EndColumn'))) THEN NULL
                         WHEN s.COLUMN_NAME IS NOT NULL THEN
                        CONCAT(SchemaSmith_QuoteIdentifier(s.COLUMN_NAME),
                            CASE WHEN s.SUB_PART IS NOT NULL AND s.INDEX_TYPE != 'SPATIAL' AND NOT (s.SUB_PART = 25 AND EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS pc WHERE pc.TABLE_SCHEMA = s.TABLE_SCHEMA AND pc.TABLE_NAME = s.TABLE_NAME AND pc.COLUMN_NAME = s.COLUMN_NAME AND pc.DATA_TYPE = 'point')) THEN CONCAT('(', s.SUB_PART, ')') ELSE '' END,
                            CASE WHEN s.COLLATION = 'D' THEN ' DESC' ELSE '' END
                        )
                    ELSE
                        CONCAT('(', REGEXP_REPLACE(
                            REPLACE(s.EXPRESSION, CONCAT(CHAR(92), CHAR(39)), CHAR(39)),
                            '_[A-Za-z0-9]+''', ''''), ')',
                            CASE WHEN s.COLLATION = 'D' THEN ' DESC' ELSE '' END
                        )
                    END
                    ORDER BY s.SEQ_IN_INDEX
                    SEPARATOR ','
                ), CASE WHEN pj.PeriodJson IS NOT NULL THEN CONCAT(',', SchemaSmith_QuoteIdentifier(JSON_UNQUOTE(JSON_EXTRACT(pj.PeriodJson, '$.Name')))) ELSE '' END),
                'Visible', CASE WHEN SchemaSmith_IndexIsVisible(p_Schema, p_Table, s.INDEX_NAME) = 1 THEN TRUE ELSE FALSE END,
                'Description', CASE WHEN s.INDEX_COMMENT = '' THEN NULL ELSE s.INDEX_COMMENT END
            ), CASE WHEN pj.PeriodJson IS NOT NULL THEN '$.___dummy___' ELSE '$.WithoutOverlaps' END) AS idx_json,
                   s.INDEX_NAME AS idx_name
            FROM INFORMATION_SCHEMA.STATISTICS s
            -- The period a temporal key is declared over (MariaDB 11.4+, where the catalog can say; NULL elsewhere and
            -- below, where the key reads back as a plain unique key over the period's columns).
            LEFT JOIN (SELECT DISTINCT s2.INDEX_NAME, SchemaSmith_IndexPeriodJson(p_Schema, p_Table, s2.INDEX_NAME) AS PeriodJson
                         FROM INFORMATION_SCHEMA.STATISTICS s2
                        WHERE s2.TABLE_SCHEMA = p_Schema AND SchemaSmith_IdentifierKey(s2.TABLE_SCHEMA) = SchemaSmith_IdentifierKey(p_Schema) /*M! AND (@@lower_case_table_names = 2 OR s2.TABLE_SCHEMA = CONVERT(IF(@@lower_case_table_names = 0, p_Schema, LOWER(p_Schema)) USING utf8mb3)) */ AND (@ss_exempt_held IS NULL OR s2.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(s2.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND s2.TABLE_NAME = p_Table AND s2.NON_UNIQUE = 0) pj
                   ON pj.INDEX_NAME = s.INDEX_NAME
            WHERE s.TABLE_SCHEMA = p_Schema AND SchemaSmith_IdentifierKey(s.TABLE_SCHEMA) = SchemaSmith_IdentifierKey(p_Schema) /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_SCHEMA = CONVERT(IF(@@lower_case_table_names = 0, p_Schema, LOWER(p_Schema)) USING utf8mb3)) */ AND (@ss_exempt_held IS NULL OR s.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(s.TABLE_NAME AS BINARY), @ss_exempt_held) = 0)
              AND s.TABLE_NAME = p_Table AND SchemaSmith_IdentifierKey(s.TABLE_NAME) = SchemaSmith_IdentifierKey(p_Table) /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_NAME = CONVERT(IF(@@lower_case_table_names = 0, p_Table, LOWER(p_Table)) USING utf8mb3)) */
              AND s.INDEX_TYPE != 'FULLTEXT'
              -- MariaDB adds a versioned table's ROW END column to its unique keys itself, so a unique key is written
              -- without it; the deploy compares the two as one. Any other index naming a period column keeps it.
              AND (s.COLUMN_NAME IS NULL OR s.NON_UNIQUE = 1 OR SchemaSmith_SystemTimePeriodRole(p_Schema, p_Table, s.COLUMN_NAME) <> 2)
              AND NOT (s.INDEX_NAME = 'PRIMARY' AND SchemaSmith_IsGeneratedInvisiblePrimaryKey(p_Schema, p_Table, s.COLUMN_NAME) = 1)
            GROUP BY CAST(s.INDEX_NAME AS BINARY), s.INDEX_NAME, s.NON_UNIQUE, s.INDEX_TYPE, s.INDEX_COMMENT, pj.PeriodJson
        ) idx_subquery;
    ELSE
        SELECT CONCAT('[', IFNULL(GROUP_CONCAT(idx_json ORDER BY idx_name SEPARATOR ','), ''), ']') INTO v_indexes
        FROM (
            SELECT JSON_REMOVE(JSON_OBJECT(
                'Name', s.INDEX_NAME,
                -- MariaDB only (NULL elsewhere and stripped below, so a MySQL package never carries a key its schema does
                -- not declare): the key is declared WITHOUT OVERLAPS over the period pj names.
                'WithoutOverlaps', CASE WHEN pj.PeriodJson IS NOT NULL THEN TRUE ELSE NULL END,
                'PrimaryKey', CASE WHEN s.INDEX_NAME = 'PRIMARY' THEN TRUE ELSE FALSE END,
                'Unique', CASE WHEN s.NON_UNIQUE = 0 THEN TRUE ELSE FALSE END,
                'UniqueConstraint', CASE WHEN s.INDEX_NAME = 'PRIMARY' OR s.NON_UNIQUE = 0 THEN TRUE ELSE FALSE END,
                'IndexType', s.INDEX_TYPE,
                'IndexColumns', CONCAT(GROUP_CONCAT(
                    CASE WHEN pj.PeriodJson IS NOT NULL AND s.COLUMN_NAME IN (JSON_UNQUOTE(JSON_EXTRACT(pj.PeriodJson, '$.StartColumn')), JSON_UNQUOTE(JSON_EXTRACT(pj.PeriodJson, '$.EndColumn'))) THEN NULL ELSE
                    CONCAT(SchemaSmith_QuoteIdentifier(s.COLUMN_NAME),
                        CASE WHEN s.SUB_PART IS NOT NULL AND s.INDEX_TYPE != 'SPATIAL' AND NOT (s.SUB_PART = 25 AND EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS pc WHERE pc.TABLE_SCHEMA = s.TABLE_SCHEMA AND pc.TABLE_NAME = s.TABLE_NAME AND pc.COLUMN_NAME = s.COLUMN_NAME AND pc.DATA_TYPE = 'point')) THEN CONCAT('(', s.SUB_PART, ')') ELSE '' END,
                        CASE WHEN s.COLLATION = 'D' THEN ' DESC' ELSE '' END
                    ) END
                    ORDER BY s.SEQ_IN_INDEX
                    SEPARATOR ','
                ), CASE WHEN pj.PeriodJson IS NOT NULL THEN CONCAT(',', SchemaSmith_QuoteIdentifier(JSON_UNQUOTE(JSON_EXTRACT(pj.PeriodJson, '$.Name')))) ELSE '' END),
                'Visible', CASE WHEN SchemaSmith_IndexIsVisible(p_Schema, p_Table, s.INDEX_NAME) = 1 THEN TRUE ELSE FALSE END,
                'Description', CASE WHEN s.INDEX_COMMENT = '' THEN NULL ELSE s.INDEX_COMMENT END
            ), CASE WHEN pj.PeriodJson IS NOT NULL THEN '$.___dummy___' ELSE '$.WithoutOverlaps' END) AS idx_json,
                   s.INDEX_NAME AS idx_name
            FROM INFORMATION_SCHEMA.STATISTICS s
            -- The period a temporal key is declared over (MariaDB 11.4+, where the catalog can say; NULL elsewhere and
            -- below, where the key reads back as a plain unique key over the period's columns).
            LEFT JOIN (SELECT DISTINCT s2.INDEX_NAME, SchemaSmith_IndexPeriodJson(p_Schema, p_Table, s2.INDEX_NAME) AS PeriodJson
                         FROM INFORMATION_SCHEMA.STATISTICS s2
                        WHERE s2.TABLE_SCHEMA = p_Schema AND SchemaSmith_IdentifierKey(s2.TABLE_SCHEMA) = SchemaSmith_IdentifierKey(p_Schema) /*M! AND (@@lower_case_table_names = 2 OR s2.TABLE_SCHEMA = CONVERT(IF(@@lower_case_table_names = 0, p_Schema, LOWER(p_Schema)) USING utf8mb3)) */ AND (@ss_exempt_held IS NULL OR s2.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(s2.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND s2.TABLE_NAME = p_Table AND s2.NON_UNIQUE = 0) pj
                   ON pj.INDEX_NAME = s.INDEX_NAME
            WHERE s.TABLE_SCHEMA = p_Schema AND SchemaSmith_IdentifierKey(s.TABLE_SCHEMA) = SchemaSmith_IdentifierKey(p_Schema) /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_SCHEMA = CONVERT(IF(@@lower_case_table_names = 0, p_Schema, LOWER(p_Schema)) USING utf8mb3)) */ AND (@ss_exempt_held IS NULL OR s.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(s.TABLE_NAME AS BINARY), @ss_exempt_held) = 0)
              AND s.TABLE_NAME = p_Table AND SchemaSmith_IdentifierKey(s.TABLE_NAME) = SchemaSmith_IdentifierKey(p_Table) /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_NAME = CONVERT(IF(@@lower_case_table_names = 0, p_Table, LOWER(p_Table)) USING utf8mb3)) */
              AND s.INDEX_TYPE != 'FULLTEXT'
              -- MariaDB adds a versioned table's ROW END column to its unique keys itself, so a unique key is written
              -- without it; the deploy compares the two as one. Any other index naming a period column keeps it.
              AND (s.COLUMN_NAME IS NULL OR s.NON_UNIQUE = 1 OR SchemaSmith_SystemTimePeriodRole(p_Schema, p_Table, s.COLUMN_NAME) <> 2)
              AND NOT (s.INDEX_NAME = 'PRIMARY' AND SchemaSmith_IsGeneratedInvisiblePrimaryKey(p_Schema, p_Table, s.COLUMN_NAME) = 1)
            GROUP BY CAST(s.INDEX_NAME AS BINARY), s.INDEX_NAME, s.NON_UNIQUE, s.INDEX_TYPE, s.INDEX_COMMENT, pj.PeriodJson
        ) idx_subquery;
    END IF;

    -- Get foreign keys
    SELECT CONCAT('[', IFNULL(GROUP_CONCAT(fk_json ORDER BY fk_name SEPARATOR ','), ''), ']') INTO v_foreign_keys
    FROM (
        SELECT JSON_OBJECT(
            'Name', tc.CONSTRAINT_NAME,
            'Columns', (
                SELECT GROUP_CONCAT(SchemaSmith_QuoteIdentifier(kcu2.COLUMN_NAME) ORDER BY kcu2.ORDINAL_POSITION SEPARATOR ',')
                FROM INFORMATION_SCHEMA.KEY_COLUMN_USAGE kcu2
                WHERE kcu2.CONSTRAINT_SCHEMA = p_Schema AND kcu2.TABLE_SCHEMA = p_Schema AND SchemaSmith_IdentifierKey(kcu2.TABLE_SCHEMA) = SchemaSmith_IdentifierKey(p_Schema) /*M! AND (@@lower_case_table_names = 2 OR kcu2.TABLE_SCHEMA = CONVERT(IF(@@lower_case_table_names = 0, p_Schema, LOWER(p_Schema)) USING utf8mb3)) */ AND (@ss_exempt_held IS NULL OR kcu2.CONSTRAINT_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(kcu2.TABLE_NAME AS BINARY), @ss_exempt_held) = 0)
                  AND kcu2.CONSTRAINT_NAME = tc.CONSTRAINT_NAME
                  AND kcu2.TABLE_NAME = p_Table AND SchemaSmith_IdentifierKey(kcu2.TABLE_NAME) = SchemaSmith_IdentifierKey(p_Table) /*M! AND (@@lower_case_table_names = 2 OR kcu2.TABLE_NAME = CONVERT(IF(@@lower_case_table_names = 0, p_Table, LOWER(p_Table)) USING utf8mb3)) */
            ),
            'RelatedTableSchema', CASE
                WHEN SchemaSmith_IdentifierKey(rc.UNIQUE_CONSTRAINT_SCHEMA) = SchemaSmith_IdentifierKey(p_Schema) THEN ''
                ELSE rc.UNIQUE_CONSTRAINT_SCHEMA
            END,
            'RelatedTable', SchemaSmith_QuoteIdentifier(rc.REFERENCED_TABLE_NAME),
            -- MySQL below 8.0.14 gives a foreign key's referenced column in lowercase; its table's own column list keeps the declared spelling.
            'RelatedColumns', (
                SELECT GROUP_CONCAT(SchemaSmith_QuoteIdentifier(COALESCE(CASE WHEN SchemaSmith_ServerVersionPatchNum() BETWEEN 80000 AND 80013 THEN (SELECT c.COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS c WHERE c.TABLE_SCHEMA = kcu3.REFERENCED_TABLE_SCHEMA AND c.TABLE_NAME = kcu3.REFERENCED_TABLE_NAME AND c.COLUMN_NAME = kcu3.REFERENCED_COLUMN_NAME LIMIT 1) END, kcu3.REFERENCED_COLUMN_NAME)) ORDER BY kcu3.ORDINAL_POSITION SEPARATOR ',')
                FROM INFORMATION_SCHEMA.KEY_COLUMN_USAGE kcu3
                WHERE kcu3.CONSTRAINT_SCHEMA = p_Schema AND kcu3.TABLE_SCHEMA = p_Schema AND SchemaSmith_IdentifierKey(kcu3.TABLE_SCHEMA) = SchemaSmith_IdentifierKey(p_Schema) /*M! AND (@@lower_case_table_names = 2 OR kcu3.TABLE_SCHEMA = CONVERT(IF(@@lower_case_table_names = 0, p_Schema, LOWER(p_Schema)) USING utf8mb3)) */ AND (@ss_exempt_held IS NULL OR kcu3.CONSTRAINT_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(kcu3.TABLE_NAME AS BINARY), @ss_exempt_held) = 0)
                  AND kcu3.CONSTRAINT_NAME = tc.CONSTRAINT_NAME
                  AND kcu3.TABLE_NAME = p_Table AND SchemaSmith_IdentifierKey(kcu3.TABLE_NAME) = SchemaSmith_IdentifierKey(p_Table) /*M! AND (@@lower_case_table_names = 2 OR kcu3.TABLE_NAME = CONVERT(IF(@@lower_case_table_names = 0, p_Table, LOWER(p_Table)) USING utf8mb3)) */
            ),
            'DeleteAction', rc.DELETE_RULE,
            'UpdateAction', rc.UPDATE_RULE
        ) AS fk_json,
               tc.CONSTRAINT_NAME AS fk_name
        FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
        JOIN INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS rc
          ON tc.CONSTRAINT_SCHEMA = rc.CONSTRAINT_SCHEMA
          AND tc.CONSTRAINT_NAME = rc.CONSTRAINT_NAME
          -- Foreign-key names are unique per table from MariaDB 12.1, so the name alone matches other tables' keys.
          AND tc.TABLE_NAME = rc.TABLE_NAME
          -- Each view is given the table's own database and name: MariaDB answers a view it can only join to by opening
          -- every table on the server, and is then refused by DDL in any other database.
          AND rc.CONSTRAINT_SCHEMA = p_Schema AND SchemaSmith_IdentifierKey(rc.CONSTRAINT_SCHEMA) = SchemaSmith_IdentifierKey(p_Schema) AND (@ss_exempt_held IS NULL OR rc.CONSTRAINT_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(rc.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND rc.TABLE_NAME = p_Table /*M! AND (@@lower_case_table_names = 2 OR rc.TABLE_NAME = CONVERT(IF(@@lower_case_table_names = 0, p_Table, LOWER(p_Table)) USING utf8mb3)) */
        WHERE tc.TABLE_SCHEMA = p_Schema AND SchemaSmith_IdentifierKey(tc.TABLE_SCHEMA) = SchemaSmith_IdentifierKey(p_Schema) /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_SCHEMA = CONVERT(IF(@@lower_case_table_names = 0, p_Schema, LOWER(p_Schema)) USING utf8mb3)) */ AND (@ss_exempt_held IS NULL OR tc.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(tc.TABLE_NAME AS BINARY), @ss_exempt_held) = 0)
          AND tc.TABLE_NAME = p_Table AND SchemaSmith_IdentifierKey(tc.TABLE_NAME) = SchemaSmith_IdentifierKey(p_Table) /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_NAME = CONVERT(IF(@@lower_case_table_names = 0, p_Table, LOWER(p_Table)) USING utf8mb3)) */
          AND tc.CONSTRAINT_TYPE = 'FOREIGN KEY'
    ) fk_subquery;

    -- Get check constraints (MySQL 8.0.16+ / MariaDB; INFORMATION_SCHEMA.CHECK_CONSTRAINTS does not
    -- exist on MySQL 5.7). MySQL binds INFORMATION_SCHEMA references at CREATE time, so the read must
    -- live only inside this dynamically-built string, executed under the SupportsCheckConstraints guard.
    IF SchemaSmith_SupportsCheckConstraints() = 1 THEN
        SET @v_ccSchema = p_Schema;
        SET @v_ccTable = p_Table;
        SET @v_ccSql = CONCAT('SELECT CONCAT(''['', IFNULL(GROUP_CONCAT(
    JSON_OBJECT(
        ''Name'', cc.CONSTRAINT_NAME,
        ''Expression'', SchemaSmith_CleanCheckClause(SchemaSmith_CheckClauseText(cc.CHECK_CLAUSE))', IF(VERSION() LIKE '%MariaDB%', '', ', ''Enforced'', CASE WHEN tc.ENFORCED = ''NO'' THEN FALSE END'), '
    )
    ORDER BY cc.CONSTRAINT_NAME SEPARATOR '',''
), ''''), '']'') INTO @v_ccResult
FROM INFORMATION_SCHEMA.CHECK_CONSTRAINTS cc
JOIN INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
  ON cc.CONSTRAINT_SCHEMA = tc.CONSTRAINT_SCHEMA
  AND cc.CONSTRAINT_NAME = tc.CONSTRAINT_NAME', SchemaSmith_CheckTableJoin(), '
  /*M! AND cc.CONSTRAINT_SCHEMA = @v_ccSchema AND (@@lower_case_table_names = 2 OR cc.TABLE_NAME = CONVERT(IF(@@lower_case_table_names = 0, @v_ccTable, LOWER(@v_ccTable)) USING utf8mb3)) */
WHERE tc.TABLE_SCHEMA = @v_ccSchema AND SchemaSmith_IdentifierKey(tc.TABLE_SCHEMA) = SchemaSmith_IdentifierKey(@v_ccSchema) /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_SCHEMA = CONVERT(IF(@@lower_case_table_names = 0, @v_ccSchema, LOWER(@v_ccSchema)) USING utf8mb3)) */ AND cc.CONSTRAINT_SCHEMA = @v_ccSchema AND SchemaSmith_IdentifierKey(cc.CONSTRAINT_SCHEMA) = SchemaSmith_IdentifierKey(@v_ccSchema)
  AND tc.TABLE_NAME = @v_ccTable AND SchemaSmith_IdentifierKey(tc.TABLE_NAME) = SchemaSmith_IdentifierKey(@v_ccTable) /*M! AND (@@lower_case_table_names = 2 OR tc.TABLE_NAME = CONVERT(IF(@@lower_case_table_names = 0, @v_ccTable, LOWER(@v_ccTable)) USING utf8mb3)) */
  AND tc.CONSTRAINT_TYPE = ''CHECK''',
  -- A MariaDB check named after a column of the table is that column's own (column-level) check, written on the column above.
  IF(VERSION() LIKE '%MariaDB%', '
  AND NOT EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS col
                   WHERE col.TABLE_SCHEMA = @v_ccSchema AND SchemaSmith_IdentifierKey(col.TABLE_SCHEMA) = SchemaSmith_IdentifierKey(@v_ccSchema) /*M! AND (@@lower_case_table_names = 2 OR col.TABLE_SCHEMA = CONVERT(IF(@@lower_case_table_names = 0, @v_ccSchema, LOWER(@v_ccSchema)) USING utf8mb3)) */ AND col.TABLE_NAME = @v_ccTable AND col.TABLE_NAME = tc.TABLE_NAME
                     AND SchemaSmith_NameKeyCI(col.COLUMN_NAME) = SchemaSmith_NameKeyCI(cc.CONSTRAINT_NAME))
  -- and one named after an application-time period is the period''s own (start < end), written with the period.
  AND NOT JSON_CONTAINS(COALESCE(JSON_EXTRACT(SchemaSmith_TablePeriodsJson(tc.TABLE_SCHEMA, tc.TABLE_NAME), ''$[*].Name''), ''[]''),
                        JSON_QUOTE(cc.CONSTRAINT_NAME))', ''));
        PREPARE stmt FROM @v_ccSql;
        EXECUTE stmt;
        DEALLOCATE PREPARE stmt;
        SET v_check_constraints = @v_ccResult;
    ELSE
        SET v_check_constraints = '[]';
    END IF;

    -- Get fulltext indexes
    SELECT CONCAT('[', IFNULL(GROUP_CONCAT(ft_json ORDER BY ft_name SEPARATOR ','), ''), ']') INTO v_fulltext_indexes
    FROM (
        SELECT JSON_OBJECT(
            'Name', s.INDEX_NAME,
            'Columns', GROUP_CONCAT(SchemaSmith_QuoteIdentifier(s.COLUMN_NAME) ORDER BY s.SEQ_IN_INDEX SEPARATOR ','),
            'Description', CASE WHEN MAX(s.INDEX_COMMENT) = '' THEN NULL ELSE MAX(s.INDEX_COMMENT) END
        ) AS ft_json,
               s.INDEX_NAME AS ft_name
        FROM INFORMATION_SCHEMA.STATISTICS s
        WHERE s.TABLE_SCHEMA = p_Schema AND SchemaSmith_IdentifierKey(s.TABLE_SCHEMA) = SchemaSmith_IdentifierKey(p_Schema) /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_SCHEMA = CONVERT(IF(@@lower_case_table_names = 0, p_Schema, LOWER(p_Schema)) USING utf8mb3)) */ AND (@ss_exempt_held IS NULL OR s.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(s.TABLE_NAME AS BINARY), @ss_exempt_held) = 0)
          AND s.TABLE_NAME = p_Table AND SchemaSmith_IdentifierKey(s.TABLE_NAME) = SchemaSmith_IdentifierKey(p_Table) /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_NAME = CONVERT(IF(@@lower_case_table_names = 0, p_Table, LOWER(p_Table)) USING utf8mb3)) */
          AND s.INDEX_TYPE = 'FULLTEXT'
        GROUP BY CAST(s.INDEX_NAME AS BINARY), s.INDEX_NAME
    ) ft_subquery;

    -- Combine all into final JSON. Nest the JSON-text vars as JSON values via JSON_EXTRACT(x,'$')
    -- rather than CAST(x AS JSON): MariaDB has no native JSON type and rejects the CAST syntax,
    -- while JSON_EXTRACT(x,'$') nests identically on both engines (and yields JSON null for NULL).
    SET v_json = JSON_SET(v_json,
        '$.Columns', JSON_EXTRACT(v_columns, '$'),
        '$.Indexes', JSON_EXTRACT(v_indexes, '$'),
        '$.ForeignKeys', JSON_EXTRACT(v_foreign_keys, '$'),
        '$.CheckConstraints', JSON_EXTRACT(v_check_constraints, '$'),
        '$.FullTextIndexes', JSON_EXTRACT(v_fulltext_indexes, '$'),
        -- Application-time periods, MariaDB only. Nested the same way as every array above, and for the
        -- same reason the comment there gives: MariaDB rejects CAST(x AS JSON).
        '$.Periods', JSON_EXTRACT(SchemaSmith_TablePeriodsJson(p_Schema, p_Table), '$'),
        -- Partitioning (#partitioning, K3): an OBJECT rather than an array, nested the same way and for
        -- the same reason -- MariaDB rejects CAST(x AS JSON). 'null' for an unpartitioned table, stripped
        -- by the JSON_REMOVE pass below so every existing package extracts byte-identically.
        '$.Partitioning', JSON_EXTRACT(SchemaSmith_TablePartitioningJson(p_Schema, p_Table), '$')
    );

    -- Remove null values for cleaner output
    SET v_json = JSON_REMOVE(v_json,
        CASE WHEN JSON_EXTRACT(v_json, '$.Description') IS NULL THEN '$.Description' ELSE '$.___dummy___' END,
        CASE WHEN JSON_EXTRACT(v_json, '$.AutoIncrementValue') IS NULL THEN '$.AutoIncrementValue' ELSE '$.___dummy___' END,
        CASE WHEN JSON_EXTRACT(v_json, '$.RowFormat') IS NULL THEN '$.RowFormat' ELSE '$.___dummy___' END,
        CASE WHEN COALESCE(JSON_TYPE(JSON_EXTRACT(v_json, '$.PreventDrop')), 'NULL') = 'NULL' THEN '$.PreventDrop' ELSE '$.___dummy___' END,
        -- Same treatment as PreventDrop: a bool the package only carries when true. Without this the
        -- property serialises as null and deserialisation of the non-nullable bool fails outright.
        CASE WHEN COALESCE(JSON_TYPE(JSON_EXTRACT(v_json, '$.IsSystemVersioned')), 'NULL') = 'NULL' THEN '$.IsSystemVersioned' ELSE '$.___dummy___' END,
        -- The CREATE_OPTIONS four, same treatment: absent means the table declares none, and a MySQL
        -- package must not carry PageCompressed* (nor a MariaDB one Compression) at all.
        CASE WHEN COALESCE(JSON_TYPE(JSON_EXTRACT(v_json, '$.Compression')), 'NULL') = 'NULL' THEN '$.Compression' ELSE '$.___dummy___' END,
        CASE WHEN COALESCE(JSON_TYPE(JSON_EXTRACT(v_json, '$.KeyBlockSize')), 'NULL') = 'NULL' THEN '$.KeyBlockSize' ELSE '$.___dummy___' END,
        CASE WHEN COALESCE(JSON_TYPE(JSON_EXTRACT(v_json, '$.PageCompressed')), 'NULL') = 'NULL' THEN '$.PageCompressed' ELSE '$.___dummy___' END,
        CASE WHEN COALESCE(JSON_TYPE(JSON_EXTRACT(v_json, '$.PageCompressionLevel')), 'NULL') = 'NULL' THEN '$.PageCompressionLevel' ELSE '$.___dummy___' END,
        -- The encryption three, same treatment: absent means the table declares none, and a MariaDB
        -- package must not carry Encryption (nor a MySQL one Encrypted/EncryptionKeyId) at all.
        CASE WHEN COALESCE(JSON_TYPE(JSON_EXTRACT(v_json, '$.Encryption')), 'NULL') = 'NULL' THEN '$.Encryption' ELSE '$.___dummy___' END,
        CASE WHEN COALESCE(JSON_TYPE(JSON_EXTRACT(v_json, '$.Encrypted')), 'NULL') = 'NULL' THEN '$.Encrypted' ELSE '$.___dummy___' END,
        CASE WHEN COALESCE(JSON_TYPE(JSON_EXTRACT(v_json, '$.EncryptionKeyId')), 'NULL') = 'NULL' THEN '$.EncryptionKeyId' ELSE '$.___dummy___' END,
        -- Tablespace (F2b): absent means the table lives in its own implicit per-table tablespace, and a
        -- package must not carry the key at all -- the no-churn contract every property in this block shares.
        CASE WHEN COALESCE(JSON_TYPE(JSON_EXTRACT(v_json, '$.Tablespace')), 'NULL') = 'NULL' THEN '$.Tablespace' ELSE '$.___dummy___' END,
        -- DataDirectory (F2c): absent means no declared placement, same no-churn contract as Tablespace.
        CASE WHEN COALESCE(JSON_TYPE(JSON_EXTRACT(v_json, '$.DataDirectory')), 'NULL') = 'NULL' THEN '$.DataDirectory' ELSE '$.___dummy___' END,
        -- Empty array, not null: the function returns '[]' for a table with no periods, and an
        -- ordinary table's package must not carry the key at all -- nor must any MySQL package,
        -- whose schema does not declare this property.
        CASE WHEN JSON_LENGTH(JSON_EXTRACT(v_json, '$.Periods')) = 0 THEN '$.Periods' ELSE '$.___dummy___' END,
        -- JSON null, not SQL NULL: the helper returns the literal 'null' for an unpartitioned table, which
        -- JSON_EXTRACT yields as a JSON null value -- so JSON_TYPE, not IS NULL, is what detects it.
        CASE WHEN COALESCE(JSON_TYPE(JSON_EXTRACT(v_json, '$.Partitioning')), 'NULL') = 'NULL' THEN '$.Partitioning' ELSE '$.___dummy___' END
    );
    END reading;

    IF v_held = 1 THEN
        SIGNAL SQLSTATE 'HY000' SET MYSQL_ERRNO = 1205, MESSAGE_TEXT = 'Lock wait timeout exceeded: the table is held by another session''s DDL and could not be read in full';
    END IF;
    SELECT v_json AS TableJson;
END //

DELIMITER ;

-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

DELIMITER //

DROP PROCEDURE IF EXISTS SchemaSmith_SnapshotIndexVisibility//

CREATE PROCEDURE SchemaSmith_SnapshotIndexVisibility(
    IN p_Schema VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci
)
SQL SECURITY DEFINER
BEGIN
    -- Name keys: the catalog may spell the schema and table differently from the caller (lower_case_table_names).
    DECLARE v_DbCi VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci DEFAULT p_Schema;
    DECLARE v_DbKey VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT SchemaSmith_IdentifierKey(p_Schema);
    CALL SchemaSmith_RequireOwnDatabase(p_Schema);
    -- MariaDb variant override of the shared MySQL procedure. MariaDB has no IS_VISIBLE column on
    -- INFORMATION_SCHEMA.STATISTICS; it exposes the inverted IGNORED column ('NO' = visible,
    -- 'YES' = ignored/invisible). This override mirrors SchemaSmith_IndexIsVisible's divergence, so the
    -- large caller procs stay shared across the variant. See the MySQL base for the full rationale.
    --
    -- IGNORED is a MariaDB 10.6 feature; the column is absent on the 10.2 floor, where a static read fails
    -- at runtime binding. Below 10.6 no index can be invisible, so the callers gate the visibility
    -- comparison behind SchemaSmith_SupportsInvisibleIndex() and never consult this snapshot; the early skip
    -- leaves the IGNORED statement unreached -> unbound on 10.2 (column resolution is deferred to execution).
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ExistingIndexVisibility;
    CREATE TEMPORARY TABLE _SchemaSmith_ExistingIndexVisibility (
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        IndexName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        IsVisible TINYINT NOT NULL DEFAULT 1,
        PRIMARY KEY (TableName, IndexName)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    IF SchemaSmith_ServerVersionNum() >= 1006 THEN
        INSERT INTO _SchemaSmith_ExistingIndexVisibility (TableName, IndexName, IsVisible)
        SELECT CONVERT(s.TABLE_NAME USING utf8mb4),
               CONVERT(s.INDEX_NAME USING utf8mb4),
               CASE WHEN MAX(s.IGNORED) = 'NO' THEN 1 ELSE 0 END
        FROM INFORMATION_SCHEMA.STATISTICS s
        WHERE s.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR s.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(s.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(s.TABLE_SCHEMA) = v_DbKey AND (@@lower_case_table_names = 2 OR s.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3))
        GROUP BY CAST(s.TABLE_NAME AS BINARY), CAST(s.INDEX_NAME AS BINARY), s.TABLE_NAME, s.INDEX_NAME;
    END IF;
END //

DELIMITER ;

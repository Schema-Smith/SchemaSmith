-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

DELIMITER //

DROP PROCEDURE IF EXISTS SchemaSmith_SnapshotIndexExistence//

CREATE PROCEDURE SchemaSmith_SnapshotIndexExistence(
    IN p_Schema VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci
)
SQL SECURITY DEFINER
BEGIN
    -- Case-insensitive schema prefilter, then the exact key compare; TableKey/IndexKey carry the name keys.
    DECLARE v_DbCi VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci DEFAULT p_Schema;
    DECLARE v_DbKey VARCHAR(260) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT SchemaSmith_IdentifierKey(p_Schema);
    CALL SchemaSmith_RequireOwnDatabase(p_Schema);

    -- (Re)build _SchemaSmith_IdxExist -- one row per index in the schema (TableName, IndexName, IndexType)
    -- -- in a SINGLE pass over STATISTICS. IndexOnlyQuench's create/ownership passes checked index
    -- existence per declared index against live INFORMATION_SCHEMA, which re-materialises server-wide
    -- metadata on every access (INFORMATION_SCHEMA is not a stored table on MySQL/MariaDB). Those passes
    -- run at different points in the pipeline (post-drop create, post-create ownership, and the fulltext
    -- equivalents), so this is CALLed to refresh the snapshot at each point where the catalog has just
    -- changed -- every existence read then reflects the state at its own position. IndexType is carried so
    -- the fulltext passes can discriminate. No engine divergence (INDEX_TYPE is standard), so no MariaDb
    -- override is needed.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_IdxExist;
    CREATE TEMPORARY TABLE _SchemaSmith_IdxExist (
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        IndexName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        IndexType VARCHAR(32),
        TableKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        IndexKey VARCHAR(260) COLLATE utf8mb4_bin NOT NULL,
        PRIMARY KEY (TableName, IndexName),
        KEY ix_key (TableKey, IndexKey)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    INSERT INTO _SchemaSmith_IdxExist (TableName, IndexName, IndexType, TableKey, IndexKey)
    SELECT CONVERT(s.TABLE_NAME USING utf8mb4), CONVERT(s.INDEX_NAME USING utf8mb4), CONVERT(MAX(s.INDEX_TYPE) USING utf8mb4),
           SchemaSmith_IdentifierKey(s.TABLE_NAME), SchemaSmith_NameKeyCI(s.INDEX_NAME)
    FROM INFORMATION_SCHEMA.STATISTICS s
    WHERE s.TABLE_SCHEMA = v_DbCi AND (@ss_exempt_held IS NULL OR s.TABLE_SCHEMA <> @ss_skip_scope_db OR FIND_IN_SET(CAST(s.TABLE_NAME AS BINARY), @ss_exempt_held) = 0) AND SchemaSmith_IdentifierKey(s.TABLE_SCHEMA) = v_DbKey /*M! AND (@@lower_case_table_names = 2 OR s.TABLE_SCHEMA = CONVERT(v_DbKey USING utf8mb3)) */
    GROUP BY CAST(s.TABLE_NAME AS BINARY), CAST(s.INDEX_NAME AS BINARY), s.TABLE_NAME, s.INDEX_NAME;
END //

DELIMITER ;

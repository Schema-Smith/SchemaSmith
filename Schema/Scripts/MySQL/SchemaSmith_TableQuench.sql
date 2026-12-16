-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

DELIMITER //

DROP PROCEDURE IF EXISTS SchemaSmith_TableQuench//

CREATE PROCEDURE SchemaSmith_TableQuench(
    IN p_ProductName VARCHAR(100) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_TableDefinitions LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_WhatIf TINYINT,
    IN p_DropUnknownIndexes TINYINT,
    IN p_DropTablesRemovedFromProduct TINYINT
)
SQL SECURITY INVOKER
BEGIN
    -- Combined TableQuench procedure for bootstrapping and manual table updates.
    -- Calls the individual procedures in sequence:
    -- 1. ParseTableJson - creates temp tables from JSON
    -- 2. MissingTableAndColumnQuench - creates new tables and columns
    -- 3. ModifiedTableQuench - modifies existing columns
    -- 4. (Future) MissingIndexesAndConstraintsQuench - creates indexes and constraints

    -- What this call declares, so a table another session's DDL holds that the call cannot act on is read around rather
    -- than waited for (SchemaSmith_FirstRelevantSkip). Cleared on the way out, failed or not, so a later caller on this
    -- session waits for every held table as before.
    DECLARE EXIT HANDLER FOR SQLEXCEPTION
    BEGIN
        CALL SchemaSmith_ClearSkipScope();
        RESIGNAL;
    END;
    CALL SchemaSmith_ClearSkipScope();
    SET @ss_skip_scope_product = p_ProductName, @ss_skip_scope_db = p_DatabaseName;

    -- Step 1: Parse JSON into temp tables
    CALL SchemaSmith_ParseTableJson(p_DatabaseName, p_TableDefinitions);

    -- Step 2: Create missing tables and add missing columns, after the ownership check so a refusal leaves another
    -- product's table as it was
    CALL SchemaSmith_ValidateTableOwnership(p_ProductName, p_DatabaseName);
    -- #508: before any table or column is created, so only what already exists is checked on a scratch copy.
    CALL SchemaSmith_ExpressionMapAdopt(p_DatabaseName, p_WhatIf);
    CALL SchemaSmith_MissingTableAndColumnQuench(p_DatabaseName, p_WhatIf);

    -- Step 3: Modify existing tables (column changes, drops if configured)
    -- The deploy's settings (rebuild policy, destructive policy, OnlineApply and the rest) reach the procedures below in
    -- session variables: MySQL has no default parameter values, so a parameter would break every direct caller. This
    -- wrapper applies what its caller set and overrides none of it. A caller sets every one of them before each call, the
    -- neutral values included, with Schema.DataAccess.MySqlQuenchSession, so nothing a pooled connection carried applies.
    CALL SchemaSmith_ModifiedTableQuench(p_ProductName, p_DatabaseName, p_WhatIf, p_DropTablesRemovedFromProduct, 1, 1, 1, 1, 0, p_DropUnknownIndexes, 1);

    -- Step 4: Create missing indexes and check constraints (no FKs)
    CALL SchemaSmith_MissingIndexesAndConstraintsQuench(p_ProductName, p_DatabaseName, p_WhatIf, 1);

    -- Step 5: Create/modify/drop foreign keys
    CALL SchemaSmith_ForeignKeyQuench(p_ProductName, p_DatabaseName, p_WhatIf, p_DropUnknownIndexes, 1);
    -- #242: last, so anything the passes above created is recorded on this run rather than churning once more.
    CALL SchemaSmith_ExpressionMapRecord(p_DatabaseName, p_WhatIf);

    -- Cleanup temp tables
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_Tables;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_Columns;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_Indexes;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_ForeignKeys;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_CheckConstraints;
    CALL SchemaSmith_ClearSkipScope();

END//

DELIMITER ;

-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

DROP PROCEDURE IF EXISTS `SchemaSmith_StageAddedColumnChecks`;

DELIMITER //

-- MariaDB adds a column with its declared check without reading the rows, so a default that breaks the check goes in unseen.
-- Only a copy of the table reads them. Leaves in _SchemaSmith_AddedColumnChecks each column being added to an existing
-- table whose check has to be read that way; empty on MySQL, which checks the rows itself. Also warns about a JSON NOT NULL
-- column with no default: the server stores '' in the rows, which its own json_valid check would refuse.
CREATE PROCEDURE `SchemaSmith_StageAddedColumnChecks`(IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci)
SQL SECURITY INVOKER
BEGIN
    DECLARE v_Id INT;
    DECLARE v_Table, v_Column VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_AddedColumnChecks;
    CREATE TEMPORARY TABLE _SchemaSmith_AddedColumnChecks (
        RowId INT AUTO_INCREMENT PRIMARY KEY,
        TableName VARCHAR(128) COLLATE utf8mb4_bin NOT NULL,
        ColumnName VARCHAR(256) COLLATE utf8mb4_bin NOT NULL,
        CheckText TEXT NOT NULL,
        StartsNull TINYINT NOT NULL
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
    IF VERSION() LIKE '%MariaDB%' THEN
        INSERT INTO _SchemaSmith_AddedColumnChecks (TableName, ColumnName, CheckText, StartsNull)
        SELECT c.TableName, c.ColumnName, c.CompareCheckExpression,
               IF(c.IsNullable = 1 AND c.IsAutoIncrement = 0 AND (c.DefaultValue IS NULL OR UPPER(TRIM(c.DefaultValue)) IN ('', 'NULL'))
                  AND UPPER(TRIM(c.DataType)) NOT LIKE 'TIMESTAMP%', 1, 0)
          FROM _SchemaSmith_Columns c
          INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
         WHERE t.NewTable = 0
           AND c.NewColumn = 1
           AND (c.GeneratedExpression IS NULL OR TRIM(c.GeneratedExpression) = '')
           AND TRIM(COALESCE(c.CheckExpression, '')) <> ''
           AND c.CompareCheckExpression IS NOT NULL;

        -- A column that starts NULL in every row passes most checks. Ask the server, with that one value: a check that also
        -- reads another column does not run here, and stays on the list.
        SET v_Id = (SELECT MIN(RowId) FROM _SchemaSmith_AddedColumnChecks WHERE StartsNull = 1);
        WHILE v_Id IS NOT NULL DO
            SET @ss_null_passes = 0;
            SELECT CONCAT('SELECT COALESCE((', CheckText, '), 1) <> 0 INTO @ss_null_passes FROM (SELECT NULL AS `',
                          SchemaSmith_EscapeBackticks(SchemaSmith_StripBacktickWrapping(ColumnName)), '`) one_value')
              INTO @exec_sql FROM _SchemaSmith_AddedColumnChecks WHERE RowId = v_Id;
            null_value: BEGIN
                DECLARE EXIT HANDLER FOR SQLEXCEPTION SET @ss_null_passes = 0;
                PREPARE stmt FROM @exec_sql;
                EXECUTE stmt;
                DEALLOCATE PREPARE stmt;
            END null_value;
            IF @ss_null_passes = 1 THEN
                DELETE FROM _SchemaSmith_AddedColumnChecks WHERE RowId = v_Id;
            END IF;
            SET v_Id = (SELECT MIN(RowId) FROM _SchemaSmith_AddedColumnChecks WHERE StartsNull = 1 AND RowId > v_Id);
        END WHILE;

        SET v_Id = 0;
        json_columns: LOOP
            SET v_Id = (SELECT MIN(c.RowId)
                          FROM _SchemaSmith_Columns c
                          INNER JOIN _SchemaSmith_Tables t ON t.TableName = c.TableName
                         WHERE c.RowId > v_Id
                           AND t.NewTable = 0
                           AND c.NewColumn = 1
                           AND UPPER(TRIM(c.DataType)) = 'JSON'
                           AND c.IsNullable = 0
                           AND TRIM(COALESCE(c.DefaultValue, '')) = ''
                           AND TRIM(COALESCE(c.GeneratedExpression, '')) = '');
            IF v_Id IS NULL THEN LEAVE json_columns; END IF;
            SELECT TableName, SchemaSmith_StripBacktickWrapping(ColumnName) INTO v_Table, v_Column FROM _SchemaSmith_Columns WHERE RowId = v_Id;
            SET @exec_sql = CONCAT('SELECT EXISTS (SELECT 1 FROM `', SchemaSmith_EscapeBackticks(p_DatabaseName), '`.', v_Table, ') INTO @ss_has_rows');
            PREPARE stmt FROM @exec_sql;
            EXECUTE stmt;
            DEALLOCATE PREPARE stmt;
            IF @ss_has_rows = 1 THEN
                INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
                VALUES (CONNECTION_ID(), CONCAT('  WARNING: ', SchemaSmith_StripBacktickWrapping(v_Table), '.', v_Column, ' is a new JSON column that is NOT NULL and has no default. ',
                                                'The server stores an empty string in the rows already there, which is not valid JSON. A Default in the package, such as ''{}'', avoids it'));
            END IF;
        END LOOP;
    END IF;
END //

DELIMITER ;

-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

DROP PROCEDURE IF EXISTS `SchemaSmith_ObjectNames`;

DELIMITER //

-- The tables, views, triggers (with their table), events, routines and (MariaDB) sequences and packages in this database, by kind and name only, read with the
-- definer's rights. The catalog lists an account only what it holds a privilege on, so an extraction compares this list
-- with its own and names what it was not shown, rather than leaving it out without a word. It answers only for the
-- database it is installed in (DATABASE() inside a routine) and returns no definition.
CREATE PROCEDURE `SchemaSmith_ObjectNames`()
READS SQL DATA
SQL SECURITY DEFINER
BEGIN
    SELECT 'TABLE' AS Kind, CONVERT(TABLE_NAME USING utf8mb4) AS Name, CAST(NULL AS CHAR(64)) AS TableName
      FROM INFORMATION_SCHEMA.TABLES
     WHERE TABLE_SCHEMA = DATABASE() AND TABLE_TYPE IN ('BASE TABLE', 'SYSTEM VERSIONED') AND TABLE_NAME NOT LIKE 'SchemaSmith\_%'
    UNION ALL
    SELECT 'VIEW', CONVERT(TABLE_NAME USING utf8mb4), NULL
      FROM INFORMATION_SCHEMA.TABLES
     WHERE TABLE_SCHEMA = DATABASE() AND TABLE_TYPE = 'VIEW' AND TABLE_NAME NOT LIKE 'SchemaSmith\_%'
    UNION ALL
    SELECT 'TRIGGER', CONVERT(TRIGGER_NAME USING utf8mb4), CONVERT(EVENT_OBJECT_TABLE USING utf8mb4)
      FROM INFORMATION_SCHEMA.TRIGGERS
     WHERE TRIGGER_SCHEMA = DATABASE() AND TRIGGER_NAME NOT LIKE 'SchemaSmith\_%'
    UNION ALL
    SELECT 'EVENT', CONVERT(EVENT_NAME USING utf8mb4), NULL
      FROM INFORMATION_SCHEMA.EVENTS
     WHERE EVENT_SCHEMA = DATABASE() AND EVENT_NAME NOT LIKE 'SchemaSmith\_%'
    UNION ALL
    SELECT CONVERT(ROUTINE_TYPE USING utf8mb4), CONVERT(ROUTINE_NAME USING utf8mb4), NULL
      FROM INFORMATION_SCHEMA.ROUTINES
     WHERE ROUTINE_SCHEMA = DATABASE() AND ROUTINE_TYPE IN ('PROCEDURE', 'FUNCTION', 'PACKAGE') AND ROUTINE_NAME NOT LIKE 'SchemaSmith\_%'
    UNION ALL
    SELECT 'SEQUENCE', CONVERT(TABLE_NAME USING utf8mb4), NULL
      FROM INFORMATION_SCHEMA.TABLES
     WHERE TABLE_SCHEMA = DATABASE() AND TABLE_TYPE = 'SEQUENCE' AND TABLE_NAME NOT LIKE 'SchemaSmith\_%';
END //

DELIMITER ;

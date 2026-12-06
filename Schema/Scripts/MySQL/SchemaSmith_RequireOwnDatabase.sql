-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

DROP PROCEDURE IF EXISTS `SchemaSmith_RequireOwnDatabase`;

DELIMITER //

-- The routines that read the catalog with the installer's rights answer only for the database they are installed in: any
-- account holding EXECUTE could otherwise read, through them, what it may not read itself in other databases. Each calls
-- this first with the name it was given. In a database kindled as a drift helper database every routine runs with the
-- caller's rights instead, so the kindle switches the check off there ({{OwnDatabaseOnly}} is 0) and the routines take
-- the target's name. DATABASE() inside a routine is the routine's own database. An empty name means this one.
CREATE PROCEDURE `SchemaSmith_RequireOwnDatabase`(IN p_DatabaseName VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci)
CONTAINS SQL
SQL SECURITY INVOKER
BEGIN
    IF {{OwnDatabaseOnly}} = 1 AND COALESCE(p_DatabaseName, '') <> ''
       AND CAST(SchemaSmith_IdentifierKey(p_DatabaseName) AS BINARY) <> CAST(SchemaSmith_IdentifierKey(DATABASE()) AS BINARY) THEN
        SET @ss_msg = LEFT(CONCAT('SchemaSmith helpers in ', DATABASE(), ' read only that database, not ', p_DatabaseName), 128);
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
    END IF;
END //

DELIMITER ;

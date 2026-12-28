-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

DROP FUNCTION IF EXISTS `SchemaSmith_SetAsideRunIsLive`;

DELIMITER //

-- 1 when the session a set-aside foreign key's record names is another deploy that is still running. A deploy that takes a
-- key off holds the lock named after its session from before it records the key until its foreign-key pass ends, and puts
-- the key back itself; the server frees the lock of a session that is gone. A record without a session is a stopped run's.
CREATE FUNCTION `SchemaSmith_SetAsideRunIsLive`(p_SessionId BIGINT)
RETURNS TINYINT
NOT DETERMINISTIC
NO SQL
SQL SECURITY INVOKER
BEGIN
    RETURN p_SessionId IS NOT NULL AND p_SessionId <> CONNECTION_ID()
       AND COALESCE(IS_USED_LOCK(CONCAT('ss_rbrun_', p_SessionId)), 0) = p_SessionId;
END//

DELIMITER ;

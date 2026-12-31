-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

DROP PROCEDURE IF EXISTS `SchemaSmith_EventQuench`;

DELIMITER //

CREATE PROCEDURE `SchemaSmith_EventQuench`(
    IN p_ProductName VARCHAR(100) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_DatabaseName VARCHAR(200) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_EventDefinitions LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
    IN p_WhatIf TINYINT,
    IN p_DropEventsRemovedFromProduct TINYINT,
    IN p_TemplateName VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci
)
SQL SECURITY INVOKER
BEGIN
    -- Converges declared scheduled events, and RETURNS THE STATEMENTS TO RUN rather than running them.
    --
    -- WHY THIS PROCEDURE IS SHAPED UNLIKE EVERY OTHER QUENCH. The others build DDL as a string and run it
    -- with PREPARE/EXECUTE. That is impossible for events below MySQL 9: MySQL 8 cannot prepare event DDL at
    -- all -- both CREATE EVENT and DROP EVENT fail with 1295, "This command is not supported in the prepared
    -- statement protocol yet" (probed on 8.4; 9.7 prepares them). MariaDB CAN prepare them, so the limit is
    -- MySQL 8 and older, and writing to the lower common denominator is what keeps ONE implementation for
    -- every supported version of both engines instead of two.
    --
    -- The decision-making therefore stays here in SQL and the caller is a dumb executor: this returns an
    -- ORDERED list of statements and SchemaQuench runs them in sequence. The ownership and audit writes
    -- are IN that list rather than done here, which is what makes failure safe -- if a CREATE fails,
    -- execution stops and the ownership row that would have claimed it is never written.
    --
    -- WHAT CHANGES BY DECLARING AN EVENT. As a scripted object it was re-run every deploy (DROP then
    -- CREATE), never compared, and never removed when it left the package -- so a retired event kept
    -- firing until someone dropped it by hand. Declared, it is compared, converges, and can be dropped by
    -- absence.
    --
    -- SCRIPTED EVENTS ARE UNTOUCHED. A .sql file in Events/ still runs through the Objects slot exactly as
    -- before, and can never be dropped by absence here because it has no ownership row.
    --
    -- No version gate: events predate both floors (MySQL 5.7, MariaDB 10.2) and INFORMATION_SCHEMA.EVENTS
    -- is identical on both.
    DECLARE v_idx INT DEFAULT 0;
    DECLARE v_count INT DEFAULT 0;
    DECLARE v_comment_kept INT;
    -- The name a changed event's new definition is tried under. SchemaTongs passes it over.
    DECLARE v_trial VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci DEFAULT 'SchemaSmith_EventCheck';
    -- An event of that name is the deploy's own only while the ownership table says so; another is the user's and stays.
    DECLARE v_trial_live, v_trial_ours TINYINT DEFAULT 0;

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_Events;
    -- No ENGINE=MEMORY: it cannot hold BLOB/TEXT, and three of these columns are TEXT.
    CREATE TEMPORARY TABLE _SchemaSmith_Events (
        Id INT AUTO_INCREMENT PRIMARY KEY,
        Name VARCHAR(64) NOT NULL,
        Definition LONGTEXT,
        -- A FIXED binary collation, not the target database's. Uncollated, these inherited the database
        -- default, so 'AT ' equalled 'AT' under PAD SPACE and not under NO PAD, and accent- or width-insensitive
        -- collations matched spellings a binary one would not -- the same package deployed differently per database.
        ScheduleType VARCHAR(10) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin,
        `Interval` VARCHAR(64),
        ExecuteAt VARCHAR(64),
        Starts VARCHAR(64),
        Ends VARCHAR(64),
        Status VARCHAR(20) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin,
        StatusKept TINYINT NOT NULL DEFAULT 0,
        Preserve TINYINT,
        Comment TEXT,
        TimeZone VARCHAR(64),
        SqlMode VARCHAR(1024),
        SqlModeCanonical VARCHAR(2048),
        SessionMode VARCHAR(2048),
        ShouldApply TINYINT DEFAULT 1,
        Changed TINYINT DEFAULT 0,
        -- Whether the database has the event, and the CREATE in its parts.
        IsLive TINYINT NOT NULL DEFAULT 0,
        DdlSchedule LONGTEXT,
        DdlStatus VARCHAR(20),
        DdlTail LONGTEXT,
        DdlScript LONGTEXT,
        TrialScript LONGTEXT
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_EventStatements;
    -- Seq is assigned explicitly rather than auto-incremented, because the statements are inserted in
    -- FOUR passes (see below) and the order that matters is per-EVENT, not per-pass.
    CREATE TEMPORARY TABLE _SchemaSmith_EventStatements (
        Seq INT NOT NULL PRIMARY KEY,
        Statement LONGTEXT,
        TrialOf VARCHAR(64)
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

    SET v_count = COALESCE(JSON_LENGTH(p_EventDefinitions), 0);
    WHILE v_idx < v_count DO
        -- UPPER runs in utf8mb4_bin so case mapping is the same on every server: MySQL 8.0's default collation
    -- truncates a letter whose upper case is longer to the input's byte length, so 'AT' + U+023F read as 'AT'.
    INSERT INTO _SchemaSmith_Events (Name, Definition, ScheduleType, `Interval`, ExecuteAt, Starts, Ends,
                                         Status, Preserve, Comment, TimeZone, SqlMode)
        SELECT SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_EventDefinitions, CONCAT('$[', v_idx, '].Name'))),
               SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_EventDefinitions, CONCAT('$[', v_idx, '].Definition'))),
               UPPER(COALESCE(NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_EventDefinitions, CONCAT('$[', v_idx, '].ScheduleType')))) COLLATE utf8mb4_bin, ''), 'EVERY')),
               COALESCE(NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_EventDefinitions, CONCAT('$[', v_idx, '].Interval')))), ''), '1 DAY'),
               SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_EventDefinitions, CONCAT('$[', v_idx, '].ExecuteAt'))),
               SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_EventDefinitions, CONCAT('$[', v_idx, '].Starts'))),
               SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_EventDefinitions, CONCAT('$[', v_idx, '].Ends'))),
               UPPER(NULLIF(TRIM(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_EventDefinitions, CONCAT('$[', v_idx, '].Status')))) COLLATE utf8mb4_bin, '')),
               COALESCE(SchemaSmith_JsonScalarInt(JSON_EXTRACT(p_EventDefinitions, CONCAT('$[', v_idx, '].Preserve'))), 0),
               COALESCE(SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_EventDefinitions, CONCAT('$[', v_idx, '].Description'))),
                        SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_EventDefinitions, CONCAT('$[', v_idx, '].Comment')))),
               SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_EventDefinitions, CONCAT('$[', v_idx, '].TimeZone'))),
               SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_EventDefinitions, CONCAT('$[', v_idx, '].SqlMode')));
        -- An event whose ShouldApplyExpression is false is left out of this deploy, as every other declared type is.
        SET @ss_ev_apply_expr = SchemaSmith_JsonScalarStr(JSON_EXTRACT(p_EventDefinitions, CONCAT('$[', v_idx, '].ShouldApplyExpression')));
        IF @ss_ev_apply_expr IS NOT NULL AND TRIM(@ss_ev_apply_expr) <> '' THEN
            SET @ss_ev_apply = 1;
            SET @ss_ev_apply_sql = CONCAT('SELECT CASE WHEN (', @ss_ev_apply_expr, ') THEN 1 ELSE 0 END INTO @ss_ev_apply');
            PREPARE ss_ev_apply FROM @ss_ev_apply_sql;
            EXECUTE ss_ev_apply;
            DEALLOCATE PREPARE ss_ev_apply;
            UPDATE _SchemaSmith_Events SET ShouldApply = @ss_ev_apply WHERE Id = LAST_INSERT_ID();
        END IF;
        SET v_idx = v_idx + 1;
    END WHILE;

    -- A Status left out keeps the one the event has, so an event switched off on the server stays off. The server itself
    -- switches off a one-time event that has run: that is not a choice to keep, and a new time makes it run again.
    -- Read into a table first: MySQL 8.0 before 8.0.22 refuses an UPDATE that joins the catalog.
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_LiveEvents;
    CREATE TEMPORARY TABLE _SchemaSmith_LiveEvents (
        RowId INT AUTO_INCREMENT PRIMARY KEY,
        EVENT_NAME VARCHAR(64) NOT NULL,
        STATUS VARCHAR(64) NOT NULL,
        EXECUTE_AT DATETIME NULL,
        LAST_EXECUTED DATETIME NULL
    ) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_general_ci;
    INSERT INTO _SchemaSmith_LiveEvents (EVENT_NAME, STATUS, EXECUTE_AT, LAST_EXECUTED)
        SELECT CONVERT(ie.EVENT_NAME USING utf8mb4), CONVERT(ie.STATUS USING utf8mb4), ie.EXECUTE_AT, ie.LAST_EXECUTED
          FROM INFORMATION_SCHEMA.EVENTS ie
         WHERE ie.EVENT_SCHEMA = p_DatabaseName AND SchemaSmith_IdentifierKey(ie.EVENT_SCHEMA) = SchemaSmith_IdentifierKey(p_DatabaseName);
    UPDATE _SchemaSmith_Events e
      JOIN _SchemaSmith_LiveEvents ie
        ON ie.EVENT_NAME = CONVERT(e.Name USING utf8mb4) COLLATE utf8mb4_general_ci
       SET e.Status = CASE WHEN ie.STATUS = 'ENABLED' THEN 'ENABLE' WHEN ie.STATUS = 'DISABLED' THEN 'DISABLE' ELSE 'DISABLE ON SLAVE' END,
           e.StatusKept = CASE WHEN ie.STATUS = 'ENABLED' OR (ie.EXECUTE_AT IS NOT NULL AND ie.LAST_EXECUTED IS NOT NULL) THEN 0 ELSE 1 END
     WHERE e.Status IS NULL
       AND NOT (ie.STATUS = 'DISABLED' AND ie.EXECUTE_AT IS NOT NULL AND ie.LAST_EXECUTED IS NOT NULL
                AND (e.ScheduleType <> 'AT' OR CAST(ie.EXECUTE_AT AS CHAR) <> CONVERT(COALESCE(e.ExecuteAt, '') USING utf8mb4) COLLATE utf8mb4_general_ci));
    UPDATE _SchemaSmith_Events e
      JOIN _SchemaSmith_LiveEvents ie
        ON ie.EVENT_NAME = CONVERT(e.Name USING utf8mb4) COLLATE utf8mb4_general_ci
       SET e.IsLive = 1;
    SELECT COUNT(*) INTO v_trial_live FROM _SchemaSmith_LiveEvents WHERE EVENT_NAME = v_trial COLLATE utf8mb4_general_ci;
    -- A preview's account need not read the ownership table.
    IF p_WhatIf = 0 OR v_trial_live = 1 THEN
        SELECT COUNT(*) INTO v_trial_ours FROM SchemaSmith_ProductOwnership WHERE ObjectType = 'EVENT CHECK';
    END IF;
    -- A deploy stopped during a trial leaves its event, switched off.
    IF p_WhatIf = 0 AND v_trial_live = 1 AND v_trial_ours > 0 THEN
        INSERT INTO _SchemaSmith_EventStatements (Seq, Statement)
            SELECT 1, CONCAT('DROP EVENT IF EXISTS `', SchemaSmith_EscapeBackticks(p_DatabaseName), '`.`', v_trial, '`');
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  Drop event `', v_trial, '` (left by a stopped deploy)');
    END IF;
    IF p_WhatIf = 0 AND v_trial_ours > 0 THEN
        INSERT INTO _SchemaSmith_EventStatements (Seq, Statement) VALUES (2, 'DELETE FROM SchemaSmith_ProductOwnership WHERE ObjectType = ''EVENT CHECK''');
    END IF;
    DROP TEMPORARY TABLE _SchemaSmith_LiveEvents;
    UPDATE _SchemaSmith_Events SET Status = 'ENABLE' WHERE Status IS NULL;
    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(), CONCAT('  WARNING: Kept event ', p_DatabaseName, '.', Name, ' switched off (', Status,
                                       '): the package does not set it. "Status": "', Status, '" declares it, "Status": "ENABLE" switches it on')
          FROM _SchemaSmith_Events WHERE ShouldApply = 1 AND StatusKept = 1 ORDER BY Id;

    -- Refuse what is still outside the vocabulary after trimming and upper-casing, rather than guess. The DDL below
    -- reads "not AT" as EVERY and "not DISABLE..." as ENABLE -- the two directions that make an event RUN -- and
    -- which way an accented or full-width spelling went depended on whether the database collation happened to be
    -- accent- or width-insensitive. The package schema already rejects every one of these, so --Validate reports
    -- the same thing earlier. Compared in utf8mb4_bin (the column's collation), so the answer is identical on every
    -- database.
    IF EXISTS (SELECT 1 FROM _SchemaSmith_Events
                WHERE ScheduleType NOT IN ('EVERY', 'AT')
                   OR Status NOT IN ('ENABLE', 'DISABLE', 'DISABLE ON SLAVE')) THEN
        SELECT CONCAT('`', SchemaSmith_EscapeBackticks(Name), '` ScheduleType=''', ScheduleType, ''' Status=''', Status, '''')
          INTO @ss_bad_event
          FROM _SchemaSmith_Events
         WHERE ScheduleType NOT IN ('EVERY', 'AT')
            OR Status NOT IN ('ENABLE', 'DISABLE', 'DISABLE ON SLAVE')
         ORDER BY Id LIMIT 1;
        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) VALUES (CONNECTION_ID(), CONCAT(
            'Event ', @ss_bad_event, ' is not a recognised value: ScheduleType must be EVERY or AT, and Status ',
            'ENABLE, DISABLE or DISABLE ON SLAVE. Refusing rather than guessing.'));
        SET @ss_msg = LEFT(CONCAT('Unrecognised event value: ', @ss_bad_event,
                                  '. Expected ScheduleType EVERY|AT, Status ENABLE|DISABLE|DISABLE ON SLAVE.'), 128);
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
    END IF;

    -- MySQL 5.7 in strict mode refuses a comment longer than its catalog column instead of cutting it, so it is cut
    -- here to what the engine keeps -- the same length the comparison uses.
    SELECT CHARACTER_MAXIMUM_LENGTH INTO v_comment_kept FROM INFORMATION_SCHEMA.COLUMNS
     WHERE TABLE_SCHEMA = 'information_schema' AND TABLE_NAME = 'EVENTS' AND COLUMN_NAME = 'EVENT_COMMENT';

    -- @ss_ev_session_mode is the mode the caller's session has outside this step, set where that differs from the one the
    -- step runs under. An event that declares no mode takes it.
    UPDATE _SchemaSmith_Events SET SessionMode = @ss_ev_session_mode WHERE SqlMode IS NULL;

    -- A combination mode (TRADITIONAL, ANSI) is stored as the flags it stands for, so the declared mode is compared as
    -- the server spells it: set on this session, read back, and the session's own put back. Compared as written, an
    -- event declared TRADITIONAL never matched and was re-created, its schedule reset, on every deploy. A mode the
    -- server refuses fails here, before any event is touched.
    SET @ss_ev_saved_mode = @@SESSION.sql_mode;
    BEGIN
        DECLARE v_ModeId INT DEFAULT 0;
        DECLARE v_ModeNext INT;
        DECLARE v_ModeText VARCHAR(1024) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
        mode_loop: LOOP
            SET v_ModeNext = NULL;
            SELECT MIN(Id) INTO v_ModeNext FROM _SchemaSmith_Events WHERE SqlMode IS NOT NULL AND Id > v_ModeId;
            IF v_ModeNext IS NULL THEN LEAVE mode_loop; END IF;
            SELECT SqlMode INTO v_ModeText FROM _SchemaSmith_Events WHERE Id = v_ModeNext;
            SET SESSION sql_mode = v_ModeText;
            SET @ss_ev_mode = @@SESSION.sql_mode;
            SET SESSION sql_mode = @ss_ev_saved_mode;
            UPDATE _SchemaSmith_Events SET SqlModeCanonical = @ss_ev_mode WHERE Id = v_ModeNext;
            SET v_ModeId = v_ModeNext;
        END LOOP;
    END;

    -- Build the CREATE once, so the text that is COMPARED and the text that is EMITTED cannot drift apart.
    -- Rebuilding the string separately in two places is how an object ends up churning forever.
    -- The comment is quoted for the mode the CREATE runs under, which may read a backslash as it is.
    UPDATE _SchemaSmith_Events
    SET DdlSchedule = CONCAT(
        '` ON SCHEDULE ',
        CASE WHEN ScheduleType = 'AT'
             THEN CONCAT('AT ''', COALESCE(ExecuteAt, ''), '''')
             ELSE CONCAT('EVERY ', `Interval`,
                         CASE WHEN NULLIF(Starts, '') IS NOT NULL THEN CONCAT(' STARTS ''', Starts, '''') ELSE '' END,
                         CASE WHEN NULLIF(Ends, '') IS NOT NULL THEN CONCAT(' ENDS ''', Ends, '''') ELSE '' END)
             END,
        ' ON COMPLETION ', CASE WHEN Preserve = 1 THEN 'PRESERVE' ELSE 'NOT PRESERVE' END),
        DdlStatus = CASE Status WHEN 'DISABLE' THEN 'DISABLE'
                         -- MySQL 8.4 deprecates the SLAVE spelling (warning 1287) and 8.0 does not accept REPLICA;
                         -- MariaDB accepts SLAVE without complaint back to the 10.2 floor.
                         WHEN 'DISABLE ON SLAVE' THEN IF(VERSION() NOT LIKE '%MariaDB%' AND SchemaSmith_ServerVersionNum() >= 804,
                                                         'DISABLE ON REPLICA', 'DISABLE ON SLAVE')
                         ELSE 'ENABLE' END,
        DdlTail = CONCAT(
        CASE WHEN NULLIF(Comment, '') IS NOT NULL
             THEN CONCAT(' COMMENT ', IF(FIND_IN_SET('NO_BACKSLASH_ESCAPES', COALESCE(SqlModeCanonical, SessionMode, '')) > 0,
                                         CONCAT('''', REPLACE(LEFT(Comment, COALESCE(v_comment_kept, 2048)), '''', ''''''), ''''),
                                         QUOTE(LEFT(Comment, COALESCE(v_comment_kept, 2048)))), '') ELSE '' END,
        ' DO ', COALESCE(Definition, ''));
    UPDATE _SchemaSmith_Events
    SET DdlScript = CONCAT('CREATE EVENT `', SchemaSmith_EscapeBackticks(p_DatabaseName), '`.`', SchemaSmith_EscapeBackticks(Name), DdlSchedule, ' ', DdlStatus, DdlTail),
        TrialScript = CONCAT('CREATE EVENT `', SchemaSmith_EscapeBackticks(p_DatabaseName), '`.`', v_trial, DdlSchedule, ' DISABLE', DdlTail);

    -- The caller fills this from SHOW CREATE EVENT, which a procedure cannot read; an event it does not list is compared
    -- with the catalog's text. Dropped below, so a later call never compares with this call's bodies.
    CREATE TEMPORARY TABLE IF NOT EXISTS _SchemaSmith_LiveEventBodies (Name VARCHAR(64) COLLATE utf8mb4_bin NOT NULL PRIMARY KEY, Definition LONGTEXT NOT NULL)
        ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4;

    -- Decide "changed" ONCE and store it. Calling the comparison inline in four places would re-evaluate
    -- it against a catalog that the earlier statements have already altered.
    UPDATE _SchemaSmith_Events e
    SET Changed = CASE WHEN SchemaSmith_EventMatches(p_DatabaseName, Name, ScheduleType, `Interval`,
                                                     ExecuteAt, Starts, Ends, Status, Preserve,
                                                     Comment, Definition, TimeZone, SqlModeCanonical,
                                                     (SELECT l.Definition FROM _SchemaSmith_LiveEventBodies l WHERE l.Name = e.Name COLLATE utf8mb4_bin)) = 1 THEN 0 ELSE 1 END;
    DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_LiveEventBodies;

    IF v_trial_live = 1 AND v_trial_ours = 0 AND EXISTS (SELECT 1 FROM _SchemaSmith_Events WHERE ShouldApply = 1 AND Changed = 1 AND IsLive = 1) THEN
        SET @ss_msg = CONCAT('No event was changed: `', v_trial, '`, the name a new definition is tried under, is an event no deploy left. Rename it.');
        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = @ss_msg;
    END IF;

    -- One line per event the deploy changes, previewed or not: the DDL runs from the caller, which logs nothing per event.
    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
        SELECT CONNECTION_ID(),
               CONCAT(IF(EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.EVENTS ie
                                  WHERE ie.EVENT_SCHEMA = p_DatabaseName AND SchemaSmith_IdentifierKey(ie.EVENT_SCHEMA) = SchemaSmith_IdentifierKey(p_DatabaseName)
                                    AND CONVERT(ie.EVENT_NAME USING utf8mb4) COLLATE utf8mb4_general_ci = CONVERT(e.Name USING utf8mb4) COLLATE utf8mb4_general_ci),
                         '  Replace changed event `', '  Create event `'), e.Name, '`',
                      -- The body runs with the definer's rights, and the account that creates the event becomes its definer.
                      COALESCE((SELECT CONCAT(': its definer changes from ', CONVERT(ie.DEFINER USING utf8mb4), ' to ', CONVERT(CURRENT_USER() USING utf8mb4))
                                  FROM INFORMATION_SCHEMA.EVENTS ie
                                 WHERE ie.EVENT_SCHEMA = p_DatabaseName AND SchemaSmith_IdentifierKey(ie.EVENT_SCHEMA) = SchemaSmith_IdentifierKey(p_DatabaseName)
                                   AND CONVERT(ie.EVENT_NAME USING utf8mb4) COLLATE utf8mb4_general_ci = CONVERT(e.Name USING utf8mb4) COLLATE utf8mb4_general_ci
                                   AND CAST(CONVERT(ie.DEFINER USING utf8mb4) AS BINARY) <> CAST(CONVERT(CURRENT_USER() USING utf8mb4) AS BINARY)), ''))
          FROM _SchemaSmith_Events e WHERE e.ShouldApply = 1 AND e.Changed = 1 ORDER BY e.Id;

    -- ---- create or replace ------------------------------------------------------------------------
    -- Converging means DROP then CREATE: ALTER EVENT cannot change every attribute and CREATE OR REPLACE
    -- EVENT is MariaDB-only. Safe for an event, which carries no data -- but NOT free, because it resets
    -- the schedule. A nightly job would be pushed past its window on every deploy if this fired when
    -- nothing had actually changed, which is the whole reason SchemaSmith_EventMatches exists.
    IF p_WhatIf = 1 THEN
        INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
            SELECT CONNECTION_ID(), 'event', CONCAT(p_DatabaseName, '.', Name), 'wouldModify'
              FROM _SchemaSmith_Events WHERE ShouldApply = 1 AND Changed = 1;
    ELSE
        -- FOUR SEPARATE INSERTS, not one UNION ALL. MySQL cannot reference the same TEMPORARY table
        -- twice in a single statement -- error 1137, "Can't reopen table" -- so the obvious single
        -- query is not available here.
        --
        -- Seq is Id*100 + phase, which keeps each event's pins, DROP, CREATE, restores, ownership and audit ADJACENT.
        -- Ordering by phase across all events instead would be wrong in a specific and nasty way: if a
        -- CREATE failed partway, every later event would already have been DROPPED and never recreated.
        --
        -- The schedule is read in the event's zone and the body is parsed and run under its mode, so both are
        -- pinned on the session around the CREATE and restored after it (the session is the deploy's own). The pins
        -- come before the DROP: a zone or mode the server refuses fails the deploy with the event still in place.
        INSERT INTO _SchemaSmith_EventStatements (Seq, Statement)
            SELECT Id * 100 + 20, 'SET @ss_saved_time_zone = @@SESSION.time_zone'
              FROM _SchemaSmith_Events WHERE ShouldApply = 1 AND Changed = 1 AND NULLIF(TimeZone, '') IS NOT NULL;
        INSERT INTO _SchemaSmith_EventStatements (Seq, Statement)
            SELECT Id * 100 + 21, CONCAT('SET SESSION time_zone = ', QUOTE(TimeZone), '')
              FROM _SchemaSmith_Events WHERE ShouldApply = 1 AND Changed = 1 AND NULLIF(TimeZone, '') IS NOT NULL;
        INSERT INTO _SchemaSmith_EventStatements (Seq, Statement)
            SELECT Id * 100 + 22, 'SET @ss_saved_sql_mode = @@SESSION.sql_mode'
              FROM _SchemaSmith_Events WHERE ShouldApply = 1 AND Changed = 1 AND COALESCE(SqlMode, SessionMode) IS NOT NULL;
        INSERT INTO _SchemaSmith_EventStatements (Seq, Statement)
            SELECT Id * 100 + 23, CONCAT('SET SESSION sql_mode = ', QUOTE(COALESCE(SqlMode, SessionMode)), '')
              FROM _SchemaSmith_Events WHERE ShouldApply = 1 AND Changed = 1 AND COALESCE(SqlMode, SessionMode) IS NOT NULL;

        -- The server reads the new definition here, before the event it replaces is dropped: refused, the deploy stops
        -- with that one as it was. Created switched off, so it never runs. Its row carries the event's name for the caller.
        INSERT INTO _SchemaSmith_EventStatements (Seq, Statement)
            SELECT Id * 100 + 19, CONCAT('INSERT INTO SchemaSmith_ProductOwnership (ObjectType, ObjectSchema, ObjectName, ProductName, TemplateName) ',
                                         'VALUES (''EVENT CHECK'', DATABASE(), ', QUOTE(v_trial), ', ', QUOTE(p_ProductName), ', ', QUOTE(COALESCE(p_TemplateName, '')), ')')
              FROM _SchemaSmith_Events WHERE ShouldApply = 1 AND Changed = 1 AND IsLive = 1;
        INSERT INTO _SchemaSmith_EventStatements (Seq, Statement, TrialOf)
            SELECT Id * 100 + 25, TrialScript, Name
              FROM _SchemaSmith_Events WHERE ShouldApply = 1 AND Changed = 1 AND IsLive = 1;
        INSERT INTO _SchemaSmith_EventStatements (Seq, Statement)
            SELECT Id * 100 + 26, CONCAT('DROP EVENT IF EXISTS `', SchemaSmith_EscapeBackticks(p_DatabaseName), '`.`', v_trial, '`')
              FROM _SchemaSmith_Events WHERE ShouldApply = 1 AND Changed = 1 AND IsLive = 1;
        INSERT INTO _SchemaSmith_EventStatements (Seq, Statement)
            SELECT Id * 100 + 27, 'DELETE FROM SchemaSmith_ProductOwnership WHERE ObjectType = ''EVENT CHECK'''
              FROM _SchemaSmith_Events WHERE ShouldApply = 1 AND Changed = 1 AND IsLive = 1;

        INSERT INTO _SchemaSmith_EventStatements (Seq, Statement)
            SELECT Id * 100 + 28, CONCAT('DROP EVENT IF EXISTS `', SchemaSmith_EscapeBackticks(p_DatabaseName), '`.`', SchemaSmith_EscapeBackticks(Name), '`')
              FROM _SchemaSmith_Events WHERE ShouldApply = 1 AND Changed = 1;

        INSERT INTO _SchemaSmith_EventStatements (Seq, Statement)
            SELECT Id * 100 + 30, DdlScript
              FROM _SchemaSmith_Events WHERE ShouldApply = 1 AND Changed = 1;

        INSERT INTO _SchemaSmith_EventStatements (Seq, Statement)
            SELECT Id * 100 + 40, 'SET SESSION time_zone = @ss_saved_time_zone'
              FROM _SchemaSmith_Events WHERE ShouldApply = 1 AND Changed = 1 AND NULLIF(TimeZone, '') IS NOT NULL;
        INSERT INTO _SchemaSmith_EventStatements (Seq, Statement)
            SELECT Id * 100 + 41, 'SET SESSION sql_mode = @ss_saved_sql_mode'
              FROM _SchemaSmith_Events WHERE ShouldApply = 1 AND Changed = 1 AND COALESCE(SqlMode, SessionMode) IS NOT NULL;

        -- Ownership AFTER the create, so a failed create never leaves a claim on an event that does not
        -- exist. Recorded for every declared event, not only changed ones, so adopting one that already
        -- matched still records who owns it.
        INSERT INTO _SchemaSmith_EventStatements (Seq, Statement)
            -- Every interpolated value is quote-escaped (doubled '') the same way the Comment field is
            -- above: a database, event, product or template name containing a single quote would
            -- otherwise break -- or inject into -- this generated INSERT.
            SELECT Id * 100 + 50,
                   CONCAT('INSERT INTO SchemaSmith_ProductOwnership (ObjectType, ObjectSchema, ObjectName, ProductName, TemplateName) ',
                          'SELECT ''EVENT'', ', QUOTE(p_DatabaseName), ', ', QUOTE(Name), ', ', QUOTE(p_ProductName), ', ', QUOTE(COALESCE(p_TemplateName, '')), ' ',
                          'FROM DUAL WHERE NOT EXISTS (SELECT 1 FROM SchemaSmith_ProductOwnership po WHERE po.ObjectType = ''EVENT'' ',
                          'AND CONVERT(po.ObjectSchema USING utf8mb4) COLLATE utf8mb4_general_ci = ', QUOTE(p_DatabaseName), ' ',
                          'AND CONVERT(po.ObjectName USING utf8mb4) COLLATE utf8mb4_general_ci = ', QUOTE(Name), ')')
              FROM _SchemaSmith_Events WHERE ShouldApply = 1;

        -- A record in another spelling of this product's name is rewritten while the package still declares the event: the
        -- drop by absence below takes only what is recorded for exactly this product.
        INSERT INTO _SchemaSmith_EventStatements (Seq, Statement)
            SELECT e.Id * 100 + 51,
                   CONCAT('UPDATE SchemaSmith_ProductOwnership SET ProductName = ', QUOTE(p_ProductName), ' WHERE Id = ', po.Id)
              FROM _SchemaSmith_Events e
              JOIN SchemaSmith_ProductOwnership po
                ON CONVERT(po.ObjectName USING utf8mb4) COLLATE utf8mb4_general_ci = CONVERT(e.Name USING utf8mb4) COLLATE utf8mb4_general_ci
             WHERE e.ShouldApply = 1
               AND po.ObjectType = 'EVENT'
               AND CONVERT(po.ObjectSchema USING utf8mb4) COLLATE utf8mb4_general_ci = p_DatabaseName
               AND CONVERT(po.ProductName USING utf8mb4) COLLATE utf8mb4_general_ci = p_ProductName
               AND CAST(CONVERT(po.ProductName USING utf8mb4) AS BINARY) <> CAST(CONVERT(p_ProductName USING utf8mb4) AS BINARY);

        INSERT INTO _SchemaSmith_EventStatements (Seq, Statement)
            SELECT Id * 100 + 60,
                   CONCAT('INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) ',
                          'VALUES (CONNECTION_ID(), ''event'', ', QUOTE(CONCAT(p_DatabaseName, '.', Name)), ', ''created'')')
              FROM _SchemaSmith_Events WHERE ShouldApply = 1 AND Changed = 1;
    END IF;

    -- ---- drop by absence --------------------------------------------------------------------------
    -- Opt-in, and scoped to events SchemaSmith OWNS. An event created by hand -- or by a scripted Events/
    -- .sql file, which is still fully supported -- has no ownership row and is invisible here. Without
    -- that scoping, turning the flag on would delete every event the package happens not to mention.
    -- The caller lists the events the product's other templates declare in this database, and they stay.
    --
    -- Every comparison over a stored string is CONVERT(x USING utf8mb4) COLLATE utf8mb4_general_ci, and it
    -- needs BOTH halves. Two different engines break it two different ways:
    --   * MariaDB 11.4: the temp table takes the DATABASE default (utf8mb4_uca1400_ai_ci) while the kindled
    --     tables are utf8mb4_unicode_ci, so a column-to-column compare fails 1267 -- the COLLATE unifies it.
    --   * MySQL 5.7: the default charset is latin1, so a bare `COLLATE utf8mb4_general_ci` over a latin1
    --     value is error 1253 ("not valid for CHARACTER SET 'latin1'") -- the CONVERT lifts it to utf8mb4
    --     first so the collation is legal. This was the original bug: the COLLATE alone shipped and the
    --     event drop path failed on the 5.7 floor.
    -- COLLATE without CONVERT fixes only 11.4; CONVERT without COLLATE fixes only the parameter case. The
    -- pair is what makes the drop path work on every supported MySQL and MariaDB.
    IF p_DropEventsRemovedFromProduct = 1 THEN
        CREATE TEMPORARY TABLE IF NOT EXISTS _SchemaSmith_EventsDeclaredElsewhere (RowId INT AUTO_INCREMENT PRIMARY KEY, Name VARCHAR(256) NOT NULL)
            ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_EventsToDrop;
        CREATE TEMPORARY TABLE _SchemaSmith_EventsToDrop (Id INT AUTO_INCREMENT PRIMARY KEY, Name VARCHAR(64) NOT NULL) ENGINE=InnoDB ROW_FORMAT=DYNAMIC DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
        INSERT INTO _SchemaSmith_EventsToDrop (Name)
            SELECT po.ObjectName
              FROM SchemaSmith_ProductOwnership po
             WHERE po.ObjectType = 'EVENT'
               AND CONVERT(po.ObjectSchema USING utf8mb4) COLLATE utf8mb4_general_ci = p_DatabaseName
               AND CAST(CONVERT(po.ProductName USING utf8mb4) AS BINARY) = CAST(CONVERT(p_ProductName USING utf8mb4) AS BINARY)
               AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_Events e
                                WHERE CONVERT(e.Name USING utf8mb4) COLLATE utf8mb4_general_ci = CONVERT(po.ObjectName USING utf8mb4) COLLATE utf8mb4_general_ci
                                  AND e.ShouldApply = 1)
               AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_EventsDeclaredElsewhere d
                                WHERE CONVERT(d.Name USING utf8mb4) COLLATE utf8mb4_general_ci = CONVERT(po.ObjectName USING utf8mb4) COLLATE utf8mb4_general_ci);

        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  Kept event ', po.ObjectName, ': it is recorded for product [', po.ProductName, '], not [', p_ProductName,
                                           '], so leaving this package does not drop it. If it is this product''s, drop it by hand.')
              FROM SchemaSmith_ProductOwnership po
             WHERE po.ObjectType = 'EVENT'
               AND CONVERT(po.ObjectSchema USING utf8mb4) COLLATE utf8mb4_general_ci = p_DatabaseName
               AND CONVERT(po.ProductName USING utf8mb4) COLLATE utf8mb4_general_ci = p_ProductName
               AND CAST(CONVERT(po.ProductName USING utf8mb4) AS BINARY) <> CAST(CONVERT(p_ProductName USING utf8mb4) AS BINARY)
               AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_Events e
                                WHERE CONVERT(e.Name USING utf8mb4) COLLATE utf8mb4_general_ci = CONVERT(po.ObjectName USING utf8mb4) COLLATE utf8mb4_general_ci
                                  AND e.ShouldApply = 1)
               AND NOT EXISTS (SELECT 1 FROM _SchemaSmith_EventsDeclaredElsewhere d
                                WHERE CONVERT(d.Name USING utf8mb4) COLLATE utf8mb4_general_ci = CONVERT(po.ObjectName USING utf8mb4) COLLATE utf8mb4_general_ci);

        INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
            SELECT CONNECTION_ID(), CONCAT('  Drop event `', SchemaSmith_EscapeBackticks(Name), '` (removed from product)') FROM _SchemaSmith_EventsToDrop ORDER BY Id;

        IF p_WhatIf = 1 THEN
            INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType)
                SELECT CONNECTION_ID(), 'event', CONCAT(p_DatabaseName, '.', Name), 'wouldDrop'
                  FROM _SchemaSmith_EventsToDrop;
        ELSE
            -- Same 1137 constraint as above: one reference per statement, explicit Seq. Offset well
            -- past the create range so drops always follow creates.
            SET @ss_ev_base = 100000000;
            INSERT INTO _SchemaSmith_EventStatements (Seq, Statement)
                SELECT @ss_ev_base + Id * 10 + 1, CONCAT('DROP EVENT IF EXISTS `', SchemaSmith_EscapeBackticks(p_DatabaseName), '`.`', SchemaSmith_EscapeBackticks(Name), '`')
                  FROM _SchemaSmith_EventsToDrop;

            INSERT INTO _SchemaSmith_EventStatements (Seq, Statement)
                SELECT @ss_ev_base + Id * 10 + 2,
                       CONCAT('DELETE FROM SchemaSmith_ProductOwnership WHERE ObjectType = ''EVENT'' ',
                              'AND CONVERT(ObjectSchema USING utf8mb4) COLLATE utf8mb4_general_ci = ', QUOTE(p_DatabaseName), ' ',
                              'AND CONVERT(ObjectName USING utf8mb4) COLLATE utf8mb4_general_ci = ', QUOTE(Name))
                  FROM _SchemaSmith_EventsToDrop;

            INSERT INTO _SchemaSmith_EventStatements (Seq, Statement)
                SELECT @ss_ev_base + Id * 10 + 3,
                       CONCAT('INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) ',
                              'VALUES (CONNECTION_ID(), ''event'', ', QUOTE(CONCAT(p_DatabaseName, '.', Name)), ', ''dropped'')')
                  FROM _SchemaSmith_EventsToDrop;
        END IF;
        DROP TEMPORARY TABLE IF EXISTS _SchemaSmith_EventsToDrop;
    END IF;

    -- The caller executes these in order. An empty set means nothing to do, the common case.
    SELECT Statement, TrialOf FROM _SchemaSmith_EventStatements ORDER BY Seq;
END //

DELIMITER ;

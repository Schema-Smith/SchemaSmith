-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.
DELIMITER //
DROP FUNCTION IF EXISTS SchemaSmith_CleanCheckClause//
CREATE FUNCTION SchemaSmith_CleanCheckClause(
    p_Text TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci
) RETURNS TEXT CHARSET utf8mb4 COLLATE utf8mb4_unicode_ci
DETERMINISTIC
NO SQL
SQL SECURITY DEFINER
BEGIN
    -- A check expression as it is declared: the catalog writes its string literals with the client character set's
    -- introducer and their quotes backslash-escaped (_utf8mb4\'x\'), and a package extracted from it carries the same.
    -- An introducer is an underscore and a run of letters and digits that opens a quoted literal and is not the tail
    -- of a longer word, so `raw_binary` and 'x_latin1' are left as they are; only the introducer is removed, then the
    -- escaped quotes are unescaped. Each literal is passed over whole, or the closing quote of '_latin1' would read as one
    -- that such a word opens. A loop, not REGEXP_REPLACE, which MySQL 5.7 does not have. The replace runs on the
    -- declared variable here, not over the result at the caller, where 5.7 refuses the mix of the result's collation
    -- with the literals' (1270).
    -- Binary: a full-width quote in a literal's text is not a quote, and unicode_ci reads it as one.
    DECLARE v_Text TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
    DECLARE v_Pos INT;
    DECLARE v_End INT;
    DECLARE v_Start INT;
    DECLARE v_From INT DEFAULT 1;
    DECLARE v_Other INT;
    DECLARE v_Escaped BOOLEAN;
    IF p_Text IS NULL THEN RETURN NULL; END IF;
    SET v_Text = p_Text;
    -- A clause extracted before SchemaSmith_CheckClauseText was string-escaped: every quote follows a backslash.
    SET v_Escaped = LOCATE('''', v_Text) > 0 AND NOT (CONCAT(' ', v_Text) REGEXP '[^\\\\]''');
    SET v_Pos = LOCATE('''', v_Text);
    clean: WHILE v_Pos > 0 DO
        -- A name in backticks, or a string in double quotes, may hold a quote that opens nothing.
        SET v_Start = LOCATE('`', v_Text, v_From);
        SET v_Other = LOCATE('"', v_Text, v_From);
        IF v_Start = 0 OR (v_Other > 0 AND v_Other < v_Start) THEN SET v_Start = v_Other; END IF;
        IF v_Start > 0 AND v_Start < v_Pos THEN
            SET v_From = LOCATE(SUBSTRING(v_Text, v_Start, 1), v_Text, v_Start + 1) + 1;
            IF v_From = 1 THEN LEAVE clean; END IF;
            SET v_Pos = LOCATE('''', v_Text, v_From);
            ITERATE clean;
        END IF;
        SET v_End = IF(v_Escaped, v_Pos - 2, v_Pos - 1);
        SET v_Start = v_End;
        WHILE v_Start >= 1 AND SUBSTRING(v_Text, v_Start, 1) REGEXP '^[A-Za-z0-9]$' DO
            SET v_Start = v_Start - 1;
        END WHILE;
        IF v_Start >= 1 AND v_Start < v_End AND SUBSTRING(v_Text, v_Start, 1) = '_'
           AND (v_Start = 1 OR SUBSTRING(v_Text, v_Start - 1, 1) NOT REGEXP '^[A-Za-z0-9_$`]$') THEN
            SET v_Text = CONCAT(LEFT(v_Text, v_Start - 1), SUBSTRING(v_Text, v_End + 1));
            SET v_Pos = v_Pos - (v_End - v_Start + 1);
        END IF;
        -- To the closing quote. One inside the literal follows an odd number of backslashes, or 3, 7, ... string-escaped.
        SET v_From = v_Pos + 1;
        SET v_Other = v_From;
        REPEAT
            SET v_Pos = LOCATE('''', v_Text, v_From);
            SET v_Start = v_Pos - 1;
            WHILE v_Start >= v_Other AND SUBSTRING(v_Text, v_Start, 1) = '\\' DO
                SET v_Start = v_Start - 1;
            END WHILE;
            SET v_From = v_Pos + 1;
        UNTIL v_Pos = 0 OR IF(v_Escaped, MOD(v_Pos - 1 - v_Start, 4) <> 3, MOD(v_Pos - 1 - v_Start, 2) = 0) END REPEAT;
        IF v_Pos = 0 THEN LEAVE clean; END IF;
        SET v_Pos = LOCATE('''', v_Text, v_From);
    END WHILE;
    -- Only a string-escaped clause is unescaped; a declared 'a\'b' has quotes of its own and is kept as written.
    IF v_Escaped THEN
        RETURN REPLACE(REPLACE(REPLACE(v_Text, '\\\\', CHAR(1 USING utf8mb4)), '\\''', ''''), CHAR(1 USING utf8mb4), '\\');
    END IF;
    RETURN v_Text;
END //
DELIMITER ;

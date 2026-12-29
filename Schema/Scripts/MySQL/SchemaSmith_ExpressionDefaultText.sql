-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.
DELIMITER //
DROP FUNCTION IF EXISTS SchemaSmith_ExpressionDefaultText//
CREATE FUNCTION SchemaSmith_ExpressionDefaultText(
    p_Default TEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci
) RETURNS TEXT CHARSET utf8mb4 COLLATE utf8mb4_unicode_ci
DETERMINISTIC
NO SQL
SQL SECURITY DEFINER
BEGIN
    -- The SQL of a live expression default (#520). MariaDB reports SQL as written. MySQL reports the expression with
    -- every string literal carrying the introducer of the client character set that CREATED the column
    -- (concat(_utf8mb4\'A\',_utf8mb4\'B\')) and every quote backslash-escaped, so its text is neither the declaration
    -- nor valid SQL until both are undone. The introducer is a client artefact, never part of the declaration.
    DECLARE v_Text LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
    DECLARE v_Pos INT;
    DECLARE v_Start INT;
    DECLARE v_Name INT;
    DECLARE v_From INT DEFAULT 1;
    DECLARE v_NonAscii TINYINT DEFAULT 0;
    DECLARE v_Code INT;
    DECLARE v_Hex LONGTEXT CHARACTER SET ascii DEFAULT '';
    DECLARE v_Charset VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
    DECLARE v_Literal LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_bin;
    DECLARE v_Escaped TINYINT;
    IF p_Default IS NULL THEN RETURN NULL; END IF;
    -- MySQL 5.7 and MariaDB show the expression as SQL, so there is nothing here to undo.
    IF VERSION() LIKE '%MariaDB%' OR VERSION() LIKE '5.%' THEN RETURN p_Default; END IF;
    SET v_Text = p_Default;
    -- MySQL 8.0 and later show the expression's bytes one character each, so a character outside ASCII, in a name or a
    -- literal, reads as two or more. The literals are read as bytes first, since each may be in its own character set.
    SET v_NonAscii = LENGTH(p_Default) <> CHAR_LENGTH(p_Default);
    -- Each escaped quote that opens a literal may be preceded by an introducer: an underscore and a run of
    -- letters and digits that is not itself the tail of a longer word. Remove the introducer, keep the quote.
    -- _binary stays: it changes what a comparison means, and is written only where the declaration has it.
    SET v_Pos = LOCATE('\\''', v_Text);
    WHILE v_Pos > 0 DO
        -- A backticked name before the quote may itself hold one: go past the name, it opens no literal.
        SET v_Name = LOCATE('`', v_Text, v_From);
        IF v_Name > 0 AND v_Name < v_Pos THEN
            SET v_From = LOCATE('`', v_Text, v_Name + 1) + 1;
            IF v_From = 1 THEN SET v_From = CHAR_LENGTH(v_Text) + 1; END IF;
        ELSE
            SET v_Charset = '';
            SET v_Start = v_Pos - 1;
            WHILE v_Start >= 1 AND SUBSTRING(v_Text, v_Start, 1) REGEXP '^[A-Za-z0-9]$' DO
                SET v_Start = v_Start - 1;
            END WHILE;
            IF v_Start >= 1 AND v_Start < v_Pos - 1 AND SUBSTRING(v_Text, v_Start, 1) = '_'
               AND (v_Start = 1 OR SUBSTRING(v_Text, v_Start - 1, 1) NOT REGEXP '^[A-Za-z0-9_]$') THEN
                SET v_Charset = SUBSTRING(v_Text, v_Start, v_Pos - v_Start);
                IF v_Charset <> '_binary' THEN
                    SET v_Text = CONCAT(LEFT(v_Text, v_Start - 1), SUBSTRING(v_Text, v_Pos));
                    SET v_Pos = v_Start;
                END IF;
            END IF;
            -- To the end of the literal, whose own text may look like an introducer. A quote inside it was escaped
            -- before the whole text was, so it follows 3, 7, ... backslashes; the closing one follows 1, 5, ...
            SET v_Name = v_Pos;
            SET v_From = v_Pos + 2;
            REPEAT
                SET v_Pos = LOCATE('''', v_Text, v_From);
                SET v_Start = v_Pos - 1;
                WHILE v_Start >= v_From AND SUBSTRING(v_Text, v_Start, 1) = '\\' DO
                    SET v_Start = v_Start - 1;
                END WHILE;
                SET v_From = v_Pos + 1;
            UNTIL v_Pos = 0 OR MOD(v_Pos - 1 - v_Start, 4) <> 3 END REPEAT;
            IF v_Pos = 0 THEN SET v_From = CHAR_LENGTH(v_Text) + 1; END IF;
            -- Bytes of another character set, or binary ones that are not UTF-8, have no quoted form in a UTF-8 package:
            -- write them in hex, the same value. UTF-16, UTF-32 and SWE7 need it even where every byte is ASCII.
            IF v_Pos > 0 AND v_Charset NOT IN ('', '_utf8mb4', '_utf8mb3', '_utf8') THEN
                SET v_Literal = SUBSTRING(v_Text, v_Name + 2, v_From - v_Name - 4);
                IF CHAR_LENGTH(v_Literal) > 0 AND (LENGTH(v_Literal) <> CHAR_LENGTH(v_Literal)
                                        OR v_Charset IN ('_ucs2', '_utf16', '_utf16le', '_utf32', '_swe7')) THEN
                    SET v_Literal = REPLACE(REPLACE(v_Literal, '\\''', ''''), '\\\\', '\\');
                    SET v_Hex = '';
                    SET v_Escaped = 0;
                    SET v_Pos = 1;
                    WHILE v_Pos <= CHAR_LENGTH(v_Literal) DO
                        SET v_Code = CONV(HEX(CONVERT(SUBSTRING(v_Literal, v_Pos, 1) USING utf32)), 16, 10);
                        IF v_Code > 255 THEN RETURN p_Default; END IF;
                        IF v_Code = 92 AND v_Escaped = 0 THEN
                            SET v_Escaped = 1;
                        ELSE
                            -- The four control characters the server names: \0, \n, \r and \Z.
                            IF v_Escaped = 1 THEN
                                SET v_Code = CASE v_Code WHEN 48 THEN 0 WHEN 110 THEN 10 WHEN 114 THEN 13 WHEN 90 THEN 26 ELSE v_Code END;
                                SET v_Escaped = 0;
                            END IF;
                            SET v_Hex = CONCAT(v_Hex, LPAD(HEX(v_Code), 2, '0'));
                        END IF;
                        SET v_Pos = v_Pos + 1;
                    END WHILE;
                    SET v_Literal = NULL;
                    IF v_Charset = '_binary' THEN
                        BEGIN
                            DECLARE CONTINUE HANDLER FOR SQLEXCEPTION SET v_Literal = NULL;
                            SET v_Literal = CONVERT(UNHEX(v_Hex) USING utf8mb4);
                        END;
                        SET v_Name = v_Name - CHAR_LENGTH(v_Charset);
                    END IF;
                    IF v_Literal IS NULL OR HEX(v_Literal) <> v_Hex THEN
                        SET v_Literal = CONCAT(v_Charset, ' 0x', v_Hex);
                        SET v_Text = CONCAT(LEFT(v_Text, v_Name - 1), v_Literal, SUBSTRING(v_Text, v_From));
                        SET v_From = v_Name + CHAR_LENGTH(v_Literal);
                    END IF;
                END IF;
            END IF;
        END IF;
        SET v_Pos = LOCATE('\\''', v_Text, v_From);
    END WHILE;
    SET v_Text = REPLACE(REPLACE(v_Text, '\\''', ''''), '\\\\', '\\');
    -- What is left is UTF-8: put the bytes back together. Where they are not, the server's own text goes back
    -- untouched: it fails a deploy, where a guess would store another value.
    IF v_NonAscii THEN
        SET v_Hex = '';
        SET v_Pos = 1;
        WHILE v_Pos <= CHAR_LENGTH(v_Text) DO
            SET v_Code = CONV(HEX(CONVERT(SUBSTRING(v_Text, v_Pos, 1) USING utf32)), 16, 10);
            IF v_Code > 255 THEN RETURN p_Default; END IF;
            SET v_Hex = CONCAT(v_Hex, LPAD(HEX(v_Code), 2, '0'));
            SET v_Pos = v_Pos + 1;
        END WHILE;
        BEGIN
            DECLARE CONTINUE HANDLER FOR SQLEXCEPTION SET v_Text = NULL;
            SET v_Text = CONVERT(UNHEX(v_Hex) USING utf8mb4);
        END;
        IF v_Text IS NULL OR HEX(v_Text) <> v_Hex THEN RETURN p_Default; END IF;
    END IF;
    RETURN v_Text;
END //
DELIMITER ;

-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- A column that gains a sequence while the table has rows: PostgreSQL starts it at its first number, whatever the rows
-- hold, so the next insert failed on a duplicate key or gave out a number again. It goes on after the furthest of the
-- rows' values and the positions of the column's other sequence (a serial that becomes an identity, or the other way
-- round), which may stand past the rows when some were deleted. Values outside the new sequence's bounds do not count,
-- and a start value past all of them stands. p_Kind names the new one, as in ColumnSequence.
CREATE OR REPLACE FUNCTION "SchemaSmith"."StartSequenceAfterRows"(p_Schema TEXT, p_Table TEXT, p_Column TEXT, p_Kind TEXT) RETURNS VOID
    LANGUAGE plpgsql
AS $$
DECLARE
  v_Table REGCLASS := TO_REGCLASS(QUOTE_IDENT(p_Schema) || '.' || QUOTE_IDENT(p_Table));
  v_New REGCLASS := "SchemaSmith"."ColumnSequence"(p_Schema, p_Table, p_Column, p_Kind);
  v_Other REGCLASS := "SchemaSmith"."ColumnSequence"(p_Schema, p_Table, p_Column, CASE p_Kind WHEN 'i' THEN 'a' ELSE 'i' END);
  v_Up BOOLEAN;
  v_Min BIGINT;
  v_Max BIGINT;
  v_At BIGINT;
  v_Used BOOLEAN;
  v_Furthest BIGINT;
  v_OtherAt BIGINT;
  v_Filtered BOOLEAN := row_security_active(v_Table);
BEGIN
  SELECT q.seqincrement > 0, q.seqmin, q.seqmax INTO v_Up, v_Min, v_Max FROM pg_catalog.pg_sequence q WHERE q.seqrelid = v_New;
  IF NOT FOUND THEN RETURN; END IF;

  -- FORCE ROW LEVEL SECURITY hides rows from the owner too, and their numbers are as taken as the others'. The change
  -- that gave the column its sequence holds the table's exclusive lock, so nobody reads it meanwhile.
  IF v_Filtered THEN EXECUTE FORMAT('ALTER TABLE %s NO FORCE ROW LEVEL SECURITY', v_Table); END IF;
  EXECUTE FORMAT('SELECT %s(%I) FROM %s WHERE %I BETWEEN %s AND %s', CASE WHEN v_Up THEN 'MAX' ELSE 'MIN' END, p_Column, v_Table, p_Column, v_Min, v_Max)
     INTO v_Furthest;
  IF v_Filtered THEN EXECUTE FORMAT('ALTER TABLE %s FORCE ROW LEVEL SECURITY', v_Table); END IF;
  IF v_Other <> v_New THEN
    EXECUTE FORMAT('SELECT last_value FROM %s WHERE is_called AND last_value BETWEEN %s AND %s', v_Other, v_Min, v_Max) INTO v_OtherAt;
    v_Furthest := CASE WHEN v_Up THEN GREATEST(v_Furthest, v_OtherAt) ELSE LEAST(v_Furthest, v_OtherAt) END;
  END IF;

  EXECUTE FORMAT('SELECT last_value, is_called FROM %s', v_New) INTO v_At, v_Used;
  IF (CASE WHEN v_Up THEN v_Furthest > v_At ELSE v_Furthest < v_At END) OR (v_Furthest = v_At AND NOT v_Used) THEN
    RAISE NOTICE '  Starting the sequence of %.%.% after %', p_Schema, p_Table, p_Column, v_Furthest;
    PERFORM SETVAL(v_New, v_Furthest, TRUE);
  END IF;

  -- PostgreSQL 12 refuses every insert, and DROP IDENTITY, on an identity column that owns a second sequence. The old
  -- one stays in the schema, owned by no column; an identity that becomes a serial goes while the new one is set aside.
  IF v_Other <> v_New AND "SchemaSmith"."ServerVersionNum"() < 13 THEN
    IF p_Kind = 'i' THEN
      EXECUTE FORMAT('ALTER SEQUENCE %s OWNED BY NONE', v_Other);
    ELSE
      EXECUTE FORMAT('ALTER SEQUENCE %s OWNED BY NONE', v_New);
      EXECUTE FORMAT('ALTER TABLE %s ALTER COLUMN %I DROP IDENTITY', v_Table, p_Column);
      EXECUTE FORMAT('ALTER SEQUENCE %s OWNED BY %s.%I', v_New, v_Table, p_Column);
    END IF;
  END IF;
END;
$$;

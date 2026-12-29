-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- The explicit cast that carries a live column's values to its declared type, for the ALTER's USING and a rebuild's copy,
-- or NULL to leave the statement to the engine: either it converts the column on its own, or the explicit cast can change a
-- value without an error, and the engine's refusal is what protects the rows. Probed on 17.
CREATE OR REPLACE FUNCTION "SchemaSmith"."ColumnTypeCast"(p_Schema TEXT, p_Table TEXT, p_Column TEXT, p_Type TEXT)
  RETURNS TEXT
  LANGUAGE plpgsql STABLE
AS $$
DECLARE
  v_from OID; v_to OID; v_base OID; v_typmod INT; v_exact BOOLEAN; v_fromElement OID; v_toElement OID;
BEGIN
  -- An explicit cast applies a modifier by rounding or cutting: '1.239' becomes 1.24 as numeric(10,2).
  IF p_Type ~ '\([^"]*\)\s*(\[[^]]*\]\s*)*$' THEN RETURN NULL; END IF;

  -- A generated column takes no USING.
  SELECT a.atttypid INTO v_from
    FROM pg_catalog.pg_attribute a
   WHERE a.attrelid = TO_REGCLASS(QUOTE_IDENT(p_Schema) || '.' || QUOTE_IDENT(p_Table))
     AND a.attname = p_Column AND NOT a.attisdropped AND a.attgenerated = '';
  -- Below 16 to_regtype raises on a spelling it cannot parse; the ALTER itself reports that better.
  BEGIN
    v_to := TO_REGTYPE(p_Type);
  EXCEPTION WHEN OTHERS THEN
    RETURN NULL;
  END;
  IF v_from IS NULL OR v_to IS NULL THEN RETURN NULL; END IF;

  LOOP
    -- A domain is cast as the type under it; its own checks then raise on a value they refuse.
    LOOP
      SELECT typbasetype INTO v_base FROM pg_catalog.pg_type WHERE oid = v_from AND typtype = 'd';
      EXIT WHEN NOT FOUND;
      v_from := v_base;
    END LOOP;
    LOOP
      SELECT typbasetype, typtypmod INTO v_base, v_typmod FROM pg_catalog.pg_type WHERE oid = v_to AND typtype = 'd';
      EXIT WHEN NOT FOUND;
      IF v_typmod <> -1 THEN RETURN NULL; END IF;
      v_to := v_base;
    END LOOP;
    IF v_from = v_to THEN RETURN NULL; END IF;

    -- A declared cast is the engine's to make when it is automatic. Of the explicit ones only the engine's own boolean to
    -- integer keeps every value: integer to boolean makes 2 true, and a cast a user created can do anything.
    SELECT castcontext = 'e' AND oid < 16384 AND castsource = 'boolean'::REGTYPE AND casttarget = 'integer'::REGTYPE
      INTO v_exact
      FROM pg_catalog.pg_cast WHERE castsource = v_from AND casttarget = v_to;
    IF FOUND THEN EXIT; END IF;

    -- With none of its own, an array converts element by element, by the elements' cast.
    SELECT f.oid, t.oid INTO v_fromElement, v_toElement
      FROM pg_catalog.pg_type f, pg_catalog.pg_type t
     WHERE f.typarray = v_from AND t.typarray = v_to;
    IF FOUND THEN
      v_from := v_fromElement;
      v_to := v_toElement;
      CONTINUE;
    END IF;

    -- Text is read by the new type's input function. These read a value whole or raise; left out are the ones that cut or
    -- round it: float and money digits, a date's time, a timestamp's zone, jsonb's duplicate keys, a bit string's length.
    v_exact := v_from IN ('text'::REGTYPE, 'character varying'::REGTYPE, 'character'::REGTYPE)
               AND (v_to IN ('smallint'::REGTYPE, 'integer'::REGTYPE, 'bigint'::REGTYPE, 'numeric'::REGTYPE,
                             'boolean'::REGTYPE, 'uuid'::REGTYPE, 'json'::REGTYPE, 'inet'::REGTYPE, 'macaddr'::REGTYPE)
                    OR EXISTS (SELECT 1 FROM pg_catalog.pg_type WHERE oid = v_to AND typtype = 'e'));
    EXIT;
  END LOOP;

  RETURN CASE WHEN v_exact THEN QUOTE_IDENT(p_Column) || '::' || p_Type END;
END;
$$;

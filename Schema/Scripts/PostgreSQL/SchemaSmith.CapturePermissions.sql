-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- A new object starts with what ALTER DEFAULT PRIVILEGES gives the role that creates it, here the role deploying. Renders
-- the statements that take from the replacement what the old object did not have, and that give back what it had by the
-- engine's default and those settings leave out. NULL when there is no difference.
CREATE OR REPLACE FUNCTION "SchemaSmith"."DefaultPrivilegeChanges"(p_Type "char", p_Acl ACLITEM[], p_Owner OID, p_Namespace OID, p_Target TEXT) RETURNS TEXT
    LANGUAGE sql STABLE
AS $$
  WITH me AS (SELECT r.oid FROM pg_catalog.pg_roles r WHERE r.rolname = current_user),
  given AS (
    SELECT a.grantee, a.privilege_type, BOOL_OR(a.is_grantable) AS is_grantable
      FROM me CROSS JOIN LATERAL (
        SELECT * FROM aclexplode(COALESCE((SELECT d.defaclacl FROM pg_catalog.pg_default_acl d WHERE d.defaclrole = me.oid AND d.defaclnamespace = 0 AND d.defaclobjtype = p_Type),
                                          acldefault(p_Type, me.oid)))
        UNION ALL
        SELECT x.* FROM pg_catalog.pg_default_acl d CROSS JOIN LATERAL aclexplode(d.defaclacl) x
         WHERE d.defaclrole = me.oid AND d.defaclnamespace = p_Namespace AND d.defaclobjtype = p_Type) a
     WHERE a.grantee NOT IN (me.oid, p_Owner)
     GROUP BY a.grantee, a.privilege_type),
  had AS (
    SELECT a.grantee, a.privilege_type, BOOL_OR(a.is_grantable) AS is_grantable
      FROM aclexplode(COALESCE(p_Acl, acldefault(p_Type, p_Owner))) a
     GROUP BY a.grantee, a.privilege_type),
  changes AS (
    SELECT 'REVOKE ' || CASE WHEN h.grantee IS NULL THEN '' ELSE 'GRANT OPTION FOR ' END || g.privilege_type || ' ON ' || p_Target || ' FROM ' ||
           CASE WHEN g.grantee = 0 THEN 'PUBLIC' ELSE quote_ident(pg_get_userbyid(g.grantee)) END || ' CASCADE;' AS statement, g.grantee, g.privilege_type
      FROM given g LEFT JOIN had h ON h.grantee = g.grantee AND h.privilege_type = g.privilege_type
     WHERE h.grantee IS NULL OR (g.is_grantable AND NOT h.is_grantable)
    UNION ALL
    SELECT 'GRANT ' || h.privilege_type || ' ON ' || p_Target || ' TO PUBLIC;', h.grantee, h.privilege_type
      FROM had h
     WHERE p_Acl IS NULL AND h.grantee = 0 AND NOT EXISTS (SELECT 1 FROM given g WHERE g.grantee = 0 AND g.privilege_type = h.privilege_type))
  SELECT STRING_AGG(c.statement, CHR(10) ORDER BY c.grantee, c.privilege_type) || CHR(10) FROM changes c;
$$;

-- The same for an object a script of the package creates, by name. The deploy leaves it out where that script grants
-- something itself, because the script's word counts there.
CREATE OR REPLACE FUNCTION "SchemaSmith"."ModuleDefaultPrivilegeChanges"(p_Schema TEXT, p_Name TEXT) RETURNS TEXT
    LANGUAGE sql STABLE
AS $$
  SELECT STRING_AGG(x.script, '' ORDER BY x.oid)
    FROM (SELECT c.oid, "SchemaSmith"."DefaultPrivilegeChanges"('r', c.relacl, c.relowner, c.relnamespace, 'TABLE ' || quote_ident(p_Schema) || '.' || quote_ident(p_Name)) AS script
            FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
           WHERE n.nspname = p_Schema AND c.relname = p_Name AND c.relkind = 'v'
          UNION ALL
          SELECT p.oid, "SchemaSmith"."DefaultPrivilegeChanges"('f', p.proacl, p.proowner, p.pronamespace,
                   CASE WHEN p.prokind = 'p' THEN 'PROCEDURE ' ELSE 'FUNCTION ' END || quote_ident(p_Schema) || '.' || quote_ident(p_Name) || '(' || pg_get_function_identity_arguments(p.oid) || ')')
            FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace
           WHERE n.nspname = p_Schema AND p.proname = p_Name) x;
$$;

-- Renders what a DROP, or a rename-and-replace, takes off a relation or a routine that the package does not carry,
-- as the statements that put it back: the ACL on the object and on each column, the owner, and the comments on the
-- object and its columns. The quench calls this before it drops or swaps an object and ReapplyPermissions with the
-- result once the replacement exists. NULL when there is nothing.
--
-- p_Kind is the word the DDL uses: TABLE, VIEW, MATERIALIZED VIEW, FUNCTION or PROCEDURE. A routine is captured for
-- every overload of the name, each by its identity signature. A non-null ACL is explicit, so it replays as a REVOKE
-- from PUBLIC followed by each entry; a null ACL is the engine's default. For a table and a materialized view, which no
-- script of the package creates, what default privileges give the replacement is taken off too, and a table's own
-- sequences are captured with it. The owner is replayed only when it is not the role deploying, which is the role the
-- replacement is created as. A column the replacement does not have gets nothing.
CREATE OR REPLACE FUNCTION "SchemaSmith"."CapturePermissions"(p_Schema TEXT, p_Name TEXT, p_Kind TEXT) RETURNS TEXT
    LANGUAGE plpgsql
AS $$
DECLARE
  v_Script TEXT := '';
  v_Qualified TEXT := quote_ident(p_Schema) || '.' || quote_ident(p_Name);
  v_Target TEXT;
  v_IfColumn TEXT := 'IF EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid = to_regclass(' || quote_literal(v_Qualified) || ') AND attname = %column% AND attnum > 0 AND NOT attisdropped) THEN ';
  v_Comment TEXT;
  obj RECORD;
  acl RECORD;
  seq RECORD;
BEGIN
  IF p_Kind IN ('TABLE', 'VIEW', 'MATERIALIZED VIEW') THEN
    FOR obj IN
      SELECT c.oid, c.relacl, c.relowner, c.relnamespace, pg_get_userbyid(c.relowner) AS owner
        FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
       WHERE n.nspname = p_Schema AND c.relname = p_Name
    LOOP
      IF obj.relacl IS NOT NULL THEN
        v_Script := v_Script || 'REVOKE ALL ON TABLE ' || v_Qualified || ' FROM PUBLIC;' || CHR(10);
        FOR acl IN SELECT * FROM aclexplode(obj.relacl) ORDER BY grantee, privilege_type LOOP
          v_Script := v_Script || 'GRANT ' || acl.privilege_type || ' ON TABLE ' || v_Qualified || ' TO '
                   || CASE WHEN acl.grantee = 0 THEN 'PUBLIC' ELSE quote_ident(pg_get_userbyid(acl.grantee)) END
                   || CASE WHEN acl.is_grantable THEN ' WITH GRANT OPTION' ELSE '' END || ';' || CHR(10);
        END LOOP;
      END IF;
      IF p_Kind IN ('TABLE', 'MATERIALIZED VIEW') THEN
        v_Script := v_Script || COALESCE("SchemaSmith"."DefaultPrivilegeChanges"('r', obj.relacl, obj.relowner, obj.relnamespace, 'TABLE ' || v_Qualified), '');
      END IF;
      FOR seq IN
        SELECT s.relname, s.relacl, s.relowner, s.relnamespace, quote_ident(n.nspname) || '.' || quote_ident(s.relname) AS qualified
          FROM pg_depend d
          JOIN pg_class s ON s.oid = d.objid AND s.relkind = 'S'
          JOIN pg_namespace n ON n.oid = s.relnamespace
         WHERE p_Kind = 'TABLE' AND d.classid = 'pg_class'::regclass AND d.refclassid = 'pg_class'::regclass
           AND d.refobjid = obj.oid AND d.refobjsubid > 0 AND d.deptype IN ('a', 'i')
         ORDER BY s.relname
      LOOP
        v_Target := COALESCE("SchemaSmith"."DefaultPrivilegeChanges"('S', seq.relacl, seq.relowner, seq.relnamespace, 'SEQUENCE ' || seq.qualified), '');
        FOR acl IN SELECT * FROM aclexplode(seq.relacl) a WHERE a.grantee <> seq.relowner ORDER BY grantee, privilege_type LOOP
          v_Target := v_Target || 'GRANT ' || acl.privilege_type || ' ON SEQUENCE ' || seq.qualified || ' TO '
                   || CASE WHEN acl.grantee = 0 THEN 'PUBLIC' ELSE quote_ident(pg_get_userbyid(acl.grantee)) END
                   || CASE WHEN acl.is_grantable THEN ' WITH GRANT OPTION' ELSE '' END || ';' || CHR(10);
        END LOOP;
        IF v_Target <> '' THEN
          v_Script := v_Script || 'IF to_regclass(' || quote_literal(seq.qualified) || ') IS NOT NULL THEN' || CHR(10) || v_Target || 'END IF;' || CHR(10);
        END IF;
      END LOOP;
      FOR acl IN
        SELECT a.attname, (aclexplode(a.attacl)).*
          FROM pg_attribute a
         WHERE a.attrelid = obj.oid AND a.attnum > 0 AND NOT a.attisdropped AND a.attacl IS NOT NULL
         ORDER BY a.attnum, 3, 4
      LOOP
        v_Script := v_Script || replace(v_IfColumn, '%column%', quote_literal(acl.attname))
                 || 'GRANT ' || acl.privilege_type || ' (' || quote_ident(acl.attname) || ') ON TABLE ' || v_Qualified || ' TO '
                 || CASE WHEN acl.grantee = 0 THEN 'PUBLIC' ELSE quote_ident(pg_get_userbyid(acl.grantee)) END
                 || CASE WHEN acl.is_grantable THEN ' WITH GRANT OPTION' ELSE '' END || '; END IF;' || CHR(10);
      END LOOP;
      IF obj.owner <> current_user THEN
        v_Script := v_Script || 'ALTER ' || p_Kind || ' ' || v_Qualified || ' OWNER TO ' || quote_ident(obj.owner) || ';' || CHR(10);
      END IF;
      v_Comment := obj_description(obj.oid, 'pg_class');
      IF v_Comment IS NOT NULL THEN
        v_Script := v_Script || 'COMMENT ON ' || p_Kind || ' ' || v_Qualified || ' IS ' || quote_literal(v_Comment) || ';' || CHR(10);
      END IF;
      FOR acl IN
        SELECT a.attname, col_description(obj.oid, a.attnum) AS comment
          FROM pg_attribute a
         WHERE a.attrelid = obj.oid AND a.attnum > 0 AND NOT a.attisdropped AND col_description(obj.oid, a.attnum) IS NOT NULL
         ORDER BY a.attnum
      LOOP
        v_Script := v_Script || replace(v_IfColumn, '%column%', quote_literal(acl.attname))
                 || 'COMMENT ON COLUMN ' || v_Qualified || '.' || quote_ident(acl.attname) || ' IS ' || quote_literal(acl.comment) || '; END IF;' || CHR(10);
      END LOOP;
    END LOOP;
  ELSIF p_Kind IN ('FUNCTION', 'PROCEDURE') THEN
    FOR obj IN
      SELECT p.oid, p.proacl, pg_get_userbyid(p.proowner) AS owner,
             CASE WHEN p.prokind = 'p' THEN 'PROCEDURE' ELSE 'FUNCTION' END AS kind,
             pg_get_function_identity_arguments(p.oid) AS args
        FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
       WHERE n.nspname = p_Schema AND p.proname = p_Name
       ORDER BY p.oid
    LOOP
      v_Target := obj.kind || ' ' || v_Qualified || '(' || obj.args || ')';
      IF obj.proacl IS NOT NULL THEN
        v_Script := v_Script || 'REVOKE ALL ON ' || v_Target || ' FROM PUBLIC;' || CHR(10);
        FOR acl IN SELECT * FROM aclexplode(obj.proacl) ORDER BY grantee, privilege_type LOOP
          v_Script := v_Script || 'GRANT ' || acl.privilege_type || ' ON ' || v_Target || ' TO '
                   || CASE WHEN acl.grantee = 0 THEN 'PUBLIC' ELSE quote_ident(pg_get_userbyid(acl.grantee)) END
                   || CASE WHEN acl.is_grantable THEN ' WITH GRANT OPTION' ELSE '' END || ';' || CHR(10);
        END LOOP;
      END IF;
      IF obj.owner <> current_user THEN
        v_Script := v_Script || 'ALTER ' || v_Target || ' OWNER TO ' || quote_ident(obj.owner) || ';' || CHR(10);
      END IF;
      v_Comment := obj_description(obj.oid, 'pg_proc');
      IF v_Comment IS NOT NULL THEN
        v_Script := v_Script || 'COMMENT ON ' || v_Target || ' IS ' || quote_literal(v_Comment) || ';' || CHR(10);
      END IF;
    END LOOP;
  END IF;
  RETURN NULLIF(v_Script, '');
END $$;

-- Runs before every deploy, on the server. Creates what is missing; changes nothing that exists.
DO $$
BEGIN
    IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'shop_reader') THEN
        CREATE ROLE shop_reader NOLOGIN;
    END IF;
    IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'shop_app') THEN
        CREATE ROLE shop_app LOGIN PASSWORD '{{AppLoginPassword}}';
    END IF;
    IF NOT pg_has_role('shop_app', 'shop_reader', 'MEMBER') THEN
        GRANT shop_reader TO shop_app;
    END IF;
    IF NOT pg_has_role('shop_app', 'pg_monitor', 'MEMBER') THEN
        GRANT pg_monitor TO shop_app;
    END IF;
END
$$;

-- Runs in each database on every deploy, before any object. Grants are idempotent.
DO $$
BEGIN
    EXECUTE format('GRANT CONNECT ON DATABASE %I TO shop_reader', current_database());
END
$$;

GRANT USAGE ON SCHEMA public TO shop_reader;

-- Tables the deploy creates from here on get SELECT for shop_reader as they are created;
-- the second line covers the tables that already exist.
ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT SELECT ON TABLES TO shop_reader;
GRANT SELECT ON ALL TABLES IN SCHEMA public TO shop_reader;

SELECT pg_sleep(30);
INSERT INTO public.migrationlog (note) VALUES ('backfill ran');

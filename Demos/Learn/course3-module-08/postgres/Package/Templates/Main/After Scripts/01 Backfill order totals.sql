-- A stand-in for a long backfill: it runs until the lab opens the gate (a row in backfillgate), ten minutes at most.
DO $$
BEGIN
  FOR waited IN 1..600 LOOP
    EXIT WHEN EXISTS (SELECT 1 FROM public.backfillgate);
    PERFORM pg_sleep(1);
  END LOOP;
END
$$;
INSERT INTO public.migrationlog (note) VALUES ('backfill ran');

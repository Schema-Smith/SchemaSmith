CREATE OR REPLACE FUNCTION public.invoice_total() RETURNS numeric
LANGUAGE sql STABLE AS $$ SELECT SUM(amount) FROM public.invoice $$;

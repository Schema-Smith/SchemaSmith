CREATE OR REPLACE VIEW public.open_invoices AS
SELECT invoiceid, amount FROM public.invoice WHERE status = 'open';

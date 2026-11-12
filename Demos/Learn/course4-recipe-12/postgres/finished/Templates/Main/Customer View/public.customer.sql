CREATE OR REPLACE VIEW public.customer AS
SELECT p.customerid, p.name, p.email, a.street, a.city
FROM public.customerprofile p
LEFT JOIN public.customeraddress a ON a.customerid = p.customerid;

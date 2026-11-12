BEGIN;
INSERT INTO public.customerprofile (customerid, name, email) SELECT customerid, name, email FROM public.customer;
INSERT INTO public.customeraddress (customerid, street, city) SELECT customerid, street, city FROM public.customer;
DROP TABLE public.customer;
CREATE VIEW public.customer AS SELECT p.customerid, p.name, p.email, a.street, a.city FROM public.customerprofile p LEFT JOIN public.customeraddress a ON a.customerid = p.customerid;
COMMIT;

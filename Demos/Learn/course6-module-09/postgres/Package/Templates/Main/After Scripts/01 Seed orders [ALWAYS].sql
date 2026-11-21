INSERT INTO public.orders (order_id, amount, status) SELECT * FROM (VALUES (1, 10.00, 'open'), (2, 20.00, 'open'), (3, 30.00, 'shipped')) v
WHERE NOT EXISTS (SELECT 1 FROM public.orders);

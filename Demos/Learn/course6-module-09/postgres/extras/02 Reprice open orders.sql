UPDATE public.orders SET amount = amount * 1.10 WHERE status = 'open';
INSERT INTO public.pricelog (note) VALUES ('repriced open orders');

CREATE OR REPLACE FUNCTION public.get_customer_orders(p_customer_id int)
RETURNS TABLE (orderid int, orderdate timestamp, status varchar)
LANGUAGE sql STABLE
AS $$
    SELECT s.orderid, s.orderdate, s.status
    FROM public.salesorder s
    WHERE s.customerid = p_customer_id;
$$;

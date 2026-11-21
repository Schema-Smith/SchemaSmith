-- [ALWAYS] at the end of the file name: runs on every deploy, after the objects exist.
-- A new function is executable by PUBLIC; this one is for shop_reader only.
REVOKE EXECUTE ON FUNCTION public.get_customer_orders(int) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION public.get_customer_orders(int) TO shop_reader;

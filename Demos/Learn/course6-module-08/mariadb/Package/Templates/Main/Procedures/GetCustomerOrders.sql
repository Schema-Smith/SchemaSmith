DROP PROCEDURE IF EXISTS GetCustomerOrders;
CREATE PROCEDURE GetCustomerOrders(IN p_customer_id INT)
SELECT OrderId, OrderDate, `Status`
FROM SalesOrder
WHERE CustomerId = p_customer_id;

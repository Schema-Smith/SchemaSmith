CREATE OR ALTER PROCEDURE [dbo].[GetCustomerOrders] @CustomerId INT
AS
SELECT [OrderId], [OrderDate], [Status]
FROM [dbo].[SalesOrder]
WHERE [CustomerId] = @CustomerId;

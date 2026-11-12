CREATE OR ALTER VIEW dbo.Customer AS
SELECT p.CustomerId, p.Name, p.Email, a.Street, a.City
FROM dbo.CustomerProfile p
LEFT JOIN dbo.CustomerAddress a ON a.CustomerId = p.CustomerId;

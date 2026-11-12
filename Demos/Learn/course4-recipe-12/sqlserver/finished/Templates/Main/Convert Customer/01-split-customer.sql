BEGIN TRANSACTION;
INSERT INTO dbo.CustomerProfile (CustomerId, Name, Email) SELECT CustomerId, Name, Email FROM dbo.Customer;
INSERT INTO dbo.CustomerAddress (CustomerId, Street, City) SELECT CustomerId, Street, City FROM dbo.Customer;
DROP TABLE dbo.Customer;
EXEC (N'CREATE VIEW dbo.Customer AS SELECT p.CustomerId, p.Name, p.Email, a.Street, a.City FROM dbo.CustomerProfile p LEFT JOIN dbo.CustomerAddress a ON a.CustomerId = p.CustomerId');
COMMIT;

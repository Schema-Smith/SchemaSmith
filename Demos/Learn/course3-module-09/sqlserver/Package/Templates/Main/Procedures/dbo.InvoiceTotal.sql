CREATE OR ALTER PROCEDURE dbo.InvoiceTotal AS
SELECT SUM(Amount) AS Total FROM dbo.Invoice;

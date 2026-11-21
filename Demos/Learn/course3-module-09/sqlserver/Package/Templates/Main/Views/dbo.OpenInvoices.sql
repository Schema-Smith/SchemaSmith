CREATE OR ALTER VIEW dbo.OpenInvoices AS
SELECT InvoiceId, Amount FROM dbo.Invoice WHERE Status = 'open';

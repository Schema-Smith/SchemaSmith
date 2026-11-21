CREATE OR REPLACE VIEW OpenInvoices AS
SELECT InvoiceId, Amount FROM Invoice WHERE `Status` = 'open';

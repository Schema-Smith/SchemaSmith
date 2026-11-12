CREATE OR REPLACE VIEW Customer AS
SELECT p.CustomerId, p.Name, p.Email, a.Street, a.City
FROM CustomerProfile p
LEFT JOIN CustomerAddress a ON a.CustomerId = p.CustomerId;

INSERT INTO CustomerProfile (CustomerId, Name, Email) SELECT c.CustomerId, c.Name, c.Email FROM Customer c
  WHERE NOT EXISTS (SELECT 1 FROM CustomerProfile p WHERE p.CustomerId = c.CustomerId);
INSERT INTO CustomerAddress (CustomerId, Street, City) SELECT c.CustomerId, c.Street, c.City FROM Customer c
  WHERE NOT EXISTS (SELECT 1 FROM CustomerAddress a WHERE a.CustomerId = c.CustomerId);
DROP TABLE Customer;
CREATE VIEW Customer AS SELECT p.CustomerId, p.Name, p.Email, a.Street, a.City FROM CustomerProfile p LEFT JOIN CustomerAddress a ON a.CustomerId = p.CustomerId;

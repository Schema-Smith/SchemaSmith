INSERT INTO Orders (OrderId, Amount, `Status`)
SELECT * FROM (SELECT 1, 10.00, 'open' UNION ALL SELECT 2, 20.00, 'open' UNION ALL SELECT 3, 30.00, 'shipped') v
WHERE NOT EXISTS (SELECT 1 FROM Orders);

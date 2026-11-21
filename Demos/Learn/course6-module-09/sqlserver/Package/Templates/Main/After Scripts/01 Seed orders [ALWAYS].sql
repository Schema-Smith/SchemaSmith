IF NOT EXISTS (SELECT * FROM dbo.Orders)
    INSERT dbo.Orders (OrderId, Amount, Status) VALUES (1, 10.00, 'open'), (2, 20.00, 'open'), (3, 30.00, 'shipped');

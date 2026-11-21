UPDATE dbo.Orders SET Amount = Amount * 1.10 WHERE Status = 'open';
INSERT dbo.PriceLog (Note) VALUES ('repriced open orders');

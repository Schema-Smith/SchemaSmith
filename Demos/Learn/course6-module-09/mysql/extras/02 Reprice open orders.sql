UPDATE Orders SET Amount = Amount * 1.10 WHERE `Status` = 'open';
INSERT INTO PriceLog (Note) VALUES ('repriced open orders');

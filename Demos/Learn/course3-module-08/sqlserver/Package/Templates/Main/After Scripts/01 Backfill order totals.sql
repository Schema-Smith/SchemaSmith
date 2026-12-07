-- A stand-in for a long backfill: it runs until the lab opens the gate (a row in BackfillGate), ten minutes at most.
DECLARE @waited int = 0;
WHILE @waited < 600 AND NOT EXISTS (SELECT 1 FROM dbo.BackfillGate)
BEGIN
  WAITFOR DELAY '00:00:01';
  SET @waited += 1;
END;
INSERT INTO dbo.MigrationLog (Note) VALUES ('backfill ran');

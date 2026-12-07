-- A stand-in for a long backfill: it runs until the lab opens the gate (a row in BackfillGate), ten minutes at most.
DROP PROCEDURE IF EXISTS `backfill_wait_for_gate`;
DELIMITER //
CREATE PROCEDURE `backfill_wait_for_gate` ()
BEGIN
  DECLARE waited INT DEFAULT 0;
  WHILE waited < 600 AND NOT EXISTS (SELECT 1 FROM BackfillGate) DO
    DO SLEEP(1);
    SET waited = waited + 1;
  END WHILE;
END //
DELIMITER ;
CALL `backfill_wait_for_gate`();
DROP PROCEDURE `backfill_wait_for_gate`;
INSERT INTO MigrationLog (Note) VALUES ('backfill ran');

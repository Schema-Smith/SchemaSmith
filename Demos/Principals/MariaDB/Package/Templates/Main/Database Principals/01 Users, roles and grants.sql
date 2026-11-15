-- Runs in each database on every deploy, before any object. Grants are idempotent.
-- A database-scope grant covers tables that do not exist yet; GRANT takes no expression,
-- so the statement is built from DATABASE().
SET @grant_sql = CONCAT('GRANT SELECT ON `', DATABASE(), '`.* TO ''shop_reader''');
PREPARE grant_stmt FROM @grant_sql;
EXECUTE grant_stmt;
DEALLOCATE PREPARE grant_stmt;

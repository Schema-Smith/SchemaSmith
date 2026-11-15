-- [ALWAYS] at the end of the file name: runs on every deploy, after the objects exist.
SET @grant_sql = CONCAT('GRANT EXECUTE ON PROCEDURE `', DATABASE(), '`.`GetCustomerOrders` TO ''shop_reader''');
PREPARE grant_stmt FROM @grant_sql;
EXECUTE grant_stmt;
DEALLOCATE PREPARE grant_stmt;

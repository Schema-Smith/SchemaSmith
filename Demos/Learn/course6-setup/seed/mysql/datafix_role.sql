-- Course 6 setup — scoped datafix_user account + per-tenant grants (MySQL).
-- In MySQL a schema and a database are the same thing, so per-tenant grants
-- target each shop_tenant_* database directly. Run as root or any account
-- with GRANT OPTION on the target databases.
-- Each grant names a table: the fix reads SalesOrder and Product, reads and updates OrderItem,
-- and creates and fills its own backup table. Nothing is granted on the whole database, so
-- the account has no rights on any table it isn't told about, and none to alter or drop one.
-- These grants are provisional: certify against your own fix and tighten.

-- Recreate the account, so a re-run leaves exactly the grants below: grants on a database outlive the database
-- (the --reset drops the tenants), and anything added by hand would otherwise carry over.
DROP USER IF EXISTS 'datafix_user'@'%';
CREATE USER 'datafix_user'@'%' IDENTIFIED BY 'DataFix!Demo123';

-- ── shop_tenant_a ────────────────────────────────────────────────────────────
-- Read and fix the product data
GRANT SELECT, UPDATE ON `shop_tenant_a`.`OrderItem`  TO 'datafix_user'@'%';
GRANT SELECT         ON `shop_tenant_a`.`SalesOrder` TO 'datafix_user'@'%';
GRANT SELECT         ON `shop_tenant_a`.`Product`    TO 'datafix_user'@'%';
-- The backup table: CREATE on that one name lets the fix create it (MySQL accepts a grant on a table
-- that doesn't exist yet only when CREATE is among the privileges)
GRANT SELECT, INSERT, CREATE ON `shop_tenant_a`.`OrderItem_PriceFix_Backup` TO 'datafix_user'@'%';

-- No EXECUTE: this fix calls no routine. If yours calls one of your own, grant EXECUTE on that routine
-- by name, never on the whole database or schema:  GRANT EXECUTE ON PROCEDURE `shop_tenant_a`.`<your_procedure>` TO 'datafix_user'@'%';

-- ── shop_tenant_b ────────────────────────────────────────────────────────────
GRANT SELECT, UPDATE ON `shop_tenant_b`.`OrderItem`  TO 'datafix_user'@'%';
GRANT SELECT         ON `shop_tenant_b`.`SalesOrder` TO 'datafix_user'@'%';
GRANT SELECT         ON `shop_tenant_b`.`Product`    TO 'datafix_user'@'%';
GRANT SELECT, INSERT, CREATE ON `shop_tenant_b`.`OrderItem_PriceFix_Backup` TO 'datafix_user'@'%';

-- ── shop_tenant_c ────────────────────────────────────────────────────────────
GRANT SELECT, UPDATE ON `shop_tenant_c`.`OrderItem`  TO 'datafix_user'@'%';
GRANT SELECT         ON `shop_tenant_c`.`SalesOrder` TO 'datafix_user'@'%';
GRANT SELECT         ON `shop_tenant_c`.`Product`    TO 'datafix_user'@'%';
GRANT SELECT, INSERT, CREATE ON `shop_tenant_c`.`OrderItem_PriceFix_Backup` TO 'datafix_user'@'%';

FLUSH PRIVILEGES;

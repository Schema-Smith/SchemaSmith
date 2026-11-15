-- Runs before every deploy, on the server. Creates what is missing; changes nothing that exists.
CREATE ROLE IF NOT EXISTS 'shop_reader';
CREATE USER IF NOT EXISTS 'shop_app'@'%' IDENTIFIED BY '{{AppLoginPassword}}';
GRANT 'shop_reader' TO 'shop_app'@'%';
SET DEFAULT ROLE 'shop_reader' FOR 'shop_app'@'%';
GRANT PROCESS ON *.* TO 'shop_app'@'%';

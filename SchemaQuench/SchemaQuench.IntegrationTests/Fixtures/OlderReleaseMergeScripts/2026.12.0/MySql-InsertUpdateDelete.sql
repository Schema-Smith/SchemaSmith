SET @json_data = '[{"id":null,"a":"file","v":100}]';

UPDATE `nkd_db`.`nkd_old` Target
JOIN /*ss-typed-row-source:bmtkX29sZA==*/JSON_TABLE(
    @json_data,
    '$[*]' COLUMNS (
      `id` INT PATH '$.id',
    `a` VARCHAR(20) CHARACTER SET utf8mb4 PATH '$.a',
    `v` INT PATH '$.v'
    )
  ) AS jt/*ss-typed-row-source-end*/
  ON (jt.`id` IS NULL) AND Target.`id` <=> jt.`id`
SET Target.`a` = jt.`a`,
    Target.`v` = jt.`v`;
INSERT INTO `nkd_db`.`nkd_old` (`id`, `a`, `v`)
SELECT `id`, `a`, `v`
FROM /*ss-typed-row-source:bmtkX29sZA==*/JSON_TABLE(
    @json_data,
    '$[*]' COLUMNS (
      `id` INT PATH '$.id',
    `a` VARCHAR(20) CHARACTER SET utf8mb4 PATH '$.a',
    `v` INT PATH '$.v'
    )
  ) AS jt/*ss-typed-row-source-end*/
WHERE NOT EXISTS (SELECT 1 FROM `nkd_db`.`nkd_old` _ss_live
                  WHERE _ss_live.`id` <=> jt.`id`
                    AND CAST(CONVERT(_ss_live.`a` USING utf8mb4) AS BINARY) <=> CAST(CONVERT(jt.`a` USING utf8mb4) AS BINARY)
                    AND _ss_live.`v` <=> jt.`v`)
  AND NOT EXISTS (SELECT 1 FROM `nkd_db`.`nkd_old` Target WHERE (jt.`id` IS NULL) AND Target.`id` <=> jt.`id`)
ON DUPLICATE KEY UPDATE
  `a` = VALUES(`a`),
  `v` = VALUES(`v`);

DELETE Target FROM `nkd_db`.`nkd_old` Target
WHERE NOT EXISTS (
  SELECT 1 FROM /*ss-typed-row-source:bmtkX29sZA==*/JSON_TABLE(
    @json_data,
    '$[*]' COLUMNS (
      `id` INT PATH '$.id',
    `a` VARCHAR(20) CHARACTER SET utf8mb4 PATH '$.a',
    `v` INT PATH '$.v'
    )
  ) AS jt/*ss-typed-row-source-end*/
  WHERE Target.`id` <=> jt.`id`
);

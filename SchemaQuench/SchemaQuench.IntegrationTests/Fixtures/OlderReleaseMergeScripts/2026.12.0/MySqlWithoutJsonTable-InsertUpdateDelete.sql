SET @json_data = '[{"id":null,"a":"file","v":100}]';

UPDATE `nkd_db`.`nkd_old` Target
JOIN (
    SELECT
      IF(JSON_TYPE(_ss_jt.`id`) = 'BOOLEAN', IF(JSON_UNQUOTE(_ss_jt.`id`) = 'true', '1', '0'), SchemaSmith_JsonScalarStr(_ss_jt.`id`)) AS `id`,
      SchemaSmith_JsonScalarStr(_ss_jt.`a`) AS `a`,
      IF(JSON_TYPE(_ss_jt.`v`) = 'BOOLEAN', IF(JSON_UNQUOTE(_ss_jt.`v`) = 'true', '1', '0'), SchemaSmith_JsonScalarStr(_ss_jt.`v`)) AS `v`
    FROM (
      WITH RECURSIVE _ss_seq AS (SELECT 0 i UNION ALL SELECT i + 1 FROM _ss_seq WHERE i + 1 < JSON_LENGTH(@json_data))
      SELECT
        JSON_EXTRACT(@json_data, CONCAT('$[', _ss_seq.i, '].id')) AS `id`,
        JSON_EXTRACT(@json_data, CONCAT('$[', _ss_seq.i, '].a')) AS `a`,
        JSON_EXTRACT(@json_data, CONCAT('$[', _ss_seq.i, '].v')) AS `v`
      FROM _ss_seq WHERE _ss_seq.i < JSON_LENGTH(@json_data)
    ) AS _ss_jt
  ) AS jt
  ON (jt.`id` IS NULL) AND Target.`id` <=> jt.`id`
SET Target.`a` = jt.`a`,
    Target.`v` = jt.`v`;
INSERT INTO `nkd_db`.`nkd_old` (`id`, `a`, `v`)
SELECT `id`, `a`, `v`
FROM (
    SELECT
      IF(JSON_TYPE(_ss_jt.`id`) = 'BOOLEAN', IF(JSON_UNQUOTE(_ss_jt.`id`) = 'true', '1', '0'), SchemaSmith_JsonScalarStr(_ss_jt.`id`)) AS `id`,
      SchemaSmith_JsonScalarStr(_ss_jt.`a`) AS `a`,
      IF(JSON_TYPE(_ss_jt.`v`) = 'BOOLEAN', IF(JSON_UNQUOTE(_ss_jt.`v`) = 'true', '1', '0'), SchemaSmith_JsonScalarStr(_ss_jt.`v`)) AS `v`
    FROM (
      WITH RECURSIVE _ss_seq AS (SELECT 0 i UNION ALL SELECT i + 1 FROM _ss_seq WHERE i + 1 < JSON_LENGTH(@json_data))
      SELECT
        JSON_EXTRACT(@json_data, CONCAT('$[', _ss_seq.i, '].id')) AS `id`,
        JSON_EXTRACT(@json_data, CONCAT('$[', _ss_seq.i, '].a')) AS `a`,
        JSON_EXTRACT(@json_data, CONCAT('$[', _ss_seq.i, '].v')) AS `v`
      FROM _ss_seq WHERE _ss_seq.i < JSON_LENGTH(@json_data)
    ) AS _ss_jt
  ) AS jt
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
  SELECT 1 FROM (
    SELECT
      IF(JSON_TYPE(_ss_jt.`id`) = 'BOOLEAN', IF(JSON_UNQUOTE(_ss_jt.`id`) = 'true', '1', '0'), SchemaSmith_JsonScalarStr(_ss_jt.`id`)) AS `id`,
      SchemaSmith_JsonScalarStr(_ss_jt.`a`) AS `a`,
      IF(JSON_TYPE(_ss_jt.`v`) = 'BOOLEAN', IF(JSON_UNQUOTE(_ss_jt.`v`) = 'true', '1', '0'), SchemaSmith_JsonScalarStr(_ss_jt.`v`)) AS `v`
    FROM (
      WITH RECURSIVE _ss_seq AS (SELECT 0 i UNION ALL SELECT i + 1 FROM _ss_seq WHERE i + 1 < JSON_LENGTH(@json_data))
      SELECT
        JSON_EXTRACT(@json_data, CONCAT('$[', _ss_seq.i, '].id')) AS `id`,
        JSON_EXTRACT(@json_data, CONCAT('$[', _ss_seq.i, '].a')) AS `a`,
        JSON_EXTRACT(@json_data, CONCAT('$[', _ss_seq.i, '].v')) AS `v`
      FROM _ss_seq WHERE _ss_seq.i < JSON_LENGTH(@json_data)
    ) AS _ss_jt
  ) AS jt
  WHERE Target.`id` <=> jt.`id`
);

SET @json_data = '[{"id":1,"n":null,"big":9007199254740993,"note":null,"j":{"a":[1,2]},"g":"POINT(1 2)","g.STSrid":0},{"id":2,"n":7,"big":4294967297,"note":"x","j":{"b":null},"g":null}]';

INSERT INTO `gen_misread_t` (`id`, `n`, `big`, `note`, `j`, `g`)
SELECT `id`, `n`, `big`, `note`, `j`, ST_GeomFromText(`g`, COALESCE(`g.STSrid`, 0))
FROM /*ss-typed-row-source:Z2VuX21pc3JlYWRfdA==*/(
    SELECT
      IF(JSON_TYPE(_ss_jt.`id`) = 'NULL', NULL, IF(JSON_TYPE(_ss_jt.`id`) = 'BOOLEAN', IF(JSON_UNQUOTE(_ss_jt.`id`) = 'true', '1', '0'), JSON_UNQUOTE(_ss_jt.`id`))) AS `id`,
      IF(JSON_TYPE(_ss_jt.`n`) = 'NULL', NULL, IF(JSON_TYPE(_ss_jt.`n`) = 'BOOLEAN', IF(JSON_UNQUOTE(_ss_jt.`n`) = 'true', '1', '0'), JSON_UNQUOTE(_ss_jt.`n`))) AS `n`,
      IF(JSON_TYPE(_ss_jt.`big`) = 'NULL', NULL, IF(JSON_TYPE(_ss_jt.`big`) = 'BOOLEAN', IF(JSON_UNQUOTE(_ss_jt.`big`) = 'true', '1', '0'), JSON_UNQUOTE(_ss_jt.`big`))) AS `big`,
      IF(JSON_TYPE(_ss_jt.`note`) = 'NULL', NULL, JSON_UNQUOTE(_ss_jt.`note`)) AS `note`,
      _ss_jt.`j` AS `j`,
      IF(JSON_TYPE(_ss_jt.`g`) = 'NULL', NULL, JSON_UNQUOTE(_ss_jt.`g`)) AS `g`,
      IF(JSON_TYPE(_ss_jt.`g.STSrid`) = 'NULL', NULL, JSON_UNQUOTE(_ss_jt.`g.STSrid`)) AS `g.STSrid`
    FROM JSON_TABLE(
      @json_data,
      '$[*]' COLUMNS (
        `id` JSON PATH '$.id',
        `n` JSON PATH '$.n',
        `big` JSON PATH '$.big',
        `note` JSON PATH '$.note',
        `j` JSON PATH '$.j',
        `g` JSON PATH '$.g',
        `g.STSrid` JSON PATH '$."g.STSrid"'
      )
    ) AS _ss_jt
  ) AS jt/*ss-typed-row-source-end*/
WHERE NOT EXISTS (SELECT 1 FROM `gen_misread_t` _ss_live
                  WHERE _ss_live.`id` <=> jt.`id`
                    AND _ss_live.`n` <=> jt.`n`
                    AND _ss_live.`big` <=> jt.`big`
                    AND CAST(CONVERT(_ss_live.`note` USING utf8mb4) AS BINARY) <=> CAST(CONVERT(jt.`note` USING utf8mb4) AS BINARY)
                    AND JSON_EXTRACT(_ss_live.`j`, '$') <=> JSON_EXTRACT(jt.`j`, '$')
                    AND _ss_live.`g` <=> ST_GeomFromText(jt.`g`, COALESCE(jt.`g.STSrid`, 0)))
ON DUPLICATE KEY UPDATE
  `n` = VALUES(`n`),
  `big` = VALUES(`big`),
  `note` = VALUES(`note`),
  `j` = IF(JSON_EXTRACT(VALUES(`j`), '$') = JSON_EXTRACT(`gen_misread_t`.`j`, '$'), `gen_misread_t`.`j`, VALUES(`j`)),
  `g` = VALUES(`g`);

DELETE Target FROM `gen_misread_t` Target
WHERE NOT EXISTS (
  SELECT 1 FROM /*ss-typed-row-source:Z2VuX21pc3JlYWRfdA==*/(
    SELECT
      IF(JSON_TYPE(_ss_jt.`id`) = 'NULL', NULL, IF(JSON_TYPE(_ss_jt.`id`) = 'BOOLEAN', IF(JSON_UNQUOTE(_ss_jt.`id`) = 'true', '1', '0'), JSON_UNQUOTE(_ss_jt.`id`))) AS `id`,
      IF(JSON_TYPE(_ss_jt.`n`) = 'NULL', NULL, IF(JSON_TYPE(_ss_jt.`n`) = 'BOOLEAN', IF(JSON_UNQUOTE(_ss_jt.`n`) = 'true', '1', '0'), JSON_UNQUOTE(_ss_jt.`n`))) AS `n`,
      IF(JSON_TYPE(_ss_jt.`big`) = 'NULL', NULL, IF(JSON_TYPE(_ss_jt.`big`) = 'BOOLEAN', IF(JSON_UNQUOTE(_ss_jt.`big`) = 'true', '1', '0'), JSON_UNQUOTE(_ss_jt.`big`))) AS `big`,
      IF(JSON_TYPE(_ss_jt.`note`) = 'NULL', NULL, JSON_UNQUOTE(_ss_jt.`note`)) AS `note`,
      _ss_jt.`j` AS `j`,
      IF(JSON_TYPE(_ss_jt.`g`) = 'NULL', NULL, JSON_UNQUOTE(_ss_jt.`g`)) AS `g`,
      IF(JSON_TYPE(_ss_jt.`g.STSrid`) = 'NULL', NULL, JSON_UNQUOTE(_ss_jt.`g.STSrid`)) AS `g.STSrid`
    FROM JSON_TABLE(
      @json_data,
      '$[*]' COLUMNS (
        `id` JSON PATH '$.id',
        `n` JSON PATH '$.n',
        `big` JSON PATH '$.big',
        `note` JSON PATH '$.note',
        `j` JSON PATH '$.j',
        `g` JSON PATH '$.g',
        `g.STSrid` JSON PATH '$."g.STSrid"'
      )
    ) AS _ss_jt
  ) AS jt/*ss-typed-row-source-end*/
  WHERE Target.`id` = jt.`id`
);

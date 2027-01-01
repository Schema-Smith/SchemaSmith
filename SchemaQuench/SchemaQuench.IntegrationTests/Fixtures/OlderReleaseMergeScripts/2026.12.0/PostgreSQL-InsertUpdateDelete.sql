
DO $SchemaSmithData$
DECLARE
  v_json JSON = '[{"id":null,"a":"file","v":100}]';
  nextval BIGINT;
BEGIN

MERGE INTO ONLY "public"."nkd_old" AS "Target"
USING (
    WITH my_tables(arr) AS (VALUES(v_json::JSON))
    SELECT (elem ->> 'a')::character varying(20) AS "a",
           (elem ->> 'id')::integer AS "id",
           (elem ->> 'v')::integer AS "v"
      FROM my_tables, JSON_ARRAY_ELEMENTS(arr) AS elem
) AS "Source"
ON ("Source"."id" = "Target"."id" OR ("Source"."id" IS NULL AND "Target"."id" IS NULL))

WHEN MATCHED AND ("Target"."a" IS DISTINCT FROM "Source"."a" OR "Target"."id" IS DISTINCT FROM "Source"."id" OR "Target"."v" IS DISTINCT FROM "Source"."v") THEN
  UPDATE SET
        "a" = "Source"."a",
        "id" = "Source"."id",
        "v" = "Source"."v"

 WHEN NOT MATCHED BY TARGET THEN -- 'BY TARGET' requires PostgreSQL v17+; add it only when the v17 delete-on-absence clause is also emitted
   INSERT (
         "a",
        "id",
        "v"
   ) 
  VALUES (
         "Source"."a",
        "Source"."id",
        "Source"."v"
   )
 

 WHEN NOT MATCHED BY SOURCE THEN -- Requires PostgreSQL v17+
   DELETE
 ;



END $SchemaSmithData$ LANGUAGE plpgsql;

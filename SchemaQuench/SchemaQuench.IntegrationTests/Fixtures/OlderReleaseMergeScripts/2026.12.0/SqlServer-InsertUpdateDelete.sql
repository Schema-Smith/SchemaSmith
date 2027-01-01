
DECLARE @v_json NVARCHAR(MAX) = N'[{"id":null,"a":"file","v":100}]';



MERGE INTO [dbo].[nkd_old] AS Target
USING (
  SELECT COALESCE([a], [a (as JSON)]) AS [a],[id],[v]
    FROM OPENJSON(@v_json)
    WITH (
           [a] varchar(20),
           [a (as JSON)] NVARCHAR(MAX) '$."a"' AS JSON,
           [id] int,
           [v] int
    )
) AS Source
ON (Source.[id] = Target.[id] OR (Source.[id] IS NULL AND Target.[id] IS NULL))

WHEN MATCHED AND ((((Target.[a]) IS NULL AND (Source.[a]) IS NOT NULL) OR ((Target.[a]) IS NOT NULL AND (Source.[a]) IS NULL) OR (Target.[a]) <> (Source.[a])) OR (((Target.[id]) IS NULL AND (Source.[id]) IS NOT NULL) OR ((Target.[id]) IS NOT NULL AND (Source.[id]) IS NULL) OR (Target.[id]) <> (Source.[id])) OR (((Target.[v]) IS NULL AND (Source.[v]) IS NOT NULL) OR ((Target.[v]) IS NOT NULL AND (Source.[v]) IS NULL) OR (Target.[v]) <> (Source.[v]))) THEN
  UPDATE SET
        [a] = Source.[a],
        [id] = Source.[id],
        [v] = Source.[v]

 WHEN NOT MATCHED BY TARGET THEN
   INSERT (
         [a],
        [id],
        [v]
   ) VALUES (
         Source.[a],
        Source.[id],
        Source.[v]
   )
 

 WHEN NOT MATCHED BY SOURCE THEN
   DELETE
 ;

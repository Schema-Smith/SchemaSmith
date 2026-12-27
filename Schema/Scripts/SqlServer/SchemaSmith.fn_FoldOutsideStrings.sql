-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

IF OBJECT_ID('SchemaSmith.fn_FoldOutsideStrings') IS NOT NULL
  DROP FUNCTION SchemaSmith.fn_FoldOutsideStrings
GO

-- A view's text with blanks folded outside its strings, and letter case too where the database ignores it in names. Inside a
-- string both are data: folded there, a change of 'a' to 'A' read as no change and the old view stayed.
CREATE FUNCTION SchemaSmith.fn_FoldOutsideStrings(@p_Text NVARCHAR(MAX))
RETURNS NVARCHAR(MAX)
AS
BEGIN
  DECLARE @v_Text NVARCHAR(MAX) = LTRIM(RTRIM(@p_Text)), @v_Out NVARCHAR(MAX) = N'', @v_Segment NVARCHAR(MAX)
  DECLARE @v_At INT = 1, @v_Len INT, @v_Quote INT, @v_End INT
  DECLARE @v_FoldCase BIT = CASE WHEN CAST(COLLATIONPROPERTY(CAST(DATABASEPROPERTYEX(DB_NAME(), 'Collation') AS NVARCHAR(128)), 'ComparisonStyle') AS INT) & 1 = 1 THEN 1 ELSE 0 END
  SET @v_Len = DATALENGTH(@v_Text) / 2
  WHILE @v_At <= @v_Len
  BEGIN
    SET @v_Quote = CHARINDEX(N'''', @v_Text, @v_At)
    SET @v_Segment = SUBSTRING(@v_Text, @v_At, CASE WHEN @v_Quote = 0 THEN @v_Len - @v_At + 1 ELSE @v_Quote - @v_At END)
    SET @v_Segment = REPLACE(REPLACE(REPLACE(@v_Segment, CHAR(13), N''), CHAR(10), N' '), N'  ', N' ')
    SET @v_Out = @v_Out + CASE WHEN @v_FoldCase = 1 THEN LOWER(@v_Segment COLLATE Latin1_General_BIN2) ELSE @v_Segment END
    IF @v_Quote = 0 BREAK

    -- A doubled quote ends one string and starts the next, which copies the same text.
    SET @v_End = CHARINDEX(N'''', @v_Text, @v_Quote + 1)
    IF @v_End = 0 SET @v_End = @v_Len
    SET @v_Out = @v_Out + SUBSTRING(@v_Text, @v_Quote, @v_End - @v_Quote + 1)
    SET @v_At = @v_End + 1
  END
  RETURN @v_Out
END
GO

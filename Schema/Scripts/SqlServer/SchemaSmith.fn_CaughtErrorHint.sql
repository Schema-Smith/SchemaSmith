-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

IF OBJECT_ID('SchemaSmith.fn_CaughtErrorHint') IS NOT NULL DROP FUNCTION SchemaSmith.fn_CaughtErrorHint
GO
CREATE FUNCTION SchemaSmith.fn_CaughtErrorHint(@ErrorNumber INT, @Step NVARCHAR(200))
  RETURNS NVARCHAR(1000)
AS
BEGIN
  -- SQL Server refuses a constraint or index with two errors, the cause and then 1750 "See previous errors", and a CATCH
  -- sees only the second (measured with 1505, 1778, 1779 and 1785). The procedure cannot read the cause, so the message
  -- names the step and the causes that end in 1750, as possibilities.
  IF @ErrorNumber <> 1750 RETURN N''
  RETURN N' This happened while applying ' + @Step + N'. SQL Server reported the cause in an earlier message that does not'
       + N' reach SchemaSmith. Possible causes: stored rows that repeat a value of a new unique key or primary key; foreign'
       + N' key columns whose type differs from the key they reference; a second primary key on a table; a foreign key whose'
       + N' cascade would loop or reach a table by two paths.'
END

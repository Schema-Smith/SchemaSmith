-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

IF OBJECT_ID('SchemaSmith.fn_MemoryOptimizedIndexClause') IS NOT NULL DROP FUNCTION SchemaSmith.fn_MemoryOptimizedIndexClause
GO
CREATE FUNCTION SchemaSmith.fn_MemoryOptimizedIndexClause(@IndexName NVARCHAR(500), @IndexColumns NVARCHAR(MAX), @PrimaryKey BIT, @Unique BIT,
                                                          @UniqueConstraint BIT, @ColumnStore BIT, @BucketCount INT)
RETURNS NVARCHAR(MAX)
AS
-- An index of a memory-optimized table, as CREATE TABLE and ALTER TABLE ... ADD take it: CREATE INDEX is refused there
-- (10794). Rowstore ones are all NONCLUSTERED, HASH when a bucket count is declared. Compression, fill factor, filters,
-- included columns and placement do not exist on such a table. A clustered columnstore index has no key columns.
BEGIN
  RETURN CASE WHEN @ColumnStore = 1
              THEN 'INDEX ' + @IndexName + ' CLUSTERED COLUMNSTORE'
              ELSE CASE WHEN @PrimaryKey = 1 THEN 'CONSTRAINT ' + @IndexName + ' PRIMARY KEY NONCLUSTERED '
                        WHEN @UniqueConstraint = 1 THEN 'CONSTRAINT ' + @IndexName + ' UNIQUE NONCLUSTERED '
                        ELSE 'INDEX ' + @IndexName + CASE WHEN @Unique = 1 THEN ' UNIQUE' ELSE '' END + ' NONCLUSTERED ' END +
                   CASE WHEN @BucketCount IS NOT NULL
                        THEN 'HASH (' + @IndexColumns + ') WITH (BUCKET_COUNT = ' + CAST(@BucketCount AS NVARCHAR(20)) + ')'
                        ELSE '(' + @IndexColumns + ')' END END
END

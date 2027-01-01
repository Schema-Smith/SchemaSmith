-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

-- Table-level Change Tracking convergence.
--
-- Its own procedure because of WHERE it has to run, not merely for tidiness: enabling change tracking
-- requires a primary key on the table ("Change tracking requires a primary key on the table"), and for a
-- table SchemaSmith is creating in this same run the primary key does not exist until
-- SchemaSmith.MissingIndexesAndConstraintsQuench has run. Inside ModifiedTableQuench it would fail every new
-- table. (CDC turned out to have an ordering prerequisite of its own -- computed columns -- and now runs later
-- too, in SchemaSmith.CdcQuench.)
--
-- TableQuench therefore calls this AFTER MissingIndexesAndConstraintsQuench.
IF OBJECT_ID('SchemaSmith.ChangeTrackingQuench', 'P') IS NOT NULL DROP PROCEDURE SchemaSmith.ChangeTrackingQuench
GO
CREATE PROCEDURE SchemaSmith.ChangeTrackingQuench
    @WhatIf BIT = 0
AS
BEGIN TRY
  DECLARE @v_SQL NVARCHAR(MAX) = ''
  SET NOCOUNT ON

  RAISERROR('Enable/Disable Change Tracking', 10, 100) WITH NOWAIT
  -- Table-level Change Tracking. NOT the full-text index option spelled WITH CHANGE_TRACKING = AUTO,
  -- which is unrelated and handled in the index scripts.
  --
  -- The database toggle is a prerequisite SchemaSmith does not own: ALTER DATABASE ... SET
  -- CHANGE_TRACKING = ON sets retention and auto-cleanup for every table in the database. When it is
  -- off, this pass does nothing and SchemaSmith.DegradeUnsupportedFeatures reports the tables that
  -- asked -- rather than deploying green and leaving them untracked, which is what EnableCDC did.
  IF EXISTS (SELECT 1 FROM sys.change_tracking_databases WHERE database_id = DB_ID())
  BEGIN
    SELECT @v_SQL = (SELECT 'RAISERROR(''  WARNING: ' + REPLACE(REPLACE(CASE WHEN t.EnableChangeTracking = 0
                                 THEN 'Switching change tracking off on ' + t.[Schema] + '.' + t.[Name] + ', as the package declares: its tracking information goes, and a reader of the changes has to read the whole table again'
                                 ELSE 'Resetting change tracking on ' + t.[Schema] + '.' + t.[Name] + ' to set TRACK_COLUMNS_UPDATED to ' + CASE WHEN t.TrackColumnsUpdated = 1 THEN 'ON' ELSE 'OFF' END +
                                      ': SQL Server cannot change the option in place, so the tracking baseline goes, and every reader of the changes has to read the whole table again (CHANGE_TRACKING_MIN_VALID_VERSION gives the new baseline)'
                                 END, '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10)
                       FROM #Tables t WITH (NOLOCK)
                       JOIN sys.change_tracking_tables ctt ON ctt.[object_id] = OBJECT_ID(t.[Schema] + '.' + t.[Name])
                       WHERE t.EnableChangeTracking = 0
                          OR (t.EnableChangeTracking = 1 AND ctt.is_track_columns_updated_on <> t.TrackColumnsUpdated)
                       ORDER BY t.[Schema], t.[Name]
                       FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)')
    EXEC(@v_SQL)

    SET @v_SQL = ''
    SELECT @v_SQL = @v_SQL +
      CASE
        WHEN t.EnableChangeTracking = 1 AND ctt.[object_id] IS NULL
        THEN 'RAISERROR(''  Enable Change Tracking on ' + REPLACE(REPLACE(t.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(t.[Name], '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
             'ALTER TABLE ' + t.[Schema] + '.' + t.[Name] + ' ENABLE CHANGE_TRACKING' +
             CASE WHEN t.TrackColumnsUpdated = 1 THEN ' WITH (TRACK_COLUMNS_UPDATED = ON)' ELSE '' END + ';' + CHAR(13) + CHAR(10) +
             'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''changeTracking'', ''' + REPLACE((t.[Schema] + '.' + t.[Name]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''created'');' + CHAR(13) + CHAR(10)

        WHEN t.EnableChangeTracking = 0 AND ctt.[object_id] IS NOT NULL
        THEN 'RAISERROR(''  Disable Change Tracking on ' + REPLACE(REPLACE(t.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(t.[Name], '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
             'ALTER TABLE ' + t.[Schema] + '.' + t.[Name] + ' DISABLE CHANGE_TRACKING;' + CHAR(13) + CHAR(10) +
             'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''changeTracking'', ''' + REPLACE((t.[Schema] + '.' + t.[Name]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''dropped'');' + CHAR(13) + CHAR(10)

        -- TRACK_COLUMNS_UPDATED cannot be altered in place. Codebase-certified against SQL Server:
        -- re-running ENABLE on a tracked table fails 4996 ("Change tracking is already enabled"), and
        -- neither ALTER TABLE ... CHANGE_TRACKING = ON (...) nor ALTER TABLE ... SET (...) parses.
        -- Disable-then-enable is the only path, and it DISCARDS the tracking baseline: consumers must
        -- re-synchronize from scratch, which the warning above says.
        WHEN t.EnableChangeTracking = 1 AND ctt.[object_id] IS NOT NULL AND ctt.is_track_columns_updated_on <> t.TrackColumnsUpdated
        THEN 'RAISERROR(''  Reset Change Tracking on ' + REPLACE(REPLACE(t.[Schema], '''', ''''''), '%', '%%') + '.' + REPLACE(REPLACE(t.[Name], '''', ''''''), '%', '%%') + ''', 10, 100) WITH NOWAIT;' + CHAR(13) + CHAR(10) +
             'ALTER TABLE ' + t.[Schema] + '.' + t.[Name] + ' DISABLE CHANGE_TRACKING;' + CHAR(13) + CHAR(10) +
             'ALTER TABLE ' + t.[Schema] + '.' + t.[Name] + ' ENABLE CHANGE_TRACKING' +
             CASE WHEN t.TrackColumnsUpdated = 1 THEN ' WITH (TRACK_COLUMNS_UPDATED = ON)' ELSE '' END + ';' + CHAR(13) + CHAR(10) +
             'INSERT INTO SchemaSmith.ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) VALUES (@@SPID, ''changeTracking'', ''' + REPLACE((t.[Schema] + '.' + t.[Name]) COLLATE DATABASE_DEFAULT, '''', '''''') + ''', ''modified'');' + CHAR(13) + CHAR(10)
        ELSE '' END
      FROM #Tables t WITH (NOLOCK)
      JOIN sys.tables st ON st.[object_id] = OBJECT_ID(t.[Schema] + '.' + t.[Name])
      LEFT JOIN sys.change_tracking_tables ctt ON ctt.[object_id] = st.[object_id]
      WHERE (t.EnableChangeTracking = 1 AND ctt.[object_id] IS NULL)
         OR (t.EnableChangeTracking = 0 AND ctt.[object_id] IS NOT NULL)
         OR (t.EnableChangeTracking = 1 AND ctt.[object_id] IS NOT NULL AND ctt.is_track_columns_updated_on <> t.TrackColumnsUpdated)
    IF @v_SQL <> ''
    BEGIN
      IF @WhatIf = 1 BEGIN EXEC SchemaSmith.PrintWithNoWait @v_SQL; EXEC SchemaSmith.RecordWouldChanges @v_SQL END ELSE EXEC(@v_SQL)
    END
  END
  SET NOCOUNT OFF
END TRY
BEGIN CATCH
    DECLARE @v_RethrowMsg NVARCHAR(4000) = CASE WHEN ERROR_NUMBER() = 50000 THEN ERROR_MESSAGE() ELSE N'Msg ' + CAST(ERROR_NUMBER() AS NVARCHAR(10)) + N', Line ' + CAST(ERROR_LINE() AS NVARCHAR(10)) + ISNULL(N', Procedure ' + ERROR_PROCEDURE(), N'') + N': ' + ERROR_MESSAGE() END + SchemaSmith.fn_CaughtErrorHint(ERROR_NUMBER(), N'change tracking');
    RAISERROR('%s', 16, 1, @v_RethrowMsg);
END CATCH

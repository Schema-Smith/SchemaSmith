-- Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
-- Licensed for use and modification with SchemaSmith products only.
-- Redistribution outside of SchemaSmith product usage is prohibited.

DROP PROCEDURE IF EXISTS `SchemaSmith_KeepCutIndexes`;

DELIMITER //

-- TRANSITIONAL (packages extracted by 2026.12.0 or earlier): such a package can hold a functional index's expression with
-- part of its text missing. Replacing the live index with it would build one no query uses, so an index that differs from
-- the package in that way alone stays, with a warning. From here on _SchemaSmith_IdxDetectSnap shows it as declared.
CREATE PROCEDURE `SchemaSmith_KeepCutIndexes`()
SQL SECURITY INVOKER
BEGIN
    INSERT INTO SchemaSmith_StatusMessages (SessionId, Message)
    SELECT CONNECTION_ID(), CONCAT('  WARNING: index ', SchemaSmith_StripBacktickWrapping(i.TableName), '.', snap.IndexName,
                                   ' stays as it is, ', snap.NormColumns, ', where the package has ', SchemaSmith_NormalizeIndexColumns(i.CompareColumns),
                                   '. SchemaTongs up to 2026.12.0 wrote such an expression with part of its text missing: extract the table again. ',
                                   'If the package is right, drop the index and deploy')
      FROM _SchemaSmith_Indexes i
      JOIN _SchemaSmith_IdxDetectSnap snap ON snap.TableKey = i.TableKey AND snap.IndexKey = i.IndexKey
     WHERE i.IsPrimaryKey = 0
       AND CAST(snap.CutColumns AS BINARY) <> CAST(snap.NormColumns AS BINARY)
       AND CAST(SchemaSmith_NormalizeIndexColumns(i.CompareColumns) AS BINARY) = CAST(snap.CutColumns AS BINARY);

    UPDATE _SchemaSmith_IdxDetectSnap snap
      JOIN _SchemaSmith_Indexes i ON snap.TableKey = i.TableKey AND snap.IndexKey = i.IndexKey
       SET snap.NormColumns = snap.CutColumns
     WHERE i.IsPrimaryKey = 0
       AND CAST(snap.CutColumns AS BINARY) <> CAST(snap.NormColumns AS BINARY)
       AND CAST(SchemaSmith_NormalizeIndexColumns(i.CompareColumns) AS BINARY) = CAST(snap.CutColumns AS BINARY);
END //

DELIMITER ;

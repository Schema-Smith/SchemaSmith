// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using MySqlConnector;
using Schema.Utility;

namespace Schema.DataAccess;

/// <summary>
/// MySQL and MariaDB: whether this account holds the rights a deploy needs on SchemaSmith's own tables, asked before it
/// changes anything. Throws a <see cref="RunFailedException"/> that names the table and the grant when it does not.
/// The table procedures run with the caller's rights on MySQL and MariaDB, so an account that may not write these tables
/// would otherwise be refused after a table has changed. A statement that touches no row still checks the right, and each
/// checks only the right it names: the column values come from no table, so reading the table is not checked by a write.
/// The procedures read the ownership table and the change audit during the work, and delete audit rows, so those rights
/// are checked too, each by a statement of its own. MariaDB refuses an insert that leaves out a column
/// that must have a value even when no row is inserted (1364), so each insert names those columns.
/// </summary>
public static class SchemaSmithTableRights
{
    public static void Check(IDbCommand command, string database)
    {
        (string Table, string Purpose, string Rights, string Sql)[] checks =
        [
            ("SchemaSmith_ProductOwnership", "records which tables this product owns in", "SELECT, INSERT, UPDATE and DELETE",
                "SELECT 1 FROM SchemaSmith_ProductOwnership WHERE 1 = 0; "
                + "INSERT INTO SchemaSmith_ProductOwnership (ObjectType, ObjectSchema, ObjectName, ProductName, TemplateName) SELECT '', '', '', '', '' FROM DUAL WHERE 1 = 0; "
                + "UPDATE SchemaSmith_ProductOwnership SET ProductName = NULL WHERE 1 = 0; "
                + "DELETE FROM SchemaSmith_ProductOwnership WHERE 1 = 0"),
            ("SchemaSmith_ChangeAudit", "records each change it makes in", "SELECT, INSERT and DELETE",
                "SELECT 1 FROM SchemaSmith_ChangeAudit WHERE 1 = 0; "
                + "INSERT INTO SchemaSmith_ChangeAudit (SessionId, ObjectType, ObjectName, ActionType) SELECT 0, '', '', '' FROM DUAL WHERE 1 = 0; "
                + "DELETE FROM SchemaSmith_ChangeAudit WHERE 1 = 0"),
            ("SchemaSmith_PendingIndexSwaps", "records the indexes it is about to replace in", "SELECT, INSERT and DELETE",
                "SELECT 1 FROM SchemaSmith_PendingIndexSwaps WHERE 1 = 0; "
                + "INSERT INTO SchemaSmith_PendingIndexSwaps (TableName, IndexName) SELECT '', '' FROM DUAL WHERE 1 = 0; "
                + "DELETE FROM SchemaSmith_PendingIndexSwaps WHERE 1 = 0"),
            ("SchemaSmith_RebuildSetAsideForeignKeys", "records each foreign key it takes off in", "SELECT, INSERT and DELETE",
                "SELECT 1 FROM SchemaSmith_RebuildSetAsideForeignKeys WHERE 1 = 0; "
                + "INSERT INTO SchemaSmith_RebuildSetAsideForeignKeys (ChildSchema, ChildTable, KeyName, ParentSchema, ParentTable, ChildColumnNames, ReferencedColumnNames, DeleteRule, UpdateRule) "
                + "SELECT '', '', '', '', '', '', '', '', '' FROM DUAL WHERE 1 = 0; "
                + "DELETE FROM SchemaSmith_RebuildSetAsideForeignKeys WHERE 1 = 0"),
            ("SchemaSmith_StatusMessages", "reports its progress through", "INSERT",
                "INSERT INTO SchemaSmith_StatusMessages (SessionId, Message) SELECT 0, '' FROM DUAL WHERE 1 = 0")
        ];
        foreach (var (table, purpose, rights, sql) in checks)
        {
            try
            {
                command.CommandText = sql;
                command.ExecuteNonQuery();
            }
            // 1142 a right denied on the table, 1143 on a column of it.
            catch (MySqlException e) when (e.Number is 1142 or 1143)
            {
                throw new RunFailedException($"SchemaSmith {purpose} {table}, and this account may not {(rights.StartsWith("SELECT", StringComparison.Ordinal) ? "read and write" : "write")} it: "
                                             + $"{e.Message.Trim().TrimEnd('.')}. Grant this account {rights} on {database}.{table}.", e);
            }
        }
    }
}

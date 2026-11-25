// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using NUnit.Framework;
using Schema.DataAccess;

namespace SchemaQuench.IntegrationTests.Shared;

// On MySQL and MariaDB a unique index and a UNIQUE constraint are one object. An index declared with UniqueConstraint
// but not Unique was deployed as an ordinary index, while --Validate counted it as a key.
[Category("Integration")]
public abstract class UniqueConstraintMySqlFamilySharedTests : BaseTableQuenchTests
{
    private static string TableJson(string table, bool withConstraint = true) => $$"""
[
  {
    "Name": "{{table}}",
    "Columns": [ { "Name": "`Id`", "DataType": "int", "Nullable": false }, { "Name": "`Code`", "DataType": "varchar(20)", "Nullable": false } ],
    "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "`Id`" }{{(withConstraint ? """, { "Name": "`UQ_Code`", "UniqueConstraint": true, "IndexColumns": "`Code`" }""" : "")}} ]
  }
]
""";

    [TestCase(false)]
    [TestCase(true)]
    public void AnIndexDeclaredAsAUniqueConstraint_IsUnique_AndARedeployLeavesIt(bool indexOnly)
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        var product = $"UqcProduct_{uid}";
        var table = $"UqcTable_{uid}";

        using var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        try
        {
            if (indexOnly)
            {
                // The index-only path changes indexes on a table that exists; the table comes from a full deploy without it.
                RunTableQuenchProc(cmd, TableJson(table, withConstraint: false), productName: product);
            }
            RunTableQuenchProc(cmd, TableJson(table), indexOnly: indexOnly, productName: product);
            var unique = NonUnique(cmd, table);
            cmd.CommandText = "DELETE FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID()";
            cmd.ExecuteNonQuery();

            RunTableQuenchProc(cmd, TableJson(table), indexOnly: indexOnly, productName: product);

            cmd.CommandText = $"SELECT GROUP_CONCAT(CONCAT(ObjectType, ' ', ObjectName, ' ', ActionType)) FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID() AND ObjectName LIKE '%{table}%'";
            var redeployChanges = cmd.ExecuteScalar()?.ToString() ?? "";
            Assert.Multiple(() =>
            {
                Assert.That(unique, Is.EqualTo("0"), "the index declared as a unique constraint is unique");
                Assert.That(redeployChanges, Is.Empty, "and a redeploy leaves it as it is");
            });
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS `{_mainDb}`.`{table}`;";
            cmd.ExecuteNonQuery();
        }
    }

    private string NonUnique(IDbCommand cmd, string table)
    {
        cmd.CommandText = $"SELECT MAX(NON_UNIQUE) FROM INFORMATION_SCHEMA.STATISTICS WHERE TABLE_SCHEMA = '{_mainDb}' AND TABLE_NAME = '{table}' AND INDEX_NAME = 'UQ_Code'";
        return cmd.ExecuteScalar()?.ToString();
    }
}

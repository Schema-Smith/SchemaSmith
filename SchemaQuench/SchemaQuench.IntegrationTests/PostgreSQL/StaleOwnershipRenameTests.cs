// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using Schema.DataAccess;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

// A table the product owned is dropped by hand, and a table the product never owned is then renamed onto its name
// through OldName. The ownership rows the dropped table left under that name describe objects that no longer exist;
// they must not make the deploy drop the renamed table's own index, which the package does not declare.
[Category("PostgreSQL")]
[TestFixture]
public class StaleOwnershipRenameTests : BaseTableQuenchTests
{
    [Test]
    public void ShouldKeepAnUndeclaredIndexOnANeverOwnedTableRenamedOntoAHandDroppedOwnedTablesName()
    {
        var id = Guid.NewGuid().ToString("N")[..8];
        var product = $"StaleRename_{id}";
        var oldTable = $"kn_old_{id}";
        var newTable = $"kn_new_{id}";
        var index = $"kn_ix_{id}";

        string Json(string oldName, bool withIndex) => $$"""
            [{ "Schema": "public", "Name": "{{newTable}}"{{(oldName == null ? "" : $", \"OldName\": \"{oldName}\"")}},
               "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false, "PrimaryKey": true },
                            { "Name": "code", "DataType": "INT", "Nullable": false } ]
               {{(withIndex ? $", \"Indexes\": [ {{ \"Name\": \"{index}\", \"IndexColumns\": \"code\" }} ]" : "")}} }]
            """;

        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();
        void Exec(string sql) { cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
        void DropBoth() => Exec($@"DROP TABLE IF EXISTS ""public"".""{oldTable}""; DROP TABLE IF EXISTS ""public"".""{newTable}"";");
        DropBoth();
        try
        {
            RunTableQuenchProc(cmd, Json(null, true), productName: product);
            Exec($@"DROP TABLE ""public"".""{newTable}""");
            Exec($@"CREATE TABLE ""public"".""{oldTable}"" (id INT NOT NULL PRIMARY KEY, code INT NOT NULL); CREATE INDEX ""{index}"" ON ""public"".""{oldTable}"" (code);");

            RunTableQuenchProc(cmd, Json(oldTable, false), productName: product);

            cmd.CommandText = $"SELECT COUNT(*) FROM pg_tables WHERE schemaname = 'public' AND tablename = '{newTable}'";
            Assert.That(Convert.ToInt64(cmd.ExecuteScalar()), Is.EqualTo(1), "Precondition: the never-owned table was renamed");
            cmd.CommandText = $"SELECT COUNT(*) FROM pg_indexes WHERE schemaname = 'public' AND tablename = '{newTable}' AND indexname = '{index}'";
            Assert.That(Convert.ToInt64(cmd.ExecuteScalar()), Is.EqualTo(1),
                "The renamed table's own index, which the package never declared, was dropped");
        }
        finally
        {
            DropBoth();
            Exec($@"DELETE FROM ""SchemaSmith"".""ProductOwnership"" WHERE ""ProductName"" = '{product}'");
        }
    }

    // A table the product owned is dropped by hand, a later deploy creates it again without the index it once had, and an
    // index of that old name is then added by hand. The rows the dropped table left must not make the next deploy drop
    // that index, which the package does not declare. Nothing here clears them on purpose: the deploy that re-creates the
    // table already prunes them (FixupIndexOwnership drops index rows on a declared table that it does not declare).
    // This keeps that true.
    [Test]
    public void ShouldKeepAHandAddedIndexOnATableRecreatedAfterAHandDrop()
    {
        var id = Guid.NewGuid().ToString("N")[..8];
        var product = $"StaleRecreate_{id}";
        var table = $"kr_t_{id}";
        var index = $"kr_ix_{id}";

        string Json(bool withIndex) => $$"""
            [{ "Schema": "public", "Name": "{{table}}",
               "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false, "PrimaryKey": true },
                            { "Name": "code", "DataType": "INT", "Nullable": false } ]
               {{(withIndex ? $", \"Indexes\": [ {{ \"Name\": \"{index}\", \"IndexColumns\": \"code\" }} ]" : "")}} }]
            """;

        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();
        void Exec(string sql) { cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
        Exec($@"DROP TABLE IF EXISTS ""public"".""{table}""");
        try
        {
            RunTableQuenchProc(cmd, Json(true), productName: product);
            Exec($@"DROP TABLE ""public"".""{table}""");
            RunTableQuenchProc(cmd, Json(false), productName: product);
            cmd.CommandText = $"SELECT COUNT(*) FROM pg_tables WHERE schemaname = 'public' AND tablename = '{table}'";
            Assert.That(Convert.ToInt64(cmd.ExecuteScalar()), Is.EqualTo(1), "Precondition: the table was created again");
            Exec($@"CREATE INDEX ""{index}"" ON ""public"".""{table}"" (code)");

            RunTableQuenchProc(cmd, Json(false), productName: product);

            cmd.CommandText = $"SELECT COUNT(*) FROM pg_indexes WHERE schemaname = 'public' AND tablename = '{table}' AND indexname = '{index}'";
            Assert.That(Convert.ToInt64(cmd.ExecuteScalar()), Is.EqualTo(1),
                "The index added by hand, which the package never declared, was dropped");
        }
        finally
        {
            Exec($@"DROP TABLE IF EXISTS ""public"".""{table}""");
            Exec($@"DELETE FROM ""SchemaSmith"".""ProductOwnership"" WHERE ""ProductName"" = '{product}'");
        }
    }
}

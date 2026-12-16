// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using MySqlConnector;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.IntegrationTests.MariaDb;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MariaDb;

/// <summary>
/// A table declaring <c>IsSystemVersioned: true</c> has to actually deploy WITH SYSTEM VERSIONING, not
/// as an ordinary table.
/// <para>Extraction already reads <c>TABLE_TYPE = 'SYSTEM VERSIONED'</c> back into the package (the
/// round-trip half); this is the write half, closing the gap documented on
/// <see cref="Schema.Domain.MariaDb.MariaDbTable.IsSystemVersioned"/> and exercised by hand in
/// <c>Schema.IntegrationTests.MariaDb.WithoutSystemVersioningTests</c> ("because SchemaSmith cannot").
/// A package extracted from a versioned server and redeployed to a fresh database must produce a
/// versioned table, not silently lose the attribute.</para>
/// <para>MariaDB-only: MySQL has no system versioning at any version.</para>
/// <para>Covers both F1S1 (CREATE a new versioned table) and F1S2 (converge an EXISTING table's
/// versioning in <c>SchemaSmith_ModifiedTableQuench</c> STEP 7.5): ADD SYSTEM VERSIONING when the
/// package newly declares it, a hard refuse-by-name (never DROP -- MariaDB purges row history) when the
/// package stops declaring it on an already-versioned table, and a no-op when declared and deployed
/// already agree.</para>
/// </summary>
[Category("MariaDb")]
[TestFixture]
public class SystemVersioningDeployTests : BaseTableQuenchTests
{
    protected override Platform Platform => Platform.MariaDb;
    protected override string MainDbName => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();

    private const string TableName = "SystemVersionedDeployTarget";

    private static string TableJson() => $$"""
        [{
            "Name": "{{TableName}}",
            "IsSystemVersioned": true,
            "Columns": [
                { "Name": "Id", "DataType": "INT", "Nullable": false },
                { "Name": "Description", "DataType": "VARCHAR(100)", "Nullable": true }
            ],
            "Indexes": [ { "Name": "PRIMARY", "IndexColumns": "Id", "PrimaryKey": true, "Unique": true } ]
        }]
        """;

    private string GetTableType(System.Data.IDbCommand cmd, string tableName = TableName)
    {
        cmd.CommandText = $"SELECT TABLE_TYPE FROM INFORMATION_SCHEMA.TABLES "
                          + $"WHERE TABLE_SCHEMA = '{_mainDb}' AND TABLE_NAME = '{tableName}'";
        return cmd.ExecuteScalar()?.ToString() ?? "";
    }

    // F1S2 (STEP 7.5) convergence: an EXISTING table's declared IsSystemVersioned vs its deployed
    // TABLE_TYPE. Each scenario below uses its own table name (not the F1S1 CREATE-path TableName
    // above) so the three converge scenarios cannot interfere with each other or with the CREATE tests.
    private static string TableJsonFor(string tableName, bool? isSystemVersioned)
    {
        // null omits the property entirely (mirrors a hand-edited package that never mentions it);
        // false declares it explicitly false. Both must be distinguishable in the DROP-refuse test.
        var versionedClause = isSystemVersioned.HasValue
            ? $"\"IsSystemVersioned\": {(isSystemVersioned.Value ? "true" : "false")},"
            : "";
        return $$"""
            [{
                "Name": "{{tableName}}",
                {{versionedClause}}
                "Columns": [
                    { "Name": "Id", "DataType": "INT", "Nullable": false },
                    { "Name": "Description", "DataType": "VARCHAR(100)", "Nullable": true }
                ],
                "Indexes": [ { "Name": "PRIMARY", "IndexColumns": "Id", "PrimaryKey": true, "Unique": true } ]
            }]
            """;
    }

    [Test]
    public void ADeclaredSystemVersionedTableIsCreatedAsSystemVersioned()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.MariaDb).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();

        cmd.CommandText = "SELECT SchemaSmith_SupportsSystemVersioning()";
        if (Convert.ToInt32(cmd.ExecuteScalar()) == 0)
            Assert.Ignore("This server cannot declare system versioning (MariaDB 10.3+), so the clause is "
                          + "deliberately suppressed and there is nothing to verify.");

        cmd.CommandText = $"DROP TABLE IF EXISTS `{TableName}`";
        cmd.ExecuteNonQuery();

        RunTableQuenchProc(cmd, TableJson());

        // Asserted against the catalog rather than against the generated SQL: the point is that the
        // table IS system-versioned, not that a particular statement was emitted.
        Assert.That(GetTableType(cmd), Is.EqualTo("SYSTEM VERSIONED"),
            "A table declaring IsSystemVersioned: true must deploy WITH SYSTEM VERSIONING, not as an "
            + "ordinary table — losing this silently would mean the package's declared history-tracking "
            + "attribute never reaches the database.");

        cmd.CommandText = $"DROP TABLE IF EXISTS `{TableName}`";
        cmd.ExecuteNonQuery();
        conn.Close();
    }

    /// <summary>
    /// Redeploying the same unchanged package is a clean no-op: no error, and the table stays
    /// SYSTEM VERSIONED.
    /// <para>The table is no longer NewTable on redeploy, so F1S1's CREATE path is skipped entirely;
    /// F1S2's STEP 7.5 convergence runs instead and must also no-op, since declared (true) and deployed
    /// (SYSTEM VERSIONED) already agree — see <see cref="RedeployingAnUnchangedSystemVersionedPackageDoesNotReissueAddSystemVersioning"/>
    /// for the converge-step-specific version of this same idempotency guarantee.</para>
    /// </summary>
    [Test]
    public void RedeployingAnUnchangedSystemVersionedPackageIsANoOp()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.MariaDb).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();

        cmd.CommandText = "SELECT SchemaSmith_SupportsSystemVersioning()";
        if (Convert.ToInt32(cmd.ExecuteScalar()) == 0)
            Assert.Ignore("This server cannot declare system versioning (MariaDB 10.3+), so the clause is "
                          + "deliberately suppressed and there is nothing to verify.");

        cmd.CommandText = $"DROP TABLE IF EXISTS `{TableName}`";
        cmd.ExecuteNonQuery();

        RunTableQuenchProc(cmd, TableJson());
        Assert.That(GetTableType(cmd), Is.EqualTo("SYSTEM VERSIONED"), "setup: the table must be created versioned");

        Assert.DoesNotThrow(() => RunTableQuenchProc(cmd, TableJson()),
            "Re-deploying an unchanged package must be a no-op. The table is no longer new on this pass, "
            + "so nothing should attempt to re-issue WITH SYSTEM VERSIONING against an already-versioned table.");

        Assert.That(GetTableType(cmd), Is.EqualTo("SYSTEM VERSIONED"),
            "the table must remain system-versioned after the no-op redeploy");

        cmd.CommandText = $"DROP TABLE IF EXISTS `{TableName}`";
        cmd.ExecuteNonQuery();
        conn.Close();
    }

    /// <summary>
    /// F1S2 ADD converge: an ordinary EXISTING table whose package starts declaring
    /// <c>IsSystemVersioned: true</c> must pick up ADD SYSTEM VERSIONING on the next deploy. Additive
    /// and lossless, so it applies unconditionally (gated only on SchemaSmith_SupportsSystemVersioning())
    /// -- unlike the DROP direction, which refuses.
    /// </summary>
    [Test]
    public void AnExistingOrdinaryTableConvergesToSystemVersionedWhenDeclaredTrue()
    {
        const string table = "SysVerConvergeAdd";

        using var conn = DbConnectionFactory.ForPlatform(Platform.MariaDb).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();

        cmd.CommandText = "SELECT SchemaSmith_SupportsSystemVersioning()";
        if (Convert.ToInt32(cmd.ExecuteScalar()) == 0)
            Assert.Ignore("This server cannot declare system versioning (MariaDB 10.3+), so there is "
                          + "nothing for the converge step to do.");

        cmd.CommandText = $"DROP TABLE IF EXISTS `{table}`";
        cmd.ExecuteNonQuery();

        RunTableQuenchProc(cmd, TableJsonFor(table, isSystemVersioned: null));
        Assert.That(GetTableType(cmd, table), Is.EqualTo("BASE TABLE"), "setup: table must deploy ordinary (no IsSystemVersioned declared)");

        RunTableQuenchProc(cmd, TableJsonFor(table, isSystemVersioned: true));

        // Outcome, not mechanism: assert what the table IS, not that a particular ALTER TABLE
        // statement was emitted.
        Assert.That(GetTableType(cmd, table), Is.EqualTo("SYSTEM VERSIONED"),
            "Redeclaring IsSystemVersioned: true on an existing ordinary table must converge it to "
            + "system-versioned (ALTER TABLE ... ADD SYSTEM VERSIONING) -- an existing table must not be "
            + "stuck ordinary forever just because it predates the declaration.");

        cmd.CommandText = $"DROP TABLE IF EXISTS `{table}`";
        cmd.ExecuteNonQuery();
        conn.Close();
    }

    /// <summary>
    /// F1S2 DROP refuse: once a table is system-versioned, a package that stops declaring
    /// IsSystemVersioned must NOT cause SchemaSmith to DROP SYSTEM VERSIONING -- MariaDB purges the row
    /// history on that DROP, and there is no way to tell "never wanted it" apart from "stopped
    /// declaring it by mistake" from a state diff alone. The quench must fail closed (SIGNAL, refusing
    /// by name) and leave the table's versioning untouched.
    /// </summary>
    [Test]
    public void AnExistingSystemVersionedTableRefusesToDropVersioningWhenNoLongerDeclared()
    {
        const string table = "SysVerConvergeRefuse";

        using var conn = DbConnectionFactory.ForPlatform(Platform.MariaDb).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();

        cmd.CommandText = "SELECT SchemaSmith_SupportsSystemVersioning()";
        if (Convert.ToInt32(cmd.ExecuteScalar()) == 0)
            Assert.Ignore("This server cannot declare system versioning (MariaDB 10.3+), so there is "
                          + "nothing for the refuse guard to protect.");

        cmd.CommandText = $"DROP TABLE IF EXISTS `{table}`";
        cmd.ExecuteNonQuery();

        try
        {
            RunTableQuenchProc(cmd, TableJsonFor(table, isSystemVersioned: true));
            Assert.That(GetTableType(cmd, table), Is.EqualTo("SYSTEM VERSIONED"), "setup: table must be created versioned");

            var ex = Assert.Throws<MySqlException>(() => RunTableQuenchProc(cmd, TableJsonFor(table, isSystemVersioned: false)),
                "Declaring IsSystemVersioned: false (or omitting it) on an already-versioned table must "
                + "refuse rather than silently DROP SYSTEM VERSIONING and purge the row history.");
            Assert.That(ex!.Message, Does.Contain(table),
                $"The refusal must name the offending table so the operator knows what to fix. Message: {ex.Message}");

            Assert.That(GetTableType(cmd, table), Is.EqualTo("SYSTEM VERSIONED"),
                "The data-loss guard must leave the table's versioning untouched -- nothing was dropped.");
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS `{table}`";
            cmd.ExecuteNonQuery();
        }
        conn.Close();
    }

    /// <summary>
    /// F1S2 idempotent converge: redeploying an unchanged versioned package must not re-issue ADD SYSTEM
    /// VERSIONING against a table that is already versioned (STEP 7.5's converge predicate excludes a
    /// deployed TABLE_TYPE that already reads 'SYSTEM VERSIONED'). Distinct from
    /// <see cref="RedeployingAnUnchangedSystemVersionedPackageIsANoOp"/> above, which covers the same
    /// shape for the shared TableName fixture; this one is dedicated to proving STEP 7.5 specifically
    /// (not just the F1S1 CREATE-path skip) no-ops.
    /// </summary>
    [Test]
    public void RedeployingAnUnchangedSystemVersionedPackageDoesNotReissueAddSystemVersioning()
    {
        const string table = "SysVerConvergeIdempotent";

        using var conn = DbConnectionFactory.ForPlatform(Platform.MariaDb).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();

        cmd.CommandText = "SELECT SchemaSmith_SupportsSystemVersioning()";
        if (Convert.ToInt32(cmd.ExecuteScalar()) == 0)
            Assert.Ignore("This server cannot declare system versioning (MariaDB 10.3+), so there is "
                          + "nothing for the converge step to no-op on.");

        cmd.CommandText = $"DROP TABLE IF EXISTS `{table}`";
        cmd.ExecuteNonQuery();

        RunTableQuenchProc(cmd, TableJsonFor(table, isSystemVersioned: true));
        Assert.That(GetTableType(cmd, table), Is.EqualTo("SYSTEM VERSIONED"), "setup: table must be created versioned");

        Assert.DoesNotThrow(() => RunTableQuenchProc(cmd, TableJsonFor(table, isSystemVersioned: true)),
            "Redeploying the same IsSystemVersioned: true declaration against an already-versioned table "
            + "must be a clean no-op -- declared and deployed already agree, so STEP 7.5 must not attempt "
            + "any ALTER.");

        Assert.That(GetTableType(cmd, table), Is.EqualTo("SYSTEM VERSIONED"),
            "the table must remain system-versioned after the no-op redeploy");

        cmd.CommandText = $"DROP TABLE IF EXISTS `{table}`";
        cmd.ExecuteNonQuery();
        conn.Close();
    }

    // MariaDB's grammar puts WITH SYSTEM VERSIONING before PARTITION BY. The CREATE wrote it after, so a table that was
    // both versioned and partitioned failed with a syntax error and could not be deployed at all.
    [Test]
    public void AVersionedPartitionedTable_IsCreatedVersionedAndPartitioned()
    {
        const string table = "SysVerPartitioned";

        using var conn = DbConnectionFactory.ForPlatform(Platform.MariaDb).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();

        cmd.CommandText = "SELECT SchemaSmith_SupportsSystemVersioning()";
        if (Convert.ToInt32(cmd.ExecuteScalar()) == 0)
            Assert.Ignore("This server cannot declare system versioning (MariaDB 10.3+).");

        cmd.CommandText = $"DROP TABLE IF EXISTS `{table}`";
        cmd.ExecuteNonQuery();
        try
        {
            var package = TableJsonFor(table, isSystemVersioned: true).Replace(
                "\"IsSystemVersioned\": true,",
                "\"IsSystemVersioned\": true, \"Partitioning\": { \"Method\": \"HASH\", \"Expression\": \"Id\", \"PartitionCount\": 2 },");
            Assert.That(package, Does.Contain("Partitioning"));
            RunTableQuenchProc(cmd, package);

            var tableType = GetTableType(cmd, table);
            cmd.CommandText = $"SELECT COUNT(*) FROM INFORMATION_SCHEMA.PARTITIONS WHERE TABLE_SCHEMA = '{_mainDb}' AND TABLE_NAME = '{table}' AND PARTITION_NAME IS NOT NULL";
            var partitions = Convert.ToInt32(cmd.ExecuteScalar());
            Assert.Multiple(() =>
            {
                Assert.That(tableType, Is.EqualTo("SYSTEM VERSIONED"));
                Assert.That(partitions, Is.EqualTo(2));
            });
            Assert.DoesNotThrow(() => RunTableQuenchProc(cmd, package), "and it redeploys");
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS `{table}`";
            cmd.ExecuteNonQuery();
        }
        conn.Close();
    }

    // ---- SYSTEM_TIME partitioning (D8 slice 3) -------------------------------------------------------------

    private static string SystemTimePackage(string table, string partitioning) => $$"""
        [{
            "Name": "{{table}}",
            "IsSystemVersioned": true,
            "Partitioning": {{partitioning}},
            "Columns": [ { "Name": "Id", "DataType": "INT", "Nullable": false } ],
            "Indexes": [ { "Name": "PRIMARY", "IndexColumns": "Id", "PrimaryKey": true, "Unique": true } ]
        }]
        """;

    private static int Scalar(System.Data.IDbCommand cmd, string sql)
    {
        cmd.CommandText = sql;
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private string LiveSystemTimeMethod(System.Data.IDbCommand cmd, string table)
    {
        cmd.CommandText = $"SELECT MAX(PARTITION_METHOD) FROM INFORMATION_SCHEMA.PARTITIONS WHERE TABLE_SCHEMA = '{_mainDb}' AND TABLE_NAME = '{table}'";
        return cmd.ExecuteScalar() as string;
    }

    // QUOTE(NULL) is the word NULL, not a NULL, so an interval declared without StartsAt was created with "STARTS NULL" and
    // the engine refused the table ("wrong value for 'STARTS'").
    [Test]
    public void ASystemTimeIntervalWithoutStartsAt_IsCreated()
    {
        const string table = "SysTimeNoStarts";
        using var conn = DbConnectionFactory.ForPlatform(Platform.MariaDb).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        if (Scalar(cmd, "SELECT SchemaSmith_SupportsSystemTimePartitionCount()") == 0)
            Assert.Ignore("This server cannot create SYSTEM_TIME partitioning by interval (MariaDB 10.5+).");
        cmd.CommandText = $"DROP TABLE IF EXISTS `{table}`";
        cmd.ExecuteNonQuery();
        try
        {
            RunTableQuenchProc(cmd, SystemTimePackage(table, """{ "Method": "SYSTEM_TIME", "SystemTime": { "Interval": "1 MONTH" } }"""));

            cmd.CommandText = $"SHOW CREATE TABLE `{_mainDb}`.`{table}`";
            string created;
            using (var reader = cmd.ExecuteReader()) { reader.Read(); created = reader.GetString(1); }
            Assert.Multiple(() =>
            {
                Assert.That(LiveSystemTimeMethod(cmd, table), Is.EqualTo("SYSTEM_TIME"), created);
                Assert.That(created, Does.Contain("INTERVAL 1 MONTH"), created);
            });
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS `{table}`";
            cmd.ExecuteNonQuery();
        }
    }

    // The interval form, as the engine writes it on extraction. Where AUTO or the count form is newer than the server,
    // the table is still created versioned, without what it cannot have, and the loss is recorded.
    [Test]
    public void ASystemTimeIntervalTable_IsCreated_RedeploysAsANoOp_AndDegradesWhereTheServerIsOlder()
    {
        const string table = "SysTimeInterval";
        using var conn = DbConnectionFactory.ForPlatform(Platform.MariaDb).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        if (Scalar(cmd, "SELECT SchemaSmith_SupportsSystemVersioning()") == 0)
            Assert.Ignore("This server cannot declare system versioning (MariaDB 10.3+).");
        var counts = Scalar(cmd, "SELECT SchemaSmith_SupportsSystemTimePartitionCount()") == 1;
        var auto = Scalar(cmd, "SELECT SchemaSmith_SupportsSystemTimeAutoPartitions()") == 1;
        cmd.CommandText = $"DROP TABLE IF EXISTS `{table}`";
        cmd.ExecuteNonQuery();
        var package = SystemTimePackage(table, """{ "Method": "SYSTEM_TIME", "SystemTime": { "Interval": "1 MONTH", "StartsAt": "2026-01-01 00:00:00", "Auto": true } }""");
        try
        {
            cmd.CommandText = "DELETE FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID()";
            cmd.ExecuteNonQuery();
            RunTableQuenchProc(cmd, package);

            cmd.CommandText = "SELECT GROUP_CONCAT(ObjectType) FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID() AND ActionType = 'downgraded' AND ObjectName = '" + table + "'";
            var downgrades = cmd.ExecuteScalar() as string ?? "";
            cmd.CommandText = $"SHOW CREATE TABLE `{_mainDb}`.`{table}`";
            string created;
            using (var reader = cmd.ExecuteReader()) { reader.Read(); created = reader.GetString(1); }
            Assert.Multiple(() =>
            {
                Assert.That(GetTableType(cmd, table), Is.EqualTo("SYSTEM VERSIONED"));
                if (!counts)
                {
                    Assert.That(LiveSystemTimeMethod(cmd, table), Is.Null, created);
                    Assert.That(downgrades, Is.EqualTo("table without its SYSTEM_TIME partitioning"));
                    return;
                }
                Assert.That(LiveSystemTimeMethod(cmd, table), Is.EqualTo("SYSTEM_TIME"), created);
                Assert.That(created, Does.Contain("INTERVAL 1 MONTH STARTS TIMESTAMP'2026-01-01 00:00:00'"), created);
                if (auto)
                {
                    Assert.That(created, Does.Contain(" AUTO"), created);
                    Assert.That(downgrades, Is.Empty);
                }
                else
                {
                    Assert.That(created, Does.Not.Contain(" AUTO"), created);
                    Assert.That(downgrades, Is.EqualTo("SYSTEM_TIME partitioning without AUTO"));
                }
            });

            // A history partition added since -- by the engine under AUTO, or by hand -- is not a change to the package.
            if (counts)
            {
                cmd.CommandText = $"ALTER TABLE `{_mainDb}`.`{table}` ADD PARTITION (PARTITION p_extra HISTORY)";
                cmd.ExecuteNonQuery();
            }
            cmd.CommandText = "DELETE FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID()";
            cmd.ExecuteNonQuery();
            Assert.DoesNotThrow(() => RunTableQuenchProc(cmd, package), "and it redeploys");
            // What the server could not hold is recorded on every deploy, as the versioning is, not only on the first.
            cmd.CommandText = "SELECT GROUP_CONCAT(ObjectType) FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID() AND ActionType = 'downgraded' AND ObjectName = '" + table + "'";
            Assert.That(cmd.ExecuteScalar() as string ?? "", Is.EqualTo(downgrades), "the redeploy records the same downgrade");
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS `{table}`";
            cmd.ExecuteNonQuery();
        }
        conn.Close();
    }

    // The list form, the one MariaDB 10.3 and 10.4 accept: every partition named, HISTORY or CURRENT.
    [Test]
    public void ASystemTimeLimitTableWithAList_IsCreated_RedeploysAsANoOp_AndExtractsTheList()
    {
        const string table = "SysTimeList";
        using var conn = DbConnectionFactory.ForPlatform(Platform.MariaDb).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        if (Scalar(cmd, "SELECT SchemaSmith_SupportsSystemVersioning()") == 0)
            Assert.Ignore("This server cannot declare system versioning (MariaDB 10.3+).");
        cmd.CommandText = $"DROP TABLE IF EXISTS `{table}`";
        cmd.ExecuteNonQuery();
        var package = SystemTimePackage(table, """{ "Method": "SYSTEM_TIME", "SystemTime": { "Limit": 1000 }, "Partitions": [ { "Name": "h1", "Values": "HISTORY" }, { "Name": "h2", "Values": "HISTORY" }, { "Name": "cur", "Values": "CURRENT" } ] }""");
        try
        {
            RunTableQuenchProc(cmd, package);
            cmd.CommandText = $"SELECT GROUP_CONCAT(CONCAT(PARTITION_NAME, ':', COALESCE(PARTITION_DESCRIPTION, 'HISTORY')) ORDER BY PARTITION_ORDINAL_POSITION) FROM INFORMATION_SCHEMA.PARTITIONS WHERE TABLE_SCHEMA = '{_mainDb}' AND TABLE_NAME = '{table}'";
            Assert.That(cmd.ExecuteScalar() as string, Is.EqualTo("h1:HISTORY,h2:HISTORY,cur:CURRENT"));
            Assert.DoesNotThrow(() => RunTableQuenchProc(cmd, package), "and it redeploys");

            cmd.CommandText = $"CALL SchemaSmith_GenerateTableJSON('{_mainDb}', '{table}')";
            var partitioning = Newtonsoft.Json.Linq.JObject.Parse(TransientRetry.Run(() => cmd.ExecuteScalar())?.ToString() ?? "{}")["Partitioning"];
            Assert.Multiple(() =>
            {
                Assert.That((string)partitioning?["Method"], Is.EqualTo("SYSTEM_TIME"), partitioning?.ToString());
                Assert.That(partitioning?["Expression"], Is.Null, "SYSTEM_TIME has no declared expression");
                Assert.That(partitioning?["Partitions"]?.Select(x => $"{x["Name"]}:{x["Values"]}"),
                    Is.EqualTo(new[] { "h1:HISTORY", "h2:HISTORY", "cur:CURRENT" }));
            });

            // History partitions are added as the history grows; one added by hand is not a change to the package.
            cmd.CommandText = $"ALTER TABLE `{_mainDb}`.`{table}` ADD PARTITION (PARTITION h3 HISTORY)";
            cmd.ExecuteNonQuery();
            Assert.DoesNotThrow(() => RunTableQuenchProc(cmd, package), "a history partition added since is not refused");
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS `{table}`";
            cmd.ExecuteNonQuery();
        }
        conn.Close();
    }

    // Partitioning the history differently is repartitioning, and is refused like any other.
    [Test]
    public void ChangingASystemTimeTableToAnotherMethod_IsRefused()
    {
        const string table = "SysTimeRefuse";
        using var conn = DbConnectionFactory.ForPlatform(Platform.MariaDb).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        if (Scalar(cmd, "SELECT SchemaSmith_SupportsSystemVersioning()") == 0)
            Assert.Ignore("This server cannot declare system versioning (MariaDB 10.3+).");
        cmd.CommandText = $"DROP TABLE IF EXISTS `{table}`";
        cmd.ExecuteNonQuery();
        try
        {
            RunTableQuenchProc(cmd, SystemTimePackage(table, """{ "Method": "SYSTEM_TIME", "SystemTime": { "Limit": 1000 }, "Partitions": [ { "Name": "h1", "Values": "HISTORY" }, { "Name": "cur", "Values": "CURRENT" } ] }"""));
            var refused = Assert.Throws<MySqlException>(() => RunTableQuenchProc(cmd, SystemTimePackage(table, """{ "Method": "HASH", "Expression": "Id", "PartitionCount": 2 }""")));
            Assert.That(refused!.Message, Does.Contain("Repartitioning rewrites every row and is refused"));
            Assert.That(LiveSystemTimeMethod(cmd, table), Is.EqualTo("SYSTEM_TIME"), "and nothing changed");
        }
        finally
        {
            cmd.CommandText = "DELETE FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID()";
            cmd.ExecuteNonQuery();
            cmd.CommandText = $"DROP TABLE IF EXISTS `{table}`";
            cmd.ExecuteNonQuery();
        }
        conn.Close();
    }
}

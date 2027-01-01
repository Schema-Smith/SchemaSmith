// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Threading;
using log4net;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json.Linq;
using NSubstitute;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// Table-level features that live in their own procedure, deployed through SchemaQuench's REAL path
/// (<c>Program.Main</c> → <c>DatabaseQuench</c>), not the <c>SchemaSmith.TableQuench</c> SQL wrapper.
/// <para>Every other test of these features calls that wrapper, and the product never does: it runs each table
/// step itself. A step added only to the wrapper therefore passed every test while a real deploy never ran it —
/// CDC (#423), table Change Tracking and FILESTREAM columns (#424), and the below-floor degrade (#425). These
/// tests assert what a user gets from a deploy, so a step the product stops calling fails here.</para>
/// </summary>
public abstract class DeployPathScenarioFixture
{
    protected readonly ILog _errorLog = Substitute.For<ILog>();
    protected readonly ILog _progressLog = Substitute.For<ILog>();
    protected readonly IEnvironment _environment = Substitute.For<IEnvironment>();
    protected string _betweenScript;
    protected string _beforeScript;
    protected string _prerequisiteScript;
    protected string _securityPolicyScript;
    protected string _tableData;
    protected bool _nextDeployFails;

    // A new database costs CREATE DATABASE, sp_cdc_enable_db, a full kindle and a cold plan compile on the first
    // deploy -- most of a scenario. Scenarios differ only in the database setup, the policy and the ingest encoding the
    // forge was kindled with, so one database per combination is reused, and each scenario starts by removing what
    // the previous one left (ResetProbe).
    private readonly Dictionary<(string Setup, string Policy, bool XmlIngest), string> _sharedDatabases = new();

    [OneTimeTearDown]
    public void DropSharedDatabases()
    {
        if (_sharedDatabases.Count == 0) return;
        using var conn = OpenMaster();
        using var cmd = conn.CreateCommand();
        foreach (var db in _sharedDatabases.Values) DropDatabase(cmd, db);
        _sharedDatabases.Clear();
    }

    protected static string CdcTable(bool? enableCdc, bool extraColumn, bool? netChanges = null, bool primaryKey = true,
                                   bool extraColumnC = false, bool uniqueIndex = false, string cdcIndexName = null,
                                   string altUniqueIndexColumn = null, string primaryKeyName = "[PK_DeployProbe]",
                                   string primaryKeyColumns = "[Id]", string clusteredIndexColumn = null,
                                   string tableExtra = "") => $$"""
        { "Schema": "[dbo]", "Name": "[DeployProbe]", {{tableExtra}} {{(enableCdc is { } cdc ? $"\"EnableCDC\": {(cdc ? "true" : "false")}," : "")}}
          {{(netChanges is { } nc ? $"\"CdcSupportsNetChanges\": {(nc ? "true" : "false")}," : "")}}
          {{(cdcIndexName != null ? $"\"CdcIndexName\": \"{cdcIndexName}\"," : "")}}
          "Columns": [
            { "Name": "[Id]", "DataType": "INT", "Nullable": false },
            { "Name": "[A]", "DataType": "INT", "Nullable": true },
            {{(extraColumn ? """{ "Name": "[B]", "DataType": "INT", "Nullable": true },""" : "")}}
            {{(extraColumnC ? """{ "Name": "[C]", "DataType": "INT", "Nullable": true },""" : "")}}
            { "Name": "[Twice]", "DataType": "INT", "Nullable": true, "ComputedExpression": "[A] * 2" }
          ],
          "Indexes": [ {{(clusteredIndexColumn != null ? $"{{ \"Name\": \"[CX_DeployProbe]\", \"IndexColumns\": \"{clusteredIndexColumn}\", \"Clustered\": true }}," : "")}}
                       {{(altUniqueIndexColumn != null ? $"{{ \"Name\": \"[UX_DeployProbe]\", \"IndexColumns\": \"{altUniqueIndexColumn}\", \"Unique\": true }}," : "")}}
                       {{(primaryKey
              ? $"{{ \"Name\": \"{primaryKeyName}\", \"PrimaryKey\": true, \"Unique\": true, \"Clustered\": true, \"IndexColumns\": \"{primaryKeyColumns}\" }}"
              : uniqueIndex
                  ? """{ "Name": "[IX_DeployProbe]", "IndexColumns": "[Id]", "Unique": true }"""
                  : """{ "Name": "[IX_DeployProbe]", "IndexColumns": "[Id]" }""")}} ] }
        """;

    // freshDatabase: the scenario reconfigures the database itself (a Before script that enables CDC or Change
    // Tracking), so a shared one would carry that into the next scenario.
    protected void RunScenario(string prefix, string setupDatabase, Action<Action<string>, string, IDbCommand> body,
                             string templateExtra = "", bool expectFailure = false, string policy = "warn", bool xmlIngest = false,
                             bool expectIncomplete = false, bool freshDatabase = false, bool contained = false, string setupObjects = null)
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"{prefix}_{Guid.NewGuid():N}");
        var key = (setupDatabase ?? "", policy, xmlIngest);

        lock (FactoryContainer.SharedLockObject)
        {
            SetupSharedMocks();
            var config = FactoryContainer.Resolve<IConfigurationRoot>();
            using var conn = OpenMaster();
            using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = 300;
            var savedPath = config["SchemaPackagePath"];
            var savedEncoding = config["Target:CompatEncoding"];
            var savedPolicy = config["Target:UnsupportedFeaturePolicy"];
            var shared = !freshDatabase && !contained && _sharedDatabases.ContainsKey(key);
            var containmentWas = 1;
            var db = shared ? _sharedDatabases[key] : prefix + "_" + Guid.NewGuid().ToString("N")[..12];

            try
            {
                if (shared)
                {
                    conn.ChangeDatabase(db);
                    ResetProbe(cmd);
                }
                else
                {
                    if (contained)
                    {
                        // A partially contained database keeps its catalog in a fixed collation, so its own must differ from it.
                        cmd.CommandText = "SELECT CAST(value_in_use AS INT) FROM sys.configurations WHERE [name] = 'contained database authentication'";
                        containmentWas = Convert.ToInt32(cmd.ExecuteScalar());
                        if (containmentWas == 0) { cmd.CommandText = "EXEC sp_configure 'contained database authentication', 1; RECONFIGURE;"; cmd.ExecuteNonQuery(); }
                        cmd.CommandText = $"CREATE DATABASE [{db}] CONTAINMENT = PARTIAL COLLATE Japanese_CS_AS_KS;";
                    }
                    else
                        cmd.CommandText = $"CREATE DATABASE [{db}] COLLATE {Schema.IntegrationTests.SqlServer.ForeignCollation.For(cmd)};";
                    cmd.ExecuteNonQuery();
                    if (!freshDatabase && !contained) _sharedDatabases[key] = db;
                    conn.ChangeDatabase(db);
                    if (setupDatabase != null) ExecuteWithDeadlockRetry(cmd, setupDatabase);
                    ForgeKindler.KindleTheForge(cmd, Platform.SqlServer, policy: policy);
                }
                // Objects a scenario needs that say nothing about the database itself; ResetProbe removes them again.
                if (setupObjects != null) ExecuteWithDeadlockRetry(cmd, setupObjects);
                config["SchemaPackagePath"] = tempDir;
                // The deploy runs without kindling on the helpers kindled above, so it runs with the policy they were kindled
                // under: a different one is refused (the helpers' stamp covers it).
                config["Target:UnsupportedFeaturePolicy"] = policy;
                // The encoding is chosen during version detection, which SkipKindlingForge also skips.
                if (xmlIngest) config["Target:CompatEncoding"] = "legacy";

                body(tableJson =>
                {
                    WritePackage(tempDir, db, tableJson, templateExtra, _betweenScript, _beforeScript, _prerequisiteScript, _securityPolicyScript, _tableData);
                    _environment.ClearReceivedCalls();
                    var reportBase = Path.Join(tempDir, "summary");
                    if (expectIncomplete) _environment.CommandLine.Returns($"SchemaQuench.exe --report:{reportBase}");
                    Program.Main(xmlIngest ? [] : ["SkipKindlingForge"]);
                    if (expectIncomplete) _environment.CommandLine.Returns("");
                    var fails = expectFailure || _nextDeployFails;
                    _nextDeployFails = false;
                    if (fails) _environment.Received().Exit(Arg.Is<int>(code => code != 0));
                    else if (expectIncomplete)
                    {
                        _environment.Received(1).Exit(1);
                        _environment.DidNotReceive().Exit(Arg.Is<int>(code => code > 1));
                        var summary = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(reportBase + ".json"));
                        Assert.That(summary.SelectToken("run.outcome")?.ToString(), Is.EqualTo("Incomplete"),
                            "a run that downgraded a feature must say Incomplete in its summary, not only in its exit code");
                    }
                    else _environment.DidNotReceive().Exit(Arg.Is<int>(code => code != 0));
                }, db, cmd);
            }
            finally
            {
                config["SchemaPackagePath"] = savedPath;
                config["Target:CompatEncoding"] = savedEncoding;
                config["Target:UnsupportedFeaturePolicy"] = savedPolicy;
                if (freshDatabase || contained) DropDatabase(cmd, db);
                // Left on: fixtures in other shard processes create contained databases too, and switching it off under them fails both.
                conn.Close();
                LogFactory.Clear();
                FactoryContainer.Unregister<IEnvironment>();
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); }
                catch (IOException) { /* a held log handle must not fail a passing test */ }
            }
        }
    }

    protected static IDbConnection OpenMaster()
    {
        var config = FactoryContainer.Resolve<IConfigurationRoot>();
        var connProps = ConnectionString.ReadProperties(config, "Target:ConnectionProperties");
        var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(
            ConnectionString.Build(Platform.SqlServer, config["Target:Server"], "master",
                config["Target:User"], config["Target:Password"], config["Target:Port"], connProps));
        conn.Open();
        return conn;
    }

    private static void DropDatabase(IDbCommand cmd, string db)
    {
        try
        {
            cmd.Connection!.ChangeDatabase("master");
            Schema.IntegrationTests.SqlServer.TestDatabaseDrop.Drop(cmd, db);
        }
        // Cleanup must not fail the test, but a database it leaves behind keeps running (a CDC capture job), so say so.
        catch (DbException e) { TestContext.Progress.WriteLine($"WARNING: test database {db} was not dropped: {e.Message}"); }
        catch (InvalidOperationException e) { TestContext.Progress.WriteLine($"WARNING: test database {db} was not dropped: {e.Message}"); }
    }

    // Everything a scenario can leave in a shared database: the probe table with its capture instances, Change Tracking
    // and history table, and SchemaSmith's own per-object state, so the next scenario deploys as if into a new one.
    // Run at the start rather than the end, so a scenario that failed half-way cannot leak into the next.
    private static void ResetProbe(IDbCommand cmd) => ExecuteWithDeadlockRetry(cmd, """
        IF CONVERT(INT, SERVERPROPERTY('ProductMajorVersion')) >= 13
            EXEC(N'IF OBJECT_ID(N''sec.ProbePolicy'') IS NOT NULL DROP SECURITY POLICY sec.ProbePolicy;
                   IF OBJECT_ID(N''sec.HandMade'') IS NOT NULL DROP SECURITY POLICY sec.HandMade;');
        IF EXISTS (SELECT 1 FROM sys.tables WHERE [object_id] = OBJECT_ID('dbo.DeployProbe') AND is_tracked_by_cdc = 1)
            EXEC sys.sp_cdc_disable_table @source_schema = N'dbo', @source_name = N'DeployProbe', @capture_instance = N'all';
        IF EXISTS (SELECT 1 FROM sys.change_tracking_tables WHERE [object_id] = OBJECT_ID('dbo.DeployProbe'))
            ALTER TABLE dbo.DeployProbe DISABLE CHANGE_TRACKING;
        IF EXISTS (SELECT 1 FROM sys.tables WHERE [object_id] = OBJECT_ID('dbo.DeployProbe') AND temporal_type = 2)
            ALTER TABLE dbo.DeployProbe SET (SYSTEM_VERSIONING = OFF);
        IF OBJECT_ID('dbo.DeployProbe') IS NOT NULL DROP TABLE dbo.DeployProbe;
        IF OBJECT_ID('dbo.DeployProbe_Archive') IS NOT NULL DROP TABLE dbo.DeployProbe_Archive;
        IF OBJECT_ID('sec.fn_rep') IS NOT NULL DROP FUNCTION sec.fn_rep;
        IF SCHEMA_ID('sec') IS NOT NULL DROP SCHEMA sec;
        IF OBJECT_ID('sales.Customer') IS NOT NULL DROP TABLE sales.Customer;
        IF SCHEMA_ID('sales') IS NOT NULL DROP SCHEMA sales;
        IF OBJECT_ID('dbo.ProbePerson') IS NOT NULL DROP TABLE dbo.ProbePerson;
        IF OBJECT_ID('dbo.ProbeCity') IS NOT NULL DROP TABLE dbo.ProbeCity;
        IF CONVERT(INT, SERVERPROPERTY('ProductMajorVersion')) >= 13
            EXEC(N'IF EXISTS (SELECT 1 FROM sys.column_encryption_keys WHERE [name] = N''CEK_Deploy'') DROP COLUMN ENCRYPTION KEY [CEK_Deploy];
                   IF EXISTS (SELECT 1 FROM sys.column_master_keys WHERE [name] = N''CMK_Deploy'') DROP COLUMN MASTER KEY [CMK_Deploy];');
        DELETE SchemaSmith.ChangeAudit;
        DELETE SchemaSmith.ExpressionMap;
        DELETE SchemaSmith.ProductOwnership;
        DELETE SchemaSmith.CompletedMigrationScripts;
        """);

    // sp_cdc_enable_db writes database-wide replication metadata and can be chosen as a deadlock victim against a
    // sibling fixture's DDL; retrying is what the CDC fixture does for the same reason.
    protected static void ExecuteWithDeadlockRetry(IDbCommand cmd, string sql)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                cmd.CommandText = sql;
                cmd.ExecuteNonQuery();
                return;
            }
            catch (DbException e) when (e.Message.Contains("deadlock victim", StringComparison.OrdinalIgnoreCase))
            {
                Thread.Sleep(1000);
            }
        }
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    // The warnings the last deploy logged about the probe table's capture or tracking.
    protected string[] TrackingWarnings() => _progressLog.ReceivedCalls()
        .Where(c => c.GetMethodInfo().Name == nameof(ILog.Warn))
        .Select(c => c.GetArguments()[0]?.ToString() ?? "")
        .Where(m => m.Contains("DeployProbe", StringComparison.Ordinal) && (m.Contains("change data capture", StringComparison.Ordinal) || m.Contains("change tracking", StringComparison.Ordinal)))
        .Select(m => m[Math.Max(m.IndexOf("Switching", StringComparison.Ordinal), Math.Max(0, m.IndexOf("Resetting", StringComparison.Ordinal)))..])
        .ToArray();

    protected void Preview(Action deploy)
    {
        var config = FactoryContainer.Resolve<IConfigurationRoot>();
        config["WhatIfONLY"] = "true";
        try { deploy(); }
        finally { config["WhatIfONLY"] = "false"; }
    }

    protected static bool IsTrackedByCdc(IDbCommand cmd)
    {
        cmd.CommandText = "SELECT is_tracked_by_cdc FROM sys.tables WHERE [object_id] = OBJECT_ID('dbo.DeployProbe')";
        return Convert.ToBoolean(cmd.ExecuteScalar());
    }

    private static void WritePackage(string dir, string db, string tableJson, string templateExtra = "", string betweenScript = null,
                                     string beforeScript = null, string prerequisiteScript = null, string securityPolicyScript = null,
                                     string tableData = null)
    {
        var tables = Path.Join(dir, "Templates", "Main", "Tables");
        Directory.CreateDirectory(tables);
        var between = Path.Join(dir, "Templates", "Main", "Between");
        if (Directory.Exists(between)) Directory.Delete(between, true);
        var folders = "";
        if (betweenScript != null)
        {
            Directory.CreateDirectory(between);
            File.WriteAllText(Path.Join(between, "Fail.sql"), betweenScript);
            folders = "{ \"FolderPath\": \"Between\", \"QuenchSlot\": \"BetweenTablesAndKeys\" }";
        }
        var before = Path.Join(dir, "Templates", "Main", "Before");
        if (Directory.Exists(before)) Directory.Delete(before, true);
        if (beforeScript != null)
        {
            Directory.CreateDirectory(before);
            File.WriteAllText(Path.Join(before, "Prepare.sql"), beforeScript);
            folders += (folders.Length > 0 ? ", " : "") + "{ \"FolderPath\": \"Before\", \"QuenchSlot\": \"Before\" }";
        }
        var prerequisites = Path.Join(dir, "Templates", "Main", "Prerequisites");
        if (Directory.Exists(prerequisites)) Directory.Delete(prerequisites, true);
        if (prerequisiteScript != null)
        {
            Directory.CreateDirectory(prerequisites);
            File.WriteAllText(Path.Join(prerequisites, "AlwaysEncryptedKeys.sql"), prerequisiteScript);
            folders = "{ \"FolderPath\": \"Prerequisites\", \"QuenchSlot\": \"Objects\" }" + (folders.Length > 0 ? ", " : "") + folders;
        }
        var policies = Path.Join(dir, "Templates", "Main", "SecurityPolicies");
        if (Directory.Exists(policies)) Directory.Delete(policies, true);
        if (securityPolicyScript != null)
        {
            Directory.CreateDirectory(policies);
            File.WriteAllText(Path.Join(policies, "sec.ProbePolicy.sql"), securityPolicyScript);
            folders += (folders.Length > 0 ? ", " : "") + "{ \"FolderPath\": \"SecurityPolicies\", \"QuenchSlot\": \"AfterTablesObjects\", \"ObjectType\": \"SecurityPolicies\" }";
        }
        File.WriteAllText(Path.Join(dir, "Product.json"),
            "{ \"Name\": \"DeployPathProbe\", \"ValidationScript\": \"SELECT CAST(1 AS BIT)\", \"TemplateOrder\": [\"Main\"], "
            + "\"ScriptTokens\": {}, \"ScriptFolders\": [], \"Platform\": \"SqlServer\" }");
        File.WriteAllText(Path.Join(dir, "Templates", "Main", "Template.json"),
            "{ \"Name\": \"Main\", \"DatabaseIdentificationScript\": "
            + $"\"SELECT [name] FROM sys.databases WHERE [name] = '{db}'\", \"ScriptFolders\": [{folders}]{templateExtra} }}");
        var dataFile = Path.Join(dir, "Templates", "Main", "DeployProbe.tabledata");
        if (tableData != null) File.WriteAllText(dataFile, tableData);
        else if (File.Exists(dataFile)) File.Delete(dataFile);
        File.WriteAllText(Path.Join(tables, "dbo.DeployProbe.json"), tableJson);
    }

    private void SetupSharedMocks()
    {
        _progressLog.ClearReceivedCalls();
        _errorLog.ClearReceivedCalls();
        _environment.ClearReceivedCalls();
        _betweenScript = null;
        _beforeScript = null;
        _prerequisiteScript = null;
        _securityPolicyScript = null;
        _tableData = null;
        _nextDeployFails = false;
        FactoryContainer.Register(_environment);
        LogFactory.Register("ErrorLog", _errorLog);
        LogFactory.Register("ProgressLog", _progressLog);
    }
}

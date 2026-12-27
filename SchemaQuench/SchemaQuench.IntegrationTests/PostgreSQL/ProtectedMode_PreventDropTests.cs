// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using log4net;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Schema.DataAccess;
using Schema.Domain;
using Schema.IntegrationTests;
using Schema.Isolators;
using Schema.Utility;
using System;
using System.IO;
using System.Linq;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

// Verifies the environment-level no-drop protection tier (env PreventDrop). When on, the environment
// never drops an object for being ABSENT from the product: an unprotected table removed from the
// package survives (unlike the sticky per-table case, nothing here is individually marked), the run
// completes normally (exit 0, no abort), and the suppressed drop is itemized in the deployment
// summary's PreventDrop manifest.
[Category("PostgreSQL")]
public class ProtectedMode_PreventDropTests
{
    private readonly ILog _errorLog = Substitute.For<ILog>();
    private readonly ILog _progressLog = Substitute.For<ILog>();
    private readonly IEnvironment _environment = Substitute.For<IEnvironment>();
    private readonly string _connectionString;
    private readonly string _mainDb;

    public ProtectedMode_PreventDropTests()
    {
        var config = FactoryContainer.Resolve<IConfigurationRoot>();
        var connProps = ConnectionString.ReadProperties(config, "Target:ConnectionProperties");
        _connectionString = ConnectionString.Build(Platform.PostgreSQL, config["Target:Server"], "postgres",
            config["Target:User"], config["Target:Password"], config["Target:Port"], connProps);
        _mainDb = config["ScriptTokens:MainDB"];
    }

    [Test]
    public void ProtectedMode_RemovedTable_NotDropped_ManifestLists_Exit0()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"ProtMode_Skip_{Guid.NewGuid():N}");

        lock (FactoryContainer.SharedLockObject)
        {
            SetupSharedMocks();
            CopyFixtureTo(tempDir);

            using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
            conn.Open();
            conn.ChangeDatabase(_mainDb);
            using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = 300;

            try
            {
                FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = tempDir;
                RunSchemaQuench();
                Assert.That(TableExists(cmd, "RemovableTable"), Is.True, "Setup: RemovableTable should exist.");

                File.Delete(Path.Join(tempDir, "Templates", "Main", "Tables", "public.RemovableTable.json"));

                FactoryContainer.Resolve<IConfigurationRoot>()["PreventDrop"] = "true";
                _environment.ClearReceivedCalls();
                RunSchemaQuench();

                _environment.DidNotReceive().Exit(2);
                _environment.DidNotReceive().Exit(3);
                Assert.Multiple(() =>
                {
                    Assert.That(TableExists(cmd, "RemovableTable"), Is.True,
                        "Protected environment must NOT drop RemovableTable for being absent from the product.");
                    Assert.That(TableExists(cmd, "KeeperTable"), Is.True, "KeeperTable stays in the package and must survive.");
                });

                var manifest = ReadWouldDropNames();
                Assert.That(manifest.Any(n => n.Contains("RemovableTable")), Is.True,
                    $"PreventDrop manifest must list the suppressed RemovableTable drop. Manifest: [{string.Join(", ", manifest)}]");
            }
            finally
            {
                FactoryContainer.Resolve<IConfigurationRoot>()["PreventDrop"] = string.Empty;
                DropTablesAndCleanup(cmd);
                conn.Close();
                FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = string.Empty;
                Directory.Delete(tempDir, true);
                LogFactory.Clear();
                FactoryContainer.Unregister<IEnvironment>();
            }
        }
    }

    [Test]
    public void ProtectedMode_NothingRemoved_EmptyManifest_Exit0()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"ProtMode_Empty_{Guid.NewGuid():N}");

        lock (FactoryContainer.SharedLockObject)
        {
            SetupSharedMocks();
            CopyFixtureTo(tempDir);

            using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
            conn.Open();
            conn.ChangeDatabase(_mainDb);
            using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = 300;

            try
            {
                FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = tempDir;
                RunSchemaQuench();

                FactoryContainer.Resolve<IConfigurationRoot>()["PreventDrop"] = "true";
                _environment.ClearReceivedCalls();
                RunSchemaQuench();

                _environment.DidNotReceive().Exit(2);
                _environment.DidNotReceive().Exit(3);
                Assert.Multiple(() =>
                {
                    Assert.That(TableExists(cmd, "RemovableTable"), Is.True, "Nothing removed — all tables survive.");
                    Assert.That(ReadWouldDropNames(), Is.Empty,
                        "Protection on but nothing suppressed — the manifest must be empty.");
                });
            }
            finally
            {
                FactoryContainer.Resolve<IConfigurationRoot>()["PreventDrop"] = string.Empty;
                DropTablesAndCleanup(cmd);
                conn.Close();
                FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = string.Empty;
                Directory.Delete(tempDir, true);
                LogFactory.Clear();
                FactoryContainer.Unregister<IEnvironment>();
            }
        }
    }

    [Test]
    public void ProtectedMode_RemovedColumn_NotDropped_ManifestLists_Exit0()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"ProtMode_Col_{Guid.NewGuid():N}");

        lock (FactoryContainer.SharedLockObject)
        {
            SetupSharedMocks();
            CopyFixtureTo(tempDir);

            using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
            conn.Open();
            conn.ChangeDatabase(_mainDb);
            using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = 300;

            try
            {
                FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = tempDir;
                RunSchemaQuench();
                Assert.That(ColumnExists(cmd, "KeeperTable", "Notes"), Is.True, "Setup: KeeperTable.Notes should exist.");

                RemoveColumnFromTable(Path.Join(tempDir, "Templates", "Main", "Tables", "public.KeeperTable.json"), "Notes");

                FactoryContainer.Resolve<IConfigurationRoot>()["PreventDrop"] = "true";
                _environment.ClearReceivedCalls();
                RunSchemaQuench();

                _environment.DidNotReceive().Exit(2);
                _environment.DidNotReceive().Exit(3);
                Assert.That(ColumnExists(cmd, "KeeperTable", "Notes"), Is.True,
                    "Protected environment must NOT drop the Notes column for being absent from the product.");

                var manifest = ReadWouldDropNames();
                Assert.That(manifest.Any(n => n.Contains("Notes")), Is.True,
                    $"PreventDrop manifest must list the suppressed Notes column drop. Manifest: [{string.Join(", ", manifest)}]");
            }
            finally
            {
                FactoryContainer.Resolve<IConfigurationRoot>()["PreventDrop"] = string.Empty;
                DropTablesAndCleanup(cmd);
                conn.Close();
                FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = string.Empty;
                Directory.Delete(tempDir, true);
                LogFactory.Clear();
                FactoryContainer.Unregister<IEnvironment>();
            }
        }
    }

    [Test]
    public void ProtectedMode_RemovedCheckConstraint_NotDropped_ManifestLists_Exit0()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"ProtMode_Chk_{Guid.NewGuid():N}");

        lock (FactoryContainer.SharedLockObject)
        {
            SetupSharedMocks();
            CopyFixtureTo(tempDir);

            using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
            conn.Open();
            conn.ChangeDatabase(_mainDb);
            using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = 300;

            try
            {
                FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = tempDir;
                RunSchemaQuench();
                Assert.That(CheckConstraintExists(cmd, "CK_KeeperTable_Id"), Is.True, "Setup: check constraint should exist.");

                RemoveCheckConstraints(Path.Join(tempDir, "Templates", "Main", "Tables", "public.KeeperTable.json"));

                FactoryContainer.Resolve<IConfigurationRoot>()["PreventDrop"] = "true";
                _environment.ClearReceivedCalls();
                RunSchemaQuench();

                _environment.DidNotReceive().Exit(2);
                _environment.DidNotReceive().Exit(3);
                var manifest = ReadWouldDropNames();
                Assert.Multiple(() =>
                {
                    Assert.That(CheckConstraintExists(cmd, "CK_KeeperTable_Id"), Is.True,
                        "Protected environment must NOT drop the table-level check for being absent from the product.");
                    Assert.That(manifest.Any(n => n.Contains("CK_KeeperTable_Id")), Is.True,
                        $"Manifest must list the suppressed table-level check. Manifest: [{string.Join(", ", manifest)}]");
                    Assert.That(CheckConstraintExists(cmd, "CK_KeeperTable_IdPos"), Is.True,
                        "Protected environment must NOT drop a single-column NAMED check for being absent from the product.");
                    Assert.That(manifest.Any(n => n.Contains("CK_KeeperTable_IdPos")), Is.True,
                        $"Manifest must list the suppressed single-column named check. Manifest: [{string.Join(", ", manifest)}]");
                });
            }
            finally
            {
                FactoryContainer.Resolve<IConfigurationRoot>()["PreventDrop"] = string.Empty;
                DropTablesAndCleanup(cmd);
                conn.Close();
                FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = string.Empty;
                Directory.Delete(tempDir, true);
                LogFactory.Clear();
                FactoryContainer.Unregister<IEnvironment>();
            }
        }
    }

    [Test]
    public void ProtectedMode_RemovedIndex_NotDropped_ManifestLists_Exit0()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"ProtMode_Idx_{Guid.NewGuid():N}");
        lock (FactoryContainer.SharedLockObject)
        {
            SetupSharedMocks();
            CopyFixtureTo(tempDir);
            using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
            conn.Open(); conn.ChangeDatabase(_mainDb);
            using var cmd = conn.CreateCommand(); cmd.CommandTimeout = 300;
            try
            {
                FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = tempDir;
                RunSchemaQuench();
                Assert.That(IndexExists(cmd, "IX_KeeperTable_Notes"), Is.True, "Setup: index should exist.");

                RemoveIndexFromTable(Path.Join(tempDir, "Templates", "Main", "Tables", "public.KeeperTable.json"), "IX_KeeperTable_Notes");

                FactoryContainer.Resolve<IConfigurationRoot>()["PreventDrop"] = "true";
                _environment.ClearReceivedCalls();
                RunSchemaQuench();

                _environment.DidNotReceive().Exit(2);
                _environment.DidNotReceive().Exit(3);
                Assert.That(IndexExists(cmd, "IX_KeeperTable_Notes"), Is.True,
                    "Protected environment must NOT drop the index for being absent from the product.");
                var manifest = ReadWouldDropNames();
                Assert.That(manifest.Any(n => n.Contains("IX_KeeperTable_Notes")), Is.True,
                    $"PreventDrop manifest must list the suppressed index drop. Manifest: [{string.Join(", ", manifest)}]");
            }
            finally
            {
                FactoryContainer.Resolve<IConfigurationRoot>()["PreventDrop"] = string.Empty;
                DropTablesAndCleanup(cmd); conn.Close();
                FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = string.Empty;
                Directory.Delete(tempDir, true); LogFactory.Clear(); FactoryContainer.Unregister<IEnvironment>();
            }
        }
    }

    [Test]
    public void ProtectedMode_ModifiedIndex_IsRecreated_NotInManifest()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"ProtMode_IdxMod_{Guid.NewGuid():N}");
        lock (FactoryContainer.SharedLockObject)
        {
            SetupSharedMocks();
            CopyFixtureTo(tempDir);
            using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
            conn.Open(); conn.ChangeDatabase(_mainDb);
            using var cmd = conn.CreateCommand(); cmd.CommandTimeout = 300;
            try
            {
                FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = tempDir;
                RunSchemaQuench();
                Assert.That(IndexExists(cmd, "IX_KeeperTable_Notes"), Is.True, "Setup: index should exist.");

                ModifyIndexColumns(Path.Join(tempDir, "Templates", "Main", "Tables", "public.KeeperTable.json"), "IX_KeeperTable_Notes", "Id");

                FactoryContainer.Resolve<IConfigurationRoot>()["PreventDrop"] = "true";
                _environment.ClearReceivedCalls();
                RunSchemaQuench();

                _environment.DidNotReceive().Exit(2);
                _environment.DidNotReceive().Exit(3);
                Assert.Multiple(() =>
                {
                    Assert.That(IndexExists(cmd, "IX_KeeperTable_Notes"), Is.True,
                        "A modified index must still be recreated under protection (transient drop-recreate is allowed).");
                    Assert.That(ReadWouldDropNames().Any(n => n.Contains("IX_KeeperTable_Notes")), Is.False,
                        "A MODIFIED (for-change) index drop must NOT appear in the PreventDrop manifest — only by-absence drops do.");
                });
            }
            finally
            {
                FactoryContainer.Resolve<IConfigurationRoot>()["PreventDrop"] = string.Empty;
                DropTablesAndCleanup(cmd); conn.Close();
                FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = string.Empty;
                Directory.Delete(tempDir, true); LogFactory.Clear(); FactoryContainer.Unregister<IEnvironment>();
            }
        }
    }

    private static void RemoveIndexFromTable(string tableJsonPath, string indexName)
    {
        var root = JObject.Parse(File.ReadAllText(tableJsonPath));
        ((JArray)root["Indexes"]!).First(i => (string)i["Name"]! == indexName).Remove();
        File.WriteAllText(tableJsonPath, root.ToString());
    }

    private static void ModifyIndexColumns(string tableJsonPath, string indexName, string newColumns)
    {
        var root = JObject.Parse(File.ReadAllText(tableJsonPath));
        ((JArray)root["Indexes"]!).First(i => (string)i["Name"]! == indexName)["IndexColumns"] = newColumns;
        File.WriteAllText(tableJsonPath, root.ToString());
    }

    private static bool IndexExists(System.Data.IDbCommand cmd, string indexName)
    {
        cmd.CommandText = $"SELECT EXISTS(SELECT 1 FROM pg_indexes WHERE schemaname = 'public' AND indexname = '{indexName}')";
        return (bool)cmd.ExecuteScalar()!;
    }

    [Test]
    public void ProtectedMode_ModifiedCheckConstraint_IsRecreated_NotInManifest()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"ProtMode_ChkMod_{Guid.NewGuid():N}");
        lock (FactoryContainer.SharedLockObject)
        {
            SetupSharedMocks();
            CopyFixtureTo(tempDir);
            using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
            conn.Open(); conn.ChangeDatabase(_mainDb);
            using var cmd = conn.CreateCommand(); cmd.CommandTimeout = 300;
            try
            {
                FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = tempDir;
                RunSchemaQuench();
                Assert.That(CheckConstraintExists(cmd, "CK_KeeperTable_IdPos"), Is.True, "Setup: single-column check should exist.");

                ModifyCheckExpression(Path.Join(tempDir, "Templates", "Main", "Tables", "public.KeeperTable.json"), "CK_KeeperTable_IdPos", "\"Id\" >= 0");

                FactoryContainer.Resolve<IConfigurationRoot>()["PreventDrop"] = "true";
                _environment.ClearReceivedCalls();
                RunSchemaQuench();

                _environment.DidNotReceive().Exit(2);
                _environment.DidNotReceive().Exit(3);
                Assert.Multiple(() =>
                {
                    Assert.That(CheckConstraintExists(cmd, "CK_KeeperTable_IdPos"), Is.True,
                        "A modified check must still be recreated under protection (transient drop-recreate is allowed).");
                    Assert.That(ReadWouldDropNames().Any(n => n.Contains("CK_KeeperTable_IdPos")), Is.False,
                        "A MODIFIED check must NOT appear in the manifest — only by-absence removals do.");
                });
            }
            finally
            {
                FactoryContainer.Resolve<IConfigurationRoot>()["PreventDrop"] = string.Empty;
                DropTablesAndCleanup(cmd); conn.Close();
                FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = string.Empty;
                Directory.Delete(tempDir, true); LogFactory.Clear(); FactoryContainer.Unregister<IEnvironment>();
            }
        }
    }

    private static void RemoveCheckConstraints(string tableJsonPath)
    {
        var root = JObject.Parse(File.ReadAllText(tableJsonPath));
        root.Remove("CheckConstraints");
        File.WriteAllText(tableJsonPath, root.ToString());
    }

    private static void ModifyCheckExpression(string tableJsonPath, string checkName, string newExpression)
    {
        var root = JObject.Parse(File.ReadAllText(tableJsonPath));
        ((JArray)root["CheckConstraints"]!).First(c => (string)c["Name"]! == checkName)["Expression"] = newExpression;
        File.WriteAllText(tableJsonPath, root.ToString());
    }

    private static bool CheckConstraintExists(System.Data.IDbCommand cmd, string checkName)
    {
        cmd.CommandText = $"SELECT EXISTS(SELECT 1 FROM pg_constraint WHERE conname = '{checkName}')";
        return (bool)cmd.ExecuteScalar()!;
    }

    private static void RemoveColumnFromTable(string tableJsonPath, string columnName)
    {
        var root = JObject.Parse(File.ReadAllText(tableJsonPath));
        var columns = (JArray)root["Columns"]!;
        columns.First(c => (string)c["Name"]! == columnName).Remove();
        File.WriteAllText(tableJsonPath, root.ToString());
    }

    private static bool ColumnExists(System.Data.IDbCommand cmd, string tableName, string columnName)
    {
        cmd.CommandText = $"SELECT EXISTS(SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = '{tableName}' AND column_name = '{columnName}')";
        return (bool)cmd.ExecuteScalar()!;
    }

    // #840: a materialized view the template no longer declares (while it declares another), an index removed from a
    // materialized view still declared, and a CHECK removed from a domain type are kept under protection and listed.
    [Test]
    public void ProtectedMode_RemovedMaterializedViewViewIndexAndDomainCheck_NotDropped_ManifestLists_Exit0()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"ProtMode_MvDomain_{Guid.NewGuid():N}");

        lock (FactoryContainer.SharedLockObject)
        {
            SetupSharedMocks();
            CopyFixtureTo(tempDir);
            var template = Path.Join(tempDir, "Templates", "Main");
            var views = Path.Join(template, "Materialized Views");
            var domains = Path.Join(template, "Domain Types");
            Directory.CreateDirectory(views);
            Directory.CreateDirectory(domains);
            File.WriteAllText(Path.Join(views, "public.pm_keep.json"), MatView("pm_keep", secondIndex: true));
            File.WriteAllText(Path.Join(views, "public.pm_gone.json"), MatView("pm_gone", secondIndex: false));
            File.WriteAllText(Path.Join(domains, "public.pm_code.json"), Domain(secondCheck: true));

            using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
            conn.Open();
            conn.ChangeDatabase(_mainDb);
            using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = 300;

            try
            {
                FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = tempDir;
                RunSchemaQuench();
                Assert.Multiple(() =>
                {
                    Assert.That(Count(cmd, "SELECT COUNT(*) FROM pg_matviews WHERE schemaname = 'public' AND matviewname = 'pm_gone'"), Is.EqualTo(1), "Setup: pm_gone");
                    Assert.That(Count(cmd, "SELECT COUNT(*) FROM pg_indexes WHERE schemaname = 'public' AND indexname = 'ix_pm_keep_notes'"), Is.EqualTo(1), "Setup: the view index");
                    Assert.That(Count(cmd, "SELECT COUNT(*) FROM pg_constraint WHERE conname = 'pm_code_short'"), Is.EqualTo(1), "Setup: the domain check");
                });

                File.Delete(Path.Join(views, "public.pm_gone.json"));
                File.WriteAllText(Path.Join(views, "public.pm_keep.json"), MatView("pm_keep", secondIndex: false));
                File.WriteAllText(Path.Join(domains, "public.pm_code.json"), Domain(secondCheck: false));

                FactoryContainer.Resolve<IConfigurationRoot>()["PreventDrop"] = "true";
                _environment.ClearReceivedCalls();
                RunSchemaQuench();

                _environment.DidNotReceive().Exit(2);
                _environment.DidNotReceive().Exit(3);
                var manifest = ReadWouldDropNames();
                Assert.Multiple(() =>
                {
                    Assert.That(Count(cmd, "SELECT COUNT(*) FROM pg_matviews WHERE schemaname = 'public' AND matviewname = 'pm_gone'"), Is.EqualTo(1),
                        "A protected environment must not drop a materialized view for being absent from the template.");
                    Assert.That(Count(cmd, "SELECT COUNT(*) FROM pg_indexes WHERE schemaname = 'public' AND indexname = 'ix_pm_keep_notes'"), Is.EqualTo(1),
                        "A protected environment must not drop an index removed from a declared materialized view.");
                    Assert.That(Count(cmd, "SELECT COUNT(*) FROM pg_constraint WHERE conname = 'pm_code_short'"), Is.EqualTo(1),
                        "A protected environment must not drop a CHECK removed from a domain type.");
                    Assert.That(manifest, Has.Some.Contains("pm_gone"), $"The manifest lists the kept view. Manifest: [{string.Join(", ", manifest)}]");
                    Assert.That(manifest, Has.Some.Contains("ix_pm_keep_notes"), $"The manifest lists the kept view index. Manifest: [{string.Join(", ", manifest)}]");
                    Assert.That(manifest, Has.Some.Contains("pm_code_short"), $"The manifest lists the kept domain check. Manifest: [{string.Join(", ", manifest)}]");
                });
            }
            finally
            {
                FactoryContainer.Resolve<IConfigurationRoot>()["PreventDrop"] = string.Empty;
                cmd.CommandText = "DROP MATERIALIZED VIEW IF EXISTS public.pm_keep; DROP MATERIALIZED VIEW IF EXISTS public.pm_gone; DROP DOMAIN IF EXISTS public.pm_code;";
                cmd.ExecuteNonQuery();
                DropTablesAndCleanup(cmd);
                conn.Close();
                FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = string.Empty;
                Directory.Delete(tempDir, true);
                LogFactory.Clear();
                FactoryContainer.Unregister<IEnvironment>();
            }
        }
    }

    // #841: a SchemaShears patch sets DropViewsRemovedFromProduct and DropIndexesRemovedFromProduct false in its
    // Product.json, so a materialized view it does not carry, and an index removed from one it does, stay.
    [Test]
    public void WithTheProductsViewAndIndexDropsOff_ARemovedMaterializedViewAndItsRemovedIndex_AreKept()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"ProtMode_MvFlags_{Guid.NewGuid():N}");

        lock (FactoryContainer.SharedLockObject)
        {
            SetupSharedMocks();
            CopyFixtureTo(tempDir);
            var views = Path.Join(tempDir, "Templates", "Main", "Materialized Views");
            Directory.CreateDirectory(views);
            File.WriteAllText(Path.Join(views, "public.pm_keep.json"), MatView("pm_keep", secondIndex: true));
            File.WriteAllText(Path.Join(views, "public.pm_gone.json"), MatView("pm_gone", secondIndex: false));
            var productJson = Path.Join(tempDir, "Product.json");
            var originalProduct = File.ReadAllText(productJson);

            using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
            conn.Open();
            conn.ChangeDatabase(_mainDb);
            using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = 300;
            const string goneView = "SELECT COUNT(*) FROM pg_matviews WHERE schemaname = 'public' AND matviewname = 'pm_gone'";
            const string removedIndex = "SELECT COUNT(*) FROM pg_indexes WHERE schemaname = 'public' AND indexname = 'ix_pm_keep_notes'";

            try
            {
                FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = tempDir;
                RunSchemaQuench();
                Assert.That(Count(cmd, goneView) + Count(cmd, removedIndex), Is.EqualTo(2), "Setup: pm_gone and the view index");

                File.Delete(Path.Join(views, "public.pm_gone.json"));
                File.WriteAllText(Path.Join(views, "public.pm_keep.json"), MatView("pm_keep", secondIndex: false));
                var product = JObject.Parse(originalProduct);
                product["DropViewsRemovedFromProduct"] = false;
                product["DropIndexesRemovedFromProduct"] = false;
                File.WriteAllText(productJson, product.ToString());
                _environment.ClearReceivedCalls();
                _progressLog.ClearReceivedCalls();
                RunSchemaQuench();

                _environment.DidNotReceive().Exit(Arg.Is<int>(code => code != 0));
                Assert.Multiple(() =>
                {
                    Assert.That(Count(cmd, goneView), Is.EqualTo(1), "DropViewsRemovedFromProduct false keeps a materialized view its template no longer declares.");
                    Assert.That(Count(cmd, removedIndex), Is.EqualTo(1), "DropIndexesRemovedFromProduct false keeps an index removed from a declared materialized view.");
                    var logged = _progressLog.ReceivedCalls().Select(c => c.GetArguments()[0]?.ToString()).ToList();
                    Assert.That(logged, Has.One.StartsWith("  DropIndexesRemovedFromProduct: False, from Product.json"), "the settings list cannot show it");
                    Assert.That(logged, Has.One.StartsWith("  DropViewsRemovedFromProduct: False, from Product.json"));
                });

                File.WriteAllText(productJson, originalProduct);
                RunSchemaQuench();
                Assert.Multiple(() =>
                {
                    Assert.That(Count(cmd, goneView), Is.EqualTo(0), "With the flags back to their default, the view goes.");
                    Assert.That(Count(cmd, removedIndex), Is.EqualTo(0), "And so does the index.");
                });
            }
            finally
            {
                cmd.CommandText = "DROP MATERIALIZED VIEW IF EXISTS public.pm_keep; DROP MATERIALIZED VIEW IF EXISTS public.pm_gone;";
                cmd.ExecuteNonQuery();
                DropTablesAndCleanup(cmd);
                conn.Close();
                FactoryContainer.Resolve<IConfigurationRoot>()["SchemaPackagePath"] = string.Empty;
                Directory.Delete(tempDir, true);
                LogFactory.Clear();
                FactoryContainer.Unregister<IEnvironment>();
            }
        }
    }

    private static string MatView(string name, bool secondIndex) =>
        "{ \"Schema\": \"public\", \"Name\": \"" + name + "\", \"Definition\": \"SELECT \\\"Id\\\" AS id, \\\"Notes\\\" AS notes FROM public.\\\"KeeperTable\\\"\","
        + " \"Indexes\": [ { \"Name\": \"ux_" + name + "_id\", \"Unique\": true, \"IndexColumns\": \"id\" }"
        + (secondIndex ? ", { \"Name\": \"ix_" + name + "_notes\", \"IndexColumns\": \"notes\" }" : "") + " ] }";

    private static string Domain(bool secondCheck) =>
        "{ \"Schema\": \"public\", \"Name\": \"pm_code\", \"DataType\": \"VARCHAR(20)\", \"CheckConstraints\": [ { \"Name\": \"pm_code_not_blank\", \"Expression\": \"VALUE <> ''\" }"
        + (secondCheck ? ", { \"Name\": \"pm_code_short\", \"Expression\": \"LENGTH(VALUE) < 10\" }" : "") + " ] }";

    private static long Count(System.Data.IDbCommand cmd, string sql)
    {
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private void SetupSharedMocks()
    {
        _progressLog.ClearReceivedCalls();
        _errorLog.ClearReceivedCalls();
        _environment.ClearReceivedCalls();
        FactoryContainer.Register(_environment);
        LogFactory.Register("ErrorLog", _errorLog);
        LogFactory.Register("ProgressLog", _progressLog);
    }

    private static void RunSchemaQuench() => Program.Main(["SkipKindlingForge"]);

    private static string[] ReadWouldDropNames()
    {
        var jsonPath = Path.Join(ConfigHelper.ResolveLogPath(), "SchemaQuench - Summary.json");
        var root = JObject.Parse(File.ReadAllText(jsonPath));
        var wouldDrop = root["preventDrop"]?["wouldDrop"] as JArray;
        return wouldDrop == null
            ? Array.Empty<string>()
            : wouldDrop.Select(e => e["objectName"]!.Value<string>()!).ToArray();
    }

    private static void CopyFixtureTo(string dest)
    {
        var src = TestHelper.GetTestProductPath("PostgreSQL", "StickyPreventDrop");
        CopyDirectory(src, dest);
    }

    private static void CopyDirectory(string src, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.GetFiles(src))
            File.Copy(file, Path.Join(dest, Path.GetFileName(file)), overwrite: true);
        foreach (var dir in Directory.GetDirectories(src))
            CopyDirectory(dir, Path.Join(dest, Path.GetFileName(dir)));
    }

    private static bool TableExists(System.Data.IDbCommand cmd, string tableName)
    {
        cmd.CommandText = $"SELECT EXISTS(SELECT 1 FROM information_schema.tables WHERE table_schema = 'public' AND table_name = '{tableName}')";
        return (bool)cmd.ExecuteScalar()!;
    }

    private static void DropTablesAndCleanup(System.Data.IDbCommand cmd)
    {
        cmd.CommandText = @"
DROP TABLE IF EXISTS public.""RemovableTable"";
DROP TABLE IF EXISTS public.""ProtectedTable"";
DROP TABLE IF EXISTS public.""KeeperTable"";";
        cmd.ExecuteNonQuery();
    }
}

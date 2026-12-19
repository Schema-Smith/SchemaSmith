// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using log4net;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using NUnit.Framework;
using Schema.Configuration;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;

namespace SchemaTongs.IntegrationTests.Shared;

/// <summary>
/// MySQL and MariaDB rebuild a table through a shadow (&lt;name&gt;_SchemaSmithRebuild) and, after the swap, a parked copy of
/// the table as it was (&lt;name&gt;_SchemaSmithOld). A rebuild stopped between leaves one of them, and an extraction cast it
/// into the package as a table of its own, with a child's foreign key pointing at the parked copy. The leftover is now
/// named and not written, its file left as it was, and the key is cast at the table it belongs to.
/// </summary>
public abstract class RebuildLeftoverExtractionSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string ConfigPrefix { get; }

    private string _db = "", _productPath = "";
    private IConfigurationRoot _config = null!;

    private string Connection(string database) =>
        ConnectionString.Build(Platform, _config[$"{ConfigPrefix}:Server"], database, _config[$"{ConfigPrefix}:User"],
            _config[$"{ConfigPrefix}:Password"], _config[$"{ConfigPrefix}:Port"], ConnectionString.ReadProperties(_config, $"{ConfigPrefix}:ConnectionProperties"));

    private void Run(string sql)
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(Connection("mysql"));
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    // A server that folds names (lower_case_table_names 1 or 2) lists a table created as p_SchemaSmithOld as p_schemasmithold,
    // and the extraction names it as listed.
    private bool _foldsNames;
    private string Listed(string name) => _foldsNames ? name.ToLowerInvariant() : name;

    private string Table(string name) => $"CREATE TABLE `{_db}`.`{name}` (id INT NOT NULL, v VARCHAR(20) NULL, PRIMARY KEY (id))";

    [SetUp]
    public void ADatabaseWithATable()
    {
        FactoryContainer.Clear();
        _config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
        _db = $"probe_leftover_{Guid.NewGuid():N}"[..28];
        _productPath = Path.Join(Path.GetTempPath(), $"TongsLeftover_{Guid.NewGuid():N}");
        MySqlConnector.MySqlConnection.ClearAllPools();
        Run($"CREATE DATABASE `{_db}`; {Table("p")}");
        using var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(Connection("mysql"));
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT @@lower_case_table_names";
        _foldsNames = Convert.ToInt32(cmd.ExecuteScalar()) != 0;
    }

    [TearDown]
    public void DropIt()
    {
        MySqlConnector.MySqlConnection.ClearAllPools();
        Run($"DROP DATABASE IF EXISTS `{_db}`; DROP DATABASE IF EXISTS `{_db}_o`");
        if (Directory.Exists(_productPath)) Directory.Delete(_productPath, true);
        FactoryContainer.Clear();
        LogFactory.Clear();
    }

    private List<string> Extract(bool triggers = false)
    {
        var warnings = new List<string>();
        var progress = Substitute.For<ILog>();
        progress.When(l => l.Warn(Arg.Any<object>())).Do(ci => warnings.Add(ci.ArgAt<object>(0)?.ToString() ?? ""));
        lock (FactoryContainer.SharedLockObject)
        {
            FactoryContainer.Clear();
            LogFactory.Clear();
            var values = new Dictionary<string, string>
            {
                ["Source:Server"] = _config[$"{ConfigPrefix}:Server"] ?? "127.0.0.1",
                ["Source:Port"] = _config[$"{ConfigPrefix}:Port"],
                ["Source:User"] = _config[$"{ConfigPrefix}:User"],
                ["Source:Password"] = _config[$"{ConfigPrefix}:Password"],
                ["Source:Database"] = _db,
                ["Product:Path"] = _productPath,
                ["Product:Name"] = "LeftoverProduct",
                ["Template:Name"] = "Main",
                [SettingsKeys.ShouldCast.Tables] = "true",
                [SettingsKeys.ShouldCast.Views] = "false",
                [SettingsKeys.ShouldCast.TableTriggers] = triggers ? "true" : "false",
                [SettingsKeys.ShouldCast.Events] = "false",
                [SettingsKeys.ShouldCast.Functions] = "false",
                [SettingsKeys.ShouldCast.Procedures] = "false",
                [SettingsKeys.ShouldCast.Sequences] = "false",
                [SettingsKeys.ShouldCast.Packages] = "false",
                [SettingsKeys.ShouldCast.ValidateScripts] = "false",
            };
            foreach (var kv in ConnectionString.ReadProperties(_config, $"{ConfigPrefix}:ConnectionProperties"))
                values[$"Source:ConnectionProperties:{kv.Key}"] = kv.Value;
            FactoryContainer.Register<IConfigurationRoot>(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
            FactoryContainer.Register(Substitute.For<IEnvironment>());
            LogFactory.Register("ErrorLog", Substitute.For<ILog>());
            LogFactory.Register("ProgressLog", progress);
            new global::SchemaTongs.SchemaTongs(Platform).CastTemplate();
            return warnings;
        }
    }

    private string TablesDir => Path.Join(_productPath, "Templates", "Main", "Tables");
    private string TableFile(string name) => Path.Join(TablesDir, $"{name}.json");
    private string[] TableFiles() => Directory.GetFiles(TablesDir, "*.json").Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal).ToArray();

    [Test]
    public void AShadowBesideItsTable_IsNamed_NotWritten_AndItsFileLeftAsItWas()
    {
        Extract();
        const string kept = "{ \"Name\": \"p_SchemaSmithRebuild\", \"Columns\": [ ] }";
        File.WriteAllText(TableFile("p_SchemaSmithRebuild"), kept);
        Run(Table("p_SchemaSmithRebuild") + " COMMENT='SchemaSmith rebuild working copy of p'");

        var warnings = Extract();

        Assert.Multiple(() =>
        {
            Assert.That(warnings, Has.Some.Contains($"Not extracted: {Listed("p_SchemaSmithRebuild")}").And.Contain("stopped rebuild of p").And.Contain("next rebuild of p drops it"),
                "warnings: " + string.Join(" | ", warnings));
            Assert.That(File.ReadAllText(TableFile("p_SchemaSmithRebuild")), Is.EqualTo(kept), "the leftover's file is left as it was");
            Assert.That(File.Exists(TableFile("p")), Is.True, "the table itself is extracted");
        });
    }

    // A rebuild marks the copy it works in with a comment; a table with the name and without the comment is the user's own,
    // or a copy a release that did not mark it left, and is extracted, with a warning that says which it may be.
    [Test]
    public void ATableNamedLikeAShadow_WithoutTheRebuildsComment_IsExtracted_AndNamed()
    {
        Run(Table("p_SchemaSmithRebuild") + " COMMENT='Orders awaiting a rebuild of the warehouse feed'");

        var warnings = Extract();

        Assert.Multiple(() =>
        {
            Assert.That(warnings, Has.Some.Contains($"{Listed("p_SchemaSmithRebuild")} is named like the copy a rebuild of p works in")
                    .And.Contain("extracted as a table of its own").And.Contain("2026.12.0 or earlier"),
                "warnings: " + string.Join(" | ", warnings));
            Assert.That(TableFiles(), Is.EqualTo(new[] { "p", Listed("p_SchemaSmithRebuild") }.Order(StringComparer.Ordinal).ToArray()),
                "both tables are extracted");
            Assert.That(File.ReadAllText(TableFile(Listed("p_SchemaSmithRebuild"))), Does.Contain("Orders awaiting"),
                "with its own comment");
        });
    }

    [Test]
    public void AParkedCopyBesideItsTable_IsNamed_NotWritten_AndAKeyToItIsCastAtTheTable()
    {
        Run($"{Table("p_SchemaSmithOld")}; CREATE TABLE `{_db}`.`c` (id INT NOT NULL, pid INT NULL, PRIMARY KEY (id), "
            + $"CONSTRAINT fk_c_p FOREIGN KEY (pid) REFERENCES `{_db}`.`p_SchemaSmithOld` (id))");

        var warnings = Extract();

        var child = PlatformDeserializer.DeserializeTable(File.ReadAllText(TableFile("c")), Platform);
        Assert.Multiple(() =>
        {
            Assert.That(warnings, Has.Some.Contains($"Not extracted: {Listed("p_SchemaSmithOld")}").And.Contain("p as it was before a rebuild"),
                "warnings: " + string.Join(" | ", warnings));
            Assert.That(warnings, Has.Some.Contains($"Foreign key c.fk_c_p references {Listed("p_SchemaSmithOld")}").And.Contain("extracted as referencing p"),
                "warnings: " + string.Join(" | ", warnings));
            Assert.That(TableFiles(), Is.EqualTo(new[] { "c", "p" }), "the parked copy is not written");
            Assert.That(child.ForeignKeys.Single().RelatedTable.Trim('`'), Is.EqualTo("p"), "the key is cast at the table");
        });
    }

    // Only a key to this database's parked copy is cast at its table: a key to a table of that name in another database
    // references that table, whatever this database holds.
    [Test]
    public void AKeyToAParkedCopyInAnotherDatabase_IsLeftAsItIs()
    {
        Run($"CREATE DATABASE `{_db}_o`; CREATE TABLE `{_db}_o`.`p_SchemaSmithOld` (id INT NOT NULL, PRIMARY KEY (id)); {Table("p_SchemaSmithOld")}; "
            + $"CREATE TABLE `{_db}`.`c` (id INT NOT NULL, pid INT NULL, PRIMARY KEY (id), "
            + $"CONSTRAINT fk_c_o FOREIGN KEY (pid) REFERENCES `{_db}_o`.`p_SchemaSmithOld` (id))");

        var warnings = Extract();

        var key = (Schema.Domain.MySQL.MySqlForeignKey)PlatformDeserializer.DeserializeTable(File.ReadAllText(TableFile("c")), Platform).ForeignKeys.Single();
        Assert.Multiple(() =>
        {
            Assert.That(key.RelatedTable.Trim('`'), Is.EqualTo(Listed("p_SchemaSmithOld")));
            Assert.That(key.RelatedTableSchema.Trim('`'), Is.EqualTo($"{_db}_o"));
            Assert.That(warnings, Has.None.Contains("Foreign key c.fk_c_o"), "warnings: " + string.Join(" | ", warnings));
        });
    }

    // The swap renames the table to its parked copy, and a rename takes the table's triggers with it: they are on the copy,
    // and the table has none. A trigger script on the copy would fail a deploy of the package, which no longer has the copy.
    [Test]
    public void ATriggerTheSwapMovedToAParkedCopy_IsNotExtracted_AndNamedAsGoneFromItsTable()
    {
        Run($"CREATE TRIGGER `{_db}`.`trg_p` BEFORE INSERT ON `{_db}`.`p` FOR EACH ROW SET NEW.v = 'x'");
        Extract(triggers: true);
        var file = Path.Join(_productPath, "Templates", "Main", "Triggers", "trg_p.sql");
        var kept = File.ReadAllText(file);
        Run($"RENAME TABLE `{_db}`.`p` TO `{_db}`.`p_SchemaSmithOld`; {Table("p")}");

        var warnings = Extract(triggers: true);

        Assert.Multiple(() =>
        {
            Assert.That(warnings, Has.Some.Contains($"Not extracted: trigger trg_p is on {Listed("p_SchemaSmithOld")}").And.Contain("p has no such trigger now"),
                "warnings: " + string.Join(" | ", warnings));
            Assert.That(File.ReadAllText(file), Is.EqualTo(kept), "the trigger's file is left as it was");
            Assert.That(Directory.GetFiles(Path.GetDirectoryName(file)!).Select(File.ReadAllText), Has.None.Contains("p_SchemaSmithOld").IgnoreCase);
        });
    }

    [Test]
    public void ASuffixedTableWithNoTableOfItsOwn_IsExtracted_AndNamed()
    {
        Run(Table("orders_SchemaSmithOld"));

        var warnings = Extract();

        Assert.Multiple(() =>
        {
            Assert.That(warnings, Has.Some.Contains($"{Listed("orders_SchemaSmithOld")} is named as a stopped rebuild's working table").And.Contain("Extracted as a table of its own"),
                "warnings: " + string.Join(" | ", warnings));
            Assert.That(TableFiles(), Is.EqualTo(new[] { Listed("orders_SchemaSmithOld"), "p" }));
        });
    }
}

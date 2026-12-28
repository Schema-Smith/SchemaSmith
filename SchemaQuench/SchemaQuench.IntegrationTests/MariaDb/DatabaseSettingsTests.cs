// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MariaDb;

[Category("MariaDb")]
[Category("Integration")]
[TestFixture]
public class DatabaseSettingsTests : DatabaseSettingsSharedTests
{
    private string _original;

    protected override Platform Platform => Platform.MariaDb;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MariaDB";

    protected override string Kind => "Option";
    protected override string Name => "COLLATE";
    protected override string ValueA => "utf8mb4_general_ci";
    protected override string ValueB => "utf8mb4_bin";
    protected override string EquivalentSpellingOfA => "UTF8MB4_GENERAL_CI";
    protected override (string Name, string Value, string Action, string Says) Refused => ("COLLATE", "no_such_collation_ci", "unfixable", "'no_such_collation_ci' is not one of");

    [OneTimeSetUp]
    public void RememberTheCollation() => _original = ReadCurrent();

    // A session keeps the collation its database had when it entered it, so one from the pool went on creating tables in
    // the changed collation, and a later fixture's foreign key was refused with errno 150.
    [TearDown]
    public void EndTheSessionsThatEnteredTheChangedDatabase() => MySqlConnector.MySqlConnection.ClearAllPools();

    [Test]
    public void ATableTheSameDeployCreates_HasTheCollationTheDeployGaveTheDatabase()
    {
        Package(One(ValueB, fix: true, "Warn"), withObject: true);
        WriteFile("Objects", "01-probe.sql", "CREATE TABLE settings_probe (v VARCHAR(10))");
        WriteFile("Tables", "settings_table.json", """{ "Name": "settings_table", "Columns": [ { "Name": "v", "DataType": "VARCHAR(10)", "Nullable": true } ] }""");
        try
        {
            Deploy();

            Assert.That(Scalar($"SELECT GROUP_CONCAT(COLLATION_NAME ORDER BY TABLE_NAME) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME IN ('settings_probe', 'settings_table')"),
                Is.EqualTo($"{ValueB},{ValueB}"));
        }
        finally
        {
            Exec("DROP TABLE IF EXISTS settings_table");
        }
    }

    protected override string ReadCurrent() =>
        Scalar($"SELECT DEFAULT_COLLATION_NAME FROM information_schema.SCHEMATA WHERE SCHEMA_NAME = '{MainDb}'")?.ToString();

    protected override string SetSql(string value) => $"ALTER DATABASE `{MainDb}` COLLATE {value}";
    protected override void Restore() => SetCurrent(_original ?? "utf8mb4_general_ci");
}

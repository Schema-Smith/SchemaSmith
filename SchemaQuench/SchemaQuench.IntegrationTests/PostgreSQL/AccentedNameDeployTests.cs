// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

/// <summary>
/// Names with accented letters in mixed case, in a database on the server's default locale. The deploy upper- and
/// lower-cases under the "C" collation, which maps only ASCII letters, as PostgreSQL itself folds an unquoted name; a
/// declared name must still be read as the object it created.
/// </summary>
[Category("PostgreSQL")]
[Category("Integration")]
[NonParallelizable]
public class AccentedNameDeployTests : ObjectScriptDeployFixture
{
    private readonly string _database = "accented_" + Guid.NewGuid().ToString("N")[..10];

    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => _database;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string ProductName => "AccentedNames";

    protected override void BeforeConnecting() => TurkishDatabase.Admin(TestConnection("postgres"), $"CREATE DATABASE {_database} TEMPLATE template0");

    [OneTimeTearDown]
    public void DropTheDatabase() => TurkishDatabase.Drop(TestConnection("postgres"), _database);

    [Test]
    public void AccentedMixedCaseNames_DeployOnce_AndTheSecondDeployChangesNothing()
    {
        WritePackage("");
        WriteFile("Tables", "public.Größe_Äpfel.json", """
            { "Schema": "public", "Name": "Größe_Äpfel",
              "Columns": [ { "Name": "Id", "DataType": "integer", "Nullable": false },
                           { "Name": "Résumé", "DataType": "varchar(20)", "Nullable": true },
                           { "Name": "étatCivil", "DataType": "INT", "Nullable": true } ],
              "Indexes": [ { "Name": "PK_Größe_Äpfel", "PrimaryKey": true, "Unique": true, "IndexColumns": "\"Id\"" },
                           { "Name": "IX_Résumé", "IndexColumns": "\"Résumé\"" },
                           { "Name": "ix_étatCivil", "IndexColumns": "\"étatCivil\" DESC" } ] }
            """);

        Deploy();
        var second = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(second.Audit, Is.Empty, $"the second deploy changed {second.DescribeAudit()}");
            Assert.That(Scalar("SELECT count(*) FROM pg_attribute WHERE attrelid = 'public.\"Größe_Äpfel\"'::regclass AND attname IN ('Id', 'Résumé', 'étatCivil')"),
                Is.EqualTo(3L), "the three columns, as declared");
            Assert.That(Scalar("SELECT count(*) FROM pg_indexes WHERE schemaname = 'public' AND tablename = 'Größe_Äpfel' AND indexname IN ('PK_Größe_Äpfel', 'IX_Résumé', 'ix_étatCivil')"),
                Is.EqualTo(3L), "the three indexes, as declared");
        });
    }
}

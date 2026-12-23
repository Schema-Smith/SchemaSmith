// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

[Category("PostgreSQL")]
[Category("Integration")]
[NonParallelizable]
public class KeepOldConstraintTests : KeepOldConstraintSharedTests
{
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string ProductName => "KeepOldConstraintProduct";

    protected override string PrimaryKeyName(string table) => $"{table}_pkey";
    protected override string PreviewedReplace => $"DROP CONSTRAINT \"{Check}\", ADD CONSTRAINT \"{Check}\"";
    protected override string TableIdentityJson(string name) => $"\"Name\": \"{name}\"";
    protected override string Qualified(string name) => $"public.{name}";
    protected override string Audited(string table, string name) => $"public.{table}.{name}";
    protected override long CheckCount(string table, string check) =>
        Count($"SELECT COUNT(*) FROM pg_constraint WHERE conrelid = 'public.{table}'::regclass AND conname = '{check}' AND contype = 'c'");
    protected override long IndexCount(string table, string index) =>
        Count($"SELECT COUNT(*) FROM pg_indexes WHERE schemaname = 'public' AND tablename = '{table}' AND indexname = '{index}'");
    protected override string DropIndexSql(string table, string index) => $"DROP INDEX public.{index}";
    protected override long ForeignKeyCount(string table, string key) =>
        Count($"SELECT COUNT(*) FROM pg_constraint WHERE conrelid = 'public.{table}'::regclass AND conname = '{key}' AND contype = 'f'");

    [Test]
    public void AChangedForeignKey_IsPreviewedAsDroppedAndAddedAgain()
    {
        WritePackage("");
        WriteFile("Tables", Parent + ".json", $$"""
            { {{TableIdentityJson(Parent)}},
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "pk_{{Parent}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
            """);
        void WriteChildWith(string deleteAction) => WriteFile("Tables", Child + ".json", $$"""
            { {{TableIdentityJson(Child)}},
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "pid", "DataType": "INT", "Nullable": true } ],
              "Indexes": [ { "Name": "pk_{{Child}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "ForeignKeys": [ { "Name": "{{Key}}", "Columns": "pid", {{RelatedTableJson(Parent)}}, "RelatedColumns": "id"{{deleteAction}} } ] }
            """);
        WriteChildWith("");
        Deploy();
        WriteChildWith(""", "DeleteAction": "CASCADE" """);

        var log = string.Join("\n", Deploy(whatIf: true).Log);

        Assert.Multiple(() =>
        {
            Assert.That(log, Does.Match($@"ADD CONSTRAINT ""?{Key}""? FOREIGN KEY.*ON DELETE CASCADE"), "the preview prints the key's ADD");
            Assert.That(log, Does.Not.Match($"{Key}.* no longer in product"));
            Assert.That(ForeignKeyCount(Child, Key), Is.EqualTo(1), "the preview changes nothing");
        });
    }
}

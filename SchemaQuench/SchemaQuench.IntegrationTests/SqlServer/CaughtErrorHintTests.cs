// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// A foreign key SQL Server refuses with two errors (here 1785, two cascade paths, then 1750) reaches the user with the
/// step and the possible causes, not only "See previous errors".
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class CaughtErrorHintTests : ObjectScriptDeployFixture
{
    private const string Parent = "ceh_parent", Child = "ceh_child";

    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "CaughtErrorHintProduct";

    private string Qualified(string name) => $"[{MainDb}].[dbo].[{name}]";

    [SetUp]
    [TearDown]
    public void DropThem()
    {
        foreach (var t in new[] { Child, Parent })
            Exec($"IF OBJECT_ID(N'{Qualified(t)}', N'U') IS NOT NULL DROP TABLE {Qualified(t)}");
    }

    [Test]
    public void TwoCascadingForeignKeysToOneTable_StopTheDeploy_NamingTheStepAndThePossibleCauses()
    {
        WritePackage("");
        WriteFile("Tables", Parent + ".json", $$"""
            { "Schema": "[dbo]", "Name": "[{{Parent}}]",
              "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "[pk_{{Parent}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ] }
            """);
        WriteFile("Tables", Child + ".json", $$"""
            { "Schema": "[dbo]", "Name": "[{{Child}}]",
              "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false }, { "Name": "[a1]", "DataType": "INT", "Nullable": true },
                           { "Name": "[a2]", "DataType": "INT", "Nullable": true } ],
              "Indexes": [ { "Name": "[pk_{{Child}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ],
              "ForeignKeys": [ { "Name": "[fk_{{Child}}_a1]", "Columns": "[a1]", "RelatedTableSchema": "[dbo]", "RelatedTable": "[{{Parent}}]", "RelatedColumns": "[id]", "DeleteAction": "CASCADE" },
                               { "Name": "[fk_{{Child}}_a2]", "Columns": "[a2]", "RelatedTableSchema": "[dbo]", "RelatedTable": "[{{Parent}}]", "RelatedColumns": "[id]", "DeleteAction": "CASCADE" } ] }
            """);

        var run = Deploy(expectSuccess: false);

        CaughtErrorHint.AssertNamesTheStepAndTheCauses(run.Failure, run.Log, "foreign keys");
    }
}

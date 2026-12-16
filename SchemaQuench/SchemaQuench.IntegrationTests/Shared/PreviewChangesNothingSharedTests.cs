// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Utility;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// MySQL and MariaDB: a drift check that keeps its helpers in another database (Target:DriftHelperDatabase) calls them
/// with the target's name in preview (p_WhatIf = 1), and rests on a preview changing nothing there. The helper database is
/// kindled as a drift check kindles it, every routine with the caller's rights. Called that way with a table definition
/// that would widen a column, add one, add an index and drop what the product no longer declares, the other database's
/// catalog is exactly as it was.
/// </summary>
[NonParallelizable]
public abstract class PreviewChangesNothingSharedTests : ObjectScriptDeployFixture
{
    private string _other = "", _helper = "";

    [SetUp]
    public void AnotherDatabaseWithATable_AndAHelperDatabase()
    {
        _other = $"pcn_{Guid.NewGuid():N}"[..16];
        _helper = $"pcnh_{Guid.NewGuid():N}"[..17];
        Exec($"CREATE DATABASE `{_other}`");
        Exec($"CREATE TABLE `{_other}`.`t` (id INT PRIMARY KEY, note VARCHAR(20), gone INT)");
        Exec($"CREATE TABLE `{_other}`.`removed` (id INT PRIMARY KEY)");
        Exec($"CREATE DATABASE `{_helper}`");
        using var connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString);
        connection.Open();
        connection.ChangeDatabase(_helper);
        using var command = connection.CreateCommand();
        ForgeKindler.KindleTheForge(command, Platform, callerRights: true);
    }

    [TearDown]
    public void DropThem()
    {
        Exec($"DROP DATABASE IF EXISTS `{_other}`");
        Exec($"DROP DATABASE IF EXISTS `{_helper}`");
    }

    private string Catalog() => Scalar($"""
        SELECT CONCAT_WS(' | ',
          (SELECT GROUP_CONCAT(CONCAT(TABLE_NAME, '.', COLUMN_NAME, ':', COLUMN_TYPE) ORDER BY TABLE_NAME, COLUMN_NAME) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = '{_other}'),
          (SELECT GROUP_CONCAT(CONCAT(TABLE_NAME, '.', INDEX_NAME, ':', COLUMN_NAME) ORDER BY TABLE_NAME, INDEX_NAME, SEQ_IN_INDEX) FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = '{_other}'),
          (SELECT GROUP_CONCAT(TABLE_NAME ORDER BY TABLE_NAME) FROM information_schema.TABLES WHERE TABLE_SCHEMA = '{_other}'))
        """)?.ToString();

    [Test]
    public void APreviewCalledWithAnotherDatabasesName_ChangesNothingThere()
    {
        Exec($"INSERT INTO `{_helper}`.SchemaSmith_ProductOwnership (ProductName, TemplateName, ObjectSchema, ObjectType, ObjectName) VALUES ('{ProductName}', '', '{_other}', 'TABLE', 'removed')");
        var before = Catalog();
        var json = """
            [{ "Name": "`t`", "Columns": [ {"Name":"`id`","DataType":"INT","Nullable":false}, {"Name":"`note`","DataType":"VARCHAR(80)","Nullable":true},
                 {"Name":"`added`","DataType":"INT","Nullable":true} ],
               "Indexes": [ {"Name":"`PRIMARY`","PrimaryKey":true,"Unique":true,"IndexColumns":"`id`"}, {"Name":"`ix_note`","IndexColumns":"`note`"} ] }]
            """.Replace("'", "''", StringComparison.Ordinal);

        Exec($"CALL `{_helper}`.SchemaSmith_TableQuench('{ProductName}', '{_other}', '{json}', 1, 1, 1)");
        Exec($"CALL `{_helper}`.SchemaSmith_ParseTableJson('{_other}', '{json}'); CALL `{_helper}`.SchemaSmith_IndexOnlyQuench('{ProductName}', '{_other}', 1, 1, 1)");

        Assert.That(Catalog(), Is.EqualTo(before), "a preview changed another database");
    }
}

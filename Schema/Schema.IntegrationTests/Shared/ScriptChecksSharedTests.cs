// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Delivery;
using Schema.Domain;

namespace Schema.IntegrationTests.Shared;

/// <summary>
/// The two checks a caller makes around an object script it runs on a connection of its own: whether the server takes the new
/// definition, before the script drops the old one, and whether the script left a transaction open.
/// </summary>
[NonParallelizable]
public abstract class ScriptChecksSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string MainConnectionString { get; }

    private IDbConnection _connection;
    private IDbCommand _command;
    private readonly List<string> _said = [];

    private bool MySqlFamily => Platform.GetBasePlatform() == Platform.MySQL;

    [SetUp]
    public void Connect()
    {
        _said.Clear();
        _connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString);
        _connection.Open();
        _command = _connection.CreateCommand();
        Clean();
        Run("CREATE TABLE scx_t (id INT NOT NULL)");
    }

    [TearDown]
    public void Disconnect()
    {
        Clean();
        _command.Dispose();
        _connection.Dispose();
    }

    private void Clean()
    {
        if (MySqlFamily) Run("DROP PROCEDURE IF EXISTS scx_p");
        Run("DROP TABLE IF EXISTS scx_t");
    }

    private void Run(string sql)
    {
        _command.CommandText = sql;
        _command.ExecuteNonQuery();
    }

    private string Ask(string sql)
    {
        _command.CommandText = sql;
        return Convert.ToString(_command.ExecuteScalar());
    }

    private bool Check(params string[] batches) => NewDefinitionCheck.Check(_command, Platform, _connection.Database, batches, _said.Add, _said.Add);

    [Test]
    public void ADefinitionTheServerRefuses_IsReportedBeforeTheOldOneIsDropped()
    {
        if (!MySqlFamily) Assert.Ignore("A refused CREATE OR ALTER or CREATE OR REPLACE leaves the old object.");
        Run("CREATE PROCEDURE scx_p() SELECT 1");

        var refused = Assert.Throws<DataException>(() => Check("DROP PROCEDURE IF EXISTS scx_p;", "CREATE PROCEDURE scx_p() BEGIN SELEC 1; END"));

        Assert.Multiple(() =>
        {
            Assert.That(refused!.Message, Does.Contain("refused the new definition of procedure `scx_p`").And.Contain("unchanged"));
            Assert.That(Ask("SELECT ROUTINE_DEFINITION FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = DATABASE() AND ROUTINE_NAME = 'scx_p'"), Is.EqualTo("SELECT 1"));
            Assert.That(NothingLeft(), Is.EqualTo("0|0"));
        });
    }

    [Test]
    public void ADefinitionTheServerTakes_LeavesNothingBehind()
    {
        if (!MySqlFamily) Assert.Ignore("Only MySQL and MariaDB drop an object before they create it.");
        Run("CREATE PROCEDURE scx_p() SELECT 1");

        var newSession = Check("DROP PROCEDURE IF EXISTS scx_p;", "CREATE PROCEDURE scx_p() SELECT 2");

        Assert.Multiple(() =>
        {
            Assert.That(newSession, Is.False);
            Assert.That(_said, Is.Empty);
            Assert.That(NothingLeft(), Is.EqualTo("0|0"));
        });
    }

    // The object under the check's name, and the row that claims it.
    private string NothingLeft() => Ask("SELECT CONCAT((SELECT COUNT(*) FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = DATABASE() AND ROUTINE_NAME = 'SchemaSmith_Check'), '|', "
                                        + "(SELECT COUNT(*) FROM SchemaSmith_ScriptStamp WHERE PathHash LIKE 'SchemaSmith_Check%'))");

    [Test]
    public void AScriptItHasNothingToSayAbout_IsPassed()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Check("INSERT INTO scx_t (id) VALUES (1)"), Is.False);
            Assert.That(Check("DROP PROCEDURE IF EXISTS scx_p;", "CREATE PROCEDURE scx_p() BEGIN SELEC 1; END"), Is.False, "nothing is there to lose");
            Assert.That(_said, Is.Empty);
        });
    }

    [Test]
    public void ATransactionAScriptLeftOpen_IsRolledBack_AndSaidOnce()
    {
        Run(Platform.GetBasePlatform() switch { Platform.SqlServer => "BEGIN TRANSACTION", Platform.PostgreSQL => "BEGIN", _ => "START TRANSACTION" });
        Run("INSERT INTO scx_t (id) VALUES (1)");

        var open = SessionTransaction.IsOpen(_command, Platform);
        var first = SessionTransaction.RollBackIfOpen(_command, Platform);
        var second = SessionTransaction.RollBackIfOpen(_command, Platform);

        Assert.That((open, first, second, Ask("SELECT COUNT(*) FROM scx_t")), Is.EqualTo((true, true, false, "0")));
    }

    [Test]
    public void WithoutATransaction_WhatIsStoredStays()
    {
        Run("INSERT INTO scx_t (id) VALUES (1)");

        Assert.That((SessionTransaction.RollBackIfOpen(_command, Platform), Ask("SELECT COUNT(*) FROM scx_t")), Is.EqualTo((false, "1")));
    }

    // PostgreSQL gives such a transaction up at the error, and answers nothing until it is rolled back.
    [Test]
    public void ATransactionWithAFailedStatement_IsRolledBackToo()
    {
        Run(Platform.GetBasePlatform() switch { Platform.SqlServer => "BEGIN TRANSACTION", Platform.PostgreSQL => "BEGIN", _ => "START TRANSACTION" });
        Run("INSERT INTO scx_t (id) VALUES (1)");
        Assert.Catch<System.Data.Common.DbException>(() => Run("INSERT INTO scx_none (id) VALUES (1)"));

        Assert.That((SessionTransaction.RollBackIfOpen(_command, Platform), Ask("SELECT COUNT(*) FROM scx_t")), Is.EqualTo((true, "0")));
    }
}

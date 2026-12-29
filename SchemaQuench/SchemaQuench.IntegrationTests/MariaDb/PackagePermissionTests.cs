// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MariaDb;

/// <summary>
/// A MariaDB package's script drops it and creates its specification and its body again, which takes the grants on both.
/// The deploy puts them back, and leaves a package it has not changed alone (#845).
/// </summary>
[Category("MariaDb")]
[Category("Integration")]
[NonParallelizable]
[TestFixture]
public class PackagePermissionTests : ObjectScriptDeployFixture
{
    private const string Package = "pkg_perm";

    protected override Platform Platform => Platform.MariaDb;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MariaDB";
    protected override string ProductName => "PackagePermissionProduct";

    [SetUp]
    public void SetUp()
    {
        if (ServerVersion() < 1003) Assert.Ignore("Packages arrived in MariaDB 10.3.");
        DropObjects();
        Exec("CREATE USER 'pkg_user'@'%' IDENTIFIED BY 'Pkg-user-pw1!'");
        Exec("CREATE ROLE pkg_role");
        WritePackage("""{ "FolderPath": "Packages", "QuenchSlot": "Objects", "ObjectType": "Packages" }""", "Packages");
    }

    [TearDown]
    public void TearDown()
    {
        if (ServerVersion() >= 1003) DropObjects();
    }

    [Test]
    public void AChangedPackage_KeepsWhatIsGrantedOnBothHalves()
    {
        WriteFile("Packages", $"{Package}.sql", Script(Drop, Spec, Body(1)));
        Deploy();
        GrantOnBoth();
        WriteFile("Packages", $"{Package}.sql", Script(Drop, Spec, Body(2)));

        var second = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(second.Outcomes["Packages"], Is.EqualTo(ScriptOutcome.Applied), second.Describe());
            Assert.That(BodyText(), Does.Contain("RETURN 2"), "the script ran");
            Assert.That(Grants(), Is.EquivalentTo(EveryGrant), "the script's DROP took the grants on both halves; the deploy puts each back as it was");
            Assert.That(second.Audit.Any(r => r is { ObjectType: "package", ObjectName: Package, Action: "reapplied" }), Is.True, second.DescribeAudit());
        });
    }

    [Test]
    public void AnUnchangedPackage_IsNotRunAgain_AndOneChangedByHandIs()
    {
        WriteFile("Packages", $"{Package}.sql", Script(Drop, Spec, Body(1)));
        Deploy();
        GrantOnBoth();

        var second = Deploy();
        Assert.That(second.Outcomes["Packages"], Is.EqualTo(ScriptOutcome.Unchanged), second.Describe());

        InOracleMode(Body(7).Replace("CREATE", "CREATE OR REPLACE"));
        var third = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(third.Outcomes["Packages"], Is.EqualTo(ScriptOutcome.Applied), "a body changed on the server is put back: " + third.Describe());
            Assert.That(BodyText(), Does.Contain("RETURN 1"));
            Assert.That(Grants(), Is.EquivalentTo(EveryGrant));
        });

        InOracleMode($"DROP PACKAGE BODY {Package}");
        var fourth = Deploy();
        Assert.That(fourth.Outcomes["Packages"], Is.EqualTo(ScriptOutcome.Applied), "a body dropped on the server is put back: " + fourth.Describe());
        Assert.That(BodyText(), Does.Contain("RETURN 1"));
    }

    [Test]
    public void WhatIf_SaysItWouldPutTheGrantsBack_AndRunsNothing()
    {
        WriteFile("Packages", $"{Package}.sql", Script(Drop, Spec, Body(1)));
        Deploy();
        GrantOnBoth();
        WriteFile("Packages", $"{Package}.sql", Script(Drop, Spec, Body(2)));

        var whatIf = Deploy(whatIf: true);

        Assert.Multiple(() =>
        {
            Assert.That(whatIf.Audit.Any(r => r is { ObjectType: "package", ObjectName: Package, Action: "wouldReapply" }), Is.True, whatIf.DescribeAudit());
            Assert.That(BodyText(), Does.Contain("RETURN 1"), "a preview runs nothing");
            Assert.That(Grants(), Is.EquivalentTo(EveryGrant));
        });
    }

    // The specification's DROP takes the body too, whose own script comes after it: its grants wait until then.
    [Test]
    public void HalvesInTwoScripts_KeepTheirGrants()
    {
        WriteFile("Packages", $"{Package}_1.sql", Script(Drop, Spec));
        WriteFile("Packages", $"{Package}_2.sql", Script(Body(1).Replace("CREATE", "CREATE OR REPLACE")));
        Deploy();
        GrantOnBoth();

        var second = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(BodyText(), Does.Contain("RETURN 1"), "the body is there: " + second.Describe());
            Assert.That(Grants(), Is.EquivalentTo(EveryGrant), second.DescribeAudit());
        });
    }

    [Test]
    public void AChangedPackage_KeepsTheDeniesOnBothHalves()
    {
        if (ServerVersion() < 1301) Assert.Ignore("DENY arrived in MariaDB 13.1.");
        WriteFile("Packages", $"{Package}.sql", Script(Drop, Spec, Body(1)));
        Deploy();
        GrantOnBoth();
        Exec($"DENY EXECUTE ON PACKAGE `{MainDb}`.{Package} TO 'pkg_user'@'%'");
        Exec($"DENY EXECUTE, ALTER ROUTINE ON PACKAGE BODY `{MainDb}`.{Package} TO pkg_role");
        var denies = Denies();
        Assert.That(denies, Has.Length.EqualTo(2), "setup");
        WriteFile("Packages", $"{Package}.sql", Script(Drop, Spec, Body(2)));

        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(BodyText(), Does.Contain("RETURN 2"), "the script ran");
            Assert.That(Denies(), Is.EquivalentTo(denies));
            Assert.That(Grants(), Is.EquivalentTo(EveryGrant));
        });
    }

    private const string Drop = $"DROP PACKAGE IF EXISTS `{Package}`";
    private const string Spec = $"CREATE PACKAGE `{Package}` AS FUNCTION f RETURN INT; END";
    private static string Body(int value) => $"CREATE PACKAGE BODY `{Package}` AS FUNCTION f RETURN INT AS BEGIN RETURN {value}; END; END";

    // The form SchemaTongs writes.
    private static string Script(params string[] statements) =>
        "SET @ss_saved_sql_mode = @@SESSION.sql_mode;\nSET SESSION sql_mode = 'ORACLE';\nDELIMITER //\n"
        + string.Concat(statements.Select(s => s + " //\n")) + "DELIMITER ;\nSET SESSION sql_mode = @ss_saved_sql_mode;\n";

    private static readonly string[] EveryGrant =
        ["pkg_role@/PACKAGE=Execute", "pkg_user@%/PACKAGE BODY=Execute", "pkg_user@%/PACKAGE=Execute,Alter Routine,Grant"];

    private void GrantOnBoth()
    {
        InOracleMode($"GRANT EXECUTE, ALTER ROUTINE ON PACKAGE `{MainDb}`.{Package} TO 'pkg_user'@'%' WITH GRANT OPTION",
            $"GRANT EXECUTE ON PACKAGE `{MainDb}`.{Package} TO pkg_role",
            $"GRANT EXECUTE ON PACKAGE BODY `{MainDb}`.{Package} TO 'pkg_user'@'%'");
        Assert.That(Grants(), Is.EquivalentTo(EveryGrant), "setup");
    }

    private string[] Grants() => Rows($"""
        SELECT CONCAT(User, '@', Host, '/', Routine_type, '=', Proc_priv) FROM mysql.procs_priv
         WHERE CONVERT(Db USING utf8mb4) COLLATE utf8mb4_general_ci = '{MainDb}' AND Routine_name = '{Package}'
        """);

    private string[] Denies() => Rows($"""
        SELECT CONCAT(g.User, '@', g.Host, ':', j.typ, '=', j.bits) FROM mysql.global_priv g,
          JSON_TABLE(g.Priv, '$.denies[*]' COLUMNS (typ VARCHAR(16) PATH '$.type', db VARCHAR(64) PATH '$.db', bits BIGINT PATH '$.bits')) j
         WHERE j.db = '{MainDb}' AND g.User IN ('pkg_user', 'pkg_role')
        """);

    // Not from information_schema.ROUTINES, which shows no body text on MariaDB 10.3.
    private string BodyText()
    {
        using var cmd = Connection.CreateCommand();
        cmd.CommandText = $"SHOW CREATE PACKAGE BODY `{MainDb}`.{Package}";
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? reader.GetString(2) : "";
    }

    private string[] Rows(string sql)
    {
        using var cmd = Connection.CreateCommand();
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read()) rows.Add(reader.GetString(0));
        return rows.ToArray();
    }

    // Before MariaDB 11.4 PACKAGE is a keyword only in this mode.
    private void InOracleMode(params string[] statements)
    {
        var mode = Scalar("SELECT @@SESSION.sql_mode");
        Exec("SET SESSION sql_mode = 'ORACLE'");
        try { foreach (var statement in statements) Exec(statement); }
        finally { Exec($"SET SESSION sql_mode = '{mode}'"); }
    }

    private int ServerVersion()
    {
        var parts = Scalar("SELECT VERSION()")!.ToString()!.Split('.', '-');
        return int.Parse(parts[0]) * 100 + int.Parse(parts[1]);
    }

    private void DropObjects()
    {
        InOracleMode($"DROP PACKAGE IF EXISTS `{MainDb}`.{Package}");
        Exec("DROP USER IF EXISTS 'pkg_user'@'%'");
        Exec("DROP ROLE IF EXISTS pkg_role");
    }
}

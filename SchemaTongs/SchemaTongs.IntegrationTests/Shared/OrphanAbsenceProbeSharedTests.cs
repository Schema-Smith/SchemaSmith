// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.IO;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

namespace SchemaTongs.IntegrationTests.Shared;

/// <summary>
/// The orphan pass reads a table or view by the name its package file stands for, and only the engine's "does not exist"
/// shows it gone. A name read wrongly (a file name's encoding left in, an escaped quote left doubled, a dot taken as the
/// schema separator) reads as "does not exist" too, and the file of an object that is still there would be retired. Each
/// object here has a schema and a name holding a closing bracket, quotes, a dot, a space, a percent sign and a double
/// quote (which a file name encodes) and a backtick.
/// </summary>
public abstract class OrphanAbsenceProbeSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string ConfigPrefix { get; }

    private const string Hostile = "a]b'c\"d.e f%g`h";
    private const string Schema = "s]'.\" x";
    private const string Table = "t" + Hostile, View = "v" + Hostile, GoneTable = "gt" + Hostile, GoneView = "gv" + Hostile;

    private string _serverConnection = "", _db = "", _dir = "";
    private bool MySqlFamily => Platform.GetBasePlatform() == Platform.MySQL;

    private string Q(string name) => Platform.GetBasePlatform() switch
    {
        Platform.SqlServer => "[" + name.Replace("]", "]]") + "]",
        Platform.PostgreSQL => "\"" + name.Replace("\"", "\"\"") + "\"",
        _ => "`" + name.Replace("`", "``") + "`",
    };

    // The object as a statement names it: schema-qualified, except on the MySQL family, where the schema is the database.
    private string Named(string name) => MySqlFamily ? $"{Q(_db)}.{Q(name)}" : $"{Q(Schema)}.{Q(name)}";

    private string Connection(string database)
    {
        var config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
        return ConnectionString.Build(Platform, config[$"{ConfigPrefix}:Server"], database, config[$"{ConfigPrefix}:User"],
            config[$"{ConfigPrefix}:Password"], config[$"{ConfigPrefix}:Port"], ConnectionString.ReadProperties(config, $"{ConfigPrefix}:ConnectionProperties"));
    }

    [OneTimeSetUp]
    public void CreateTheObjects()
    {
        _db = $"probe_orphan_{Guid.NewGuid():N}"[..28];
        _serverConnection = Connection(Platform.GetBasePlatform() switch { Platform.SqlServer => "master", Platform.PostgreSQL => "postgres", _ => "mysql" });
        Run(_serverConnection, $"CREATE DATABASE {Q(_db)}");
        var db = Connection(_db);
        if (!MySqlFamily) Run(db, $"CREATE SCHEMA {Q(Schema)}");
        Run(db, $"CREATE TABLE {Named(Table)} (id INT NOT NULL PRIMARY KEY)");
        Run(db, $"CREATE VIEW {Named(View)} AS SELECT id FROM {Named(Table)}");
        _dir = Path.Join(Path.GetTempPath(), $"OrphanProbe_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
    }

    [OneTimeTearDown]
    public void DropTheObjects()
    {
        if (Platform.GetBasePlatform() == Platform.PostgreSQL)
        {
            // WITH (FORCE) arrived in PostgreSQL 13; ending the sessions first works on 12, the floor, too.
            Run(_serverConnection, $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{_db}' AND pid <> pg_backend_pid()");
            Run(_serverConnection, $"DROP DATABASE IF EXISTS {Q(_db)}");
        }
        else if (Platform.GetBasePlatform() == Platform.SqlServer)
            Run(_serverConnection, $"IF DB_ID(N'{_db}') IS NOT NULL BEGIN ALTER DATABASE {Q(_db)} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {Q(_db)}; END");
        else
            Run(_serverConnection, $"DROP DATABASE IF EXISTS {Q(_db)}");
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    // The file SchemaTongs writes for a script object: the encoded schema and name (the name alone on the MySQL family).
    private string ScriptFile(string name)
    {
        var stem = MySqlFamily ? FileNameEncoder.Encode(name) : $"{FileNameEncoder.Encode(Schema)}.{FileNameEncoder.Encode(name)}";
        var path = Path.Join(_dir, stem + ".sql");
        File.WriteAllText(path, "-- script");
        return path;
    }

    // A table file, which declares its schema and name in the engine's quoting.
    private string TableFile(string name)
    {
        var schema = MySqlFamily ? _db : Schema;
        var path = Path.Join(_dir, $"{FileNameEncoder.Encode(schema)}.{FileNameEncoder.Encode(name)}.json");
        File.WriteAllText(path, Newtonsoft.Json.JsonConvert.SerializeObject(new { Schema = Q(schema), Name = Q(name) }));
        return path;
    }

    private AbsenceProof Prove(string folder, string file)
    {
        using var probe = new OrphanAbsenceProbe(() =>
        {
            var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(Connection(_db));
            conn.Open();
            return conn;
        }, Platform, _db);
        return probe.Prove(folder, file);
    }

    [Test]
    public void ATableThatIsThere_IsShownPresent() =>
        Assert.That(Prove("Tables", TableFile(Table)), Is.EqualTo(AbsenceProof.Present));

    [Test]
    public void ATableThatIsNot_IsShownGone() =>
        Assert.That(Prove("Tables", TableFile(GoneTable)), Is.EqualTo(AbsenceProof.Gone));

    [Test]
    public void AViewThatIsThere_IsShownPresent_FromItsEncodedFileName() =>
        Assert.That(Prove("Views", ScriptFile(View)), Is.EqualTo(AbsenceProof.Present));

    [Test]
    public void AViewThatIsNot_IsShownGone_FromItsEncodedFileName() =>
        Assert.That(Prove("Views", ScriptFile(GoneView)), Is.EqualTo(AbsenceProof.Gone));

    // An account whose rights on the database come only through a default role sees every routine, but information_schema
    // shows those rights nowhere: it read as unable to see them, and a routine removed from the database had its file kept
    // on every run, where 2.8.0 removed it. SHOW GRANTS states them.
    [Test]
    public void ARoutineGoneForAnAccountWhoseRightsComeThroughARole_IsShownGone()
    {
        if (!MySqlFamily) Assert.Ignore("Routine visibility through a role is a MySQL and MariaDB question; this engine's catalog is checked by its own rule.");
        const string role = "ss_probe_role", user = "ss_probe_roley", password = "Probe-Role-2026x";
        var server = _serverConnection;
        try
        {
            Run(server, $"DROP USER IF EXISTS '{user}'@'%'");
            try { Run(server, $"DROP ROLE IF EXISTS {role}"); Run(server, $"CREATE ROLE {role}"); }
            catch (System.Data.Common.DbException) { Assert.Ignore("This server has no roles (MySQL 5.7)."); }
            Run(server, $"GRANT ALL ON {Q(_db)}.* TO {role}");
            Run(server, $"CREATE USER '{user}'@'%' IDENTIFIED BY '{password}'");
            Run(server, $"GRANT {role} TO '{user}'@'%'");
            Run(server, Platform == Platform.MariaDb ? $"SET DEFAULT ROLE {role} FOR '{user}'@'%'" : $"SET DEFAULT ROLE ALL TO '{user}'@'%'");

            var config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
            var asTheRole = ConnectionString.Build(Platform, config[$"{ConfigPrefix}:Server"], _db, user, password, config[$"{ConfigPrefix}:Port"],
                ConnectionString.ReadProperties(config, $"{ConfigPrefix}:ConnectionProperties"));
            var file = Path.Join(_dir, FileNameEncoder.Encode("p_gone_" + Guid.NewGuid().ToString("N")[..6]) + ".sql");
            File.WriteAllText(file, "-- script");
            using var probe = new OrphanAbsenceProbe(() =>
            {
                var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(asTheRole);
                conn.Open();
                return conn;
            }, Platform, _db);

            Assert.That(probe.Prove("Procedures", file), Is.EqualTo(AbsenceProof.Gone),
                "the account sees every routine through its role, yet a routine missing from the catalog was not taken as gone");
        }
        finally
        {
            Run(server, $"DROP USER IF EXISTS '{user}'@'%'");
            try { Run(server, $"DROP ROLE IF EXISTS {role}"); } catch (System.Data.Common.DbException) { /* no roles here */ }
        }
    }

    // An account that cannot see every routine: a routine missing from what it is shown may still be there, so its file is
    // not taken for an orphan, and the reason says why. PostgreSQL's catalog shows every object to every role.
    [Test]
    public void ARoutineMissingForAnAccountThatCannotSeeEveryRoutine_IsNotShownGone_AndSaysWhy()
    {
        if (Platform == Platform.PostgreSQL) Assert.Ignore("pg_catalog lists every object to every role.");
        const string user = "ss_probe_narrow", password = "Probe-Narrow-2026x";
        var server = _serverConnection;
        var sqlServer = Platform == Platform.SqlServer;
        try
        {
            if (sqlServer)
            {
                Run(server, $"IF SUSER_ID('{user}') IS NOT NULL DROP LOGIN [{user}]; CREATE LOGIN [{user}] WITH PASSWORD = '{password}', CHECK_POLICY = OFF");
                Run(Connection(_db), $"CREATE USER [{user}] FOR LOGIN [{user}]; ALTER ROLE db_datareader ADD MEMBER [{user}];");
            }
            else
            {
                Run(server, $"DROP USER IF EXISTS '{user}'@'%'");
                Run(server, $"CREATE USER '{user}'@'%' IDENTIFIED BY '{password}'");
                Run(server, $"GRANT SELECT ON {Q(_db)}.* TO '{user}'@'%'");
            }

            var config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
            var narrow = ConnectionString.Build(Platform, config[$"{ConfigPrefix}:Server"], _db, user, password, config[$"{ConfigPrefix}:Port"],
                ConnectionString.ReadProperties(config, $"{ConfigPrefix}:ConnectionProperties"));
            var stem = FileNameEncoder.Encode("p_gone_" + Guid.NewGuid().ToString("N")[..6]);
            var file = Path.Join(_dir, (MySqlFamily ? stem : $"{FileNameEncoder.Encode(Schema)}.{stem}") + ".sql");
            File.WriteAllText(file, "-- script");
            using var probe = new OrphanAbsenceProbe(() =>
            {
                var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(narrow);
                conn.Open();
                return conn;
            }, Platform, _db);

            var proof = probe.Prove("Procedures", file);
            Assert.Multiple(() =>
            {
                Assert.That(proof.Proven, Is.False, "a routine this account cannot be shown was taken for gone");
                Assert.That(proof.ShownPresent, Is.False);
                Assert.That(proof.Reason ?? "(no reason given)", sqlServer
                    ? Does.Contain("lacks VIEW DEFINITION")
                    : Does.Contain("holds no right over all the procedures in the database"));
            });
        }
        finally
        {
            if (sqlServer)
            {
                Microsoft.Data.SqlClient.SqlConnection.ClearAllPools();
                Run(Connection(_db), $"IF USER_ID('{user}') IS NOT NULL DROP USER [{user}]");
                Run(server, $"IF SUSER_ID('{user}') IS NOT NULL DROP LOGIN [{user}]");
            }
            else Run(server, $"DROP USER IF EXISTS '{user}'@'%'");
        }
    }

    private void Run(string connectionString, string sql)
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}

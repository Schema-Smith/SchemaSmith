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
            Run(_serverConnection, $"DROP DATABASE IF EXISTS {Q(_db)} WITH (FORCE)");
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

    private void Run(string connectionString, string sql)
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}

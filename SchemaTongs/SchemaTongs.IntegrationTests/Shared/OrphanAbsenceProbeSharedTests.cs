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

    // The cleanup line for each kind of object, run against the object its file was written for. Only the engine says whether
    // a DROP is one it has: several kinds take no IF EXISTS, or name their table, their scope or their arguments. The file
    // names are the extraction's own; a kind that belongs to no schema has a dot in its name, which is no schema separator.
    [Test]
    public void EachKindsCleanupLine_DropsTheObjectItsFileWasWrittenFor()
    {
        var kinds = Kinds();
        var failures = new System.Collections.Generic.List<string>();
        foreach (var (type, file, create, exists) in kinds)
        {
            var line = CleanupScriptGenerator.GenerateDropStatement(file + ".sql", type, Platform);
            try
            {
                foreach (var statement in create.Split('~')) Run(Connection(_db), statement);
                if (Count(exists) != 1) failures.Add($"{type}: the test's own object was not created");
                Run(Connection(_db), line);
                if (Count(exists) != 0) failures.Add($"{type}: still there after {line}");
                // A line for an object that is already gone does nothing.
                Run(Connection(_db), line);
            }
            catch (System.Data.Common.DbException e)
            {
                failures.Add($"{type}: {line} -> {e.Message}");
            }
        }

        Assert.That(kinds, Has.Count.GreaterThanOrEqualTo(MySqlFamily ? 5 : 11));
        Assert.That(failures, Is.Empty, string.Join("\n", failures));
    }

    private System.Collections.Generic.List<(ScriptObjectType Type, string File, string Create, string Exists)> Kinds()
    {
        if (Platform == Platform.SqlServer)
        {
            const string objects = "SELECT COUNT(*) FROM sys.objects WHERE name = ";
            return [
                (ScriptObjectType.Views, "dbo.k_v", "CREATE VIEW dbo.k_v AS SELECT 1 AS a", objects + "'k_v'"),
                (ScriptObjectType.Functions, "dbo.k_f", "CREATE FUNCTION dbo.k_f() RETURNS INT AS BEGIN RETURN 1 END", objects + "'k_f'"),
                (ScriptObjectType.Procedures, "dbo.k_p", "CREATE PROCEDURE dbo.k_p AS SELECT 1", objects + "'k_p'"),
                (ScriptObjectType.Triggers, "dbo.k_t.k_tr", "CREATE TABLE dbo.k_t (id INT)~CREATE TRIGGER dbo.k_tr ON dbo.k_t AFTER INSERT AS RETURN", objects + "'k_tr'"),
                (ScriptObjectType.DDLTriggers, "k.ddl]'x", "CREATE TRIGGER [k.ddl]]'x] ON DATABASE FOR DROP_SYNONYM AS RETURN", "SELECT COUNT(*) FROM sys.triggers WHERE name = 'k.ddl]''x'"),
                (ScriptObjectType.DataTypes, "dbo.k_type", "CREATE TYPE dbo.k_type FROM INT", "SELECT COUNT(*) FROM sys.types WHERE name = 'k_type'"),
                (ScriptObjectType.Sequences, "dbo.k_seq", "CREATE SEQUENCE dbo.k_seq", objects + "'k_seq'"),
                (ScriptObjectType.Synonyms, "dbo.k_syn", "CREATE SYNONYM dbo.k_syn FOR dbo.k_t", objects + "'k_syn'"),
                (ScriptObjectType.XMLSchemaCollections, "dbo.k]'xml", "CREATE XML SCHEMA COLLECTION dbo.[k]]'xml] AS N'<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:element name=\"a\"/></xs:schema>'", "SELECT COUNT(*) FROM sys.xml_schema_collections WHERE name = 'k]''xml'"),
                (ScriptObjectType.SecurityPolicies, "dbo.k_pol", "CREATE FUNCTION dbo.k_pred(@id INT) RETURNS TABLE WITH SCHEMABINDING AS RETURN SELECT 1 AS ok~CREATE SECURITY POLICY dbo.k_pol ADD FILTER PREDICATE dbo.k_pred(id) ON dbo.k_t", objects + "'k_pol'"),
                (ScriptObjectType.FullTextCatalogs, "k.cat]'x", "CREATE FULLTEXT CATALOG [k.cat]]'x]", "SELECT COUNT(*) FROM sys.fulltext_catalogs WHERE name = 'k.cat]''x'"),
                (ScriptObjectType.FullTextStopLists, "k.stop]'x", "CREATE FULLTEXT STOPLIST [k.stop]]'x];", "SELECT COUNT(*) FROM sys.fulltext_stoplists WHERE name = 'k.stop]''x'")
            ];
        }
        if (Platform == Platform.PostgreSQL)
        {
            const string relation = "SELECT COUNT(*) FROM pg_class WHERE relname = ", routine = "SELECT COUNT(*) FROM pg_proc WHERE proname = ", type = "SELECT COUNT(*) FROM pg_type WHERE typname = ";
            return [
                (ScriptObjectType.Views, "public.k_v", "CREATE VIEW k_v AS SELECT 1 AS a", relation + "'k_v'"),
                (ScriptObjectType.Functions, "public.k_f", "CREATE FUNCTION k_f(a INT) RETURNS INT LANGUAGE sql AS 'SELECT 1'", routine + "'k_f'"),
                (ScriptObjectType.WindowFunctions, "public.k_w", "CREATE FUNCTION k_w() RETURNS BIGINT LANGUAGE internal WINDOW AS 'window_row_number'", routine + "'k_w'"),
                (ScriptObjectType.TriggerFunctions, "public.k_tf", "CREATE FUNCTION k_tf() RETURNS TRIGGER LANGUAGE plpgsql AS 'BEGIN RETURN NEW; END'", routine + "'k_tf'"),
                (ScriptObjectType.Procedures, "public.k_p", "CREATE PROCEDURE k_p(a INT) LANGUAGE sql AS 'SELECT 1'", routine + "'k_p'"),
                (ScriptObjectType.Aggregates, "public.k_a", "CREATE AGGREGATE k_a(INT) (SFUNC = int4pl, STYPE = INT)", routine + "'k_a'"),
                (ScriptObjectType.Aggregates, "public.k_b(integer)", "DROP AGGREGATE IF EXISTS k_b(BIGINT)~CREATE AGGREGATE k_b(BIGINT) (SFUNC = int8pl, STYPE = BIGINT)~CREATE AGGREGATE k_b(INT) (SFUNC = int4pl, STYPE = INT)", routine + "'k_b' AND proargtypes = '23'::oidvector"),
                (ScriptObjectType.Triggers, "public.k_t.k_tr", "CREATE TABLE k_t (id INT)~CREATE FUNCTION k_t_f() RETURNS TRIGGER LANGUAGE plpgsql AS 'BEGIN RETURN NEW; END'~CREATE TRIGGER k_tr BEFORE INSERT ON k_t FOR EACH ROW EXECUTE FUNCTION k_t_f()", "SELECT COUNT(*) FROM pg_trigger WHERE tgname = 'k_tr'"),
                (ScriptObjectType.Rules, "public.k_t.k_r", "CREATE RULE k_r AS ON INSERT TO k_t DO ALSO NOTHING", "SELECT COUNT(*) FROM pg_rewrite WHERE rulename = 'k_r'"),
                (ScriptObjectType.DomainTypes, "public.k_d", "CREATE DOMAIN k_d AS INT", type + "'k_d'"),
                (ScriptObjectType.EnumTypes, "public.k_e", "CREATE TYPE k_e AS ENUM ('a')", type + "'k_e'"),
                (ScriptObjectType.CompositeTypes, "public.k_c", "CREATE TYPE k_c AS (a INT)", type + "'k_c'"),
                (ScriptObjectType.RangeTypes, "public.k_range", "CREATE TYPE k_range AS RANGE (SUBTYPE = float8)", type + "'k_range'"),
                (ScriptObjectType.Sequences, "public.k_seq", "CREATE SEQUENCE k_seq", relation + "'k_seq'"),
                (ScriptObjectType.Collations, "public.k_coll", "CREATE COLLATION k_coll FROM \"C\"", "SELECT COUNT(*) FROM pg_collation WHERE collname = 'k_coll'"),
                (ScriptObjectType.TextSearchConfigurations, "public.k_ts", "CREATE TEXT SEARCH CONFIGURATION k_ts (COPY = simple)", "SELECT COUNT(*) FROM pg_ts_config WHERE cfgname = 'k_ts'"),
                (ScriptObjectType.Publications, "k.pub", "CREATE PUBLICATION \"k.pub\"", "SELECT COUNT(*) FROM pg_publication WHERE pubname = 'k.pub'"),
                (ScriptObjectType.EventTriggers, "k.evt", "CREATE FUNCTION k_evt_f() RETURNS event_trigger LANGUAGE plpgsql AS 'BEGIN END'~CREATE EVENT TRIGGER \"k.evt\" ON sql_drop EXECUTE FUNCTION k_evt_f()", "SELECT COUNT(*) FROM pg_event_trigger WHERE evtname = 'k.evt'")
            ];
        }
        const string named = " WHERE {0}_SCHEMA = DATABASE() AND {0}_NAME = ";
        return [
            (ScriptObjectType.Views, "k_v", "CREATE VIEW k_v AS SELECT 1 AS a", "SELECT COUNT(*) FROM information_schema.VIEWS" + string.Format(named, "TABLE") + "'k_v'"),
            (ScriptObjectType.Functions, "k_f", "CREATE FUNCTION k_f() RETURNS INT DETERMINISTIC RETURN 1", "SELECT COUNT(*) FROM information_schema.ROUTINES" + string.Format(named, "ROUTINE") + "'k_f'"),
            (ScriptObjectType.Procedures, "k_p", "CREATE PROCEDURE k_p() SELECT 1", "SELECT COUNT(*) FROM information_schema.ROUTINES" + string.Format(named, "ROUTINE") + "'k_p'"),
            (ScriptObjectType.Triggers, "k_tr", "CREATE TABLE k_t (id INT)~CREATE TRIGGER k_tr BEFORE INSERT ON k_t FOR EACH ROW SET @k = 1", "SELECT COUNT(*) FROM information_schema.TRIGGERS" + string.Format(named, "TRIGGER") + "'k_tr'"),
            (ScriptObjectType.Events, "k_ev", "CREATE EVENT k_ev ON SCHEDULE EVERY 1 DAY DISABLE DO SELECT 1", "SELECT COUNT(*) FROM information_schema.EVENTS" + string.Format(named, "EVENT") + "'k_ev'")
        ];
    }

    private long Count(string sql)
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(Connection(_db));
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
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

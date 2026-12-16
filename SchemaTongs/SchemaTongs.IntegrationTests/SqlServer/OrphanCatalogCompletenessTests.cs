// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.IO;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

namespace SchemaTongs.IntegrationTests.SqlServer;

/// <summary>
/// Whether SQL Server's catalog shows an account every procedure, so that one missing from it is gone and its file an
/// orphan. A DENY of VIEW DEFINITION hides the object it names from an account that sees the rest through database-wide
/// VIEW DEFINITION, so that account does not see every procedure; it hides nothing from a member of db_owner (measured on
/// SQL Server 2022), who does; and a DENY on a securable that hides no object (a user) hides nothing either.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[TestFixture]
[NonParallelizable]
public class OrphanCatalogCompletenessTests
{
    private const string Owner = "oc_owner_denied", Viewer = "oc_viewer", DeniedViewer = "oc_viewer_denied", Password = "Oc-Probe-2026x!";
    private string _db = "", _dir = "";

    private static string Connection(string database, string user = null, string password = null)
    {
        var config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
        return ConnectionString.Build(Platform.SqlServer, config["SqlServer:Server"], database, user ?? config["SqlServer:User"],
            password ?? config["SqlServer:Password"], config["SqlServer:Port"], ConnectionString.ReadProperties(config, "SqlServer:ConnectionProperties"));
    }

    private static void Run(string connectionString, string sql)
    {
        using var connection = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [OneTimeSetUp]
    public void CreateTheAccounts()
    {
        _db = $"probe_occ_{Guid.NewGuid():N}"[..24];
        DropLogins();
        Run(Connection("master"), $"CREATE DATABASE [{_db}]; CREATE LOGIN [{Owner}] WITH PASSWORD = '{Password}', CHECK_POLICY = OFF; "
                                   + $"CREATE LOGIN [{Viewer}] WITH PASSWORD = '{Password}', CHECK_POLICY = OFF; "
                                   + $"CREATE LOGIN [{DeniedViewer}] WITH PASSWORD = '{Password}', CHECK_POLICY = OFF;");
        Run(Connection(_db), "EXEC('CREATE PROCEDURE dbo.p_hidden AS SELECT 1');");
        Run(Connection(_db), $"CREATE USER [{Owner}] FOR LOGIN [{Owner}]; ALTER ROLE db_owner ADD MEMBER [{Owner}]; DENY VIEW DEFINITION ON dbo.p_hidden TO [{Owner}];"
                             + $"CREATE USER [{Viewer}] FOR LOGIN [{Viewer}]; GRANT VIEW DEFINITION TO [{Viewer}]; "
                             + $"CREATE USER oc_someone WITHOUT LOGIN; DENY VIEW DEFINITION ON USER::oc_someone TO [{Viewer}];"
                             + $"CREATE USER [{DeniedViewer}] FOR LOGIN [{DeniedViewer}]; GRANT VIEW DEFINITION TO [{DeniedViewer}]; DENY VIEW DEFINITION ON dbo.p_hidden TO [{DeniedViewer}];");
        _dir = Path.Join(Path.GetTempPath(), $"OrphanCatalog_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
    }

    [OneTimeTearDown]
    public void DropTheAccounts()
    {
        Run(Connection("master"), $"IF DB_ID(N'{_db}') IS NOT NULL BEGIN ALTER DATABASE [{_db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_db}]; END");
        DropLogins();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static void DropLogins() =>
        Run(Connection("master"), $"IF SUSER_ID(N'{Owner}') IS NOT NULL DROP LOGIN [{Owner}]; IF SUSER_ID(N'{Viewer}') IS NOT NULL DROP LOGIN [{Viewer}]; "
                                   + $"IF SUSER_ID(N'{DeniedViewer}') IS NOT NULL DROP LOGIN [{DeniedViewer}];");

    private string ObjectIdAs(string user, string name)
    {
        using var connection = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(Connection(_db, user, Password));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT CAST(OBJECT_ID(N'{name}') AS VARCHAR(20))";
        return command.ExecuteScalar() as string;
    }

    private AbsenceProof ProveAGoneProcedure(string user)
    {
        var file = Path.Join(_dir, "dbo.p_gone.sql");
        File.WriteAllText(file, "-- script");
        using var probe = new OrphanAbsenceProbe(() =>
        {
            var connection = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(Connection(_db, user, Password));
            connection.Open();
            return connection;
        }, Platform.SqlServer, _db);
        return probe.Prove("Procedures", file);
    }

    // The DENY hides nothing from a db_owner member: the procedure is still there for it, so a missing one is gone.
    [Test]
    public void ADbOwnerMemberDeniedAProcedure_StillSeesIt_SoAMissingProcedureIsGone()
    {
        Assert.That(ObjectIdAs(Owner, "dbo.p_hidden"), Is.Not.Null, "setup: the denied procedure is visible to the db_owner member");
        Assert.That(ProveAGoneProcedure(Owner), Is.EqualTo(AbsenceProof.Gone), "a db_owner member, whom a DENY hides nothing from, was not taken to see every procedure");
    }

    // An account seeing the rest through VIEW DEFINITION has the denied procedure hidden, so a missing one may be there.
    [Test]
    public void AViewDefinitionAccountDeniedAProcedure_DoesNotSeeIt_SoAMissingProcedureIsNotShownGone()
    {
        Assert.That(ObjectIdAs(DeniedViewer, "dbo.p_hidden"), Is.Null, "setup: the denied procedure is hidden from the account");
        Assert.That(ProveAGoneProcedure(DeniedViewer).Proven, Is.False, "an account the DENY hides a procedure from was taken to see every procedure");
    }

    [Test]
    public void AnAccountWithViewDefinitionDeniedOnlyAUser_SeesEveryProcedure() =>
        Assert.That(ProveAGoneProcedure(Viewer), Is.EqualTo(AbsenceProof.Gone), "a DENY on a user, which hides no procedure, counted against the account");
}

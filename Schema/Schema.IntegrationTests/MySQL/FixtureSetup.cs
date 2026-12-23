// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Data.Common;
using System.Globalization;
using System.Threading;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.IntegrationTests.Shared;
using Schema.Isolators;
using Schema.Utility;

namespace Schema.IntegrationTests.MySQL;

[Category("MySQL")]
[SetUpFixture]
public class FixtureSetup
{
    private static string _integrationMainDb = "";
    private static string _integrationSecondaryDb = "";
    private static string _connectionString = "";
    private static bool _initialized;
    private static ServerGlobalGuard _presence;
    private static readonly Lock _lock = new();

    public static string MainDb
    {
        get
        {
            EnsureInitialized();
            return _integrationMainDb;
        }
    }

    public static string SecondaryDb
    {
        get
        {
            EnsureInitialized();
            return _integrationSecondaryDb;
        }
    }

    public static string ConnectionString
    {
        get
        {
            EnsureInitialized();
            return _connectionString;
        }
    }

    /// <summary>
    /// Ensures the test databases are initialized. Called automatically when accessing properties.
    /// Can also be called explicitly from other test projects' SetUpFixture.
    /// </summary>
    public static void EnsureInitialized()
    {
        if (_initialized) return;
        lock (_lock)
        {
            if (_initialized) return;
            new FixtureSetup().Initialize();
            _initialized = true;
        }
    }

    [OneTimeSetUp]
    public void RunBeforeAnyTests()
    {
        EnsureInitialized();
    }

    private void Initialize()
    {
        var config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);

        var server = config["MySQL:Server"] ?? "127.0.0.1";
        var port = config["MySQL:Port"] ?? "3306";
        var user = config["MySQL:User"] ?? "TestUser";
        var password = config["MySQL:Password"] ?? "aCa2d805-41E5@40c4!98e7#92F93zzxo176";

        var mysqlProps = Schema.DataAccess.ConnectionString.ReadProperties(config, "MySQL:ConnectionProperties");
        var extraProps = string.Join("", mysqlProps.Select(p => $"{p.Key}={p.Value};"));
        // Non-pooled: the suite creates a unique database per test, and retained idle pool connections
        // across those per-DB pools otherwise pile up past the MySQL server's max_connections ceiling.
        _connectionString = $"Server={server};Port={port};User={user};Password={password};AllowUserVariables=true;Pooling=false;{extraProps}";

        // Use the literal base token, NOT config["ScriptTokens:*"]: this method overwrites that key
        // below with the full generated name, and ConfigHelper returns a shared config instance reused
        // by the sibling MariaDb fixture. Reading the key back would compound base-on-base
        // (`TestMain_MariaTest_..._Test_...`) past MySQL's 64-char identifier limit when both the MySQL
        // and MariaDb categories run in one process (error 1059). The `_Test_`/`_MariaTest_` prefix in
        // GenerateUniqueDBName already keeps the two engines' database names distinct.
        _integrationSecondaryDb = GenerateUniqueDBName("TestSecondary");
        _integrationMainDb = GenerateUniqueDBName("TestMain");

        // Map MySQL config to Target:* keys used by tools (mutate existing config, don't replace —
        // replacing would lose SqlServer:* and PostgreSQL:* keys needed by other test assemblies).
        // Publish under the shared lock: the four engine fixtures write these same global Target:* /
        // ScriptTokens:* keys, and in the full unfiltered run this OneTimeSetUp can run on the parallel
        // worker lane while a SqlServer/PostgreSQL schema-template test holds the lock mid-quench.
        // Guarding the write means it lands strictly before or after that locked test body, never during.
        lock (FactoryContainer.SharedLockObject)
        {
            config["Target:Server"] = server;
            config["Target:Port"] = port;
            config["Target:User"] = user;
            config["Target:Password"] = password;
            // Product-side connections the quench opens per target DB are non-pooled too (same ceiling reason).
            SharedTargetConnectionProperties.Replace(config, new Dictionary<string, string>(mysqlProps) { ["Pooling"] = "false" });
            config["ScriptTokens:MainDB"] = _integrationMainDb;
            config["ScriptTokens:SecondaryDB"] = _integrationSecondaryDb;
        }

        _presence = ServerGlobalGuard.JoinSuite(Platform.MySQL, _connectionString);
        DropStaleTestDatabases();
        CreateTestDatabases();

        // Register cleanup on process exit for when tests are run from other assemblies
        AppDomain.CurrentDomain.ProcessExit += (_, _) => CleanupIfInitialized();
    }

    private static bool _cleanedUp;

    /// <summary>Drops this fixture's databases if this process created them. For assemblies that borrow the fixture
    /// lazily: its own teardown runs only in this assembly, and a process-exit handler can be cut short.</summary>
    public static void CleanupIfInitialized()
    {
        if (_cleanedUp || !_initialized) return;
        _cleanedUp = true;
        new FixtureSetup().DropTestDatabases();
    }

    /// <summary>How old a test database must be before this sweep will drop it.</summary>
    private static readonly TimeSpan StaleAfter = TimeSpan.FromHours(3);

    /// <summary>
    /// Drop test databases abandoned by earlier runs. <c>OneTimeTearDown</c> drops this run's database, but
    /// it never runs when the process is killed or <c>OneTimeSetUp</c> throws — so they accumulate (~180
    /// were cleared by hand across the four engines on 2026-09-19). They are not merely untidy: on the
    /// MySQL family every INFORMATION_SCHEMA read costs roughly 1.8ms per database ON THE SERVER, so strays
    /// tax every quench, and they quietly corrupted several performance measurements. The age cut is what
    /// makes this safe at startup — the generated name embeds <c>yyyyMMdd_HHmmss</c>, so a database
    /// belonging to a sibling suite running right now is far too young to match. Unparseable names are left
    /// alone.
    /// </summary>
    private void DropStaleTestDatabases()
    {
        try
        {
            using var conn = DbConnectionFactory.ForPlatform(Platform.MySQL).GetDbConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = 120;

            cmd.CommandText = "SELECT SCHEMA_NAME FROM information_schema.SCHEMATA "
                              + "WHERE SCHEMA_NAME REGEXP '^(TestMain|TestSecondary)_Test_[0-9]{8}_' "
                              // Plus every per-class database, <prefix>_Test_<yyyyMMdd>_<HHmmss>_<8>, matched by shape.
                              + "OR SCHEMA_NAME REGEXP '_[Tt]est_[0-9]{8}_[0-9]{6}_[0-9a-fA-F]{8}$'";
            var stale = new List<string>();
            using (var reader = cmd.ExecuteReader())
                while (reader.Read())
                {
                    var name = reader.GetString(0);
                    if (IsOlderThanCutoff(name)) stale.Add(name);
                }

            foreach (var db in stale)
            {
                try
                {
                    cmd.CommandText = $"DROP DATABASE IF EXISTS `{db}`";
                    cmd.ExecuteNonQuery();
                }
                catch (DbException) { /* in use by a live run; leave it */ }
            }
        }
        catch (DbException)
        {
            // Housekeeping must never stop the suite from starting.
        }
    }

    /// <summary>True when a generated name's embedded timestamp is older than <see cref="StaleAfter"/>.</summary>
    private static bool IsOlderThanCutoff(string databaseName)
    {
        // <prefix>_yyyyMMdd_HHmmss_<8 hex>
        var parts = databaseName.Split('_');
        if (parts.Length < 3) return false;
        var stamp = $"{parts[^3]}_{parts[^2]}";
        if (!DateTime.TryParseExact(stamp, "yyyyMMdd_HHmmss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var created))
            return false;

        // S6561 warns against DateTime.Now in elapsed-time maths, which is about benchmarking. This is
        // wall-clock staleness, and it MUST be local: the name is stamped with DateTime.Now, so comparing
        // in UTC would misjudge every name by the machine's offset.
#pragma warning disable S6561
        return DateTime.Now - created > StaleAfter;
#pragma warning restore S6561
    }

    [OneTimeTearDown]
    public void RunAfterAnyTests()
    {
        DropTestDatabases();
    }

    private void CreateTestDatabases()
    {
        // TestUser has been granted CREATE/DROP and SYSTEM_USER privileges via docker init script
        using var conn = DbConnectionFactory.ForPlatform(Platform.MySQL).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();

        // Create test databases
        cmd.CommandText = $"CREATE DATABASE IF NOT EXISTS `{_integrationSecondaryDb}`;";
        cmd.ExecuteNonQuery();

        cmd.CommandText = $"CREATE DATABASE IF NOT EXISTS `{_integrationMainDb}`;";
        cmd.ExecuteNonQuery();

        // Deploy ForgeKindler to main database
        conn.ChangeDatabase(_integrationMainDb);
        ForgeKindler.KindleTheForge(cmd, Platform.MySQL);

        // Create test tables that mirror Sakila structure for integration tests
        MySqlFamilyTestSchema.Create(cmd, _integrationMainDb);

        // Deploy ForgeKindler to secondary database
        conn.ChangeDatabase(_integrationSecondaryDb);
        ForgeKindler.KindleTheForge(cmd, Platform.MySQL);

        conn.Close();
    }

    private static string GenerateUniqueDBName(string dbName)
    {
        dbName = dbName ?? throw new ArgumentNullException(nameof(dbName));
        var uniqueSegment = Guid.NewGuid().ToString().Replace("-", "_").Substring(0, 8);
        return $"{dbName}_Test_{DateTime.Now:yyyyMMdd_HHmmss}_{uniqueSegment}";
    }

    private void DropTestDatabases()
    {
        try
        {
            using var conn = DbConnectionFactory.ForPlatform(Platform.MySQL).GetDbConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();

            DropOneDatabase(cmd, _integrationSecondaryDb);
            DropOneDatabase(cmd, _integrationMainDb);

            conn.Close();
        }
        catch
        {
            // Ignore errors during cleanup
        }
        finally
        {
            _presence?.Dispose();
        }
    }

    private static void DropOneDatabase(IDbCommand cmd, string dbName)
    {
        if (string.IsNullOrEmpty(dbName)) return;
        cmd.CommandText = $"DROP DATABASE IF EXISTS `{dbName}`;";
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Gets a connection string for the main test database.
    /// </summary>
    public static string GetMainDbConnectionString()
    {
        EnsureInitialized();
        return _connectionString + $"Database={_integrationMainDb};";
    }

    /// <summary>
    /// Gets a connection string for the secondary test database.
    /// </summary>
    public static string GetSecondaryDbConnectionString()
    {
        EnsureInitialized();
        return _connectionString + $"Database={_integrationSecondaryDb};";
    }
}

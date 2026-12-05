// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

namespace Schema.IntegrationTests.Shared;

/// <summary>
/// Every routine the kindle installs must create without a server warning. A warning at CREATE never fails the kindle,
/// so nothing else notices one: a deprecated form (an integer display width, utf8mb3) is warned about on every install
/// until the server version that removes it fails the kindle outright. Each batch the kindle runs is run again in a
/// database of its own, under the kindle's sql_mode, and the server's warnings are read after it.
/// </summary>
public abstract class KindleServerWarningsSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string MainConnectionString { get; }

    [Test]
    public void EveryKindledBatch_CreatesWithoutAServerWarning()
    {
        var database = "SsKindleWarn_" + Guid.NewGuid().ToString("N")[..8];
        using var connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        Exec(command, $"CREATE DATABASE `{database}`");
        try
        {
            connection.ChangeDatabase(database);
            using var sqlMode = MySqlSessionSettings.UseParseNeutralSqlMode(command);
            bool? checkConstraintsReadable = Platform == Platform.MariaDb ? ForgeKindler.ReportsCheckConstraints(command) : null;
            var warnings = new List<string>();
            var batches = 0;
            foreach (var script in ForgeKindler.GetKindlingScripts(Platform))
            foreach (var batch in BatchSplitter.Split(ForgeKindler.ResolveKindleScript(script.FileName, Platform, script.ReplaceParseJson,
                         script.ReplaceTableDef, checkConstraintsReadable: checkConstraintsReadable)))
            {
                Exec(command, batch);
                batches++;
                command.CommandText = "SHOW WARNINGS";
                using var reader = command.ExecuteReader();
                // A Note is the server confirming a DROP ... IF EXISTS found nothing, which a fresh database always gives.
                while (reader.Read())
                    if (!string.Equals(reader.GetString(0), "Note", StringComparison.OrdinalIgnoreCase))
                        warnings.Add($"{script.FileName}: {reader.GetString(0)} {reader.GetValue(1)} {reader.GetString(2)}");
            }

            Assert.That(batches, Is.GreaterThan(100), "the kindle's batches were not all run; the scripts or the split are broken");
            Assert.That(warnings, Is.Empty, "the server warned while creating these kindled routines");
        }
        finally
        {
            Exec(command, $"DROP DATABASE IF EXISTS `{database}`");
        }
    }

    private static void Exec(IDbCommand command, string sql)
    {
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}

// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using Schema.Domain;
using Schema.Utility;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// The MySQL-family helpers answer only for the database they are kindled in, so a test that deploys into a scratch
/// database kindles that database, as a target is, and calls its helpers there.
/// </summary>
internal static class ScratchDatabaseHelpers
{
    public static void KindleInto(IDbCommand command, Platform platform, string database)
    {
        command.CommandText = "SELECT DATABASE()";
        var previous = Convert.ToString(command.ExecuteScalar());
        var timeout = command.CommandTimeout;
        command.CommandTimeout = 300;
        command.CommandText = $"USE `{database}`";
        command.ExecuteNonQuery();
        ForgeKindler.KindleTheForge(command, platform);
        command.CommandTimeout = timeout;
        if (string.IsNullOrEmpty(previous)) return;
        command.CommandText = $"USE `{previous}`";
        command.ExecuteNonQuery();
    }
}

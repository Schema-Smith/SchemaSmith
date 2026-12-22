// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using log4net;
using NSubstitute;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A database's progress lines start with its <c>[server].[database]</c> scope, which the JSON log moves into fields. A
/// message that names the database again shows it twice in a plain log and keeps it in the JSON message.
/// </summary>
public static class RepeatedScope
{
    public static List<string> MessagesNamingTheirDatabaseAgain(ILog progressLog, string server, string database)
    {
        var prefix = $"[{server}].[{database}]";
        return progressLog.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name is "Info" or "Warn" or "Error")
            .Select(c => c.GetArguments()[0]?.ToString() ?? "")
            .Where(m => m.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Where(m => m[prefix.Length..].Contains($"[{database}]", StringComparison.OrdinalIgnoreCase))
            .ToList();
    }
}

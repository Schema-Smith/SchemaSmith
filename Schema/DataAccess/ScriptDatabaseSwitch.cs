// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Text.RegularExpressions;
using Schema.Domain;
using Schema.Utility;

namespace Schema.DataAccess;

/// <summary>
/// Whether a script batch may have switched its session to another database, so the deploy switches back to the target
/// after the script. Seeing a switch that is not there costs one harmless switch back; missing one leaves the rest of the
/// deploy in the other database.
/// </summary>
public static class ScriptDatabaseSwitch
{
    // USE as a word, followed by whitespace of any kind, a backtick, a bracket or a quote (USE`db`, USE[db], USE<tab>db), or by
    // a comment (USE/*c*/db, USE-- c and a line break; USE# c on MySQL and MariaDB, where seeing it elsewhere costs a switch back).
    private static readonly Regex UseStatement = new(@"\bUSE(?:[\s`\[""'#]|/\*|--)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public static bool MayChangeDatabase(string batch, Platform platform) =>
        batch.ContainsIgnoringCase("USE ")
        // A PostgreSQL session cannot change database, and its reset reopens the connection: its check stays as it was.
        || (platform.GetBasePlatform() != Platform.PostgreSQL && UseStatement.IsMatch(batch));
}

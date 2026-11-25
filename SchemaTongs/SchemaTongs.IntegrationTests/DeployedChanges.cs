// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using Schema.Utility;

namespace SchemaTongs.IntegrationTests;

/// <summary>
/// The last run's summary: its id, whether the run read its change audit at all, and the changes it made. A quiet redeploy is
/// proven by a different run id, an instrumented summary and no changes; a summary that recorded nothing would pass otherwise.
/// </summary>
internal sealed record DeployedChanges(string RunId, bool Instrumented, List<string> Changes)
{
    private static readonly HashSet<string> Applied = ["created", "modified", "dropped", "rebuilt", "renamed", "changed"];

    public static DeployedChanges Read()
    {
        var summary = JObject.Parse(File.ReadAllText(Path.Join(ConfigHelper.ResolveLogPath(), "SchemaQuench - Summary.json")));
        var changes = summary.SelectTokens("objectChanges.details[*]")
            .Where(d => Applied.Contains((string)d["action"] ?? ""))
            .Select(d => $"{d["objectType"]} {d["objectName"]} {d["action"]}")
            .ToList();
        return new DeployedChanges((string)summary.SelectToken("run.id"), (bool?)summary.SelectToken("objectChanges.instrumented") ?? false, changes);
    }
}

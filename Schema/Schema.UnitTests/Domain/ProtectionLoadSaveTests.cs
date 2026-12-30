// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Schema.Domain.MariaDb;
using Schema.Domain.MySQL;
using Schema.Domain.PostgreSQL;
using Schema.Domain.SqlServer;
using Schema.Utility;

namespace Schema.UnitTests.Domain;

// Left out, these settings mean "as the server has it"; switched off, the file says so. A load and a save must keep the two apart.
[TestFixture]
public class ProtectionLoadSaveTests
{
    private static readonly TestCaseData[] Settings =
    [
        new(typeof(PostgreSqlTable), "RowLevelSecurity", new JValue(false)),
        new(typeof(PostgreSqlTable), "RowLevelSecurity", new JValue(true)),
        new(typeof(PostgreSqlTable), "ForceRowLevelSecurity", new JValue(false)),
        new(typeof(PostgreSqlTable), "ForceRowLevelSecurity", new JValue(true)),
        new(typeof(PostgreSqlPolicy), "Permissive", new JValue("PERMISSIVE")),
        new(typeof(PostgreSqlPolicy), "Command", new JValue("ALL")),
        new(typeof(PostgreSqlPolicy), "Roles", new JValue("PUBLIC")),
        new(typeof(SqlServerTable), "IsTemporal", new JValue(false)),
        new(typeof(SqlServerTable), "IsTemporal", new JValue(true)),
        new(typeof(SqlServerColumn), "DataMaskFunction", new JValue("")),
        new(typeof(MySqlEvent), "Status", new JValue("ENABLE")),
        new(typeof(MariaDbTable), "Encrypted", new JValue(false)),
        new(typeof(MariaDbTable), "Encrypted", new JValue(true)),
    ];

    [TestCaseSource(nameof(Settings))]
    public void AValueTheFileStates_SurvivesALoadAndASave(Type type, string property, JValue value)
    {
        var saved = LoadAndSave(type, new JObject { ["Name"] = "x", [property] = value });

        Assert.That(saved.ContainsKey(property), Is.True, $"{property} was stated and the save dropped it");
        Assert.That(JToken.DeepEquals(saved[property], value), Is.True, $"{property} was {value} and came back as {saved[property]}");
    }

    [TestCaseSource(nameof(Settings))]
    public void AValueTheFileLeavesOut_IsStillLeftOut(Type type, string property, JValue value)
    {
        var saved = LoadAndSave(type, new JObject { ["Name"] = "x" });

        Assert.That(saved.ContainsKey(property), Is.False, $"{property} was left out and the save wrote {saved[property]}");
    }

    private static JObject LoadAndSave(Type type, JObject file) =>
        JObject.Parse(JsonHelper.Serialize(JsonConvert.DeserializeObject(file.ToString(), type)!));
}

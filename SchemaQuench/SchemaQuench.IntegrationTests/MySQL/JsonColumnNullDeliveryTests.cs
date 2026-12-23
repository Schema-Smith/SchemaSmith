// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using NUnit.Framework;
using Schema.Domain;
using Schema.Utility;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MySQL;

[Category("MySQL")]
[Category("Integration")]
[NonParallelizable]
public class JsonColumnNullDeliveryTests : JsonColumnNullDeliverySharedTests
{
    protected override Platform Platform => Platform.MySQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MySQL";
    protected override string ProductName => "JsonColumnNullDelivery";

    protected override string ExpectedRows => "1:<NULL>:<NULL> | 2:STRING:\"null\" | 3:BOOLEAN:false | 4:INTEGER:0 | 5:OBJECT:{\"a\": 1} | 6:STRING:\"café \\\"x\\\"\"";

    // 8.0.11-8.0.20 read a JSON null as the document null, which a NOT NULL column takes; current MySQL's JSON_TABLE gives
    // SQL NULL, which it refuses ("Column 'j' cannot be null"), as before.
    protected override string ExpectedNotNullRow =>
        MergeScriptHelper.JsonTableMisreadsScalarsMySql(Scalar("SELECT VERSION()")?.ToString()) ? "1:NULL:null" : null;

    protected override string SkipReason() =>
        Scalar("SELECT VERSION()")?.ToString() is { } version && version.StartsWith("5.", StringComparison.Ordinal)
            ? "Data delivery requires MySQL 8.0 (JSON_TABLE); this target downgrades it." : null;
}

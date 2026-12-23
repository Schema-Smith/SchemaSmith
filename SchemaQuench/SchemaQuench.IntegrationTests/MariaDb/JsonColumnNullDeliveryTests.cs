// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using Schema.Utility;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MariaDb;

[Category("MariaDb")]
[Category("Integration")]
[NonParallelizable]
public class JsonColumnNullDeliveryTests : JsonColumnNullDeliverySharedTests
{
    protected override Platform Platform => Platform.MariaDb;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MariaDB";
    protected override string ProductName => "JsonColumnNullDelivery";

    protected override string ExpectedRows => "1:<NULL>:<NULL> | 2:STRING:\"null\" | 3:BOOLEAN:false | 4:INTEGER:0 | 5:OBJECT:{\"a\":1} | 6:STRING:\"café \\\"x\\\"\"";

    protected override string ExpectedNotNullRow => "1:NULL:null";

    // MariaDB stores JSON as text, spaced as the row source wrote it; compare it compact.
    protected override string JsonText(string column) => $"JSON_COMPACT({column})";

    // Below 10.4.3 a JSON column carries no json_valid check, so nothing marks it as JSON and it is delivered as text.
    protected override string SkipReason() =>
        VersionHelper.ParsePatchComparable(Scalar("SELECT VERSION()")?.ToString(), Platform.MariaDb) < 100403
            ? "A JSON column cannot be told from LONGTEXT below MariaDB 10.4.3; it is delivered as text there." : null;
}

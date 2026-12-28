// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

[Category("PostgreSQL")]
[Category("Integration")]
[NonParallelizable]
public class ExtractThenDeployTests : ExtractThenDeploySharedTests
{
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection(MainDb);
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string ProductName => "ExtractThenDeployProduct";
    protected override string Quote(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";
    protected override string Table(string name) => $"public.{name}";
    protected override string SettingsSchema => "public";
}

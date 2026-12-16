// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using NUnit.Framework;
using SchemaQuench.IntegrationTests.MySQL;

namespace SchemaQuench.IntegrationTests.MariaDb;

/// <summary>
/// Every convergence case, again in a database whose collation is utf8mb4_turkish_ci, where i and I are different letters.
/// Nothing the deploy compares follows the database collation here; this keeps it that way.
/// </summary>
[Category("MariaDb")]
[Category("Integration")]
[NonParallelizable]
public class TurkishEnumeratedValueConvergenceTests : EnumeratedValueConvergenceTests
{
    private readonly string _database = "turkish_" + Guid.NewGuid().ToString("N")[..10];

    protected override string MainDb => _database;
    protected override string MainConnectionString => TestConnection(_database);

    protected override void BeforeConnecting() => TurkishMySqlFamily.Create(TestConnection("information_schema"), _database);

    [OneTimeTearDown]
    public void DropTheDatabase() => TurkishMySqlFamily.Drop(TestConnection("information_schema"), _database);
}

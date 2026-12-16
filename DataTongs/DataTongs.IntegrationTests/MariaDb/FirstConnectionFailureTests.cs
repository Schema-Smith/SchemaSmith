// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using DataTongs.IntegrationTests.Shared;

namespace DataTongs.IntegrationTests.MariaDb;

[Category("MariaDb")]
[Category("Integration")]
[TestFixture]
[NonParallelizable]
public class FirstConnectionFailureTests : FirstConnectionFailureSharedTests
{
    protected override Platform Platform => Platform.MariaDb;
    protected override string ConfigPrefix => "MariaDB";
    protected override string ExistingDatabase => "mysql";
}

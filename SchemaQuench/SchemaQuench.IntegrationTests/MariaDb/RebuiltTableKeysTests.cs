// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MariaDb;

[Category("MariaDb")]
[Category("Integration")]
[TestFixture]
public class RebuiltTableKeysTests : RebuiltTableKeysMySqlFamilySharedTests
{
    protected override Platform Platform => Platform.MariaDb;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => FixtureSetup.GetMainDbConnectionString();
    protected override string ConfigPrefix => "MariaDB";
    protected override string ConstraintColumns => Server >= new Version(10, 8) ? "tag DESC" : "tag";
    protected override bool HasChecks => Server >= new Version(10, 2, 22);
    protected override string PriceCheck => HasChecks ? base.PriceCheck : "";
    protected override string CheckConstraints => HasChecks ? base.CheckConstraints : "";
    protected override string Checks => $"""
        SELECT GROUP_CONCAT(CONCAT(c.CONSTRAINT_NAME, ' ', c.CHECK_CLAUSE) ORDER BY c.CONSTRAINT_NAME SEPARATOR '; ')
          FROM INFORMATION_SCHEMA.CHECK_CONSTRAINTS c WHERE c.CONSTRAINT_SCHEMA = DATABASE() AND c.TABLE_NAME = '{Table}'
        """;
}

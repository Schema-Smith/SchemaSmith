// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Utility;

namespace Schema.UnitTests.Utility;

[TestFixture]
public class InternalExtendedPropertiesTests
{
    [Test]
    public void Names_ContainsProductName()
    {
        Assert.That(InternalExtendedProperties.Names, Does.Contain("ProductName"));
    }

    [Test]
    public void SqlExclusionFilter_ContainsProductName()
    {
        Assert.That(InternalExtendedProperties.SqlExclusionFilter, Does.Contain("N'ProductName'"));
    }
}

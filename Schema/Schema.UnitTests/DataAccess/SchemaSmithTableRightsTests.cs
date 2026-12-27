// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Data;
using System.Linq;
using NSubstitute;
using NUnit.Framework;
using Schema.DataAccess;

namespace Schema.UnitTests.DataAccess;

// What a refused right says is tested on a server, by the deploys of an account without it.
[TestFixture]
public class SchemaSmithTableRightsTests
{
    [Test]
    public void EveryTableADeployWrites_IsAsked_ByStatementsThatTouchNoRow()
    {
        var sent = new List<string>();
        var command = Substitute.For<IDbCommand>();
        command.When(c => c.ExecuteNonQuery()).Do(_ => sent.Add(command.CommandText));

        SchemaSmithTableRights.Check(command, "shop");

        foreach (var table in new[] { "SchemaSmith_ProductOwnership", "SchemaSmith_ChangeAudit", "SchemaSmith_PendingIndexSwaps", "SchemaSmith_RebuildSetAsideForeignKeys", "SchemaSmith_StatusMessages" })
            Assert.That(sent, Has.Some.Contains($"INSERT INTO {table} "), table);
        Assert.That(sent.SelectMany(s => s.Split(';')).Where(s => !s.Contains("WHERE 1 = 0")), Is.Empty, "a statement that could touch a row");
    }
}

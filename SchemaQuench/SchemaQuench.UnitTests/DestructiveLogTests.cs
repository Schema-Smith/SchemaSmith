// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;

namespace SchemaQuench.UnitTests;

public class DestructiveLogTests
{
    [TestCase(1L, "column dbo.T.C changed INT -> TINYINT, which can change its values without an error (about 1 row)")]
    [TestCase(1200L, "column dbo.T.C changed INT -> TINYINT, which can change its values without an error (about 1,200 rows)")]
    [TestCase(0L, "column dbo.T.C changed INT -> TINYINT, which can change its values without an error (about 0 rows)")]
    public void Describe_CountsRowsInTheRightNumber(long rows, string expected) =>
        Assert.That(DestructiveLog.Describe(new ChangeAuditRow("type change", "dbo.T.C", DestructiveLog.Action, "warned", Detail: "INT -> TINYINT", EstimatedRows: rows)),
            Is.EqualTo(expected));

    [Test]
    public void Describe_APolicyDrop_NamesThePolicyAndNoRows() =>
        Assert.That(DestructiveLog.Describe(new ChangeAuditRow("policy drop", "public.t.p", DestructiveLog.Action, "warned")), Is.EqualTo("policy public.t.p dropped"));

    [TestCase(null, "table dbo.T dropped (about 3 rows)")]
    [TestCase("SchemaSmith.CustomTableDrop", "table dbo.T handed to the drop hook SchemaSmith.CustomTableDrop (about 3 rows)")]
    public void Describe_ATableDrop_NamesTheDropHookWhenOneTakesTheTable(string hook, string expected) =>
        Assert.That(DestructiveLog.Describe(new ChangeAuditRow("table drop", "dbo.T", DestructiveLog.Action, "warned", Detail: hook, EstimatedRows: 3)),
            Is.EqualTo(expected));

    [TestCase(false, "policy drop")]
    [TestCase(true, "table drop", "policy drop")]
    [TestCase(true, "column drop")]
    public void ARefusalNamesTheSettings_OnlyWhereOneKeepsTheObject(bool namesTheSettings, params string[] kinds)
    {
        var advice = DestructiveLog.OtherWaysOut(kinds.Select(k => new ChangeAuditRow(k, "public.t.x", DestructiveLog.Action, "refused")).ToList());

        Assert.Multiple(() =>
        {
            Assert.That(advice, namesTheSettings ? Does.Contain("DropColumnsRemovedFromProduct or PreventDrop") : Does.Contain("keep it with PreventDrop").And.Not.Contain("DropColumns"));
            Assert.That(advice, kinds.Contains("policy drop") && namesTheSettings ? Does.Contain("only PreventDrop keeps a policy") : Does.Not.Contain("policy"));
        });
    }
}

// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Data;
using log4net;
using NSubstitute;
using NUnit.Framework;
using Schema.Domain;
using Schema.Utility;

namespace Schema.UnitTests.Utility;

public class SetAsideTableShapeTests
{
    private ILog _progress = null!;

    [SetUp]
    public void CaptureTheLog()
    {
        _progress = Substitute.For<ILog>();
        LogFactory.Register("ProgressLog", _progress);
    }

    [TearDown]
    public void ReleaseTheLog() => LogFactory.Clear();

    private static (IDbCommand Command, List<string> Ran) Command(long oldShape, DataTable rows)
    {
        var ran = new List<string>();
        var command = Substitute.For<IDbCommand>();
        command.ExecuteScalar().Returns(_ => { ran.Add(command.CommandText); return oldShape; });
        command.ExecuteReader().Returns(_ => { ran.Add(command.CommandText); return rows.CreateDataReader(); });
        command.ExecuteNonQuery().Returns(_ => { ran.Add(command.CommandText); return 0; });
        return (command, ran);
    }

    private static DataTable Rows(params string[][] rows)
    {
        var table = new DataTable();
        foreach (var c in new[] { "ChildSchema", "ChildTable", "KeyName", "Definition" }) table.Columns.Add(c);
        foreach (var r in rows) table.Rows.Add(r[0], r[1], r[2], r[3]);
        return table;
    }

    [TestCase(Platform.MySQL)]
    [TestCase(Platform.MariaDb)]
    [TestCase(Platform.SqlServer)]
    [TestCase(Platform.PostgreSQL)]
    public void AnOldShapeTable_IsDropped_AndEveryRowItHeldIsNamed_NoneRun(Platform platform)
    {
        var (command, ran) = Command(1, Rows(["d", "payroll", "fk_a", "FOREIGN KEY (`id`) REFERENCES `d`.`par` (`id`), DROP COLUMN `salary`"]));

        SetAsideTableShape.RetireOldShape(command, platform);

        Assert.Multiple(() =>
        {
            Assert.That(ran, Has.Count.EqualTo(3), "a shape check, one read, one drop -- nothing else is run");
            Assert.That(ran[2], Does.StartWith("DROP TABLE").And.Contain("RebuildSetAsideForeignKeys"));
            Assert.That(ran, Has.None.Contains("salary"), "a recorded definition is never run");
        });
        _progress.Received(1).Warn(Arg.Is<object>(o => o.ToString()!.Contains("d.payroll.fk_a") && o.ToString()!.Contains("DROP COLUMN `salary`")));
        _progress.Received(1).Info(Arg.Is<object>(o => o.ToString()!.Contains("held 1 key(s)") && o.ToString()!.Contains("not restored automatically")));
    }

    [Test]
    public void ATableInTheCurrentShape_IsLeftAlone()
    {
        var (command, ran) = Command(0, Rows());

        SetAsideTableShape.RetireOldShape(command, Platform.MySQL);

        Assert.That(ran, Has.Count.EqualTo(1), "only the shape check runs");
        _progress.DidNotReceiveWithAnyArgs().Info(default);
        _progress.DidNotReceiveWithAnyArgs().Warn(default);
    }
}

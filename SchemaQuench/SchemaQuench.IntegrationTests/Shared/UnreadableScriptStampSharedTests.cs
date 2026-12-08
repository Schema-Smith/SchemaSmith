// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// An object script whose stamp could not be read was reported as never stamped (reason notStamped) without a word, so a
/// stamp that exists and an unreadable one looked the same. The run now warns once, with the engine's message, and gives
/// the reason stampUnreadable. Here a column the stamp read selects is renamed for the test, which fails the read as a
/// missing SELECT right would.
/// </summary>
[NonParallelizable]
public abstract class UnreadableScriptStampSharedTests : ObjectScriptDeployFixture
{
    protected abstract string ProcedureScript { get; }
    protected abstract string DropProcedure { get; }
    protected abstract string BreakTheStamp { get; }
    protected abstract string MendTheStamp { get; }
    protected abstract string ProcedureAuditName { get; }

    [SetUp]
    public void AStampedProcedure()
    {
        Exec(DropProcedure);
        WritePackage("""{ "FolderPath": "Procedures", "QuenchSlot": "Objects", "ObjectType": "Procedures" }""", "Procedures");
        WriteFile("Procedures", "p_stamp.sql", ProcedureScript);
        Deploy();
        Exec(BreakTheStamp);
    }

    [TearDown]
    public void MendIt()
    {
        Exec(MendTheStamp);
        Exec(DropProcedure);
    }

    [Test]
    public void AStampThatCannotBeRead_IsSaidOnce_AndIsNotReportedAsNeverStamped()
    {
        var result = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(result.Log.Count(l => l != null && l.Contains("The script stamps could not be read")), Is.EqualTo(1),
                "the unreadable stamp was not said once; log: " + string.Join(" | ", result.Log.Where(l => l != null && l.StartsWith("WARN"))));
            Assert.That(result.Audit.Where(r => r.Action == "ran" && r.ObjectName.Contains(ProcedureAuditName)).Select(r => r.Reason),
                Is.EqualTo(new[] { ModuleRunReason.StampUnreadable }), "the script's reason: " + result.DescribeAudit());
        });
    }
}

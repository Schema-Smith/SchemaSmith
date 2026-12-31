// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;

namespace SchemaQuench.UnitTests;

[TestFixture]
public class WouldRefuseExceptionTests
{
    private static readonly ChangeAuditRow Created = new("table", "dbo.a", "wouldCreate");
    private static readonly ChangeAuditRow Key = new("foreignKey", "dbo.a.fk", "wouldRefuse", Detail: "its columns differ");
    private static readonly ChangeAuditRow Drop = new("table drop", "dbo.old", "destructive", "wouldRefuse", EstimatedRows: 3);

    [Test]
    public void NothingRefused_IsNull() => Assert.That(WouldRefuseException.Of([Created, Drop with { Mode = "allowed" }]), Is.Null);

    [Test]
    public void ARefusal_IsNamedOnce_WithItsReason()
    {
        var refusal = WouldRefuseException.Of([Created, Key, Key]);

        Assert.That((refusal.Message, refusal.Destructive), Is.EqualTo(("The deploy would refuse: foreignKey dbo.a.fk: its columns differ.", false)));
    }

    [Test]
    public void BothKinds_AreNamed_AndTheFailureIsDestructive()
    {
        var refusal = WouldRefuseException.Of([Key, Drop]);

        Assert.That(refusal.Message, Is.EqualTo("Destructive change would be refused (DestructiveChangePolicy is fail): table dbo.old dropped (about 3 rows). "
                                                + "The deploy would refuse: foreignKey dbo.a.fk: its columns differ."));
        Assert.That(refusal.Destructive, Is.True);
    }
}

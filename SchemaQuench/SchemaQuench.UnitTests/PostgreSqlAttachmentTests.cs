// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;

namespace SchemaQuench.UnitTests;

public class PostgreSqlAttachmentTests
{
    [TestCase("CREATE TRIGGER trg BEFORE UPDATE ON orders FOR EACH ROW EXECUTE FUNCTION f()", "trigger", "public.orders.trg")]
    [TestCase("create or replace trigger Trg after update of a, b or insert on Sales.Orders for each row execute function f()", "trigger", "sales.orders.trg")]
    [TestCase("CREATE CONSTRAINT TRIGGER \"My \"\"T\"\"\" AFTER INSERT ON \"Sales\".\"Orders\" DEFERRABLE FOR EACH ROW EXECUTE FUNCTION f()", "trigger", "Sales.Orders.My \"T\"")]
    [TestCase("CREATE OR REPLACE RULE r AS ON UPDATE TO sales.orders WHERE NEW.b = 9 DO INSTEAD NOTHING", "rule", "sales.orders.r")]
    [TestCase("DO $$ BEGIN CREATE RULE r AS ON DELETE TO orders DO ALSO NOTIFY x; END $$", "rule", "public.orders.r")]
    [TestCase("CREATE PUBLICATION pub FOR TABLE sales.orders WHERE (b > 0)", "publication", "pub sales.orders")]
    [TestCase("ALTER PUBLICATION \"Pub\" SET TABLE orders", "publication", "Pub public.orders")]
    public void AScriptIsFoundByTheNameTheAuditGives(string script, string kind, string auditName) =>
        Assert.That(PostgreSqlAttachment.In([script]).Single().IsNamed(kind, auditName), Is.True);

    [Test]
    public void AScriptWithSeveral_GivesEach() =>
        Assert.That(PostgreSqlAttachment.In(["""
            CREATE TRIGGER one BEFORE UPDATE ON t FOR EACH ROW EXECUTE FUNCTION f();
            CREATE TRIGGER two BEFORE DELETE ON u FOR EACH ROW EXECUTE FUNCTION f();
            """, null]).Select(a => $"{a.Table}.{a.Name}"), Is.EqualTo(new[] { "t.one", "u.two" }));

    [Test]
    public void AnotherTablesTriggerOfTheSameName_IsNotIt() =>
        Assert.That(PostgreSqlAttachment.In(["CREATE TRIGGER trg BEFORE UPDATE ON orders FOR EACH ROW EXECUTE FUNCTION f()"]).Single().IsNamed("trigger", "public.items.trg"), Is.False);
}

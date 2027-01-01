// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Data;
using System.IO;
using NSubstitute;
using Schema.Delivery;

namespace Schema.UnitTests.Delivery;

[TestFixture]
public class DataDeliveryProcessorTests
{
    private class TestColumn : IDeliverableColumn
    {
        public string Name { get; set; }
        public bool Nullable { get; set; }
        public string DataType { get; set; }
    }

    private class TestFK : IDeliverableForeignKey
    {
        public string Columns { get; set; }
        public string RelatedTable { get; set; }
        public string RelatedTableSchema { get; set; }
    }

    private class TestTable : IDeliverableTable
    {
        public string Name { get; set; }
        public string Schema { get; set; }
        public IReadOnlyList<DataDelivery> DataDeliveries { get; set; } = new List<DataDelivery>();
        public IReadOnlyList<IDeliverableColumn> DeliverableColumns { get; set; } = new List<IDeliverableColumn>();
        public IReadOnlyList<IDeliverableForeignKey> DeliverableForeignKeys { get; set; } = new List<IDeliverableForeignKey>();
    }

    private IMergeScriptHelper _mockHelper;
    private IDbCommand _mockCommand;
    private List<string> _executedScripts;
    private List<string> _logs;

    [TearDown]
    public void TearDown()
    {
        _mockCommand?.Dispose();
    }

    // The view an account holding PROCESS reads, or null for one that cannot read InnoDB's catalog.
    private string _innoDbReadable;
    private string _lastSql;

    private sealed class NoProcessException() : System.Data.Common.DbException("Access denied; you need (at least one of) the PROCESS privilege(s) for this operation");

    [SetUp]
    public void SetUp()
    {
        _innoDbReadable = null;
        _mockHelper = Substitute.For<IMergeScriptHelper>();
        _mockCommand = Substitute.For<IDbCommand>();
        // The delivery account sees every table, unless a test says otherwise (DataDeliveryProcessor.ForeignKeyViewGap).
        _mockCommand.ExecuteScalar().Returns(1L);
        // ... and cannot read InnoDB's foreign-key catalog (no PROCESS) unless a test gives it that.
        _lastSql = null;
        _mockCommand.When(c => c.CommandText = Arg.Any<string>()).Do(ci => _lastSql = ci.Arg<string>());
        _mockCommand.When(c => c.ExecuteReader()).Do(_ =>
        {
            if (_innoDbReadable == null && (_lastSql ?? "").Contains("INNODB_", StringComparison.Ordinal)) throw new NoProcessException();
        });
        _executedScripts = new List<string>();
        _logs = new List<string>();

        _mockHelper.GetKeyColumns(Arg.Any<IDbCommand>(), Arg.Any<string>(), Arg.Any<string>())
            .Returns("Id");
        _mockHelper.BuildMergeScript(Arg.Any<IDbCommand>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>(),
            Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>())
            .Returns(ci => $"MERGE INTO {ci.ArgAt<string>(2)}");
    }

    // The second pass of an insert-only delivery fills the deferred columns the data carries.
    private void DataWithTheReference(DataDeliveryContext context)
    {
        context.ReadFileContent = _ => "[{\"Id\": 1, \"AssigneeId\": 1}]";
        _mockHelper.GetColumnMetadata(Arg.Any<IDbCommand>(), Arg.Any<string>(), Arg.Any<string>())
            .Returns([new MergeColumnInfo { Name = "Id", DataType = "int", JsonParseType = "INT" }, new MergeColumnInfo { Name = "AssigneeId", DataType = "int", JsonParseType = "INT" }]);
    }

    private DataDeliveryContext MakeContext(IList<IDeliverableTable> tables)
    {
        return new DataDeliveryContext
        {
            Tables = tables,
            Platform = "SqlServer",
            Command = _mockCommand,
            DatabaseName = "TestDB",
            TemplateRootPath = "/tmp",
            ScriptHelper = _mockHelper,
            ReadFileContent = path => "[{\"Id\": 1}]",
            ExecuteScript = (name, script) => _executedScripts.Add(script),
            ProgressLog = msg => _logs.Add(msg),
            ProgressLogError = msg => _logs.Add($"ERROR: {msg}")
        };
    }

    [Test]
    public void DeliverTables_NoTables_DoesNothing()
    {
        var processor = new DataDeliveryProcessor();
        var context = MakeContext(new List<IDeliverableTable>());

        processor.DeliverTables(context);

        Assert.That(_executedScripts, Is.Empty);
    }

    [Test]
    public void DeliverTables_NullContext_DoesNothing()
    {
        var processor = new DataDeliveryProcessor();
        Assert.DoesNotThrow(() => processor.DeliverTables(null));
    }

    [Test]
    public void DeliverTables_MergeTypeNone_SkipsTable()
    {
        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Config", Schema = "dbo",
                DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "None", ContentFile = "data.json" } }
            }
        };

        processor.DeliverTables(MakeContext(tables));

        Assert.That(_executedScripts, Is.Empty);
    }

    [Test]
    public void DeliverTables_SingleTable_Delivers()
    {
        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Users", Schema = "dbo",
                DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert", ContentFile = "users.json" } }
            }
        };

        processor.DeliverTables(MakeContext(tables));

        Assert.That(_executedScripts, Has.Count.EqualTo(1));
        Assert.That(_executedScripts[0], Does.Contain("Users"));
    }

    // The declared order puts the referencing table first; it has to wait for its twin, which is another table.
    [TestCase("orders", "Orders")]
    [TestCase("orders", "orders")]
    public void DeliverTables_TablesDifferingOnlyInCase_AreEachDelivered_TheReferencedOneFirst(string referenced, string spelledInTheKey)
    {
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = referenced == spelledInTheKey ? "Orders" : "Items", Schema = "dbo",
                DeliverableColumns = [new TestColumn { Name = "Ref", Nullable = false }],
                DeliverableForeignKeys = [new TestFK { Columns = "Ref", RelatedTable = spelledInTheKey, RelatedTableSchema = "dbo" }],
                DataDeliveries = [new DataDelivery { MergeType = "Insert", ContentFile = "a.json" }]
            },
            new TestTable { Name = referenced, Schema = "dbo", DataDeliveries = [new DataDelivery { MergeType = "Insert", ContentFile = "b.json" }] }
        };

        new DataDeliveryProcessor().DeliverTables(MakeContext(tables));

        Assert.That(_executedScripts, Is.EqualTo(new[] { $"MERGE INTO {referenced}", $"MERGE INTO {tables[0].Name}" }));
    }

    [Test]
    public void DeliverTables_MySqlBelowFloor_SkipsDeliveryWithClearLog()
    {
        // MySQL 5.7 has neither JSON_TABLE nor recursive CTEs, so automatic data delivery is unsupported.
        // Default policy (warn) => skip all delivery with a clear message; no merge script is executed.
        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Config", Schema = "dbo",
                DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert", ContentFile = "data.json" } }
            }
        };
        var context = MakeContext(tables);
        context.Platform = "MySQL";
        context.MySqlServerVersionNum = 507; // MySQL 5.7
        var downgrades = new List<(string Type, string Name)>();
        context.RecordDowngrade = (type, name) => downgrades.Add((type, name));

        processor.DeliverTables(context);

        Assert.That(_executedScripts, Is.Empty, "No data may be delivered below the MySQL 8.0 floor.");
        Assert.That(_logs, Has.Some.Contains("MySQL 8.0"), "A clear skip message naming the floor must be logged.");
        Assert.That(downgrades, Has.Some.Matches<(string Type, string Name)>(d => d.Type == "data delivery" && d.Name.Contains("Config")));
    }

    // Below compatibility level 130 there is no OPENJSON, so a JSON delivery used to be skipped (warn) or abort the run
    // (fail). The XML shred works at every level, so the delivery is converted and delivered instead, whatever the policy.
    [TestCase(100, "warn", "Xml")]
    [TestCase(100, "fail", "Xml")]
    [TestCase(130, "warn", "Json")]
    public void DeliverTables_SqlServerJsonDelivery_BelowCompat130_IsDeliveredAsXml(int compatLevel, string policy, string expectedEncoding)
    {
        var built = new List<(string Data, string Encoding)>();
        _mockHelper.BuildMergeScript(Arg.Any<IDbCommand>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>(),
            Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>(),
            Arg.Any<int>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<string>())
            .Returns(ci =>
            {
                built.Add((ci.ArgAt<string>(3), ci.ArgAt<string>(14)));
                return $"MERGE INTO {ci.ArgAt<string>(2)}";
            });

        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Config", Schema = "dbo",
                // ContentEncoding null => Json (the default encoding).
                DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert", ContentFile = "data.json" } }
            }
        };
        var context = MakeContext(tables);
        context.SqlServerCompatibilityLevel = compatLevel;
        context.UnsupportedFeaturePolicy = policy;
        var downgrades = new List<(string Type, string Name)>();
        context.RecordDowngrade = (type, name) => downgrades.Add((type, name));

        processor.DeliverTables(context);

        var expectedData = expectedEncoding == "Xml" ? Schema.Utility.MergeScriptHelper.JsonPayloadToXml("[{\"Id\": 1}]") : "[{\"Id\": 1}]";
        Assert.Multiple(() =>
        {
            Assert.That(built, Is.EqualTo(new[] { (expectedData, expectedEncoding) }), "the merge is built from the delivered content and encoding");
            Assert.That(_executedScripts, Has.Count.EqualTo(1));
            Assert.That(downgrades, Is.Empty, "nothing is left undelivered, so nothing is downgraded");
            Assert.That(_logs.Any(l => l.Contains("Delivering dbo.Config") && l.Contains($"(converted to Xml for compatibility level {compatLevel})")), Is.EqualTo(expectedEncoding == "Xml"),
                "the delivery line says when the payload was converted; log: " + string.Join(" | ", _logs));
        });
    }

    // XML cannot hold a control character or a lone half of a surrogate pair (which a Json file holds as its escape), so
    // such a file is not converted: the run stops before anything is delivered, naming the column and the character, and
    // says the level at which the Json is delivered as it is. A JSON reader would otherwise turn a lone half into U+FFFD.
    [TestCase(@"[{""Id"": 1, ""Note"": ""a\u0001b""}]", 0x0001)]
    [TestCase(@"[{""Id"": 1, ""Note"": ""a\ud800b""}]", 0xD800)]
    public void DeliverTables_SqlServerJsonDelivery_BelowCompat130_AValueXmlCannotHold_StopsTheRunNamingIt(string content, int character)
    {
        _mockHelper.BuildMergeScript(Arg.Any<IDbCommand>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>(),
            Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>(),
            Arg.Any<int>(), Arg.Any<int>(), Arg.Any<string>())
            .Returns(ci => $"MERGE INTO {ci.ArgAt<string>(2)}");
        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Config", Schema = "dbo",
                DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert", ContentFile = "data.json" } }
            }
        };
        var context = MakeContext(tables);
        context.SqlServerCompatibilityLevel = 100;
        context.ReadFileContent = _ => content;

        Assert.Throws<InvalidOperationException>(() => processor.DeliverTables(context));

        Assert.Multiple(() =>
        {
            Assert.That(_executedScripts, Is.Empty, "nothing is delivered");
            Assert.That(_logs, Has.Some.Contains("ERROR:").And.Contains("Config").And.Contains("column Note").And.Contains($"0x{character:X4}")
                .And.Contains("XML cannot hold").And.Contains("compatibility level 100").And.Contains("130"), string.Join(" | ", _logs));
            Assert.That(_logs, Has.None.Contains("Error reading content file"), "the file was read; it is the value XML cannot hold");
        });
    }

    [Test]
    public void DeliverTables_SqlServerBelowJsonCliff_XmlDelivery_StillDelivers()
    {
        // XML shredding (.nodes()/.value()) works at every compatibility level, so an Xml-encoded
        // delivery is NOT skipped below the JSON cliff — it applies like any other.
        _mockHelper.BuildMergeScript(Arg.Any<IDbCommand>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>(),
            Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>(),
            Arg.Any<int>(), Arg.Any<int>(), Arg.Any<string>())
            .Returns(ci => $"MERGE INTO {ci.ArgAt<string>(2)}");

        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Config", Schema = "dbo",
                DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert", ContentFile = "data.xml", ContentEncoding = "Xml" } }
            }
        };
        var context = MakeContext(tables);
        context.SqlServerCompatibilityLevel = 100;
        context.ReadFileContent = _ => "<rows><row><c n=\"Id\">1</c></row></rows>";

        processor.DeliverTables(context);

        Assert.That(_executedScripts, Has.Count.EqualTo(1), "An XML delivery must still apply below the JSON cliff.");
    }

    [Test]
    public void DeliverTables_TwoDeliveriesOneTable_DeliversBothInOrder()
    {
        // Both deliveries carry a non-blank ShouldApplyExpression, so each is gate-evaluated
        // against _mockCommand.ExecuteScalar() — make both gates pass so this test still
        // exercises "two distinct deliveries fire in order", independent of gating.
        _mockCommand.ExecuteScalar().Returns(1);
        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Ref", Schema = "dbo",
                DataDeliveries = new List<DataDelivery>
                {
                    new DataDelivery { MergeType = "Insert", ContentFile = "a.json", ShouldApplyExpression = "1=1", VariantName = "a" },
                    new DataDelivery { MergeType = "Insert", ContentFile = "b.json", ShouldApplyExpression = "1=1", VariantName = "b" }
                }
            }
        };

        var context = MakeContext(tables);
        // The shared [SetUp] mocks return identical content/scripts for both deliveries, which
        // can't distinguish "ran two distinct deliveries in order" from "ran one twice". Make
        // content encode the resolved content-file path, and echo that content (tableData, arg
        // index 3) through BuildMergeScript's output so the emitted script reveals which
        // delivery actually produced it.
        context.ReadFileContent = path => $"[{{\"Id\":\"{System.IO.Path.GetFileName(path!.Replace('\\', '/'))}\"}}]";
        _mockHelper.BuildMergeScript(Arg.Any<IDbCommand>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>(),
            Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>())
            .Returns(ci => $"MERGE INTO {ci.ArgAt<string>(2)} USING {ci.ArgAt<string>(3)}");

        processor.DeliverTables(context);

        Assert.That(_executedScripts, Has.Count.EqualTo(2));
        Assert.That(_executedScripts[0], Does.Contain("a.json").And.Not.Contain("b.json"),
            "First executed script must be the a.json delivery, not a repeat of b.json.");
        Assert.That(_executedScripts[1], Does.Contain("b.json").And.Not.Contain("a.json"),
            "Second executed script must be the b.json delivery, not a repeat of a.json.");
    }

    // ---------- ShouldApplyExpression gate evaluation (#278) ----------

    [Test]
    public void DeliverTables_GateFalse_SkipsDeliveryAndLogs()
    {
        _mockCommand.ExecuteScalar().Returns(0); // gate evaluates false
        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Seed", Schema = "dbo",
                DataDeliveries = new List<DataDelivery>
                {
                    new DataDelivery { MergeType = "Insert", ContentFile = "seed.json",
                                       ShouldApplyExpression = "DB_NAME() = 'Dev'", VariantName = "dev-seed" }
                }
            }
        };

        processor.DeliverTables(MakeContext(tables));

        Assert.That(_executedScripts, Is.Empty);
        Assert.That(_logs, Has.Some.Contains("Skipping data delivery").And.Some.Contains("dev-seed"));
    }

    [Test]
    public void DeliverTables_TwoVariants_OnlyGatePassingApplies()
    {
        // First variant's gate true, second false: use a sequenced scalar.
        _mockCommand.ExecuteScalar().Returns(1, 0);
        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Ref", Schema = "dbo",
                DataDeliveries = new List<DataDelivery>
                {
                    new DataDelivery { MergeType = "Insert", ContentFile = "dev.json",  ShouldApplyExpression = "DB_NAME()='Dev'",  VariantName = "dev" },
                    new DataDelivery { MergeType = "Insert", ContentFile = "prod.json", ShouldApplyExpression = "DB_NAME()='Prod'", VariantName = "prod" }
                }
            }
        };

        processor.DeliverTables(MakeContext(tables));

        Assert.That(_executedScripts, Has.Count.EqualTo(1));
    }

    [Test]
    public void DeliverTables_GateThrows_PropagatesFailClosed()
    {
        _mockCommand.ExecuteScalar().Returns(_ => throw new Exception("bad gate"));
        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Seed", Schema = "dbo",
                DataDeliveries = new List<DataDelivery>
                {
                    new DataDelivery { MergeType = "Insert", ContentFile = "seed.json", ShouldApplyExpression = "broken", VariantName = "x" }
                }
            }
        };

        Assert.Throws<Exception>(() => processor.DeliverTables(MakeContext(tables)));
    }

    [Test]
    public void DeliverTables_SchemaTemplate_SubstitutesIterationSchemaIntoGateExpression()
    {
        // The gate expression is verbatim text handed to GateEvaluator.ShouldApply, which sets
        // it as command.CommandText and executes it directly against the server — there is no
        // engine-level token resolution between here and the database. Mirrors the MergeFilter
        // bug (slice 7): if a schema-template Table.json's ShouldApplyExpression contains
        // {{SchemaName}}, the literal token must not reach the server.
        string capturedCommandText = null;
        _mockCommand.ExecuteScalar().Returns(ci =>
        {
            capturedCommandText = _mockCommand.CommandText;
            return 1;
        });

        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Lookups", Schema = "dbo",
                DataDeliveries = new List<DataDelivery>
                {
                    new DataDelivery
                    {
                        MergeType = "Insert",
                        ContentFile = "lookups.json",
                        ShouldApplyExpression = "SCHEMA_NAME() = '{{SchemaName}}'",
                        VariantName = "tenant-gate"
                    }
                }
            }
        };
        var context = MakeContext(tables);
        context.SchemaName = "tenant_acme";

        processor.DeliverTables(context);

        Assert.That(capturedCommandText, Does.Contain("tenant_acme"),
            "ShouldApplyExpression must have {{SchemaName}} substituted with the iteration's resolved schema.");
        Assert.That(capturedCommandText, Does.Not.Contain("{{SchemaName}}"),
            "Literal {{SchemaName}} must never reach the gate evaluation command text.");
        Assert.That(_executedScripts, Has.Count.EqualTo(1), "Gate evaluated true, so the delivery must apply.");
    }

    [Test]
    public void DeliverTables_RegularTemplate_GateExpressionPassedThroughUnchanged()
    {
        // Regression guard: regular templates (SchemaName empty) must not touch
        // ShouldApplyExpression, mirroring DeliverTables_RegularTemplate_MergeFilterPassedThroughUnchanged.
        string capturedCommandText = null;
        _mockCommand.ExecuteScalar().Returns(ci =>
        {
            capturedCommandText = _mockCommand.CommandText;
            return 1;
        });

        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Lookups", Schema = "dbo",
                DataDeliveries = new List<DataDelivery>
                {
                    new DataDelivery
                    {
                        MergeType = "Insert",
                        ContentFile = "lookups.json",
                        ShouldApplyExpression = "SCHEMA_NAME() = '{{SchemaName}}'",
                        VariantName = "tenant-gate"
                    }
                }
            }
        };
        var context = MakeContext(tables); // SchemaName defaults to ""

        processor.DeliverTables(context);

        Assert.That(capturedCommandText, Does.Contain("{{SchemaName}}"),
            "Regular templates (blank SchemaName) must leave the gate expression's literal token unchanged.");
    }

    // ---------- Gate token vocabulary uniformity (N2) ----------

    [Test]
    public void ResolveGateExpression_ResolvesVersionTokens_NotJustSchemaName()
    {
        var resolved = DataDeliveryProcessor.ResolveGateExpression(
            "{{CompatibilityLevel}} >= 130 AND '{{SchemaName}}' = 'tenant_acme'",
            "tenant_acme",
            new List<KeyValuePair<string, string>> { new("CompatibilityLevel", "150") });

        Assert.That(resolved, Is.EqualTo("150 >= 130 AND 'tenant_acme' = 'tenant_acme'"));
    }

    [Test]
    public void DeliverTables_RegularTemplate_VersionTokenGate_ResolvesInsteadOfErroring()
    {
        // The bug (N2): the old resolver early-returned unchanged whenever SchemaName was blank —
        // which is every regular (non-schema) template — so a version-token gate NEVER resolved
        // outside a schema-template iteration, and {{CompatibilityLevel}} reached the server as
        // literal text. This is the exact symptom reported: a plain DataDelivery.ShouldApplyExpression
        // of "{{CompatibilityLevel}} >= 130" on a regular template.
        string capturedCommandText = null;
        _mockCommand.ExecuteScalar().Returns(ci =>
        {
            capturedCommandText = _mockCommand.CommandText;
            return 1;
        });

        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Lookups", Schema = "dbo",
                DataDeliveries = new List<DataDelivery>
                {
                    new DataDelivery
                    {
                        MergeType = "Insert",
                        ContentFile = "lookups.json",
                        ShouldApplyExpression = "{{CompatibilityLevel}} >= 130",
                        VariantName = "modern-only"
                    }
                }
            }
        };
        var context = MakeContext(tables); // SchemaName defaults to "" — a regular template
        context.VersionTokens = new List<KeyValuePair<string, string>> { new("CompatibilityLevel", "150") };

        processor.DeliverTables(context);

        Assert.That(capturedCommandText, Does.Not.Contain("{{CompatibilityLevel}}"),
            "The version token must be substituted before the gate reaches the server.");
        Assert.That(capturedCommandText, Does.Contain("150 >= 130"));
        Assert.That(_executedScripts, Has.Count.EqualTo(1), "Gate evaluated true, so the delivery must apply.");
    }

    [Test]
    public void DeliverTables_SchemaTemplate_SchemaNameAndVersionTokensBothResolve()
    {
        // Uniformity means every gate resolves every token meaningful at that site — a schema-template
        // iteration has both {{SchemaName}} and the version tokens available simultaneously.
        string capturedCommandText = null;
        _mockCommand.ExecuteScalar().Returns(ci =>
        {
            capturedCommandText = _mockCommand.CommandText;
            return 1;
        });

        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Lookups", Schema = "dbo",
                DataDeliveries = new List<DataDelivery>
                {
                    new DataDelivery
                    {
                        MergeType = "Insert",
                        ContentFile = "lookups.json",
                        ShouldApplyExpression = "{{CompatibilityLevel}} >= 130 AND SCHEMA_NAME() = '{{SchemaName}}'",
                        VariantName = "tenant-modern-gate"
                    }
                }
            }
        };
        var context = MakeContext(tables);
        context.SchemaName = "tenant_acme";
        context.VersionTokens = new List<KeyValuePair<string, string>> { new("CompatibilityLevel", "150") };

        processor.DeliverTables(context);

        Assert.That(capturedCommandText, Does.Not.Contain("{{"),
            "Every token in the expression must resolve — neither token left behind.");
        Assert.That(capturedCommandText, Does.Contain("150 >= 130"));
        Assert.That(capturedCommandText, Does.Contain("tenant_acme"));
    }

    [Test]
    public void DeliverTables_GatedDelivery_Applies_LogsVariantNameSuffix()
    {
        // Fix 2 (#278 QA finding): the apply/"Delivering" log line must echo VariantName the
        // same way the skip line already does, for consistency and debuggability.
        _mockCommand.ExecuteScalar().Returns(1);
        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Seed", Schema = "dbo",
                DataDeliveries = new List<DataDelivery>
                {
                    new DataDelivery { MergeType = "Insert", ContentFile = "seed.json",
                                       ShouldApplyExpression = "1=1", VariantName = "dev-seed" }
                }
            }
        };

        processor.DeliverTables(MakeContext(tables));

        Assert.That(_logs, Has.Some.Match(@"Delivering dbo\.Seed \[dev-seed\]"));
    }

    [Test]
    public void DeliverTables_UngatedDelivery_BlankVariantName_LogsPlainDeliveringLine()
    {
        // Regression guard: a single ungated delivery (blank VariantName) must keep logging the
        // exact plain "Delivering {tableKey}" line — no suffix — so existing behavior/tests for
        // the common case are unaffected.
        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Users", Schema = "dbo",
                DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert", ContentFile = "users.json" } }
            }
        };

        processor.DeliverTables(MakeContext(tables));

        Assert.That(_logs, Has.Some.EqualTo("    Delivering dbo.Users"));
    }

    [Test]
    public void DeliverTables_InvalidMergeType_ThrowsWithErrors()
    {
        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Users", Schema = "dbo",
                DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "InvalidType", ContentFile = "users.json" } }
            }
        };

        Assert.Throws<InvalidOperationException>(() => processor.DeliverTables(MakeContext(tables)));
    }

    // An encoding the deploy does not know was read as JSON; like a MergeType it does not know, it stops the delivery
    // before any table delivers, whether or not that delivery's gate would pass.
    [TestCase("Csv", null)]
    [TestCase("Jsn", null)]
    [TestCase("Csv", "1 = 0")]
    public void DeliverTables_UnknownContentEncoding_StopsBeforeAnyTableDelivers(string encoding, string gate)
    {
        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable { Name = "Roles", Schema = "dbo", DataDeliveries = [new DataDelivery { MergeType = "Insert", ContentFile = "roles.json" }] },
            new TestTable
            {
                Name = "Users", Schema = "dbo",
                DataDeliveries = [new DataDelivery { MergeType = "Insert", ContentFile = "users.json", ContentEncoding = encoding, ShouldApplyExpression = gate }]
            }
        };

        var ex = Assert.Throws<InvalidOperationException>(() => processor.DeliverTables(MakeContext(tables)));
        Assert.Multiple(() =>
        {
            Assert.That(ex!.Message, Does.Contain("ContentEncoding"));
            Assert.That(_logs, Has.Some.Contains("Users").And.Contains($"'{encoding}'").And.Contains("Json, Xml"));
            Assert.That(_executedScripts, Is.Empty, "no table delivers");
        });
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("Json")]
    [TestCase("json")]
    [TestCase("XML")]
    public void DeliverTables_AKnownContentEncoding_InAnyCase_Delivers(string encoding)
    {
        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Users", Schema = "dbo",
                DataDeliveries = [new DataDelivery { MergeType = "Insert", ContentFile = "users.json", ContentEncoding = encoding }]
            }
        };

        var context = MakeContext(tables);
        if (encoding == "XML") context.ReadFileContent = _ => "<rows><row><c n=\"Id\">1</c></row></rows>";

        processor.DeliverTables(context);

        Assert.That(_logs, Has.Some.EqualTo("    Delivering dbo.Users"));
    }

    [Test]
    public void DeliverTables_DependencyOrder_ParentBeforeChild()
    {
        var processor = new DataDeliveryProcessor();
        var parent = new TestTable
        {
            Name = "Customers", Schema = "dbo",
            DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert", ContentFile = "customers.json" } }
        };
        var child = new TestTable
        {
            Name = "Orders", Schema = "dbo",
            DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert", ContentFile = "orders.json" } },
            DeliverableColumns = new List<IDeliverableColumn>
            {
                new TestColumn { Name = "CustomerId", Nullable = false }
            },
            DeliverableForeignKeys = new List<IDeliverableForeignKey>
            {
                new TestFK { Columns = "CustomerId", RelatedTable = "Customers", RelatedTableSchema = "dbo" }
            }
        };

        processor.DeliverTables(MakeContext(new List<IDeliverableTable> { child, parent }));

        Assert.That(_executedScripts, Has.Count.EqualTo(2));
        Assert.That(_executedScripts[0], Does.Contain("Customers"));
        Assert.That(_executedScripts[1], Does.Contain("Orders"));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void DeliverTables_NullableFK_UsesDeferredMerge_AndFillsWhatTheDataCarries(bool carried)
    {
        var processor = new DataDeliveryProcessor();
        var parent = new TestTable
        {
            Name = "Employees", Schema = "dbo",
            DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert", ContentFile = "employees.json" } }
        };
        var child = new TestTable
        {
            Name = "Tasks", Schema = "dbo",
            DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert", ContentFile = "tasks.json" } },
            DeliverableColumns = new List<IDeliverableColumn>
            {
                new TestColumn { Name = "AssigneeId", Nullable = true }
            },
            DeliverableForeignKeys = new List<IDeliverableForeignKey>
            {
                new TestFK { Columns = "AssigneeId", RelatedTable = "Employees", RelatedTableSchema = "dbo" }
            }
        };

        var context = MakeContext(new List<IDeliverableTable> { child, parent });
        if (carried) DataWithTheReference(context);

        processor.DeliverTables(context);

        Assert.That(_executedScripts, Has.Count.EqualTo(carried ? 3 : 2));
        Assert.That(_executedScripts[0], Does.Contain("Employees"));
        Assert.That(_executedScripts.Skip(1), Has.All.Contains("Tasks"));
    }

    // A two-pass delivery is delivered only when its second pass lands: pass 1 inserts the rows with the deferred
    // foreign-key columns NULL, so a failed pass 2 leaves the table without them, and the summary must not say otherwise.
    [Test]
    public void DeliverTables_DeferredMergeWhosePass2Fails_IsNotRecordedAsDelivered()
    {
        var processor = new DataDeliveryProcessor();
        var parent = new TestTable
        {
            Name = "Employees", Schema = "dbo",
            DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert", ContentFile = "employees.json" } }
        };
        var child = new TestTable
        {
            Name = "Tasks", Schema = "dbo",
            DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert", ContentFile = "tasks.json" } },
            DeliverableColumns = new List<IDeliverableColumn> { new TestColumn { Name = "AssigneeId", Nullable = true } },
            DeliverableForeignKeys = new List<IDeliverableForeignKey>
            {
                new TestFK { Columns = "AssigneeId", RelatedTable = "Employees", RelatedTableSchema = "dbo" }
            }
        };
        var recorded = new List<string>();
        var context = MakeContext(new List<IDeliverableTable> { child, parent });
        context.RecordDelivery = recorded.Add;
        DataWithTheReference(context);
        var tasksRuns = 0;
        context.ExecuteScript = (name, script) =>
        {
            if (name == "Tasks" && ++tasksRuns == 2) throw new InvalidOperationException("pass 2 failed");
            _executedScripts.Add(script);
        };

        Assert.Throws<DataDeliveryFailedException>(() => processor.DeliverTables(context));

        Assert.That(tasksRuns, Is.EqualTo(3), "pass 1, pass 2, and the added rows taken back");
        Assert.That(recorded, Is.EqualTo(new[] { "dbo.Employees" }));
    }

    [Test]
    public void DeliverTables_DeferredMerge_IsRecordedOnceWhenBothPassesLand()
    {
        var processor = new DataDeliveryProcessor();
        var parent = new TestTable
        {
            Name = "Employees", Schema = "dbo",
            DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert", ContentFile = "employees.json" } }
        };
        var child = new TestTable
        {
            Name = "Tasks", Schema = "dbo",
            DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert", ContentFile = "tasks.json" } },
            DeliverableColumns = new List<IDeliverableColumn> { new TestColumn { Name = "AssigneeId", Nullable = true } },
            DeliverableForeignKeys = new List<IDeliverableForeignKey>
            {
                new TestFK { Columns = "AssigneeId", RelatedTable = "Employees", RelatedTableSchema = "dbo" }
            }
        };
        var recorded = new List<string>();
        var context = MakeContext(new List<IDeliverableTable> { child, parent });
        context.RecordDelivery = recorded.Add;

        processor.DeliverTables(context);

        Assert.That(recorded, Is.EquivalentTo(new[] { "dbo.Employees", "dbo.Tasks" }));
    }

    [Test]
    public void DeliverTables_WhatIf_DoesNotExecute()
    {
        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Users", Schema = "dbo",
                DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert", ContentFile = "users.json" } }
            }
        };
        var context = MakeContext(tables);
        context.WhatIf = true;

        processor.DeliverTables(context);

        Assert.That(_executedScripts, Is.Empty);
        Assert.That(_logs, Has.Some.Contains("Delivering"));
        Assert.That(_logs, Has.Some.Contains("Would DELIVER:").And.Some.Contains("Users"));
    }

    [Test]
    public void DeliverTables_WhatIf_ReportsAFileTheDeployWouldRefuse_InsteadOfWouldDeliver()
    {
        var context = MakeContext([new TestTable
        {
            Name = "Users", Schema = "dbo",
            DeliverableColumns = [new TestColumn { Name = "[Id]" }, new TestColumn { Name = "[Name]" }],
            DataDeliveries = [new DataDelivery { MergeType = "Insert", ContentFile = "users.json" }]
        }]);
        context.WhatIf = true;
        context.ReadFileContent = _ => "[{\"Id\":1,\"Name\":\"a\",\"name\":\"b\"}]";

        var refusal = Assert.Catch(() => new DataDeliveryProcessor().DeliverTables(context));

        Assert.Multiple(() =>
        {
            Assert.That(refusal!.ToString(), Does.Contain("more than one key for column 'Name'"));
            Assert.That(_logs, Has.None.Contains("Would DELIVER"));
        });
    }

    [Test]
    public void DeliverTables_WhatIf_LogsWouldDeliverPerAppliedVariant()
    {
        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Users", Schema = "dbo",
                DataDeliveries = new List<DataDelivery>
                {
                    new DataDelivery { MergeType = "Insert", ContentFile = "eu.json", VariantName = "EU" },
                    new DataDelivery { MergeType = "Insert", ContentFile = "us.json", VariantName = "US" }
                }
            }
        };
        var context = MakeContext(tables);
        context.WhatIf = true;

        processor.DeliverTables(context);

        Assert.That(_logs.Exists(l => l.Contains("Would DELIVER") && l.Contains("[EU]")),
            "WhatIf must report a Would DELIVER line carrying the EU variant name.");
        Assert.That(_logs.Exists(l => l.Contains("Would DELIVER") && l.Contains("[US]")),
            "WhatIf must report a Would DELIVER line carrying the US variant name.");
    }

    [Test]
    public void ValidateDeleteCascade_MySql_EmptyTableList_ReturnsEmpty()
    {
        var errors = DataDeliveryProcessor.ValidateDeleteCascade(_mockCommand, "MySQL", "testdb",
            new List<(string, string)>());

        Assert.That(errors, Is.Empty);
        _mockCommand.DidNotReceive().ExecuteReader();
    }

    [Test]
    public void ValidateDeleteCascade_MySql_NoCascadeFKs_ReturnsEmpty()
    {
        var mockReader = Substitute.For<IDataReader>();
        mockReader.Read().Returns(false);
        _mockCommand.ExecuteReader().Returns(mockReader);

        var errors = DataDeliveryProcessor.ValidateDeleteCascade(_mockCommand, "MySQL", "testdb",
            new List<(string, string)> { ("testdb", "Users") });

        Assert.That(errors, Is.Empty);
    }

    // InnoDB's catalog lists every foreign key on the server to an account that can read it (PROCESS), whatever its rights on
    // the child's table: such an account's view is complete, so it is not refused for want of a server-wide table right.
    [TestCase("MySQL")]
    [TestCase("MariaDb")]
    public void ForeignKeyViewGap_AnAccountThatReadsInnoDbsCatalog_IsNotRefused(string platform)
    {
        _innoDbReadable = "INNODB_FOREIGN";
        _mockCommand.ExecuteScalar().Returns(0L);
        _mockCommand.ExecuteReader().Returns(Substitute.For<IDataReader>());

        Assert.That(DataDeliveryProcessor.ForeignKeyViewGap(_mockCommand, platform, "appdb"), Is.Null);
    }

    // A server-wide REFERENCES held through a role is in no information_schema privilege view; SHOW GRANTS states it.
    [TestCase("MySQL", "GRANT REFERENCES ON *.* TO `r_dly`")]
    [TestCase("MariaDb", "GRANT REFERENCES ON `%`.* TO `r_dly`")]
    public void ForeignKeyViewGap_AServerWideRightHeldThroughARole_IsSeen(string platform, string grantLine)
    {
        _mockCommand.ExecuteScalar().Returns(0L);
        var grants = Substitute.For<IDataReader>();
        grants.Read().Returns(true, false);
        grants.GetString(0).Returns(grantLine);
        _mockCommand.ExecuteReader().Returns(grants);

        Assert.That(DataDeliveryProcessor.ForeignKeyViewGap(_mockCommand, platform, "appdb"), Is.Null);
    }

    [TestCase("MySQL")]
    [TestCase("MariaDb")]
    public void ForeignKeyViewGap_WithoutAServerWideRightOrInnoDbsCatalog_NamesBothGrants(string platform)
    {
        _mockCommand.ExecuteScalar().Returns(0L);

        Assert.That(DataDeliveryProcessor.ForeignKeyViewGap(_mockCommand, platform, "appdb"),
            Does.Contain("GRANT REFERENCES ON *.*").And.Contain("or GRANT PROCESS ON *.*"));
    }

    // Read from InnoDB's catalog, a cascading foreign key from a table in another database, which the account cannot see
    // through information_schema, is reported; only ON DELETE CASCADE is asked for (TYPE bit 1).
    [Test]
    public void ValidateDeleteCascade_MySql_FromInnoDbsCatalog_ReportsACascadeFromAnotherDatabase()
    {
        _innoDbReadable = "INNODB_FOREIGN";
        var rows = Substitute.For<IDataReader>();
        rows.Read().Returns(true, false);
        rows.GetString(0).Returns("other/child_ibfk_1");
        rows.GetString(1).Returns("other/child");
        // The first read tries the view; the second asks it for the foreign keys.
        _mockCommand.ExecuteReader().Returns(Substitute.For<IDataReader>(), rows);

        var errors = DataDeliveryProcessor.ValidateDeleteCascade(_mockCommand, "MySQL", "appdb", new List<(string, string)> { ("appdb", "parent") });

        var sql = _mockCommand.ReceivedCalls().Where(c => c.GetMethodInfo().Name == "set_CommandText").Select(c => (string)c.GetArguments()[0]).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(errors, Has.Count.EqualTo(1));
            Assert.That(errors.FirstOrDefault() ?? "", Does.Contain("`child_ibfk_1`").And.Contain("`other`.`child`").And.Contain("`parent`"));
            Assert.That(sql, Has.Some.Contains("FROM information_schema.INNODB_FOREIGN WHERE REF_NAME = @ss_fk_parent AND (TYPE & 1) = 1"),
                "only a cascade is asked for");
            Assert.That(sql, Has.None.Contains("REFERENTIAL_CONSTRAINTS"), "the incomplete view was read as well");
        });
    }

    // MySQL 8.0.0-8.0.15 give every key TYPE 0 in INNODB_FOREIGN whatever its rules (measured on 8.0.11-8.0.15; right from
    // 8.0.16, and in 5.7's and MariaDB's INNODB_SYS_FOREIGN), so the catalog cannot say there which key cascades.
    [TestCase("8.0.11", false)]
    [TestCase("8.0.15-log", false)]
    [TestCase("8.0.16", true)]
    [TestCase("8.0.46", true)]
    [TestCase("8.4.3", true)]
    [TestCase("5.7.16-log", true)]
    [TestCase("10.2.13-MariaDB-10.2.13+maria~jessie", true)]
    [TestCase(null, true)]
    public void InnoDbForeignKeyRuleIsRecorded_ByServerVersion(string serverVersion, bool expected)
        => Assert.That(DataDeliveryProcessor.InnoDbForeignKeyRuleIsRecorded(serverVersion), Is.EqualTo(expected));

    // On those patches the catalog still lists every key into the table, so it still proves none is hidden; each key's rule
    // is read from information_schema, and a key whose rule the account cannot read there is refused by name.
    private List<string> ValidateOnMySql8015WithAKeyFromAnotherDatabase(object deleteRule, out List<string> sql)
    {
        _innoDbReadable = "INNODB_FOREIGN";
        var keys = Substitute.For<IDataReader>();
        keys.Read().Returns(true, false);
        keys.GetString(0).Returns("other/child_ibfk_1");
        keys.GetString(1).Returns("other/child");
        _mockCommand.ExecuteReader().Returns(Substitute.For<IDataReader>(), keys);
        _mockCommand.ExecuteScalar().Returns("8.0.15", deleteRule);

        var errors = DataDeliveryProcessor.ValidateDeleteCascade(_mockCommand, "MySQL", "appdb", new List<(string, string)> { ("appdb", "parent") });

        sql = _mockCommand.ReceivedCalls().Where(c => c.GetMethodInfo().Name == "set_CommandText").Select(c => (string)c.GetArguments()[0]).ToList();
        return errors;
    }

    [Test]
    public void ValidateDeleteCascade_OnMySqlBefore8016_ReadsTheRuleFromInformationSchema_AndRefusesACascade()
    {
        var errors = ValidateOnMySql8015WithAKeyFromAnotherDatabase("CASCADE", out var sql);

        Assert.Multiple(() =>
        {
            Assert.That(errors, Has.Count.EqualTo(1));
            Assert.That(errors.FirstOrDefault() ?? "", Does.Contain("`child_ibfk_1`").And.Contain("`other`.`child`").And.Contain("ON DELETE CASCADE"));
            Assert.That(sql, Has.None.Contains("(TYPE & 1)"), "the catalog's TYPE was trusted");
            Assert.That(sql, Has.Some.Contains("FROM information_schema.REFERENTIAL_CONSTRAINTS").And.Contains("CONSTRAINT_NAME"), "the key's rule was not read");
        });
    }

    [Test]
    public void ValidateDeleteCascade_OnMySqlBefore8016_AKeyThatDoesNotCascade_IsNoReasonToRefuse()
        => Assert.That(ValidateOnMySql8015WithAKeyFromAnotherDatabase("RESTRICT", out _), Is.Empty);

    [Test]
    public void ValidateDeleteCascade_OnMySqlBefore8016_AKeyWhoseRuleCannotBeRead_IsRefusedByName()
    {
        var errors = ValidateOnMySql8015WithAKeyFromAnotherDatabase(null, out _);

        Assert.Multiple(() =>
        {
            Assert.That(errors, Has.Count.EqualTo(1));
            Assert.That(errors.FirstOrDefault() ?? "", Does.Contain("`child_ibfk_1`").And.Contain("`other`.`child`").And.Contain("`parent`")
                .And.Contain("cannot read").And.Contain("REFERENCES"));
        });
    }

    [Test]
    public void ValidateDeleteCascade_MySql_CascadeFKFound_ReturnsError()
    {
        var mockReader = Substitute.For<IDataReader>();
        mockReader.Read().Returns(true, false);
        mockReader.GetString(0).Returns("FK_Orders_Users");
        mockReader.GetString(1).Returns("testdb");
        mockReader.GetString(2).Returns("Orders");
        _mockCommand.ExecuteReader().Returns(mockReader);

        var errors = DataDeliveryProcessor.ValidateDeleteCascade(_mockCommand, "MySQL", "testdb",
            new List<(string, string)> { ("testdb", "Users") });

        Assert.That(errors, Has.Count.EqualTo(1));
        Assert.That(errors[0], Does.Contain("`Users`"));
        Assert.That(errors[0], Does.Contain("`FK_Orders_Users`"));
        Assert.That(errors[0], Does.Contain("`Orders`"));
        Assert.That(errors[0], Does.Contain("CASCADE"));
    }

    [Test]
    public void ValidateDeleteCascade_MySql_MatchesTheTableTheWayTheServerFoldsNames()
    {
        var mockReader = Substitute.For<IDataReader>();
        mockReader.Read().Returns(false);
        _mockCommand.ExecuteReader().Returns(mockReader);

        DataDeliveryProcessor.ValidateDeleteCascade(_mockCommand, "MySQL", "testdb",
            new List<(string, string)> { ("testdb", "Users") });

        // Exact (binary) on a case-sensitive server, folded when lower_case_table_names >= 1.
        Assert.That(_mockCommand.CommandText, Does.Contain("COLLATE utf8mb4_bin"));
        Assert.That(_mockCommand.CommandText, Does.Contain("@@lower_case_table_names"));
        Assert.That(_mockCommand.CommandText, Does.Contain("REFERENCED_TABLE_NAME"));
    }

    [Test]
    public void ValidateDeleteCascade_MySql_DatabaseNameWithBackticks_Trimmed()
    {
        var mockReader = Substitute.For<IDataReader>();
        mockReader.Read().Returns(false);
        _mockCommand.ExecuteReader().Returns(mockReader);

        DataDeliveryProcessor.ValidateDeleteCascade(_mockCommand, "MySQL", "`mydb`",
            new List<(string, string)> { ("`mydb`", "Users") });

        Assert.That(_mockCommand.CommandText, Does.Contain(Schema.Utility.MySqlNameMatch.Literal("mydb")));
        Assert.That(_mockCommand.CommandText, Does.Not.Contain("`mydb`"));
    }

    [Test]
    public void ValidateDeleteCascade_MySql_TableNameWithQuote_PassesUnaltered()
    {
        var mockReader = Substitute.For<IDataReader>();
        mockReader.Read().Returns(false);
        _mockCommand.ExecuteReader().Returns(mockReader);

        DataDeliveryProcessor.ValidateDeleteCascade(_mockCommand, "MySQL", "testdb",
            new List<(string, string)> { ("testdb", "O'Brien") });

        Assert.That(_mockCommand.CommandText, Does.Contain(Schema.Utility.MySqlNameMatch.Literal("O'Brien")));
    }

    [Test]
    public void ValidateDeleteCascade_MySql_MultipleTables_QueriesEachOne()
    {
        var mockReader = Substitute.For<IDataReader>();
        mockReader.Read().Returns(false);
        _mockCommand.ExecuteReader().Returns(mockReader);

        DataDeliveryProcessor.ValidateDeleteCascade(_mockCommand, "MySQL", "testdb",
            new List<(string, string)> { ("testdb", "Users"), ("testdb", "Orders") });

        // One cascade query per table (the account cannot read InnoDB's catalog, so it is the visible-constraints query).
        var cascadeQueries = _mockCommand.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == "set_CommandText")
            .Select(c => (string)c.GetArguments()[0])
            .Where(sql => sql.Contains("REFERENTIAL_CONSTRAINTS", StringComparison.Ordinal)).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(cascadeQueries, Has.Count.EqualTo(2));
            Assert.That(cascadeQueries, Has.One.Contains(Schema.Utility.MySqlNameMatch.Literal("Users")));
            Assert.That(cascadeQueries, Has.One.Contains(Schema.Utility.MySqlNameMatch.Literal("Orders")));
        });
    }

    [Test]
    public void ValidateDeleteCascade_SqlServer_ReadsEveryForeignKeyWhateverItReferences()
    {
        var mockReader = Substitute.For<IDataReader>();
        mockReader.Read().Returns(false);
        _mockCommand.ExecuteReader().Returns(mockReader);

        DataDeliveryProcessor.ValidateDeleteCascade(_mockCommand, "SqlServer", "testdb",
            new List<(string, string)> { ("dbo", "Users") });

        // INFORMATION_SCHEMA has no row for a unique index, so a key that references one was not found there.
        Assert.That(_mockCommand.CommandText, Does.Contain("sys.foreign_keys"));
        Assert.That(_mockCommand.CommandText, Does.Not.Contain("INFORMATION_SCHEMA"));
        Assert.That(_mockCommand.CommandText, Does.Contain("OBJECT_ID(N'[dbo].[Users]')"));
        Assert.That(_mockCommand.CommandText, Does.Not.Contain("BINARY"));
        Assert.That(_mockCommand.CommandText, Does.Not.Contain("REFERENCED_TABLE_NAME"));
    }

    [Test]
    public void ValidateDeleteCascade_SqlServer_CascadeFKFound_ErrorUsesBracketQuoting()
    {
        var mockReader = Substitute.For<IDataReader>();
        mockReader.Read().Returns(true, false);
        mockReader.GetString(0).Returns("FK_Orders_Users");
        mockReader.GetString(1).Returns("dbo");
        mockReader.GetString(2).Returns("Orders");
        _mockCommand.ExecuteReader().Returns(mockReader);

        var errors = DataDeliveryProcessor.ValidateDeleteCascade(_mockCommand, "SqlServer", "testdb",
            new List<(string, string)> { ("dbo", "Users") });

        Assert.That(errors, Has.Count.EqualTo(1));
        Assert.That(errors[0], Does.Contain("[dbo].[Users]"));
        Assert.That(errors[0], Does.Contain("[FK_Orders_Users]"));
        Assert.That(errors[0], Does.Contain("[Orders]"));
        Assert.That(errors[0], Does.Contain("CASCADE"));
    }

    [Test]
    public void ValidateDeleteCascade_SqlServer_SchemaWithQuote_IsEscaped()
    {
        var mockReader = Substitute.For<IDataReader>();
        mockReader.Read().Returns(false);
        _mockCommand.ExecuteReader().Returns(mockReader);

        DataDeliveryProcessor.ValidateDeleteCascade(_mockCommand, "SqlServer", "testdb",
            new List<(string, string)> { ("s'chema", "Users") });

        Assert.That(_mockCommand.CommandText, Does.Contain("s''chema"));
    }

    // A name that is not found has no foreign keys, so the delete would go ahead.
    [TestCase("SqlServer", "[a]]b]", "N'[dbo].[a]]b]'")]
    [TestCase("SqlServer", "a]", "N'[dbo].[a]]]'")]
    [TestCase("SqlServer", "Ж", "N'[dbo].[Ж]'")]
    [TestCase("PostgreSQL", "\"a\"\"b\"", "'a\"b'")]
    [TestCase("PostgreSQL", "a]", "'a]'")]
    public void ValidateDeleteCascade_FindsATableWhateverItsName(string platform, string table, string expected)
    {
        var mockReader = Substitute.For<IDataReader>();
        _mockCommand.ExecuteReader().Returns(mockReader);

        DataDeliveryProcessor.ValidateDeleteCascade(_mockCommand, platform, "testdb", new List<(string, string)> { ("dbo", table) });

        Assert.That(_mockCommand.CommandText, Does.Contain(expected));
    }

    // The deploy finds no table whose name the database's code page changes; a table that is only not there yet, it creates.
    [TestCase(0, true)]
    [TestCase(1, false)]
    public void DeliverTables_WhatIf_RefusesATableTheDeployWouldNotFind(int nameIsKept, bool refused)
    {
        var context = MakeContext([new TestTable
        {
            Name = "Users", Schema = "dbo", DeliverableColumns = [new TestColumn { Name = "[Id]" }],
            DataDeliveries = [new DataDelivery { MergeType = "Insert", ContentFile = "users.json" }]
        }]);
        context.WhatIf = true;
        _mockCommand.ExecuteReader().Returns(_ => Substitute.For<IDataReader>());
        _mockCommand.ExecuteScalar().Returns(nameIsKept);

        void Deliver() => new DataDeliveryProcessor().DeliverTables(context);

        if (refused) Assert.That(Deliver, Throws.Exception);
        else Assert.DoesNotThrow(Deliver);
        Assert.That(string.Join("\n", _logs), refused ? Does.Contain("the table Users was not found").And.Not.Contain("Would DELIVER") : Does.Contain("Would DELIVER"));
    }

    // The second result holds the edge constraints, which SQL Server has from 2019 on.
    [Test]
    public void ValidateDeleteCascade_SqlServer_NamesACascadingEdgeConstraintForWhatItIs()
    {
        var mockReader = Substitute.For<IDataReader>();
        mockReader.Read().Returns(false, true, false);
        mockReader.NextResult().Returns(true, false);
        mockReader.GetString(0).Returns("EC_Likes");
        mockReader.GetString(1).Returns("dbo");
        mockReader.GetString(2).Returns("Likes");
        _mockCommand.ExecuteReader().Returns(mockReader);

        var errors = DataDeliveryProcessor.ValidateDeleteCascade(_mockCommand, "SqlServer", "testdb", new List<(string, string)> { ("dbo", "Person") });

        Assert.That(errors, Has.Count.EqualTo(1));
        Assert.That(errors[0], Does.Contain("is referenced by edge constraint [EC_Likes] on [dbo].[Likes] with ON DELETE CASCADE"));
    }

    [TestCase("SqlServer", "[dbo].[Users]", "[sales].[Orders]")]
    [TestCase("PostgreSQL", "\"dbo\".\"Users\"", "\"sales\".\"Orders\"")]
    [TestCase("MySQL", "`Users`", "`sales`.`Orders`")]
    public void ValidateDeleteCascade_NamesTheChildWithItsOwnSchema(string platform, string parent, string child)
    {
        var mockReader = Substitute.For<IDataReader>();
        mockReader.Read().Returns(true, false);
        mockReader.GetString(0).Returns("FK_Orders_Users");
        mockReader.GetString(1).Returns("sales");
        mockReader.GetString(2).Returns("Orders");
        _mockCommand.ExecuteReader().Returns(mockReader);

        var errors = DataDeliveryProcessor.ValidateDeleteCascade(_mockCommand, platform, "dbo", new List<(string, string)> { ("dbo", "Users") });

        Assert.That(errors, Has.Count.EqualTo(1));
        Assert.That(errors[0], Does.StartWith($"Table {parent} ").And.Contain($"on {child} with").And.Contain($"cascade to {child}."));
    }

    [Test]
    public void ValidateDeleteCascade_PostgreSql_ReadsPgConstraint()
    {
        var mockReader = Substitute.For<IDataReader>();
        mockReader.Read().Returns(false);
        _mockCommand.ExecuteReader().Returns(mockReader);

        DataDeliveryProcessor.ValidateDeleteCascade(_mockCommand, "PostgreSQL", "testdb",
            new List<(string, string)> { ("public", "Users") });

        // information_schema lists a foreign key only to a role with a right on its table; pg_constraint lists every one.
        Assert.That(_mockCommand.CommandText, Does.Contain("pg_catalog.pg_constraint"));
        Assert.That(_mockCommand.CommandText, Does.Not.Contain("information_schema").IgnoreCase);
        Assert.That(_mockCommand.CommandText, Does.Contain("'public'"));
        Assert.That(_mockCommand.CommandText, Does.Contain("'Users'"));
        Assert.That(_mockCommand.CommandText, Does.Not.Contain("BINARY"));
    }

    [Test]
    public void ValidateDeleteCascade_PostgreSql_CascadeFKFound_ErrorUsesDoubleQuoteQuoting()
    {
        var mockReader = Substitute.For<IDataReader>();
        mockReader.Read().Returns(true, false);
        mockReader.GetString(0).Returns("FK_Orders_Users");
        mockReader.GetString(1).Returns("public");
        mockReader.GetString(2).Returns("Orders");
        _mockCommand.ExecuteReader().Returns(mockReader);

        var errors = DataDeliveryProcessor.ValidateDeleteCascade(_mockCommand, "PostgreSQL", "testdb",
            new List<(string, string)> { ("public", "Users") });

        Assert.That(errors, Has.Count.EqualTo(1));
        Assert.That(errors[0], Does.Contain("\"public\".\"Users\""));
        Assert.That(errors[0], Does.Contain("\"FK_Orders_Users\""));
        Assert.That(errors[0], Does.Contain("\"Orders\""));
        Assert.That(errors[0], Does.Contain("CASCADE"));
    }

    // An engine lists a foreign key only to an account with a right on the table holding it, so a delete merge run by an
    // account that cannot see every table could pass the cascade check and delete rows from a table it cannot see. Such a
    // merge is refused, naming the least grant that makes the view complete; nothing is delivered.
    [TestCase("MySQL", "GRANT REFERENCES ON *.* to this account")]
    [TestCase("MariaDb", "GRANT REFERENCES ON *.* to this account")]
    [TestCase("SqlServer", "GRANT VIEW DEFINITION to this account in the database")]
    public void DeliverTables_DeleteMerge_ByAnAccountThatCannotSeeEveryTable_IsRefused_NamingTheGrant(string platform, string grant)
    {
        _mockCommand.ExecuteScalar().Returns(0L);
        var tables = new List<IDeliverableTable>
        {
            new TestTable { Name = "Users", Schema = "dbo", DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert/Update/Delete", ContentFile = "users.json" } } }
        };
        var context = MakeContext(tables);
        context.Platform = platform;

        var refused = Assert.Throws<InvalidOperationException>(() => new DataDeliveryProcessor().DeliverTables(context));

        Assert.Multiple(() =>
        {
            Assert.That(refused!.Message, Does.Contain("cannot see every table"));
            Assert.That(_logs, Has.Some.Contains("Users").And.Contains(grant));
            Assert.That(_executedScripts, Is.Empty, "nothing may be delivered");
        });
    }

    // Only a merge that can delete is checked: the same account's Insert/Update delivery goes ahead.
    [TestCase("MySQL")]
    [TestCase("SqlServer")]
    public void DeliverTables_InsertUpdateMerge_ByAnAccountThatCannotSeeEveryTable_IsDelivered(string platform)
    {
        _mockCommand.ExecuteScalar().Returns(0L);
        var tables = new List<IDeliverableTable>
        {
            new TestTable { Name = "Users", Schema = "dbo", DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert/Update", ContentFile = "users.json" } } }
        };
        var context = MakeContext(tables);
        context.Platform = platform;

        new DataDeliveryProcessor().DeliverTables(context);

        Assert.That(_executedScripts, Has.Count.EqualTo(1));
    }

    // PostgreSQL's check reads pg_constraint, which lists every foreign key to every role: no proof is asked for.
    [Test]
    public void ForeignKeyViewGap_PostgreSql_NeedsNoProof()
    {
        _mockCommand.ExecuteScalar().Returns(0L);
        Assert.That(DataDeliveryProcessor.ForeignKeyViewGap(_mockCommand, "PostgreSQL", "db"), Is.Null);
        _mockCommand.DidNotReceive().ExecuteScalar();
    }

    [Test]
    public void DeliverTables_MySqlPlatform_WithDeleteMergeType_ValidatesCascade()
    {
        var mockReader = Substitute.For<IDataReader>();
        mockReader.Read().Returns(false);
        _mockCommand.ExecuteReader().Returns(mockReader);

        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Users", Schema = "",
                DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert/Update/Delete", ContentFile = "users.json" } }
            }
        };
        var context = MakeContext(tables);
        context.Platform = "MySQL";

        processor.DeliverTables(context);

        _mockCommand.Received().ExecuteReader();
        Assert.That(_executedScripts, Has.Count.EqualTo(1));
    }

    [Test]
    public void DeliverTables_SqlServerPlatform_WithDeleteMergeType_ValidatesCascade()
    {
        var mockReader = Substitute.For<IDataReader>();
        mockReader.Read().Returns(false);
        _mockCommand.ExecuteReader().Returns(mockReader);

        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Users", Schema = "dbo",
                DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert/Update/Delete", ContentFile = "users.json" } }
            }
        };
        var context = MakeContext(tables);
        context.Platform = "SqlServer";

        processor.DeliverTables(context);

        _mockCommand.Received().ExecuteReader();
        _mockCommand.Received().CommandText = Arg.Is<string>(sql => sql.Contains("sys.foreign_keys"));
        Assert.That(_executedScripts, Has.Count.EqualTo(1));
    }

    [Test]
    public void DeliverTables_PostgreSqlPlatform_WithDeleteMergeType_ValidatesCascade()
    {
        var mockReader = Substitute.For<IDataReader>();
        mockReader.Read().Returns(false);
        _mockCommand.ExecuteReader().Returns(mockReader);

        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Users", Schema = "public",
                DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert/Update/Delete", ContentFile = "users.json" } }
            }
        };
        var context = MakeContext(tables);
        context.Platform = "PostgreSQL";

        processor.DeliverTables(context);

        _mockCommand.Received().ExecuteReader();
        _mockCommand.Received().CommandText = Arg.Is<string>(sql => sql.Contains("pg_catalog.pg_constraint"));
        Assert.That(_executedScripts, Has.Count.EqualTo(1));
    }

    [Test]
    public void DeliverTables_SqlServerPlatform_CascadeFKDetected_AbortsWithError()
    {
        var mockReader = Substitute.For<IDataReader>();
        mockReader.Read().Returns(true, false);
        mockReader.GetString(0).Returns("FK_Orders_Users");
        mockReader.GetString(1).Returns("dbo");
        mockReader.GetString(2).Returns("Orders");
        _mockCommand.ExecuteReader().Returns(mockReader);

        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Users", Schema = "dbo",
                DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert/Update/Delete", ContentFile = "users.json" } }
            }
        };
        var context = MakeContext(tables);
        context.Platform = "SqlServer";

        Assert.Throws<System.InvalidOperationException>(() => processor.DeliverTables(context));
        Assert.That(_executedScripts, Is.Empty, "Delivery must abort before any script runs");
        Assert.That(_logs, Has.Some.Contains("CASCADE"));
    }

    [Test]
    public void DeliverTables_DeleteMergeType_GateFalse_DoesNotTriggerCascadeAbort()
    {
        // The single Delete delivery's gate evaluates false (ExecuteScalar -> 0), so it will NOT
        // run in this environment. Even though the cascade query (ExecuteReader) would report a
        // CASCADE-deleting FK on this table, a gated-off delivery must not abort the whole run
        // (#278 false-abort fix). Under the pre-fix code, ValidateDeleteCascade runs over the
        // ungated ApplicableDeliveries set and would throw before the gate is ever evaluated.
        _mockCommand.ExecuteScalar().Returns(0);
        var mockReader = Substitute.For<IDataReader>();
        mockReader.Read().Returns(true, false);
        mockReader.GetString(0).Returns("FK_Orders_Users");
        mockReader.GetString(1).Returns("dbo");
        mockReader.GetString(2).Returns("Orders");
        _mockCommand.ExecuteReader().Returns(mockReader);

        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Users", Schema = "dbo",
                DataDeliveries = new List<DataDelivery>
                {
                    new DataDelivery { MergeType = "Insert/Update/Delete", ContentFile = "users.json",
                                       ShouldApplyExpression = "DB_NAME() = 'Prod'", VariantName = "prod-only" }
                }
            }
        };
        var context = MakeContext(tables);
        context.Platform = "SqlServer";

        Assert.DoesNotThrow(() => processor.DeliverTables(context));

        Assert.That(_executedScripts, Is.Empty, "Gated-off delivery must not execute");
        _mockCommand.DidNotReceive().ExecuteReader();
        Assert.That(_logs, Has.Some.Contains("Skipping data delivery").And.Some.Contains("prod-only"));
    }

    [Test]
    public void DeliverTables_NullReadFileContent_AbortsDelivery()
    {
        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Users", Schema = "dbo",
                DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert", ContentFile = "users.json" } }
            }
        };
        var context = MakeContext(tables);
        context.ReadFileContent = null;

        var ex = Assert.Throws<InvalidOperationException>(() => processor.DeliverTables(context));

        Assert.That(_executedScripts, Is.Empty);
        Assert.That(ex!.Message, Does.Contain("Unable to read"));
        Assert.That(_logs, Has.Some.Contains("ERROR:").And.Some.Contains("No content file reader configured"));
        Assert.That(_logs, Has.None.Contains("SKIPPING"));
    }

    [Test]
    public void DeliverTables_ReadFileContentReturnsNull_AbortsDelivery()
    {
        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Users", Schema = "dbo",
                DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert", ContentFile = "users.json" } }
            }
        };
        var context = MakeContext(tables);
        context.ReadFileContent = _ => null;

        var ex = Assert.Throws<InvalidOperationException>(() => processor.DeliverTables(context));

        Assert.That(_executedScripts, Is.Empty);
        Assert.That(ex!.Message, Does.Contain("Unable to read"));
        Assert.That(_logs, Has.Some.Contains("ERROR:").And.Some.Contains("Content file not found"));
        Assert.That(_logs, Has.None.Contains("SKIPPING"));
    }

    [Test]
    public void DeliverTables_WhatIfWithMissingContentFile_AbortsLikeRealDeployment()
    {
        // The content-file read loop runs before the per-table WhatIf gate, so a missing content
        // file aborts a WhatIf dry-run just like a real deployment (fail loud during the dry-run).
        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Users", Schema = "dbo",
                DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert", ContentFile = "users.json" } }
            }
        };
        var context = MakeContext(tables);
        context.WhatIf = true;
        context.ReadFileContent = _ => null;

        var ex = Assert.Throws<InvalidOperationException>(() => processor.DeliverTables(context));

        Assert.That(ex!.Message, Does.Contain("Unable to read"));
        Assert.That(_executedScripts, Is.Empty);
    }

    // The engines read these as no rows or as one row of NULLs, so a deleting delivery emptied the table with exit code 0.
    [Test]
    public void AContentFileThatIsNotAListOfRows_StopsTheRun_BeforeAnyTableIsDelivered([Values] bool whatIf,
        [Values("Insert", "Insert/Update/Delete")] string mergeType,
        [Values("{\"Id\":1}", "null", "[{\"Id\":1},null]", "[{\"Id\":1}", "<table><row/></table>")] string content)
    {
        DataDelivery Delivery(string file) => new() { MergeType = mergeType, MatchColumns = "Id", ContentFile = file, ContentEncoding = content[0] == '<' ? "Xml" : "Json" };
        var context = MakeContext([
            new TestTable { Name = "First", Schema = "dbo", DataDeliveries = [Delivery("first.json")] },
            new TestTable { Name = "Users", Schema = "dbo", DataDeliveries = [Delivery("users.json")] },
        ]);
        context.WhatIf = whatIf;
        context.ReadFileContent = path => path!.EndsWith("users.json") ? content : content[0] == '<' ? "<rows/>" : "[]";

        Assert.Throws<InvalidOperationException>(() => new DataDeliveryProcessor().DeliverTables(context));

        Assert.Multiple(() =>
        {
            Assert.That(_executedScripts, Is.Empty, "the first table's file is right, and it is not delivered either");
            Assert.That(_logs, Has.Some.Contains("ERROR:").And.Contains("Users").And.Contains("users.json").And.Contains("one for each row")
                .Or.Contains("Users").And.Contains("users.json").And.Contains("the root <rows>"), string.Join(" | ", _logs));
        });
    }

    // What a preview goes by: the package for the columns it declares, since the run may still change them.
    [TestCase("SQL_VARIANT", null, true, true)]
    [TestCase("INT", "v", true, false)]
    [TestCase("[dbo].[Any]", "v", true, true)]
    [TestCase("INT", "v", false, true)]
    [TestCase(null, "v", true, true)]
    public void AValueForAColumnADeliveryCannotWrite_StopsTheRun(string declared, string onServer, bool whatIf, bool refused)
    {
        var reader = Substitute.For<IDataReader>();
        reader.Read().Returns(onServer != null, false);
        reader.GetString(0).Returns(onServer);
        reader.GetString(1).Returns("sql_variant");
        _mockCommand.ExecuteReader().Returns(_ => _mockCommand.CommandText.Contains("system_type_id IN") ? reader : Substitute.For<IDataReader>());
        var columns = declared == null ? new List<IDeliverableColumn>() : [new global::Schema.Domain.Column { Name = "[v]", DataType = declared }];
        var context = MakeContext([new TestTable { Name = "T", Schema = "dbo", DeliverableColumns = columns, DataDeliveries = [new DataDelivery { MergeType = "Insert", ContentFile = "t.json" }] }]);
        context.WhatIf = whatIf;
        context.ReadFileContent = _ => "[{\"id\":1},{\"id\":2,\"v\":5}]";

        Assert.That(() => new DataDeliveryProcessor().DeliverTables(context), refused ? Throws.InvalidOperationException : Throws.Nothing);
        if (refused) Assert.That(_logs, Has.Some.Contains("t.json").And.Contains("column 'v'").And.Contains("sql_variant").And.Contains("in row 2"), string.Join(" | ", _logs));
    }

    [Test]
    public void DeliverTables_ReadFileContentThrows_AbortsDelivery()
    {
        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Users", Schema = "dbo",
                DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert", ContentFile = "users.json" } }
            }
        };
        var context = MakeContext(tables);
        context.ReadFileContent = _ => throw new System.IO.IOException("File not found");

        var ex = Assert.Throws<InvalidOperationException>(() => processor.DeliverTables(context));

        Assert.That(_executedScripts, Is.Empty);
        Assert.That(ex!.Message, Does.Contain("Unable to read"));
        Assert.That(_logs, Has.Some.Contains("ERROR:").And.Some.Contains("Error reading content file"));
        Assert.That(_logs, Has.None.Contains("SKIPPING"));
    }

    [Test]
    public void DeliverTables_MySqlPlatform_GetSchemaOrDb_ReturnsDatabaseName()
    {
        var mockReader = Substitute.For<IDataReader>();
        mockReader.Read().Returns(false);
        _mockCommand.ExecuteReader().Returns(mockReader);

        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Users", Schema = "custom_schema",
                DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert", ContentFile = "users.json" } }
            }
        };
        var context = MakeContext(tables);
        context.Platform = "MySQL";
        context.DatabaseName = "MyDatabase";

        processor.DeliverTables(context);

        _mockHelper.Received().BuildMergeScript(
            Arg.Any<IDbCommand>(),
            Arg.Is("MyDatabase"),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<bool>(),
            Arg.Any<bool>(),
            Arg.Any<bool>(),
            Arg.Any<bool>(),
            Arg.Any<string>(),
            Arg.Any<bool>(),
            Arg.Any<bool>());
    }

    [Test]
    public void GetFromFactory_ReturnsIDataDeliveryInstance()
    {
        var delivery = DataDeliveryProcessor.GetFromFactory();

        Assert.That(delivery, Is.Not.Null);
        Assert.That(delivery, Is.InstanceOf<IDataDelivery>());
    }

    // ---------- Schema-template token substitution (slice-3 audit B3) ----------
    //
    // Schema-template tables carry table.Schema = "{{SchemaName}}" (set by slice-1's
    // SchemaDefaultResolver). DataDeliveryProcessor must substitute the iteration's
    // resolved schema name (DataDeliveryContext.SchemaName) before passing it to the
    // metadata catalog probes and MERGE-script builder; otherwise the literal token
    // becomes the schema name in catalog queries (returning empty result sets) and
    // in the emitted MERGE INTO clause.

    [Test]
    public void DeliverTables_SchemaTemplate_SubstitutesIterationSchemaIntoMergeScript()
    {
        // Override the default mock to surface the resolved schema name in the emitted
        // script so the assertion below checks both the call argument AND that no token
        // literal can sneak into a downstream-rendered script.
        _mockHelper.BuildMergeScript(Arg.Any<IDbCommand>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>(),
            Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>())
            .Returns(ci => $"MERGE INTO [{ci.ArgAt<string>(1)}].[{ci.ArgAt<string>(2)}] AS Target");

        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Lookups", Schema = "{{SchemaName}}",
                DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert/Update", ContentFile = "lookups.json" } }
            }
        };
        var context = MakeContext(tables);
        context.SchemaName = "tenant_acme";

        processor.DeliverTables(context);

        // The processor must pass the resolved iteration schema ("tenant_acme") in place
        // of the literal "{{SchemaName}}" to the IMergeScriptHelper.
        Assert.That(_executedScripts, Has.Count.EqualTo(1));
        Assert.That(_executedScripts[0], Does.Contain("[tenant_acme].[Lookups]"),
            "Schema-template iteration must substitute {{SchemaName}} before emit.");
        Assert.That(_executedScripts[0], Does.Not.Contain("{{SchemaName}}"),
            "Literal {{SchemaName}} must never appear in an emitted merge script.");
        _mockHelper.Received().BuildMergeScript(
            Arg.Any<IDbCommand>(),
            Arg.Is("tenant_acme"),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<bool>(),
            Arg.Any<bool>(),
            Arg.Any<bool>(),
            Arg.Any<bool>(),
            Arg.Any<string>(),
            Arg.Any<bool>(),
            Arg.Any<bool>());
    }

    [Test]
    public void DeliverTables_SchemaTemplate_SubstitutesIterationSchemaIntoKeyColumnsLookup()
    {
        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Lookups", Schema = "{{SchemaName}}",
                // No MatchColumns -> processor falls back to GetKeyColumns, which probes catalog.
                DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert", ContentFile = "lookups.json" } }
            }
        };
        var context = MakeContext(tables);
        context.SchemaName = "tenant_beta";

        processor.DeliverTables(context);

        // GetKeyColumns runs a catalog query — if {{SchemaName}} reaches it as a literal,
        // the query returns no rows and the merge is silently broken.
        _mockHelper.Received().GetKeyColumns(
            Arg.Any<IDbCommand>(),
            Arg.Is("tenant_beta"),
            Arg.Is("Lookups"));
    }

    [Test]
    public void DeliverTables_RegularTemplate_DefaultSchemaName_UnchangedBehavior()
    {
        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Users", Schema = "dbo",
                DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert", ContentFile = "users.json" } }
            }
        };
        var context = MakeContext(tables); // SchemaName defaults to ""

        processor.DeliverTables(context);

        Assert.That(_executedScripts, Has.Count.EqualTo(1));
        _mockHelper.Received().BuildMergeScript(
            Arg.Any<IDbCommand>(),
            Arg.Is("dbo"),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<bool>(),
            Arg.Any<bool>(),
            Arg.Any<bool>(),
            Arg.Any<bool>(),
            Arg.Any<string>(),
            Arg.Any<bool>(),
            Arg.Any<bool>());
    }

    [Test]
    public void DataDeliveryContext_SchemaName_DefaultsToEmptyString()
    {
        var ctx = new DataDeliveryContext();
        Assert.That(ctx.SchemaName, Is.EqualTo(string.Empty),
            "Regular-template callers must not need to set SchemaName.");
    }

    // ---------- WriteResolvedSqlArtifact callback on merge failure ----------

    [Test]
    public void DeliverTables_OnMergeFailure_InvokesWriteResolvedSqlArtifact_WithFailingSql()
    {
        // Arrange: ExecuteScript throws for the target table so the processor reaches the
        // merge-failure catch path. Record every callback invocation.
        var invocations = new List<(string Label, string Sql)>();

        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Orders", Schema = "dbo",
                DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert", ContentFile = "orders.json" } }
            }
        };

        var context = MakeContext(tables);
        context.ExecuteScript = (name, script) => throw new Exception("Simulated DB failure");
        context.WriteResolvedSqlArtifact = (label, sql) => invocations.Add((label, sql));

        // Act: the permanent failure is logged + artifact-written per table, then aggregated into a
        // single throw at the end so the deploy fails (#334). The artifact write happens before the throw.
        Assert.Throws<DataDeliveryFailedException>(() => processor.DeliverTables(context));

        // Assert: callback fired EXACTLY ONCE despite the table being attempted in both the while
        // loop and the circular-fallback loop, and carried the table key + generated merge SQL.
        Assert.That(invocations, Has.Count.EqualTo(1),
            "WriteResolvedSqlArtifact must fire exactly once per failed table, not once per attempt");
        Assert.That(invocations[0].Label, Does.Contain("Orders"), "Label must identify the failing table");
        Assert.That(invocations[0].Sql, Is.Not.Null.And.Not.Empty, "Captured SQL must be non-empty");
        Assert.That(invocations[0].Sql, Does.Contain("MERGE INTO"), "Captured SQL must be the generated merge script");
    }

    [Test]
    public void DeliverTables_OnDeferredMergeFailure_InvokesWriteResolvedSqlArtifactOnce()
    {
        // Drives the pass-1 (deferred-column) merge path: a child with a nullable FK to a parent
        // delivers via the deferred merge first. ExecuteScript throws on the child's merge,
        // exercising the Site-A (deferred) catch. Assert the callback fires exactly once.
        var invocations = new List<(string Label, string Sql)>();

        var processor = new DataDeliveryProcessor();
        var parent = new TestTable
        {
            Name = "Employees", Schema = "dbo",
            DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert", ContentFile = "employees.json" } }
        };
        var child = new TestTable
        {
            Name = "Tasks", Schema = "dbo",
            DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert", ContentFile = "tasks.json" } },
            DeliverableColumns = new List<IDeliverableColumn>
            {
                new TestColumn { Name = "AssigneeId", Nullable = true }
            },
            DeliverableForeignKeys = new List<IDeliverableForeignKey>
            {
                new TestFK { Columns = "AssigneeId", RelatedTable = "Employees", RelatedTableSchema = "dbo" }
            }
        };

        var context = MakeContext(new List<IDeliverableTable> { child, parent });
        // Fail only the child's merges (the parent delivers fine); the child's pass-1 deferred merge
        // is the failing one and reaches the Site-A catch.
        context.ExecuteScript = (name, script) =>
        {
            if (name == "Tasks") throw new Exception("Simulated deferred-merge failure");
        };
        context.WriteResolvedSqlArtifact = (label, sql) => invocations.Add((label, sql));

        // The child's permanent deferred-merge failure is aggregated into a throw at the end (#334).
        Assert.Throws<DataDeliveryFailedException>(() => processor.DeliverTables(context));

        Assert.That(invocations, Has.Count.EqualTo(1),
            "Deferred-path failure must write exactly one artifact for the failing table");
        Assert.That(invocations[0].Label, Does.Contain("Tasks"));
        Assert.That(invocations[0].Sql, Is.Not.Null.And.Not.Empty);
    }

    [Test]
    public void DeliverTables_RecoversOnRetry_WritesNoFailureArtifact()
    {
        // A delivery that fails an early dependency-ordering pass but succeeds on retry must NOT
        // leave a "Failed DataDelivery" artifact. The artifact is deferred and flushed only for
        // deliveries that never recover, so a green deploy carries no misleading failure artifact.
        var invocations = new List<string>();
        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable { Name = "Alpha", Schema = "dbo",
                DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert", ContentFile = "a.json" } } },
            new TestTable { Name = "Bravo", Schema = "dbo",
                DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert", ContentFile = "b.json" } } }
        };

        var context = MakeContext(tables);
        var bravoAttempts = 0;
        context.ExecuteScript = (name, script) =>
        {
            if (name == "Bravo")
            {
                bravoAttempts++;
                if (bravoAttempts == 1) throw new Exception("transient dependency-ordering failure");
            }
            _executedScripts.Add(script);
        };
        context.WriteResolvedSqlArtifact = (label, sql) => invocations.Add(label);

        Assert.DoesNotThrow(() => processor.DeliverTables(context));

        Assert.That(invocations, Is.Empty, "A delivery that recovered on retry must not write a failure artifact");
        Assert.That(bravoAttempts, Is.EqualTo(2), "Bravo should have failed once then succeeded on retry");
    }

    [Test]
    public void DeliverTables_PermanentFailure_WritesFailureArtifactOnce()
    {
        // The complement of the recovery case: a delivery that never succeeds does get exactly one
        // artifact, flushed at the end alongside the aggregate failure.
        var invocations = new List<string>();
        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable { Name = "Broken", Schema = "dbo",
                DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert", ContentFile = "x.json" } } }
        };

        var context = MakeContext(tables);
        context.ExecuteScript = (name, script) => throw new Exception("permanent failure");
        context.WriteResolvedSqlArtifact = (label, sql) => invocations.Add(label);

        Assert.Throws<DataDeliveryFailedException>(() => processor.DeliverTables(context));

        Assert.That(invocations, Has.Count.EqualTo(1), "A permanently-failed delivery must write exactly one artifact");
        Assert.That(invocations[0], Does.Contain("Broken"));
    }

    [Test]
    public void DeliverTables_OnMergeFailure_ExistingErrorLogStillFires()
    {
        // Regression guard: adding the artifact callback must not suppress the existing error log.
        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Products", Schema = "dbo",
                DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert", ContentFile = "products.json" } }
            }
        };

        var context = MakeContext(tables);
        context.ExecuteScript = (name, script) => throw new Exception("DB error");
        context.WriteResolvedSqlArtifact = (_, _) => { };

        // The permanent failure aggregates into a throw at the end (#334); the per-table error log
        // must still fire before that.
        Assert.Throws<DataDeliveryFailedException>(() => processor.DeliverTables(context));

        Assert.That(_logs, Has.Some.Contains("ERROR:").And.Some.Contains("Error delivering"));
    }

    // A failed delivery is tried again after the tables it may depend on; each attempt logged the same line, so one
    // failing table read as several deliveries.
    [Test]
    public void DeliverTables_ATableTriedAgain_SaysSoOnTheRetry()
    {
        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Products", Schema = "dbo",
                DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert", ContentFile = "products.json" } }
            }
        };
        var context = MakeContext(tables);
        context.ExecuteScript = (name, script) => throw new Exception("DB error");
        context.WriteResolvedSqlArtifact = (_, _) => { };

        Assert.Throws<DataDeliveryFailedException>(() => processor.DeliverTables(context));

        var attempts = _logs.Where(l => l.Contains("Delivering dbo.Products")).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(attempts, Has.Count.GreaterThan(1), "the table is tried again: " + string.Join(" | ", attempts));
            Assert.That(attempts[0], Does.Not.Contain("(retry)"), "the first attempt");
            Assert.That(attempts.Skip(1), Has.All.Contains("(retry)"), "and every later one says it is a retry");
        });
    }

    [Test]
    public void DeliverTables_OnMergeFailure_NullCallback_ThrowsAggregateNotNullRef()
    {
        // Null-guard: a caller that didn't wire the artifact callback must not hit a
        // NullReferenceException on the failure path. The permanent delivery failure still fails the
        // deploy (#334), but via the aggregate InvalidOperationException — never an NRE.
        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Users", Schema = "dbo",
                DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert", ContentFile = "users.json" } }
            }
        };

        var context = MakeContext(tables);
        context.ExecuteScript = (name, script) => throw new Exception("DB error");
        context.WriteResolvedSqlArtifact = null;

        Assert.Throws<DataDeliveryFailedException>(() => processor.DeliverTables(context),
            "A permanent delivery failure must fail the deploy via the aggregate exception, not an NRE");
    }

    [Test]
    public void DeliverTables_SucceededSiblingDelivery_NotReRunWhenLaterDeliveryFailsThenRetries()
    {
        var processor = new DataDeliveryProcessor();

        // Embed the tableData in the generated script so delivery A and B are distinguishable.
        _mockHelper.BuildMergeScript(Arg.Any<IDbCommand>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>(),
            Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>())
            .Returns(ci => $"MERGE {ci.ArgAt<string>(3)}");

        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Users", Schema = "dbo",
                DataDeliveries = new List<DataDelivery>
                {
                    new DataDelivery { MergeType = "Insert", ContentFile = "a.json" },
                    new DataDelivery { MergeType = "Insert", ContentFile = "b.json" }
                }
            }
        };

        var executed = new List<string>();
        var bHasThrown = false;
        var context = new DataDeliveryContext
        {
            Tables = tables,
            Platform = "SqlServer",
            Command = _mockCommand,
            DatabaseName = "TestDB",
            TemplateRootPath = "/tmp",
            ScriptHelper = _mockHelper,
            ReadFileContent = path => path!.Replace('\\', '/').EndsWith("a.json") ? "[{\"Id\":1}]" : "[{\"Id\":2}]",
            ExecuteScript = (name, script) =>
            {
                executed.Add(script);
                if (script.Contains("\"Id\":2") && !bHasThrown) { bHasThrown = true; throw new Exception("B fails on first attempt"); }
            },
            ProgressLog = _ => { },
            ProgressLogError = _ => { }
        };

        processor.DeliverTables(context);

        Assert.That(executed.FindAll(s => s.Contains("\"Id\":1")).Count, Is.EqualTo(1),
            "The succeeded first delivery must not re-run when the second delivery's failure re-queues the table.");
        Assert.That(executed.FindAll(s => s.Contains("\"Id\":2")).Count, Is.EqualTo(2),
            "The failing second delivery runs twice (fail, then success on retry).");
    }

    [Test]
    public void DeliverTables_TwoAppliedDeliveries_SameVariantName_BothRun()
    {
        var processor = new DataDeliveryProcessor();
        // Embed tableData (arg index 3) so the two deliveries' scripts are distinguishable.
        _mockHelper.BuildMergeScript(Arg.Any<IDbCommand>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>(),
            Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>())
            .Returns(ci => $"MERGE {ci.ArgAt<string>(3)}");

        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Users", Schema = "dbo",
                DataDeliveries = new List<DataDelivery>
                {
                    new DataDelivery { MergeType = "Insert", ContentFile = "a.json", VariantName = "CHUNK" },
                    new DataDelivery { MergeType = "Insert", ContentFile = "b.json", VariantName = "CHUNK" }
                }
            }
        };

        var executed = new List<string>();
        var context = new DataDeliveryContext
        {
            Tables = tables, Platform = "SqlServer", Command = _mockCommand, DatabaseName = "TestDB",
            TemplateRootPath = "/tmp", ScriptHelper = _mockHelper,
            ReadFileContent = path => path!.Replace('\\', '/').EndsWith("a.json") ? "[{\"Id\":1}]" : "[{\"Id\":2}]",
            ExecuteScript = (name, script) => executed.Add(script),
            ProgressLog = _ => { }, ProgressLogError = _ => { }
        };

        processor.DeliverTables(context);

        Assert.That(executed.FindAll(s => s.Contains("\"Id\":1")).Count, Is.EqualTo(1),
            "first chunk runs");
        Assert.That(executed.FindAll(s => s.Contains("\"Id\":2")).Count, Is.EqualTo(1),
            "second delivery sharing the same VariantName must NOT be skipped (valid multi-chunk delivery)");
    }

    // ---------- ResolveContentFilePath separator normalization ----------
    //
    // ContentFile paths may use either separator style; resolution normalizes both to the platform
    // separator so output is native regardless of which OS runs the deployment. The CI matrix runs
    // both OSes, so these input styles cover all four input/platform combinations.
    // The method now returns the fully-resolved absolute path (Path.GetFullPath), so tests use an
    // absolute root and verify the result ends with the expected sub-path suffix.

    private static string SepNormRoot =>
        Path.Combine(Path.GetTempPath(), "ssmith_sep_" + Guid.NewGuid().ToString("N"));

    [Test]
    public void ResolveContentFilePath_WindowsStyleInput_ProducesPlatformNativePath()
    {
        var root = SepNormRoot;
        var result = DataDeliveryProcessor.ResolveContentFilePath(root, @"sub\folder\file.csv");
        Assert.That(result, Is.Not.Null);
        Assert.That(result, Does.EndWith(Path.Combine("sub", "folder", "file.csv")));
    }

    [Test]
    public void ResolveContentFilePath_LinuxStyleInput_ProducesPlatformNativePath()
    {
        var root = SepNormRoot;
        var result = DataDeliveryProcessor.ResolveContentFilePath(root, "sub/folder/file.csv");
        Assert.That(result, Is.Not.Null);
        Assert.That(result, Does.EndWith(Path.Combine("sub", "folder", "file.csv")));
    }

    [Test]
    public void ResolveContentFilePath_MixedSeparators_ProducesPlatformNativePath()
    {
        var root = SepNormRoot;
        var result = DataDeliveryProcessor.ResolveContentFilePath(root, @"sub\folder/file.csv");
        Assert.That(result, Is.Not.Null);
        Assert.That(result, Does.EndWith(Path.Combine("sub", "folder", "file.csv")));
    }

    [Test]
    public void ResolveContentFilePath_EmptyOrNullInput_ReturnsNull()
    {
        Assert.That(DataDeliveryProcessor.ResolveContentFilePath("root", ""), Is.Null);
        Assert.That(DataDeliveryProcessor.ResolveContentFilePath("root", null), Is.Null);
        Assert.That(DataDeliveryProcessor.ResolveContentFilePath("", "file.csv"), Is.Null);
        Assert.That(DataDeliveryProcessor.ResolveContentFilePath(null, "file.csv"), Is.Null);
    }

    // A zipped package's template root is a path inside the zip ("Templates/Main"), read through the zip, not the disk:
    // it must stay relative, or the content file is looked for under the working directory and never found.
    [Test]
    public void ResolveContentFilePath_RelativeRoot_StaysRelative()
    {
        var root = Path.Join("Templates", "Main");

        var result = DataDeliveryProcessor.ResolveContentFilePath(root, "Tables/public.TestTable.tabledata");

        Assert.That(result, Is.EqualTo(Path.Join("Templates", "Main", "Tables", "public.TestTable.tabledata")));
    }

    [Test]
    public void ResolveContentFilePath_RelativeRoot_StillRefusesAnEscape()
    {
        Assert.That(DataDeliveryProcessor.ResolveContentFilePath(Path.Join("Templates", "Main"), "../Other/x.tabledata"), Is.Null);
        Assert.That(DataDeliveryProcessor.ResolveContentFilePath(Path.Join("Templates", "Main"), "../../../outside.tabledata"), Is.Null);
    }

    // ---------- ResolveContentFilePath path-traversal containment ----------
    //
    // ContentFile may come from an externally-authored template. A malicious value
    // can use ".." to escape the template root or an absolute path to bypass it
    // entirely. The containment guard must reject both attack shapes and return null
    // (which routes into the caller's existing "Unable to locate content file" error
    // path). These tests are written cross-platform: they use Path helpers rather
    // than hard-coded Windows or Unix paths so CI passes on both Windows and Linux.

    private static string _tplRoot =>
        Path.Combine(Path.GetTempPath(), "ssmith_tpl_" + Guid.NewGuid().ToString("N"));

    [Test]
    public void ResolveContentFilePath_NormalRelativePath_ReturnsContainedPath()
    {
        var root = _tplRoot;
        var sep = Path.DirectorySeparatorChar.ToString();
        var contentFile = "sub" + sep + "file.sql";

        var result = DataDeliveryProcessor.ResolveContentFilePath(root, contentFile);

        Assert.That(result, Is.Not.Null);
        Assert.That(result, Does.StartWith(Path.GetFullPath(root) + sep));
    }

    [Test]
    public void ResolveContentFilePath_ParentEscape_ReturnsNull()
    {
        var root = _tplRoot;
        var sep = Path.DirectorySeparatorChar.ToString();
        var contentFile = ".." + sep + "outside.sql";

        var result = DataDeliveryProcessor.ResolveContentFilePath(root, contentFile);

        Assert.That(result, Is.Null);
    }

    [Test]
    public void ResolveContentFilePath_DeepEscapeWithBackslashes_ReturnsNull()
    {
        var root = _tplRoot;

        var result = DataDeliveryProcessor.ResolveContentFilePath(root, @"..\..\..\x");

        Assert.That(result, Is.Null);
    }

    [Test]
    public void ResolveContentFilePath_AbsoluteContentFile_ReturnsNull()
    {
        var root = _tplRoot;
        var absoluteContentFile = Path.Combine(Path.GetTempPath(), "evil.sql");

        var result = DataDeliveryProcessor.ResolveContentFilePath(root, absoluteContentFile);

        Assert.That(result, Is.Null);
    }

    // ---------- MergeFilter token substitution (slice 7) ----------
    //
    // delivery.MergeFilter is user-supplied text that gets embedded into the merge body's
    // `WHEN NOT MATCHED BY SOURCE AND ({mergeFilter})` clause and shipped straight to the
    // database via ExecuteScript — no engine-level token resolution between the helper and
    // the execute. The slice-3 audit B3 fix only addressed table.Schema; if a schema-template
    // Table.json's MergeFilter contains {{SchemaName}}, that literal token reaches the
    // server and produces a SQL parse error. This pair of tests asserts that MergeFilter is
    // token-substituted with the iteration's resolved schema name BEFORE BuildMergeScript
    // sees it, mirroring the pattern already applied to table.Schema via GetSchemaOrDb.

    // Token names ignore case everywhere else; a filter kept {{schemaname}} as text, matched no row, and stale rows stayed.
    [TestCase("SchemaName")]
    [TestCase("schemaname")]
    public void DeliverTables_SchemaTemplate_SubstitutesIterationSchemaIntoMergeFilter(string token)
    {
        _mockHelper.BuildMergeScript(Arg.Any<IDbCommand>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>(),
            Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>())
            .Returns(ci => $"MERGE INTO [{ci.ArgAt<string>(1)}].[{ci.ArgAt<string>(2)}] " +
                           $"WHEN NOT MATCHED BY SOURCE AND ({ci.ArgAt<string>(9) ?? "(none)"})");

        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Lookups", Schema = "{{" + token + "}}",
                DataDeliveries = new List<DataDelivery>
                {
                    new DataDelivery
                    {
                        MergeType = "Insert/Update/Delete",
                        ContentFile = "lookups.json",
                        MergeFilter = "Target.Status = 'Active' AND Target.[Owner] = '{{" + token + "}}'"
                    }
                }
            }
        };
        var context = MakeContext(tables);
        context.SchemaName = "tenant_acme";

        processor.DeliverTables(context);

        Assert.That(_executedScripts, Has.Count.EqualTo(1));
        Assert.That(_executedScripts[0], Does.Contain("Target.[Owner] = 'tenant_acme'"),
            "MergeFilter must have {{SchemaName}} substituted with the iteration's resolved schema.");
        Assert.That(_executedScripts[0], Does.StartWith("MERGE INTO [tenant_acme].[Lookups]"));
        Assert.That(_executedScripts[0], Does.Not.Contain("{{"),
            "Literal {{SchemaName}} must never reach the executed merge script via MergeFilter.");

        _mockHelper.Received().BuildMergeScript(
            Arg.Any<IDbCommand>(),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<bool>(),
            Arg.Any<bool>(),
            Arg.Any<bool>(),
            Arg.Any<bool>(),
            Arg.Is<string>(f => f != null && f.Contains("tenant_acme") && !f.Contains("{{SchemaName}}")),
            Arg.Any<bool>(),
            Arg.Any<bool>());
    }

    [Test]
    public void DeliverTables_RegularTemplate_MergeFilterPassedThroughUnchanged()
    {
        // Regression guard: regular templates (SchemaName empty) must not touch MergeFilter.
        _mockHelper.BuildMergeScript(Arg.Any<IDbCommand>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>(),
            Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>())
            .Returns(ci => $"MERGE INTO [{ci.ArgAt<string>(1)}] WHERE ({ci.ArgAt<string>(9) ?? "(none)"})");

        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Lookups", Schema = "dbo",
                DataDeliveries = new List<DataDelivery>
                {
                    new DataDelivery
                    {
                        MergeType = "Insert/Update/Delete",
                        ContentFile = "lookups.json",
                        MergeFilter = "Target.Status = 'Active'"
                    }
                }
            }
        };
        var context = MakeContext(tables); // SchemaName defaults to ""

        processor.DeliverTables(context);

        Assert.That(_executedScripts[0], Does.Contain("Target.Status = 'Active'"));
        _mockHelper.Received().BuildMergeScript(
            Arg.Any<IDbCommand>(),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<bool>(),
            Arg.Any<bool>(),
            Arg.Any<bool>(),
            Arg.Any<bool>(),
            Arg.Is("Target.Status = 'Active'"),
            Arg.Any<bool>(),
            Arg.Any<bool>());
    }

    [Test]
    public void DeliverTables_SchemaTemplate_NullMergeFilterStaysNull()
    {
        // Defensive guard: when MergeFilter is unset (the common case), the substitution
        // pass must not produce a non-null empty string or otherwise spuriously activate
        // the WHEN NOT MATCHED BY SOURCE delete clause.
        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Lookups", Schema = "{{SchemaName}}",
                DataDeliveries = new List<DataDelivery>
                {
                    new DataDelivery
                    {
                        MergeType = "Insert/Update",
                        ContentFile = "lookups.json",
                        MergeFilter = null
                    }
                }
            }
        };
        var context = MakeContext(tables);
        context.SchemaName = "tenant_acme";

        processor.DeliverTables(context);

        _mockHelper.Received().BuildMergeScript(
            Arg.Any<IDbCommand>(),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<bool>(),
            Arg.Any<bool>(),
            Arg.Any<bool>(),
            Arg.Any<bool>(),
            Arg.Is<string>(f => f == null),
            Arg.Any<bool>(),
            Arg.Any<bool>());
    }

    [Test]
    public void DeliverTables_SchemaTemplate_MySqlPlatform_StillReturnsDatabaseName()
    {
        // MySQL has no schema concept — GetSchemaOrDb returns DatabaseName regardless.
        // Even if a (theoretical) schema-template path set Schema = {{SchemaName}}, MySQL
        // must continue to ignore it and use the database name.
        var mockReader = Substitute.For<IDataReader>();
        mockReader.Read().Returns(false);
        _mockCommand.ExecuteReader().Returns(mockReader);

        var processor = new DataDeliveryProcessor();
        var tables = new List<IDeliverableTable>
        {
            new TestTable
            {
                Name = "Users", Schema = "{{SchemaName}}",
                DataDeliveries = new List<DataDelivery> { new DataDelivery { MergeType = "Insert", ContentFile = "users.json" } }
            }
        };
        var context = MakeContext(tables);
        context.Platform = "MySQL";
        context.DatabaseName = "tenants_db";
        context.SchemaName = "tenant_acme";

        processor.DeliverTables(context);

        _mockHelper.Received().BuildMergeScript(
            Arg.Any<IDbCommand>(),
            Arg.Is("tenants_db"),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<bool>(),
            Arg.Any<bool>(),
            Arg.Any<bool>(),
            Arg.Any<bool>(),
            Arg.Any<string>(),
            Arg.Any<bool>(),
            Arg.Any<bool>());
    }

    private static readonly string CutTo62 = new('\u00e9', 31);
    private static readonly string CutTo63 = new('a', 63);
    private static readonly string Shape60 = new('s', 60);
    private static readonly string Shape63 = new('t', 63);

    // PostgreSQL keeps 63 bytes of a name and never half a letter, so what is left of a longer one is 60 to 63.
    [TestCase(false)]
    [TestCase(true)]
    public void PostgreSql_AKeyIsCutAsItsColumnIs_WhateverIsLeftOfTheName(bool isXml)
    {
        var data = DeliveredToPostgreSql(isXml, [new TestColumn { Name = CutTo62 + "\u00e9", DataType = "text" }], CutTo62 + "\u00e9");

        Assert.That(data, Does.Contain($"\"{CutTo62}\"").And.Not.Contain(CutTo62 + "\u00e9"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void PostgreSql_TheKeyOfAnSridKeepsItsSuffix(bool isXml)
    {
        string[] keys = [CutTo63 + "b", Shape60, Shape60 + ".STSrid", Shape63 + "u", Shape63 + "u.STSrid"];
        var data = DeliveredToPostgreSql(isXml,
        [
            new TestColumn { Name = CutTo63 + "b", DataType = "text" },
            new TestColumn { Name = $"\"{Shape60}\"", DataType = "public.geometry(Point,4326)" },
            new TestColumn { Name = Shape63 + "u", DataType = "GEOGRAPHY" }
        ], keys);

        foreach (var key in new[] { CutTo63, Shape60, Shape60 + ".STSrid", Shape63, Shape63 + ".STSrid" })
            Assert.That(data, Does.Contain($"\"{key}\""));
    }

    [Test]
    public void PostgreSql_AnOrdinaryColumnThatEndsLikeAnSrid_IsCutAsAnyOther()
    {
        var name = Shape60 + ".STSrid";

        Assert.That(DeliveredToPostgreSql(false, [new TestColumn { Name = name, DataType = "integer" }], name), Does.Contain($"\"{name[..63]}\""));
    }

    private string DeliveredToPostgreSql(bool isXml, IReadOnlyList<IDeliverableColumn> columns, params string[] keys)
    {
        string delivered = null;
        _mockHelper.BuildMergeScript(Arg.Any<IDbCommand>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Do<string>(data => delivered = data), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>(),
                Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<bool>())
            .ReturnsForAnyArgs("MERGE");
        var context = MakeContext([new TestTable
        {
            Name = "places", Schema = "public", DeliverableColumns = columns,
            DataDeliveries = [new DataDelivery { MergeType = "Insert/Update", MatchColumns = "id", ContentFile = "p", ContentEncoding = isXml ? "Xml" : "Json" }]
        }]);
        context.Platform = "PostgreSQL";
        context.ReadFileContent = _ => isXml
            ? $"<rows><row>{string.Concat(keys.Select(k => $"<c n=\"{k}\">1</c>"))}</row></rows>"
            : $"[{{{string.Join(",", keys.Select(k => $"\"{k}\":1"))}}}]";

        new DataDeliveryProcessor().DeliverTables(context);

        Assert.That(delivered, Is.Not.Null, string.Join("\n", _logs));
        return delivered;
    }

    // Every row's key was read as NULL, so a deleting delivery kept none of the table's rows.
    [Test]
    public void DeliverTables_ARowWithoutItsKey_IsRefusedBeforeAnyStatement([Values] bool whatIf, [Values(null, "Id")] string matchColumns)
    {
        var context = ContextWithColumns("[{\"Id\":1},{\"Name\":\"b\"}]", matchColumns, whatIf, idNotNull: true);

        Assert.Throws<InvalidOperationException>(() => new DataDeliveryProcessor().DeliverTables(context));

        Assert.Multiple(() =>
        {
            Assert.That(_executedScripts, Is.Empty);
            Assert.That(_logs, Has.Some.StartsWith("ERROR:").And.Contains("Config").And.Contains("data.json' has no value for 'Id'").And.Contains("in row 2").And.Contains("extract the table again"), string.Join(" | ", _logs));
            Assert.That(_logs, Has.None.Contains("Would DELIVER"));
        });
    }

    [Test]
    public void DeliverTables_RowsWithoutAColumn_ForATableOfNullableColumns_AreDeliveredWithAWarning([Values] bool whatIf)
    {
        var context = ContextWithColumns("[{},{}]", "Id", whatIf, idNotNull: false);
        var warnings = new List<string>();
        context.WarningLog = warnings.Add;

        new DataDeliveryProcessor().DeliverTables(context);

        Assert.Multiple(() =>
        {
            Assert.That(warnings, Has.Count.EqualTo(1).And.Some.Contains("data.json' has no column in any of its rows"));
            Assert.That(_executedScripts, Has.Count.EqualTo(whatIf ? 0 : 1));
        });
    }

    // It reads the whole table, and both the update and the delete want the answer.
    [Test]
    public void DeliverTables_AsksOnceWhichKeysSeveralRowsHave()
    {
        var context = ContextWithColumns("[{\"Id\":1}]", "Id", whatIf: false, idNotNull: false);
        var asked = new List<string>();
        _mockCommand.When(c => c.ExecuteReader()).Do(_ => { if ((_lastSql ?? "").Contains("HAVING COUNT(*) > 1")) asked.Add(_lastSql); });

        new DataDeliveryProcessor().DeliverTables(context);

        Assert.That(asked, Has.Count.EqualTo(1), string.Join("\n", asked));
        Assert.That(_executedScripts, Has.Count.EqualTo(1));
    }

    private DataDeliveryContext ContextWithColumns(string content, string matchColumns, bool whatIf, bool idNotNull)
    {
        var context = MakeContext([new TestTable
        {
            Name = "Config", Schema = "dbo", DeliverableColumns = [new TestColumn { Name = "Id", Nullable = !idNotNull }, new TestColumn { Name = "Name", Nullable = true }],
            DataDeliveries = [new DataDelivery { MergeType = "Insert/Update/Delete", ContentFile = "data.json", MatchColumns = matchColumns }]
        }]);
        context.WhatIf = whatIf;
        context.ReadFileContent = _ => content;
        _mockCommand.ExecuteReader().Returns(_ =>
        {
            var columns = new System.Data.DataTable();
            columns.Columns.Add("name");
            columns.Columns.Add("notnull", typeof(bool));
            columns.Columns.Add("filled", typeof(bool));
            if (!(_lastSql ?? "").Contains("GeneratedAlwaysType")) return new System.Data.DataTable().CreateDataReader();
            columns.Rows.Add("Id", idNotNull, false);
            columns.Rows.Add("Name", false, false);
            return columns.CreateDataReader();
        });
        return context;
    }
}

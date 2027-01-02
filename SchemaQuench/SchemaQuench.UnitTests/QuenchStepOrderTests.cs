// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using NUnit.Framework;
using Schema.Checkpointing;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Domain.MariaDb;
using Schema.Domain.MySQL;
using Schema.Domain.PostgreSQL;
using Schema.Domain.SqlServer;
using Schema.Isolators;
using Schema.Utility;

namespace SchemaQuench.UnitTests;

/// <summary>
/// The order in which a deploy calls SchemaSmith's procedures, for a real run and for a preview. Recorded against a
/// connection that answers the version queries and runs nothing, so what is pinned is the sequence SchemaQuench sends.
/// <para>These pin the order as it stands. The order is written twice in <c>DatabaseQuench.Execute</c>, once per run
/// mode, and the two copies have drifted before; a change to either list here should be a deliberate one.</para>
/// </summary>
[TestFixture]
[NonParallelizable]
public class QuenchStepOrderTests
{
    // The helper check reads the target; these tests mock the target and are about other steps.
    [SetUp]
    public void NoHelperCheck() => FactoryContainer.Register<IHelperVerifier>(NSubstitute.Substitute.For<IHelperVerifier>());

    [TearDown]
    public void TearDown() => FactoryContainer.Clear();

    internal sealed class Recording
    {
        public readonly List<string> Statements = [];
        public readonly List<string> CheckpointedSteps = [];
    }

    // A call to one of SchemaSmith's procedures, however qualified: EXEC [db].SchemaSmith.TableQuench, CALL "SchemaSmith".x,
    // CALL SchemaSmith_x. The functions an inline script uses are not steps.
    private static readonly Regex ProcName = new(@"\b(?:EXEC(?:UTE)?|CALL)\s+(?:\[[^\]]+\]\.|""[^""]+""\.|`[^`]+`\.)?(?:\[SchemaSmith\]|""SchemaSmith""|SchemaSmith)[._](?:\[|"")?(?<name>[A-Za-z][A-Za-z0-9_]*)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>The SchemaSmith procedures each statement names, in the order sent, consecutive repeats collapsed.</summary>
    // The fixture's own scripts, baseline and stamp carry a marker so they show where they ran among the procedures.
    private static readonly Regex Marker = new(@"/\*(?<name>(?:script|baseline|stamp)[^*]*)\*/", RegexOptions.Compiled);

    internal static List<string> Procedures(IEnumerable<string> statements)
    {
        var names = new List<string>();
        foreach (var statement in statements)
            foreach (Match m in Marker.Matches(statement).Concat(ProcName.Matches(statement)).OrderBy(m => m.Index))
            {
                var name = m.Groups["name"].Value;
                if (name.Length == 0 || (names.Count > 0 && names[^1] == name)) continue;
                names.Add(name);
            }
        return names;
    }

    internal static Recording Run(Platform platform, Template template, bool whatIf, bool updateTables = true, bool deliverData = false, string serverVersion = null)
        => RunWith(platform, template, whatIf, updateTables, deliverData, checkpointing: null, serverVersion: serverVersion);

    internal static Recording RunWith(Platform platform, Template template, bool whatIf, bool updateTables = true, bool deliverData = false, ICheckpointing checkpointing = null,
        Action<IConfigurationRoot> configure = null, Action<IDbCommand> onExecute = null, bool expectSuccess = true, Action<DatabaseQuench> capture = null,
        Action<IDbConnectionFactory, IDbConnection> configureFactory = null, ChangeAuditCapture changeAudit = null, Func<string, IDataReader> readerFor = null, string serverVersion = null,
        Func<string, object> scalarFor = null, Action<string> onCommandText = null)
    {
        var recording = new Recording();
        FactoryContainer.Register<IFile>(Substitute.For<IFile>());
        FactoryContainer.Register<IDirectory>(Substitute.For<IDirectory>());
        var config = Substitute.For<IConfigurationRoot>();
        config["Target:User"].Returns("u");
        config["Target:Password"].Returns("p");
        configure?.Invoke(config);
        FactoryContainer.Register<IConfigurationRoot>(config);

        var connection = Substitute.For<IDbConnection>();
        connection.Database.Returns("db");
        connection.CreateCommand().Returns(_ => NewCommand());

        void Record(string text)
        {
            lock (recording.Statements) recording.Statements.Add(text);
        }

        IDbCommand NewCommand()
        {
            var command = Substitute.For<IDbCommand>();
            command.Connection.Returns(connection);
            command.When(c => c.CommandText = Arg.Any<string>()).Do(ci => onCommandText?.Invoke(ci.ArgAt<string>(0)));
            command.Parameters.Returns(Substitute.For<IDataParameterCollection>());
            command.CreateParameter().Returns(_ => Substitute.For<IDbDataParameter>());
            command.ExecuteNonQuery().Returns(_ => { Record(command.CommandText ?? ""); onExecute?.Invoke(command); return 0; });
            command.ExecuteScalar().Returns(_ =>
            {
                var text = command.CommandText ?? "";
                Record(text);
                onExecute?.Invoke(command);
                if (text == TargetVersionDetector.GetVersionQuery(platform))
                    return serverVersion ?? platform switch
                    {
                        Platform.SqlServer => "16.0.4135.4",
                        Platform.PostgreSQL => "160004",
                        Platform.MariaDb => "11.4.5-MariaDB",
                        _ => "8.4.3",
                    };
                if (text.Contains("compatibility_level")) return 160;
                if (text.Contains("HAS_PERMS_BY_NAME")) return 1;
                if (text.Contains("/*baseline*/")) return true;
                // The deploy lock, free: sp_getapplock's 0, pg_try_advisory_lock's true, GET_LOCK's 1.
                if (text.Contains("sp_getapplock")) return 0;
                if (text.Contains("pg_try_advisory_lock")) return true;
                if (text.Contains("GET_LOCK(")) return 1L;
                return scalarFor?.Invoke(text);
            });
            command.ExecuteReader().Returns(_ => { Record(command.CommandText ?? ""); onExecute?.Invoke(command); return readerFor?.Invoke(command.CommandText ?? "") ?? new DataTable().CreateDataReader(); });
            command.ExecuteReader(Arg.Any<CommandBehavior>()).Returns(_ => { Record(command.CommandText ?? ""); onExecute?.Invoke(command); return readerFor?.Invoke(command.CommandText ?? "") ?? new DataTable().CreateDataReader(); });
            return command;
        }

        var factory = Substitute.For<IDbConnectionFactory>();
        factory.GetDbConnection(Arg.Any<string>()).Returns(connection);
        configureFactory?.Invoke(factory, connection);
        FactoryContainer.Register<IDbConnectionFactory>(factory);

        var recorder = Substitute.For<ICheckpointing>();
        recorder.GetDatabaseCheckpointSummary(Arg.Any<TrackingScope>()).Returns(DatabaseCheckpointSummary.Empty);
        recorder.When(c => c.Track(Arg.Any<TrackingScope>(), Arg.Any<string>(), Arg.Any<Action>()))
            .Do(ci => { recording.CheckpointedSteps.Add(ci.ArgAt<string>(1)); ci.ArgAt<Action>(2)(); });
        checkpointing ??= recorder;

        var product = new Product { Name = "P", Platform = platform };
        var quench = new DatabaseQuench(product, template, new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", SuppressKindling = true, WhatIf = whatIf, UpdateTables = updateTables, DeliverData = deliverData }, checkpointing)
        {
            ChangeAudit = changeAudit,
        };
        capture?.Invoke(quench);
        quench.Execute();
        if (expectSuccess)
            Assert.That(quench.QuenchSuccessful, Is.True, $"the recorded run completed: {quench.LastFailure}");
        return recording;
    }

    // #928: a changed computed column is off the table from the modify step until the step that adds it. A deploy that stops in
    // between puts it back, and its checkpoint must then not say the change is made, or the resumed deploy keeps the old one.
    [TestCase("MissingIndexesAndConstraintsQuench", 1, true, TestName = "AStopBeforeTheAdd_PutsTheComputedColumnsBack_AndForgetsTheModifyStep")]
    [TestCase("MissingIndexesAndConstraintsQuench", 0, false, TestName = "AStopWithNoComputedColumnMissing_PutsNothingBack_AndKeepsTheModifyStep")]
    [TestCase("ForeignKeyQuench", 1, false, TestName = "AStopAfterTheAdd_PutsNothingBack_AndKeepsTheModifyStep")]
    public void AStoppedDeploy_AndTheComputedColumnsItDropped(string failingProcedure, int missing, bool putsBack)
    {
        var checkpoints = Substitute.For<ICheckpointing>();
        checkpoints.GetDatabaseCheckpointSummary(Arg.Any<TrackingScope>()).Returns(DatabaseCheckpointSummary.Empty);
        checkpoints.When(c => c.Track(Arg.Any<TrackingScope>(), Arg.Any<string>(), Arg.Any<Action>())).Do(ci => ci.ArgAt<Action>(2)());

        var run = RunWith(Platform.SqlServer, TemplateWithATable(), whatIf: false, expectSuccess: false, checkpointing: checkpoints,
            onExecute: c =>
            {
                if (Procedures([c.CommandText]).Contains(failingProcedure)) throw new InvalidOperationException("the server refused it");
            },
            configureFactory: (_, connection) => connection.State.Returns(ConnectionState.Open),
            scalarFor: text => text.Contains("#DroppedComputedColumns") ? missing : null);

        Assert.That(Procedures(run.Statements), Does.Contain(failingProcedure), "setup: the deploy reached the step that fails");
        Assert.Multiple(() =>
        {
            Assert.That(Procedures(run.Statements).Contains("PutBackComputedColumns"), Is.EqualTo(putsBack));
            checkpoints.Received(putsBack ? 1 : 0).ForgetStep(Arg.Any<TrackingScope>(), CheckpointNames.ModifiedTables);
        });
    }

    // The status monitor polls on its own thread and connection. With one command for every connection its text replaced the
    // deploy's between the set and the call, and the step was missing from the recording on a busy machine.
    [Test]
    public void AStatusPollDuringAStep_LeavesTheStepInTheRecording()
    {
        var polled = new ManualResetEventSlim();
        var parsing = false;
        var recording = RunWith(Platform.MySQL, RichTemplate(Platform.MySQL), whatIf: false, onCommandText: text =>
        {
            if (text.Contains("SchemaSmith_ParseTableJson"))
            {
                parsing = true;
                polled.Wait(TimeSpan.FromSeconds(10));
            }
            else if (Volatile.Read(ref parsing)) polled.Set();
        });

        Assert.That(polled.IsSet, Is.True, "setup: the monitor polled while the step was about to run");
        Assert.That(Procedures(recording.Statements), Does.Contain("ParseTableJson"));
    }

    // The work unit's extra connections open inside the try whose finally releases them: when one fails to open, those
    // opened before it are released, not left open for the rest of the run.
    [Test]
    public void AConnectionThatFailsToOpen_ReleasesTheOnesOpenedBeforeIt()
    {
        var second = Substitute.For<IDbConnection>();
        RunWith(Platform.SqlServer, TemplateWithATable(), whatIf: false, expectSuccess: false,
            configureFactory: (factory, main) =>
            {
                var calls = 0;
                factory.GetDbConnection(Arg.Any<string>()).Returns(_ => ++calls switch
                {
                    1 => main,
                    2 => SharingCommand(second, main),
                    _ => throw new InvalidOperationException("the third connection could not be opened")
                });
            });

        second.Received().Dispose();
    }

    // Reading the change audit at the end of a work unit can fail with an error that is not the database's (here a row whose
    // first column is not text). The deploy lock, the work lock and the connections are still released.
    [Test]
    public void AChangeAuditReadThatFailsOutsideTheDatabase_StillReleasesTheDeployLock()
    {
        var bad = new DataTable();
        bad.Columns.Add("ObjectType", typeof(int));
        bad.Rows.Add(1);
        var recording = RunWith(Platform.SqlServer, TemplateWithATable(), whatIf: false, expectSuccess: false, changeAudit: new ChangeAuditCapture(),
            readerFor: text => text.Contains("FROM SchemaSmith.ChangeAudit WHERE SessionId", StringComparison.Ordinal) ? bad.CreateDataReader() : null);

        var read = recording.Statements.FindLastIndex(t => t.Contains("FROM SchemaSmith.ChangeAudit WHERE SessionId", StringComparison.Ordinal));
        Assert.Multiple(() =>
        {
            Assert.That(read, Is.GreaterThanOrEqualTo(0), "setup: the audit was read");
            Assert.That(recording.Statements.Skip(read + 1), Has.Some.Contains("sp_releaseapplock"), "the deploy lock was released after the failed read");
        });
    }

    private static IDbConnection SharingCommand(IDbConnection connection, IDbConnection from)
    {
        var command = from.CreateCommand();
        connection.CreateCommand().Returns(command);
        connection.Database.Returns("db");
        return connection;
    }

    internal static Template TemplateWithATable(Platform platform = Platform.SqlServer)
    {
        var template = new Template { Name = "T" };
        template.Tables.Add(platform switch
        {
            Platform.SqlServer => new SqlServerTable { Name = "Orders" },
            Platform.PostgreSQL => new PostgreSqlTable { Name = "Orders" },
            Platform.MariaDb => new MariaDbTable { Name = "Orders" },
            _ => new MySqlTable { Name = "Orders" },
        });
        return template;
    }

    // The loader serialises each declared collection for its procedure; a stand-in body is enough to call it.
    private const string Declared = "[{\"Name\":\"x\"}]";

    private static SqlScript Script(string marker)
    {
        var script = new SqlScript { Name = marker + ".sql", FilePath = $"Scripts/{marker}.sql" };
        script.Batches.Add($"/*script:{marker}*/ SELECT 1");
        return script;
    }

    /// <summary>A table, one script in every slot, a baseline and a version stamp, and every optional object the
    /// engine has, so each step's predicate is true.</summary>
    internal static Template RichTemplate(Platform platform)
    {
        var template = TemplateWithATable(platform);
        template.BaselineValidationScript = "/*baseline*/ SELECT 1";
        template.VersionStampScript = "/*stamp*/ SELECT 1";
        foreach (var slot in new[] { TemplateQuenchSlot.Setup, TemplateQuenchSlot.Before, TemplateQuenchSlot.Objects, TemplateQuenchSlot.BetweenTablesAndKeys,
                                     TemplateQuenchSlot.AfterTablesScripts, TemplateQuenchSlot.AfterTablesObjects, TemplateQuenchSlot.TableData, TemplateQuenchSlot.After })
        {
            var folder = new TemplateFolder { QuenchSlot = slot, FolderPath = slot.ToString() };
            folder.Scripts.Add(Script(slot.ToString()));
            template.ScriptFolders.Add(folder);
        }
        switch (platform)
        {
            case Platform.SqlServer:
                template.IndexedViews.Add(new SqlServerIndexedView { Schema = "dbo", Name = "v", Definition = "SELECT 1 AS x",
                    Indexes = [new SqlServerIndex { Name = "ix_v", Clustered = true, Unique = true, IndexColumns = "x" }] });
                template.IndexedViewSchema = Declared;
                break;
            case Platform.PostgreSQL:
                template.DomainTypes.Add(new PostgreSqlDomainType { Schema = "public", Name = "d", DataType = "int" });
                template.EnumTypes.Add(new PostgreSqlEnumType { Schema = "public", Name = "e", Values = ["a"] });
                template.Sequences.Add(new PostgreSqlSequence { Schema = "public", Name = "s" });
                template.MaterializedViews.Add(new PostgreSqlMaterializedView { Schema = "public", Name = "mv", Definition = "SELECT 1" });
                template.DomainTypeSchema = Declared;
                template.EnumTypeSchema = Declared;
                template.SequenceSchema = Declared;
                template.MaterializedViewSchema = Declared;
                break;
            case Platform.MariaDb:
                template.MariaDbSequences.Add(new MariaDbSequence { Name = "s" });
                template.Events.Add(new MySqlEvent { Name = "ev", Definition = "DO SELECT 1" });
                template.SequenceSchema = Declared;
                template.EventSchema = Declared;
                break;
            case Platform.MySQL:
                template.Events.Add(new MySqlEvent { Name = "ev", Definition = "DO SELECT 1" });
                template.EventSchema = Declared;
                break;
        }
        return template;
    }

    public static IEnumerable<TestCaseData> Scenarios()
    {
        foreach (var platform in new[] { Platform.SqlServer, Platform.PostgreSQL, Platform.MySQL, Platform.MariaDb })
            foreach (var whatIf in new[] { false, true })
            {
                yield return new TestCaseData(platform, whatIf, "rich").SetName($"{{m}}({platform},{(whatIf ? "WhatIf" : "Quench")},rich)");
                yield return new TestCaseData(platform, whatIf, "indexOnly").SetName($"{{m}}({platform},{(whatIf ? "WhatIf" : "Quench")},indexOnly)");
                yield return new TestCaseData(platform, whatIf, "noTables").SetName($"{{m}}({platform},{(whatIf ? "WhatIf" : "Quench")},noTables)");
                yield return new TestCaseData(platform, whatIf, "deliver").SetName($"{{m}}({platform},{(whatIf ? "WhatIf" : "Quench")},deliver)");
            }
    }

    internal static Recording RunScenario(Platform platform, bool whatIf, string scenario)
    {
        var template = RichTemplate(platform);
        if (scenario == "indexOnly") template.IndexOnlyTableQuenches = true;
        return Run(platform, template, whatIf, updateTables: scenario != "noTables", deliverData: scenario == "deliver");
    }

    // Procedures called, in order (with the fixture's script, baseline and stamp markers), then the steps checkpointed.
    private static readonly Dictionary<string, (string Procedures, string Checkpointed)> Golden = new()
    {
        ["SqlServer|Quench|rich"] = ("baseline,script:Setup,script:Objects,StageGraphKeyParts,KeepUndeclaredProtections,OrderRenames,KeepUndeclaredProtections,LiftPeriodColumns,LiftLedgerColumns,ValidateTableOwnership,DegradeUnsupportedFeatures,CdcPreflight,ExpressionMapAdopt,MissingTableAndColumnQuench,script:Before,DegradeDatabaseToggles,ModifiedTableQuench,script:AfterTablesObjects,script:BetweenTablesAndKeys,MissingIndexesAndConstraintsQuench,IndexStateQuench,FileStreamColumnQuench,CdcQuench,ChangeTrackingQuench,ExpressionMapRecord,SetAsideForeignKeysForDelivery,script:AfterTablesScripts,ForeignKeyQuench,EdgeConstraintQuench,ConstraintStateQuench,ExtendedPropertyQuench,IndexedViewQuench,script:After,stamp",
            "ValidateBaseline,ModifiedTables,IndexesAndConstraints,TableFeatures,ForeignKeys,IndexedViewQuench,VersionStamp"),
        ["SqlServer|WhatIf|rich"] = ("baseline,StageGraphKeyParts,KeepUndeclaredProtections,OrderRenames,KeepUndeclaredProtections,LiftPeriodColumns,LiftLedgerColumns,ValidateTableOwnership,DegradeUnsupportedFeatures,CdcPreflight,ExpressionMapAdopt,MissingTableAndColumnQuench,DegradeDatabaseToggles,ModifiedTableQuench,MissingIndexesAndConstraintsQuench,IndexStateQuench,FileStreamColumnQuench,CdcQuench,ChangeTrackingQuench,ExpressionMapRecord,SetAsideForeignKeysForDelivery,ForeignKeyQuench,EdgeConstraintQuench,ConstraintStateQuench,ExtendedPropertyQuench,IndexedViewQuench",
            ""),
        ["SqlServer|Quench|indexOnly"] = ("baseline,script:Setup,script:Objects,script:Before,script:AfterTablesObjects,script:BetweenTablesAndKeys,IndexOnlyQuench,ExpressionMapRecord,script:AfterTablesScripts,IndexedViewQuench,script:After,stamp",
            "ValidateBaseline,IndexesAndConstraints,IndexedViewQuench,VersionStamp"),
        ["SqlServer|WhatIf|indexOnly"] = ("baseline,IndexOnlyQuench,ExpressionMapRecord,IndexedViewQuench",
            ""),
        ["SqlServer|Quench|noTables"] = ("baseline,script:Setup,script:Objects,script:Before,script:AfterTablesObjects,script:BetweenTablesAndKeys,script:AfterTablesScripts,IndexedViewQuench,script:After,stamp",
            "ValidateBaseline,IndexedViewQuench,VersionStamp"),
        ["SqlServer|WhatIf|noTables"] = ("baseline,IndexedViewQuench",
            ""),
        ["SqlServer|Quench|deliver"] = ("baseline,script:Setup,script:Objects,StageGraphKeyParts,KeepUndeclaredProtections,OrderRenames,KeepUndeclaredProtections,LiftPeriodColumns,LiftLedgerColumns,ValidateTableOwnership,DegradeUnsupportedFeatures,CdcPreflight,ExpressionMapAdopt,MissingTableAndColumnQuench,script:Before,DegradeDatabaseToggles,ModifiedTableQuench,script:AfterTablesObjects,script:BetweenTablesAndKeys,MissingIndexesAndConstraintsQuench,IndexStateQuench,FileStreamColumnQuench,CdcQuench,ChangeTrackingQuench,ExpressionMapRecord,SetAsideForeignKeysForDelivery,script:AfterTablesScripts,script:TableData,ForeignKeyQuench,EdgeConstraintQuench,ConstraintStateQuench,ExtendedPropertyQuench,IndexedViewQuench,script:After,stamp",
            "ValidateBaseline,ModifiedTables,IndexesAndConstraints,TableFeatures,TableDataDelivery,ForeignKeys,IndexedViewQuench,VersionStamp"),
        ["SqlServer|WhatIf|deliver"] = ("baseline,StageGraphKeyParts,KeepUndeclaredProtections,OrderRenames,KeepUndeclaredProtections,LiftPeriodColumns,LiftLedgerColumns,ValidateTableOwnership,DegradeUnsupportedFeatures,CdcPreflight,ExpressionMapAdopt,MissingTableAndColumnQuench,DegradeDatabaseToggles,ModifiedTableQuench,MissingIndexesAndConstraintsQuench,IndexStateQuench,FileStreamColumnQuench,CdcQuench,ChangeTrackingQuench,ExpressionMapRecord,SetAsideForeignKeysForDelivery,ForeignKeyQuench,EdgeConstraintQuench,ConstraintStateQuench,ExtendedPropertyQuench,IndexedViewQuench",
            ""),
        ["PostgreSQL|Quench|rich"] = ("baseline,script:Setup,script:Objects,EnumTypeQuench,DomainTypeQuench,SequenceQuench,ParseTableJson,ValidateTableOwnership,ExpressionMapAdopt,PartitionVerify,MissingTableAndColumnQuench,script:Before,ModifiedTableQuench,script:AfterTablesObjects,script:BetweenTablesAndKeys,MissingIndexesAndConstraintsQuench,DescriptionQuench,ReplicaIdentityQuench,FixupTableOwnership,FixupIndexOwnership,ExpressionMapRecord,SetAsideForeignKeysForDelivery,script:AfterTablesScripts,ForeignKeyQuench,ConstraintStateQuench,ConstraintDescriptionQuench,MaterializedViewQuench,script:After,stamp",
            "ValidateBaseline,EnumTypeQuench,DomainTypeQuench,SequenceQuench,ModifiedTables,IndexesAndConstraints,ForeignKeys,MaterializedViewQuench,VersionStamp"),
        ["PostgreSQL|WhatIf|rich"] = ("baseline,EnumTypeQuench,DomainTypeQuench,SequenceQuench,ParseTableJson,ValidateTableOwnership,ExpressionMapAdopt,PartitionVerify,MissingTableAndColumnQuench,ModifiedTableQuench,MissingIndexesAndConstraintsQuench,DescriptionQuench,ReplicaIdentityQuench,FixupTableOwnership,FixupIndexOwnership,ExpressionMapRecord,SetAsideForeignKeysForDelivery,ForeignKeyQuench,ConstraintStateQuench,ConstraintDescriptionQuench,MaterializedViewQuench",
            ""),
        ["PostgreSQL|Quench|indexOnly"] = ("baseline,script:Setup,script:Objects,EnumTypeQuench,DomainTypeQuench,SequenceQuench,script:Before,script:AfterTablesObjects,script:BetweenTablesAndKeys,IndexOnlyQuench,ReplicaIdentityQuench,FixupIndexOwnership,ExpressionMapRecord,script:AfterTablesScripts,MaterializedViewQuench,script:After,stamp",
            "ValidateBaseline,EnumTypeQuench,DomainTypeQuench,SequenceQuench,IndexesAndConstraints,MaterializedViewQuench,VersionStamp"),
        ["PostgreSQL|WhatIf|indexOnly"] = ("baseline,EnumTypeQuench,DomainTypeQuench,SequenceQuench,IndexOnlyQuench,ReplicaIdentityQuench,FixupIndexOwnership,ExpressionMapRecord,MaterializedViewQuench",
            ""),
        ["PostgreSQL|Quench|noTables"] = ("baseline,script:Setup,script:Objects,EnumTypeQuench,DomainTypeQuench,SequenceQuench,script:Before,script:AfterTablesObjects,script:BetweenTablesAndKeys,script:AfterTablesScripts,MaterializedViewQuench,script:After,stamp",
            "ValidateBaseline,EnumTypeQuench,DomainTypeQuench,SequenceQuench,MaterializedViewQuench,VersionStamp"),
        ["PostgreSQL|WhatIf|noTables"] = ("baseline,EnumTypeQuench,DomainTypeQuench,SequenceQuench,MaterializedViewQuench",
            ""),
        ["PostgreSQL|Quench|deliver"] = ("baseline,script:Setup,script:Objects,EnumTypeQuench,DomainTypeQuench,SequenceQuench,ParseTableJson,ValidateTableOwnership,ExpressionMapAdopt,PartitionVerify,MissingTableAndColumnQuench,script:Before,ModifiedTableQuench,script:AfterTablesObjects,script:BetweenTablesAndKeys,MissingIndexesAndConstraintsQuench,DescriptionQuench,ReplicaIdentityQuench,FixupTableOwnership,FixupIndexOwnership,ExpressionMapRecord,SetAsideForeignKeysForDelivery,script:AfterTablesScripts,script:TableData,ForeignKeyQuench,ConstraintStateQuench,ConstraintDescriptionQuench,MaterializedViewQuench,script:After,stamp",
            "ValidateBaseline,EnumTypeQuench,DomainTypeQuench,SequenceQuench,ModifiedTables,IndexesAndConstraints,TableDataDelivery,ForeignKeys,MaterializedViewQuench,VersionStamp"),
        ["PostgreSQL|WhatIf|deliver"] = ("baseline,EnumTypeQuench,DomainTypeQuench,SequenceQuench,ParseTableJson,ValidateTableOwnership,ExpressionMapAdopt,PartitionVerify,MissingTableAndColumnQuench,ModifiedTableQuench,MissingIndexesAndConstraintsQuench,DescriptionQuench,ReplicaIdentityQuench,FixupTableOwnership,FixupIndexOwnership,ExpressionMapRecord,SetAsideForeignKeysForDelivery,ForeignKeyQuench,ConstraintStateQuench,ConstraintDescriptionQuench,MaterializedViewQuench",
            ""),
        ["MySQL|Quench|rich"] = ("baseline,script:Setup,script:Objects,ParseTableJson,ValidateTableOwnership,ExpressionMapAdopt,MissingTableAndColumnQuench,script:Before,ModifiedTableQuench,script:AfterTablesObjects,script:BetweenTablesAndKeys,MissingIndexesAndConstraintsQuench,ExpressionMapRecord,script:AfterTablesScripts,ForeignKeyQuench,EventQuench,script:After,stamp,ClearSkipScope",
            "ValidateBaseline,ModifiedTables,IndexesAndConstraints,ForeignKeys,EventQuench,VersionStamp"),
        ["MySQL|WhatIf|rich"] = ("baseline,ParseTableJson,ValidateTableOwnership,ExpressionMapAdopt,MissingTableAndColumnQuench,ModifiedTableQuench,MissingIndexesAndConstraintsQuench,ExpressionMapRecord,ForeignKeyQuench,EventQuench,ClearSkipScope",
            ""),
        ["MySQL|Quench|indexOnly"] = ("baseline,script:Setup,script:Objects,script:Before,script:AfterTablesObjects,script:BetweenTablesAndKeys,IndexOnlyQuench,ExpressionMapRecord,script:AfterTablesScripts,EventQuench,script:After,stamp,ClearSkipScope",
            "ValidateBaseline,IndexesAndConstraints,EventQuench,VersionStamp"),
        ["MySQL|WhatIf|indexOnly"] = ("baseline,IndexOnlyQuench,ExpressionMapRecord,EventQuench,ClearSkipScope",
            ""),
        ["MySQL|Quench|noTables"] = ("baseline,script:Setup,script:Objects,script:Before,script:AfterTablesObjects,script:BetweenTablesAndKeys,script:AfterTablesScripts,EventQuench,script:After,stamp,ClearSkipScope",
            "ValidateBaseline,EventQuench,VersionStamp"),
        ["MySQL|WhatIf|noTables"] = ("baseline,EventQuench,ClearSkipScope",
            ""),
        ["MySQL|Quench|deliver"] = ("baseline,script:Setup,script:Objects,ParseTableJson,ValidateTableOwnership,ExpressionMapAdopt,MissingTableAndColumnQuench,script:Before,ModifiedTableQuench,script:AfterTablesObjects,script:BetweenTablesAndKeys,MissingIndexesAndConstraintsQuench,ExpressionMapRecord,script:AfterTablesScripts,script:TableData,ForeignKeyQuench,EventQuench,script:After,stamp,ClearSkipScope",
            "ValidateBaseline,ModifiedTables,IndexesAndConstraints,TableDataDelivery,ForeignKeys,EventQuench,VersionStamp"),
        ["MySQL|WhatIf|deliver"] = ("baseline,ParseTableJson,ValidateTableOwnership,ExpressionMapAdopt,MissingTableAndColumnQuench,ModifiedTableQuench,MissingIndexesAndConstraintsQuench,ExpressionMapRecord,ForeignKeyQuench,EventQuench,ClearSkipScope",
            ""),
        ["MariaDb|Quench|rich"] = ("baseline,script:Setup,script:Objects,SequenceQuench,ParseTableJson,ValidateTableOwnership,ExpressionMapAdopt,MissingTableAndColumnQuench,script:Before,ModifiedTableQuench,script:AfterTablesObjects,script:BetweenTablesAndKeys,MissingIndexesAndConstraintsQuench,ExpressionMapRecord,script:AfterTablesScripts,ForeignKeyQuench,EventQuench,script:After,stamp,ClearSkipScope",
            "ValidateBaseline,SequenceQuench,ModifiedTables,IndexesAndConstraints,ForeignKeys,EventQuench,VersionStamp"),
        ["MariaDb|WhatIf|rich"] = ("baseline,SequenceQuench,ParseTableJson,ValidateTableOwnership,ExpressionMapAdopt,MissingTableAndColumnQuench,ModifiedTableQuench,MissingIndexesAndConstraintsQuench,ExpressionMapRecord,ForeignKeyQuench,EventQuench,ClearSkipScope",
            ""),
        ["MariaDb|Quench|indexOnly"] = ("baseline,script:Setup,script:Objects,SequenceQuench,script:Before,script:AfterTablesObjects,script:BetweenTablesAndKeys,IndexOnlyQuench,ExpressionMapRecord,script:AfterTablesScripts,EventQuench,script:After,stamp,ClearSkipScope",
            "ValidateBaseline,SequenceQuench,IndexesAndConstraints,EventQuench,VersionStamp"),
        ["MariaDb|WhatIf|indexOnly"] = ("baseline,SequenceQuench,IndexOnlyQuench,ExpressionMapRecord,EventQuench,ClearSkipScope",
            ""),
        ["MariaDb|Quench|noTables"] = ("baseline,script:Setup,script:Objects,SequenceQuench,script:Before,script:AfterTablesObjects,script:BetweenTablesAndKeys,script:AfterTablesScripts,EventQuench,script:After,stamp,ClearSkipScope",
            "ValidateBaseline,SequenceQuench,EventQuench,VersionStamp"),
        ["MariaDb|WhatIf|noTables"] = ("baseline,SequenceQuench,EventQuench,ClearSkipScope",
            ""),
        ["MariaDb|Quench|deliver"] = ("baseline,script:Setup,script:Objects,SequenceQuench,ParseTableJson,ValidateTableOwnership,ExpressionMapAdopt,MissingTableAndColumnQuench,script:Before,ModifiedTableQuench,script:AfterTablesObjects,script:BetweenTablesAndKeys,MissingIndexesAndConstraintsQuench,ExpressionMapRecord,script:AfterTablesScripts,script:TableData,ForeignKeyQuench,EventQuench,script:After,stamp,ClearSkipScope",
            "ValidateBaseline,SequenceQuench,ModifiedTables,IndexesAndConstraints,TableDataDelivery,ForeignKeys,EventQuench,VersionStamp"),
        ["MariaDb|WhatIf|deliver"] = ("baseline,SequenceQuench,ParseTableJson,ValidateTableOwnership,ExpressionMapAdopt,MissingTableAndColumnQuench,ModifiedTableQuench,MissingIndexesAndConstraintsQuench,ExpressionMapRecord,ForeignKeyQuench,EventQuench,ClearSkipScope",
            ""),
    };

    [TestCaseSource(nameof(Scenarios))]
    public void TheDeploySendsItsStepsInTheRecordedOrder(Platform platform, bool whatIf, string scenario)
    {
        var key = $"{platform}|{(whatIf ? "WhatIf" : "Quench")}|{scenario}";
        var recording = RunScenario(platform, whatIf, scenario);
        Assert.Multiple(() =>
        {
            Assert.That(string.Join(",", Procedures(recording.Statements)), Is.EqualTo(Golden[key].Procedures), $"{key}: procedure order");
            Assert.That(string.Join(",", recording.CheckpointedSteps), Is.EqualTo(Golden[key].Checkpointed), $"{key}: checkpointed steps");
        });
    }

    // The procedure cannot read SHOW CREATE EVENT, so the deploy records the live bodies before it calls it, in a preview too.
    [TestCase(false)]
    [TestCase(true)]
    public void TheLiveEventBodies_AreRecordedBeforeTheEventsAreCompared(bool whatIf)
    {
        var shown = new DataTable();
        shown.Columns.Add("Create Event");
        shown.Rows.Add(@"CREATE DEFINER=`u`@`%` EVENT `x` ON SCHEDULE EVERY 1 DAY ON COMPLETION NOT PRESERVE ENABLE DO SELECT 'C:\\new'");

        var sent = RunWith(Platform.MySQL, RichTemplate(Platform.MySQL), whatIf,
            readerFor: text => text == "SHOW CREATE EVENT `db`.`x`" ? shown.CreateDataReader() : null).Statements;

        var recorded = sent.FindIndex(s => s.Contains("INSERT INTO _SchemaSmith_LiveEventBodies") && s.Contains(@"SELECT ''C:\\\\new''"));
        Assert.That(recorded, Is.GreaterThanOrEqualTo(0).And.LessThan(sent.FindIndex(s => s.Contains("CALL SchemaSmith_EventQuench"))));
    }

    // The server's own message names neither the event nor the reason.
    [Test]
    public void AnEventWhoseDefinerThisAccountMayNotReplace_IsNamedInTheFailure()
    {
        const string drop = "DROP EVENT IF EXISTS `db`.`x`";
        var statements = new DataTable();
        statements.Columns.Add("Statement");
        statements.Columns.Add("TrialOf");
        statements.Rows.Add(drop, null);
        var refused = (MySqlConnector.MySqlException)Activator.CreateInstance(typeof(MySqlConnector.MySqlException),
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null,
            [(MySqlConnector.MySqlErrorCode)1227, "Access denied; you need (at least one of) the SYSTEM_USER privilege(s) for this operation"], null);
        DatabaseQuench quench = null;

        RunWith(Platform.MySQL, RichTemplate(Platform.MySQL), whatIf: false, expectSuccess: false, capture: q => quench = q,
            readerFor: text => text.Contains("CALL SchemaSmith_EventQuench") ? statements.CreateDataReader() : null,
            onExecute: c => { if (c.CommandText == drop) throw refused!; });

        Assert.Multiple(() =>
        {
            Assert.That(quench.QuenchSuccessful, Is.False);
            Assert.That(quench.LastFailure?.ToString(), Does.Contain(drop).And.Contains("Deploy with an account that holds SYSTEM_USER"));
        });
    }

    // The step names checkpoint files written by earlier versions carry. A resume reads them back, so none may be renamed,
    // dropped or given to another step.
    private static readonly string[] FrozenCheckpointNames =
    [
        "ValidateBaseline", "EnumTypeQuench", "DomainTypeQuench", "SequenceQuench", "ModifiedTables", "IndexesAndConstraints",
        "TableFeatures", "TableDataDelivery", "ForeignKeys", "MaterializedViewQuench", "EventQuench", "IndexedViewQuench", "VersionStamp",
    ];

    private static List<QuenchStep> Steps(Platform platform)
    {
        var product = new Product { Name = "P", Platform = platform };
        var quench = new DatabaseQuench(product, TemplateWithATable(platform), new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", SuppressKindling = true }, null);
        var cmd = Substitute.For<IDbCommand>();
        return quench.QuenchSteps(new QuenchLanes(cmd, cmd, cmd, cmd));
    }

    private static QuenchStep RecordExpressionMapStep(Platform platform, bool drift, bool whatIf)
    {
        var product = new Product { Name = "P", Platform = platform };
        var quench = new DatabaseQuench(product, TemplateWithATable(platform),
            new DatabaseQuenchOptions { Server = "srv", DatabaseName = "db", SuppressKindling = true, Drift = drift, WhatIf = whatIf }, null);
        var cmd = Substitute.For<IDbCommand>();
        return quench.QuenchSteps(new QuenchLanes(cmd, cmd, cmd, cmd)).Single(s => s.Name == "RecordExpressionMap");
    }

    // A drift check in a transaction has its expression map's preview writes rolled back with it, so it skips this step;
    // one on the helpers already there (no transaction, as here) left the adopt step's preview writes in the map, so it
    // runs the step's preview branch to put them back, as a --WhatIf does (#508). The in-transaction skip is the drift
    // integration tests' to show: these steps are built without one.
    [TestCase(Platform.SqlServer)]
    [TestCase(Platform.PostgreSQL)]
    [TestCase(Platform.MySQL)]
    public void TheExpressionMapRecord_PutsBackADriftChecksPreviewWrites_AndRunsForAWhatIf(Platform platform)
    {
        Assert.Multiple(() =>
        {
            Assert.That(RecordExpressionMapStep(platform, drift: true, whatIf: false).Applies(), Is.True, "a drift check outside a transaction left the adopt step's preview writes in the map");
            Assert.That(RecordExpressionMapStep(platform, drift: false, whatIf: true).Applies(), Is.True, "a --WhatIf no longer undoes the adopt step's preview writes");
            Assert.That(RecordExpressionMapStep(platform, drift: false, whatIf: false).Applies(), Is.True, "a deploy no longer records the expression map");
        });
    }

    // The modified-table step drops changed indexes that only the indexes step puts back, so a vector index the server will
    // not build has to stop the deploy before either. Below MariaDB 11.7, and on MySQL, there is nothing to ask.
    [Test]
    public void TheVectorIndexLimit_IsAskedBeforeAnyTableStep()
    {
        var names = Steps(Platform.MariaDb).Select(s => s.Name).ToList();
        Assert.That(names.IndexOf("VectorIndexLimits"), Is.GreaterThan(-1).And.LessThan(names.IndexOf("MissingTablesAndColumns")));
    }

    [TestCase(Platform.MySQL, "8.4.3", false)]
    [TestCase(Platform.MariaDb, "10.2.44-MariaDB", false)]
    [TestCase(Platform.MariaDb, "11.7.2-MariaDB", true)]
    public void TheVectorIndexLimit_IsAskedOnlyWhereThereAreVectorIndexes(Platform platform, string version, bool asked)
    {
        var template = new Template { Name = "T" };
        if (platform == Platform.MariaDb)
            template.Tables.Add(new MariaDbTable { Name = "`t`", Indexes = { new MariaDbIndex { Name = "`vx`", IndexType = "VECTOR", IndexColumns = "`v`", M = 200 } } });
        else
            template.Tables.Add(new MySqlTable { Name = "`t`", Indexes = { new MySqlIndex { Name = "`vx`", IndexType = "VECTOR", IndexColumns = "`v`" } } });
        var sent = Run(platform, template, whatIf: false, serverVersion: version).Statements;
        Assert.That(sent.Any(s => s.Contains("MHNSW_DEFAULT_M")), Is.EqualTo(asked));
    }

    // Target:Tables runs only the steps it names, so a misspelt or renamed step would drop its check from a scoped preview
    // without a word: every name is a real step on some engine, and every step that compares a table is named.
    [Test]
    public void ATableScopedPreview_NamesOnlyRealSteps_AndEveryTableComparingStep()
    {
        var names = new[] { Platform.SqlServer, Platform.PostgreSQL, Platform.MySQL, Platform.MariaDb }
            .SelectMany(p => Steps(p)).Select(s => s.Name).ToHashSet();
        Assert.Multiple(() =>
        {
            Assert.That(DatabaseQuench.TableScopeSteps.Where(n => !names.Contains(n)), Is.Empty, "names no step");
            Assert.That(DatabaseQuench.TableScopeSteps, Is.SupersetOf(new[]
            {
                "DeclaredTablesVisible", "MissingTablesAndColumns", CheckpointNames.ModifiedTables, CheckpointNames.IndexesAndConstraints,
                CheckpointNames.TableFeatures, CheckpointNames.ForeignKeys, "VectorIndexLimits", "RebuildChangedVectorIndexes", "RecordExpressionMap",
            }));
        });
    }

    [Test]
    public void TheStepTableCheckpointsExactlyTheNamesEarlierVersionsWrote()
    {
        var names = Steps(Platform.SqlServer).Where(s => s.CheckpointName != null).Select(s => s.CheckpointName).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(names, Is.EqualTo(FrozenCheckpointNames), "in the order a deploy runs them");
            Assert.That(CheckpointNames.All, Is.EqualTo(FrozenCheckpointNames));
        });
    }

    [Test]
    public void EveryStepSaysWhatAPreviewDoesWithIt()
    {
        var steps = Steps(Platform.SqlServer);
        Assert.Multiple(() =>
        {
            Assert.That(steps.Select(s => s.Name), Is.Unique, "step names identify the step in logs and timings");
            Assert.That(steps.Where(s => s.Preview == StepPreview.Log && s.PreviewAction == null).Select(s => s.Name), Is.Empty,
                "a step whose preview is a log must say what it logs");
        });
    }

    [Test]
    public void APreviewNeverTouchesTheCheckpointer()
    {
        var throwing = Substitute.For<ICheckpointing>();
        throwing.When(c => c.Track(Arg.Any<TrackingScope>(), Arg.Any<string>(), Arg.Any<Action>())).Do(_ => throw new InvalidOperationException("a preview tracked a step"));
        throwing.When(c => c.HasCompleted(Arg.Any<TrackingScope>(), Arg.Any<string>())).Do(_ => throw new InvalidOperationException("a preview read a checkpoint"));
        throwing.GetDatabaseCheckpointSummary(Arg.Any<TrackingScope>()).Returns(_ => throw new InvalidOperationException("a preview read the summary"));

        var recording = RunWith(Platform.SqlServer, RichTemplate(Platform.SqlServer), whatIf: true, checkpointing: throwing);
        Assert.That(Procedures(recording.Statements), Does.Contain("ModifiedTableQuench"), "the preview ran its steps");
    }
}

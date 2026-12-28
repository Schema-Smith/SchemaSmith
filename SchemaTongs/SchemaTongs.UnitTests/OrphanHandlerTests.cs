// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.IO;
using log4net;
using NSubstitute;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;

namespace SchemaTongs.UnitTests;

[TestFixture]
public class OrphanHandlerTests
{
    private IFile _file;
    private IDirectory _directory;
    private ILog _progressLog;

    [SetUp]
    public void SetUp()
    {
        _file = Substitute.For<IFile>();
        _directory = Substitute.For<IDirectory>();
        _progressLog = Substitute.For<ILog>();
        FactoryContainer.Register(_file);
        FactoryContainer.Register(_directory);
        LogFactory.Register("ProgressLog", _progressLog);

        _directory.Exists(Arg.Any<string>()).Returns(false);
        _directory.GetFiles(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<SearchOption>()).Returns([]);
    }

    [TearDown]
    public void TearDown()
    {
        FactoryContainer.Clear();
        LogFactory.Clear();
    }

    private ExtractionFileIndex CreateIndexWithOrphans(string basePath, string[] indexed, string[] written)
    {
        _directory.Exists(basePath).Returns(true);
        _directory.GetFiles(basePath, "*.*", SearchOption.AllDirectories).Returns(
            indexed);

        var index = new ExtractionFileIndex();
        index.BuildIndex(basePath);

        foreach (var w in written)
            index.MarkWritten(w);

        return index;
    }

    [Test]
    public void ProcessOrphans_DetectMode_LogsOrphans_NoScriptsGenerated_NoFilesDeleted()
    {
        var viewsPath = Path.Combine("C:", "pkg", "template", "Views");
        var orphanFile = Path.Combine(viewsPath, "dbo.OldView.sql");

        var index = CreateIndexWithOrphans(viewsPath, [orphanFile], []);

        var folderIndexes = new Dictionary<string, ExtractionFileIndex> { ["Views"] = index };
        var fullyExtracted = new HashSet<string> { "Views" };
        var folderObjectTypes = new Dictionary<string, ScriptObjectType> { ["Views"] = ScriptObjectType.Views };

        var handler = new OrphanHandler();
        handler.ProcessOrphans(folderIndexes, Platform.SqlServer, OrphanHandlingMode.Detect, fullyExtracted, "C:\\logs", folderObjectTypes);

        _progressLog.Received().Warn(Arg.Is<string>(s => s.Contains("dbo.OldView.sql")));
        _file.DidNotReceive().WriteAllText(Arg.Any<string>(), Arg.Any<string>());
        _file.DidNotReceive().Delete(Arg.Any<string>());
    }

    [Test]
    public void ProcessOrphans_DetectWithCleanupScripts_GeneratesScripts_NoFilesDeleted()
    {
        var viewsPath = Path.Combine("C:", "pkg", "template", "Views");
        var orphan1 = Path.Combine(viewsPath, "dbo.OldView.sql");
        var orphan2 = Path.Combine(viewsPath, "dbo.AnotherOld.sql");

        var index = CreateIndexWithOrphans(viewsPath, [orphan1, orphan2], []);

        var folderIndexes = new Dictionary<string, ExtractionFileIndex> { ["Views"] = index };
        var fullyExtracted = new HashSet<string> { "Views" };
        var folderObjectTypes = new Dictionary<string, ScriptObjectType> { ["Views"] = ScriptObjectType.Views };

        var handler = new OrphanHandler();
        handler.ProcessOrphans(folderIndexes, Platform.SqlServer, OrphanHandlingMode.DetectWithCleanupScripts,
            fullyExtracted, "C:\\logs", folderObjectTypes);

        _file.Received().WriteAllText(
            Arg.Is<string>(s => s.Contains("_OrphanCleanup_Views.sql")),
            Arg.Is<string>(s => s.Contains("DROP VIEW IF EXISTS [dbo].[OldView];")
                             && s.Contains("DROP VIEW IF EXISTS [dbo].[AnotherOld];")));
        _file.DidNotReceive().Delete(Arg.Any<string>());

        _progressLog.Received().Info(Arg.Is<string>(s => s.Contains("_OrphanCleanup_Views.sql") && s.Contains("2 DROP")));
    }

    [Test]
    public void ProcessOrphans_DetectDeleteAndCleanup_GeneratesScripts_AndDeletesFiles()
    {
        var viewsPath = Path.Combine("C:", "pkg", "template", "Views");
        var orphanFile = Path.Combine(viewsPath, "dbo.OldView.sql");

        var index = CreateIndexWithOrphans(viewsPath, [orphanFile], []);

        var folderIndexes = new Dictionary<string, ExtractionFileIndex> { ["Views"] = index };
        var fullyExtracted = new HashSet<string> { "Views" };
        var folderObjectTypes = new Dictionary<string, ScriptObjectType> { ["Views"] = ScriptObjectType.Views };

        var handler = new OrphanHandler();
        handler.ProcessOrphans(folderIndexes, Platform.SqlServer, OrphanHandlingMode.DetectDeleteAndCleanup,
            fullyExtracted, "C:\\logs", folderObjectTypes);

        _file.Received().WriteAllText(
            Arg.Is<string>(s => s.Contains("_OrphanCleanup_Views.sql")),
            Arg.Any<string>());
        _file.Received().Delete(orphanFile);
    }

    // An object the run found in the database but could not extract (refused, failed, its file not writable) is still
    // there. Its file must not read as removed: no DROP for it in the cleanup script, and its file kept, in every mode,
    // while an object the run never found is still an orphan.
    [TestCase(OrphanHandlingMode.Detect)]
    [TestCase(OrphanHandlingMode.DetectWithCleanupScripts)]
    [TestCase(OrphanHandlingMode.DetectDeleteAndCleanup)]
    public void AnObjectThisRunCouldNotExtract_IsNotTreatedAsRemoved(OrphanHandlingMode mode)
    {
        var tablesPath = Path.Join("C:", "pkg", "template", "Tables");
        var failed = Path.Join(tablesPath, "dbo.Victim.json");
        var removed = Path.Join(tablesPath, "dbo.Dropped.json");
        var numbered = Path.Join(tablesPath, "dbo.Victim~2.json");
        var index = CreateIndexWithOrphans(tablesPath, [failed, numbered, removed], []);
        index.RetainAttempted("dbo.Victim");

        new OrphanHandler().ProcessOrphans(new Dictionary<string, ExtractionFileIndex> { ["Tables"] = index }, Platform.SqlServer, mode,
            ["Tables"], Path.Join("C:", "logs"), new Dictionary<string, ScriptObjectType> { ["Tables"] = ScriptObjectType.None });

        _file.DidNotReceive().Delete(failed);
        _file.DidNotReceive().Delete(numbered); // either file may be the failed table's
        _file.DidNotReceive().WriteAllText(Arg.Any<string>(), Arg.Is<string>(s => s.Contains("Victim")));
        _progressLog.Received().Warn(Arg.Is<string>(s => s.Contains("could not extract") && s.Contains("dbo.Victim.json")));
        // The orphan list names each file on a line of its own.
        _progressLog.DidNotReceive().Warn(Arg.Is<string>(s => s.Trim() == "dbo.Victim.json"));
        if (mode == OrphanHandlingMode.DetectWithCleanupScripts)
            _file.Received().WriteAllText(Arg.Any<string>(), Arg.Is<string>(s => s.Contains("[dbo].[Dropped]")));
        if (mode == OrphanHandlingMode.DetectDeleteAndCleanup)
            _file.Received().Delete(removed);
    }

    // A file whose object was not written this run is an orphan only when its object is shown to be gone. One the account
    // cannot see, or one shown still there, keeps its file, gets no DROP, and is counted, so the run can say so.
    [TestCase(OrphanHandlingMode.Detect)]
    [TestCase(OrphanHandlingMode.DetectWithCleanupScripts)]
    [TestCase(OrphanHandlingMode.DetectDeleteAndCleanup)]
    public void AFileWhoseObjectIsNotShownGone_IsKept_AndCounted(OrphanHandlingMode mode)
    {
        var tablesPath = Path.Join("C:", "pkg", "template", "Tables");
        var gone = Path.Join(tablesPath, "dbo.Gone.json");
        var hidden = Path.Join(tablesPath, "dbo.Hidden.json");
        var present = Path.Join(tablesPath, "dbo.Present.json");
        var index = CreateIndexWithOrphans(tablesPath, [gone, hidden, present], []);
        var probe = Substitute.For<IOrphanAbsenceProbe>();
        probe.Prove("Tables", gone).Returns(AbsenceProof.Gone);
        probe.Prove("Tables", hidden).Returns(AbsenceProof.NotShown("SELECT command denied"));
        probe.Prove("Tables", present).Returns(AbsenceProof.Present);

        var kept = new OrphanHandler().ProcessOrphans(new Dictionary<string, ExtractionFileIndex> { ["Tables"] = index }, Platform.SqlServer, mode,
            ["Tables"], Path.Join("C:", "logs"), new Dictionary<string, ScriptObjectType> { ["Tables"] = ScriptObjectType.None }, probe);

        Assert.That(kept, Is.EqualTo(2));
        _file.DidNotReceive().Delete(hidden);
        _file.DidNotReceive().Delete(present);
        _file.DidNotReceive().WriteAllText(Arg.Any<string>(), Arg.Is<string>(s => s.Contains("Hidden") || s.Contains("Present")));
        _progressLog.Received().Warn(Arg.Is<string>(s => s.Contains("Kept dbo.Hidden.json") && s.Contains("SELECT command denied") && s.Contains("remove the file by hand")));
        _progressLog.Received().Warn(Arg.Is<string>(s => s.Contains("Kept dbo.Present.json") && s.Contains("still in the database") && s.Contains("cannot see its definition")));
        _progressLog.DidNotReceive().Warn(Arg.Is<string>(s => s.Trim() == "dbo.Hidden.json" || s.Trim() == "dbo.Present.json"));
        if (mode == OrphanHandlingMode.DetectWithCleanupScripts)
            _file.Received().WriteAllText(Arg.Any<string>(), Arg.Is<string>(s => s.Contains("[dbo].[Gone]")));
        if (mode == OrphanHandlingMode.DetectDeleteAndCleanup)
            _file.Received().Delete(gone);
    }

    // A re-extraction that switches an object to its declared form writes X.json beside the X.sql it used to write.
    // The .sql is not written this run, so it read as an orphan, and the cleanup script dropped an object that is
    // still declared -- in X.json.
    [TestCase(OrphanHandlingMode.DetectWithCleanupScripts)]
    [TestCase(OrphanHandlingMode.DetectDeleteAndCleanup)]
    public void AScriptSupersededByItsDeclaredForm_IsNeverDropped(OrphanHandlingMode mode)
    {
        var path = Path.Join("C:", "pkg", "template", "Sequences");
        var script = Path.Join(path, "dbo.S.sql");
        var declared = Path.Join(path, "dbo.S.json");
        var index = CreateIndexWithOrphans(path, [script, declared], [declared]);

        new OrphanHandler().ProcessOrphans(new Dictionary<string, ExtractionFileIndex> { ["Sequences"] = index }, Platform.SqlServer, mode,
            new HashSet<string> { "Sequences" }, "C:\\logs", new Dictionary<string, ScriptObjectType> { ["Sequences"] = ScriptObjectType.Sequences });

        _file.DidNotReceive().WriteAllText(Arg.Any<string>(), Arg.Is<string>(t => t.Contains("DROP")));
        _progressLog.Received().Info(Arg.Is<string>(m => m.Contains("dbo.S.sql") && m.Contains("superseded by the declared form")));
        if (mode == OrphanHandlingMode.DetectDeleteAndCleanup)
            _file.Received().Delete(script);
        else
            _file.DidNotReceive().Delete(Arg.Any<string>());
    }

    [Test]
    public void AScriptWhoseObjectIsGone_IsStillDropped_BesideASupersededOne()
    {
        var path = Path.Join("C:", "pkg", "template", "Sequences");
        var superseded = Path.Join(path, "dbo.S.sql");
        var declared = Path.Join(path, "dbo.S.json");
        var gone = Path.Join(path, "dbo.Gone.sql");
        var index = CreateIndexWithOrphans(path, [superseded, declared, gone], [declared]);

        new OrphanHandler().ProcessOrphans(new Dictionary<string, ExtractionFileIndex> { ["Sequences"] = index }, Platform.SqlServer,
            OrphanHandlingMode.DetectWithCleanupScripts, new HashSet<string> { "Sequences" }, "C:\\logs",
            new Dictionary<string, ScriptObjectType> { ["Sequences"] = ScriptObjectType.Sequences });

        _file.Received().WriteAllText(Arg.Is<string>(p => p.Contains("_OrphanCleanup_Sequences.sql")),
            Arg.Is<string>(t => t.Contains("[dbo].[Gone]") && !t.Contains("[dbo].[S]")));
    }

    // name~2 is the file of an object whose name differs only in case from another's. A file whose own object's name ends
    // that way has no such neighbour, and its object keeps its name.
    [TestCase("dbo.Orders.sql", "[dbo].[orders]")]
    [TestCase("dbo.orders.sql", "[dbo].[orders~2]")]
    [TestCase("dbo.Items.sql", "[dbo].[orders~2]")]
    public void AnOrphanedNumberedFile_DropsTheObjectItWasWrittenFor(string neighbour, string dropped)
    {
        var viewsPath = Path.Join("C:", "pkg", "template", "Views");
        var index = CreateIndexWithOrphans(viewsPath, [Path.Join(viewsPath, neighbour), Path.Join(viewsPath, "dbo.orders~2.sql")], [Path.Join(viewsPath, neighbour)]);

        new OrphanHandler().ProcessOrphans(new Dictionary<string, ExtractionFileIndex> { ["Views"] = index }, Platform.SqlServer, OrphanHandlingMode.DetectWithCleanupScripts,
            ["Views"], "C:\\logs", new Dictionary<string, ScriptObjectType> { ["Views"] = ScriptObjectType.Views });

        _file.Received().WriteAllText(Arg.Any<string>(), Arg.Is<string>(s => s.Contains($"DROP VIEW IF EXISTS {dropped};")));
    }

    [TestCase("SchemaSmith.hook.sql", true)]
    [TestCase("schemasmith.v.sql", false)]
    public void OnPostgreSql_OnlySchemaSmithAsWritten_IsTheToolsOwnSchema(string file, bool excluded) =>
        Assert.That(OrphanHandler.IsInExcludedNamespace(file, Platform.PostgreSQL), Is.EqualTo(excluded));

    [Test]
    public void ANumberedFileWhoseObjectIsStillThere_IsKept()
    {
        var viewsPath = Path.Join("C:", "pkg", "template", "Views");
        var numbered = Path.Join(viewsPath, "dbo.orders~2.sql");
        var index = CreateIndexWithOrphans(viewsPath, [Path.Join(viewsPath, "dbo.Orders.sql"), numbered], [Path.Join(viewsPath, "dbo.Orders.sql")]);
        var probe = Substitute.For<IOrphanAbsenceProbe>();
        probe.Prove("Views", Arg.Any<string>()).Returns(AbsenceProof.Gone);
        probe.Prove("Views", Path.Join(viewsPath, "dbo.orders.sql")).Returns(AbsenceProof.Present);

        var kept = new OrphanHandler().ProcessOrphans(new Dictionary<string, ExtractionFileIndex> { ["Views"] = index }, Platform.SqlServer, OrphanHandlingMode.DetectDeleteAndCleanup,
            ["Views"], "C:\\logs", new Dictionary<string, ScriptObjectType> { ["Views"] = ScriptObjectType.Views }, probe);

        Assert.That(kept, Is.EqualTo(1), "its object is in the database, though this account cannot read it");
        _file.DidNotReceive().Delete(numbered);
    }

    [Test]
    public void ProcessOrphans_FolderNotInFullyExtracted_IsSkipped()
    {
        var viewsPath = Path.Combine("C:", "pkg", "template", "Views");
        var orphanFile = Path.Combine(viewsPath, "dbo.OldView.sql");

        var index = CreateIndexWithOrphans(viewsPath, [orphanFile], []);

        var folderIndexes = new Dictionary<string, ExtractionFileIndex> { ["Views"] = index };
        var fullyExtracted = new HashSet<string>(); // Views NOT in the set
        var folderObjectTypes = new Dictionary<string, ScriptObjectType> { ["Views"] = ScriptObjectType.Views };

        var handler = new OrphanHandler();
        handler.ProcessOrphans(folderIndexes, Platform.SqlServer, OrphanHandlingMode.DetectDeleteAndCleanup,
            fullyExtracted, "C:\\logs", folderObjectTypes);

        _file.DidNotReceive().WriteAllText(Arg.Any<string>(), Arg.Any<string>());
        _file.DidNotReceive().Delete(Arg.Any<string>());
        _progressLog.DidNotReceive().Warn(Arg.Any<string>());
    }

    [Test]
    public void ProcessOrphans_EmptyOrphanList_NoScriptsGenerated()
    {
        var viewsPath = Path.Combine("C:", "pkg", "template", "Views");
        var writtenFile = Path.Combine(viewsPath, "dbo.CurrentView.sql");

        var index = CreateIndexWithOrphans(viewsPath, [writtenFile], [writtenFile]);

        var folderIndexes = new Dictionary<string, ExtractionFileIndex> { ["Views"] = index };
        var fullyExtracted = new HashSet<string> { "Views" };
        var folderObjectTypes = new Dictionary<string, ScriptObjectType> { ["Views"] = ScriptObjectType.Views };

        var handler = new OrphanHandler();
        handler.ProcessOrphans(folderIndexes, Platform.SqlServer, OrphanHandlingMode.DetectWithCleanupScripts,
            fullyExtracted, "C:\\logs", folderObjectTypes);

        _file.DidNotReceive().WriteAllText(Arg.Any<string>(), Arg.Any<string>());
    }

    [Test]
    public void ProcessOrphans_ExistingCleanupScripts_ArchivedToTimestampedSubdir()
    {
        var viewsPath = Path.Combine("C:", "pkg", "template", "Views");
        var orphanFile = Path.Combine(viewsPath, "dbo.OldView.sql");

        var index = CreateIndexWithOrphans(viewsPath, [orphanFile], []);

        var folderIndexes = new Dictionary<string, ExtractionFileIndex> { ["Views"] = index };
        var fullyExtracted = new HashSet<string> { "Views" };
        var folderObjectTypes = new Dictionary<string, ScriptObjectType> { ["Views"] = ScriptObjectType.Views };

        // Simulate existing cleanup script
        var logsDir = Path.Combine("C:", "logs");
        var existingScript = Path.Combine(logsDir, "_OrphanCleanup_Views.sql");
        _directory.Exists(logsDir).Returns(true);
        _directory.GetFiles(logsDir, "_OrphanCleanup_*.sql", SearchOption.TopDirectoryOnly)
            .Returns([existingScript]);
        _file.Exists(existingScript).Returns(true);

        var handler = new OrphanHandler();
        handler.ProcessOrphans(folderIndexes, Platform.SqlServer, OrphanHandlingMode.DetectWithCleanupScripts,
            fullyExtracted, logsDir, folderObjectTypes);

        // Should create timestamped archive directory and move the existing script
        var expectedPrefix = logsDir + Path.DirectorySeparatorChar;
        _directory.Received().CreateDirectory(Arg.Is<string>(s => s.StartsWith(expectedPrefix) && s.Length > expectedPrefix.Length));
        _file.Received().Move(existingScript, Arg.Is<string>(s => s.Contains("_OrphanCleanup_Views.sql")));
    }

    [Test]
    public void ProcessOrphans_MultipleFolders_GeneratesSeparateScripts()
    {
        var viewsPath = Path.Combine("C:", "pkg", "template", "Views");
        var procsPath = Path.Combine("C:", "pkg", "template", "Procedures");
        var viewOrphan = Path.Combine(viewsPath, "dbo.OldView.sql");
        var procOrphan = Path.Combine(procsPath, "dbo.OldProc.sql");

        var viewIndex = CreateIndexWithOrphans(viewsPath, [viewOrphan], []);
        var procIndex = CreateIndexWithOrphans(procsPath, [procOrphan], []);

        var folderIndexes = new Dictionary<string, ExtractionFileIndex>
        {
            ["Views"] = viewIndex,
            ["Procedures"] = procIndex
        };
        var fullyExtracted = new HashSet<string> { "Views", "Procedures" };
        var folderObjectTypes = new Dictionary<string, ScriptObjectType>
        {
            ["Views"] = ScriptObjectType.Views,
            ["Procedures"] = ScriptObjectType.Procedures
        };

        var handler = new OrphanHandler();
        handler.ProcessOrphans(folderIndexes, Platform.SqlServer, OrphanHandlingMode.DetectWithCleanupScripts,
            fullyExtracted, "C:\\logs", folderObjectTypes);

        _file.Received().WriteAllText(
            Arg.Is<string>(s => s.Contains("_OrphanCleanup_Views.sql")),
            Arg.Is<string>(s => s.Contains("DROP VIEW")));
        _file.Received().WriteAllText(
            Arg.Is<string>(s => s.Contains("_OrphanCleanup_Procedures.sql")),
            Arg.Is<string>(s => s.Contains("DROP PROCEDURE")));
    }

    // The recycle-bin hooks are user-authored procedures in SchemaSmith's own namespace, which extraction never reads.
    // Treated as orphans, they were deleted from the package and the cleanup script dropped them from the database.
    [TestCase(Platform.SqlServer, "SchemaSmith.CustomTableDrop.sql")]
    [TestCase(Platform.PostgreSQL, "SchemaSmith.CustomTableRestore.sql")]
    [TestCase(Platform.MySQL, "SchemaSmith_CustomTableDrop.sql")]
    [TestCase(Platform.MariaDb, "SchemaSmith_CustomTableRestore.sql")]
    public void ProcessOrphans_DetectDeleteAndCleanup_SchemaSmithNamespaceFile_IsNeitherDroppedNorDeleted(Platform platform, string hookFile)
    {
        var procsPath = Path.Join("C:", "pkg", "template", "Procedures");
        var hook = Path.Join(procsPath, hookFile);
        var realOrphan = Path.Join(procsPath, platform.GetBasePlatform() == Platform.MySQL ? "OldProc.sql" : "dbo.OldProc.sql");

        var index = CreateIndexWithOrphans(procsPath, [hook, realOrphan], []);
        var folderIndexes = new Dictionary<string, ExtractionFileIndex> { ["Procedures"] = index };
        var folderObjectTypes = new Dictionary<string, ScriptObjectType> { ["Procedures"] = ScriptObjectType.Procedures };

        new OrphanHandler().ProcessOrphans(folderIndexes, platform, OrphanHandlingMode.DetectDeleteAndCleanup,
            ["Procedures"], Path.Join("C:", "logs"), folderObjectTypes);

        _file.Received(1).Delete(realOrphan);
        _file.DidNotReceive().Delete(hook);
        _file.Received(1).WriteAllText(Arg.Any<string>(), Arg.Is<string>(s => s.Contains("OldProc")));
        _file.DidNotReceive().WriteAllText(Arg.Any<string>(), Arg.Is<string>(s => s.Contains("CustomTable")));
        _progressLog.DidNotReceive().Warn(Arg.Is<string>(s => s.Contains("CustomTable")));
    }

    [Test]
    public void ProcessOrphans_DetectDeleteAndCleanup_GatedTableFile_NotDeleted()
    {
        var tablesPath = Path.Combine("C:", "pkg", "template", "Tables");
        var gatedFile = Path.Combine(tablesPath, "dbo.Gated.json");

        var index = CreateIndexWithOrphans(tablesPath, [gatedFile], []);

        _file.Exists(gatedFile).Returns(true);
        _file.ReadAllText(gatedFile).Returns("{\"Name\":\"Gated\",\"ShouldApplyExpression\":\"1=0\"}");

        var folderIndexes = new Dictionary<string, ExtractionFileIndex> { ["Tables"] = index };
        var fullyExtracted = new HashSet<string> { "Tables" };
        var folderObjectTypes = new Dictionary<string, ScriptObjectType> { ["Tables"] = ScriptObjectType.None };

        var handler = new OrphanHandler();
        handler.ProcessOrphans(folderIndexes, Platform.SqlServer, OrphanHandlingMode.DetectDeleteAndCleanup,
            fullyExtracted, "C:\\logs", folderObjectTypes);

        _file.DidNotReceive().Delete(gatedFile);
    }

    [Test]
    public void ProcessOrphans_GatedTableFile_LogsRetainedCount()
    {
        var tablesPath = Path.Combine("C:", "pkg", "template", "Tables");
        var gatedFile = Path.Combine(tablesPath, "dbo.Gated.json");

        var index = CreateIndexWithOrphans(tablesPath, [gatedFile], []);

        _file.Exists(gatedFile).Returns(true);
        _file.ReadAllText(gatedFile).Returns("{\"Name\":\"Gated\",\"ShouldApplyExpression\":\"1=0\"}");

        var folderIndexes = new Dictionary<string, ExtractionFileIndex> { ["Tables"] = index };
        var fullyExtracted = new HashSet<string> { "Tables" };
        var folderObjectTypes = new Dictionary<string, ScriptObjectType> { ["Tables"] = ScriptObjectType.None };

        var handler = new OrphanHandler();
        handler.ProcessOrphans(folderIndexes, Platform.SqlServer, OrphanHandlingMode.Detect,
            fullyExtracted, "C:\\logs", folderObjectTypes);

        _progressLog.Received().Info(Arg.Is<string>(s => s.Contains("Retained 1 gated table declaration file(s)")));
    }

    [Test]
    public void ProcessOrphans_DetectDeleteAndCleanup_PlainTableFile_IsDeleted()
    {
        var tablesPath = Path.Combine("C:", "pkg", "template", "Tables");
        var plainFile = Path.Combine(tablesPath, "dbo.Plain.json");

        var index = CreateIndexWithOrphans(tablesPath, [plainFile], []);

        _file.Exists(plainFile).Returns(true);
        _file.ReadAllText(plainFile).Returns("{\"Name\":\"Plain\"}");

        var folderIndexes = new Dictionary<string, ExtractionFileIndex> { ["Tables"] = index };
        var fullyExtracted = new HashSet<string> { "Tables" };
        var folderObjectTypes = new Dictionary<string, ScriptObjectType> { ["Tables"] = ScriptObjectType.None };

        var handler = new OrphanHandler();
        handler.ProcessOrphans(folderIndexes, Platform.SqlServer, OrphanHandlingMode.DetectDeleteAndCleanup,
            fullyExtracted, "C:\\logs", folderObjectTypes);

        _file.Received().Delete(plainFile);
    }

    [Test]
    public void ProcessOrphans_DetectDeleteAndCleanup_GatedFileInNonTablesFolder_StillDeleted()
    {
        var viewsPath = Path.Combine("C:", "pkg", "template", "Views");
        var orphanFile = Path.Combine(viewsPath, "dbo.OldView.sql");

        var index = CreateIndexWithOrphans(viewsPath, [orphanFile], []);

        // Even if a non-Tables orphan happened to carry a gating expression in its bytes,
        // the suppression is scoped to the Tables folder only.
        _file.Exists(orphanFile).Returns(true);
        _file.ReadAllText(orphanFile).Returns("{\"Name\":\"OldView\",\"ShouldApplyExpression\":\"1=0\"}");

        var folderIndexes = new Dictionary<string, ExtractionFileIndex> { ["Views"] = index };
        var fullyExtracted = new HashSet<string> { "Views" };
        var folderObjectTypes = new Dictionary<string, ScriptObjectType> { ["Views"] = ScriptObjectType.Views };

        var handler = new OrphanHandler();
        handler.ProcessOrphans(folderIndexes, Platform.SqlServer, OrphanHandlingMode.DetectDeleteAndCleanup,
            fullyExtracted, "C:\\logs", folderObjectTypes);

        _file.Received().Delete(orphanFile);
    }

    [Test]
    public void ProcessOrphans_JsonFolder_Tables_GeneratesDropTableScript()
    {
        var tablesPath = Path.Combine("C:", "pkg", "template", "Tables");
        var orphanFile = Path.Combine(tablesPath, "dbo.OldTable.json");

        var index = CreateIndexWithOrphans(tablesPath, [orphanFile], []);

        var folderIndexes = new Dictionary<string, ExtractionFileIndex> { ["Tables"] = index };
        var fullyExtracted = new HashSet<string> { "Tables" };
        var folderObjectTypes = new Dictionary<string, ScriptObjectType> { ["Tables"] = ScriptObjectType.None };

        var handler = new OrphanHandler();
        handler.ProcessOrphans(folderIndexes, Platform.SqlServer, OrphanHandlingMode.DetectWithCleanupScripts,
            fullyExtracted, "C:\\logs", folderObjectTypes);

        _file.Received().WriteAllText(
            Arg.Is<string>(s => s.Contains("_OrphanCleanup_Tables.sql")),
            Arg.Is<string>(s => s.Contains("DROP TABLE IF EXISTS [dbo].[OldTable];")));
    }
}

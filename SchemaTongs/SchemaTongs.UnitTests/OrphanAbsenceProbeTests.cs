// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Data;
using System.IO;
using NSubstitute;
using Schema.Domain;
using Schema.Isolators;

namespace SchemaTongs.UnitTests;

[TestFixture]
public class OrphanAbsenceProbeTests
{
    [TearDown]
    public void TearDown() => FactoryContainer.Clear();

    // A file in Tables that is not a valid table declaration names no table. Reading it ended the whole extraction with a
    // parse error (exit 3); the file is kept instead, as one whose object could not be shown gone.
    [TestCase("{ \"Name\": \"broken")]
    [TestCase("not json at all")]
    public void ATablesFileThatIsNotValidJson_IsKept_AsNotShownGone(string content)
    {
        var file = Substitute.For<IFile>();
        file.ReadAllText(Arg.Any<string>()).Returns(content);
        FactoryContainer.Register(file);
        var connection = Substitute.For<IDbConnection>();
        using var probe = new OrphanAbsenceProbe(() => connection, Platform.SqlServer, "db");

        AbsenceProof proof = null;
        Assert.DoesNotThrow(() => proof = probe.Prove("Tables", Path.Join("pkg", "Tables", "dbo.broken.json")));
        Assert.Multiple(() =>
        {
            Assert.That(proof.Proven, Is.False, "a file whose object could not be named was shown gone");
            Assert.That(proof.Reason, Does.Contain("name could not be read"));
        });
    }
}

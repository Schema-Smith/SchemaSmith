// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using Schema.Domain;
using Schema.Utility;

namespace SchemaQuench.UnitTests;

// A package the user can fix is reported in one line with exit 2; a fault in the tool must not read as one, or the
// user is sent to fix a package that is fine. LINQ's "Sequence contains no elements" is an InvalidOperationException too.
[TestFixture]
public class PackageLoadClassificationTests
{
    [Test]
    public void APackageError_IsReportedAsAFailedRun()
    {
        var e = Assert.Throws<RunFailedException>(() => ProductQuench.LoadPackage<object>(() => throw new PackageException("Template 'Main' is a schema template on MySQL.")));

        Assert.That(e!.Message, Is.EqualTo("Template 'Main' is a schema template on MySQL."));
    }

    // A key the package's file may not hold is named as the file has it; the serializer's internal type name is not the
    // reader's, and --Validate already words it this way.
    [Test]
    public void AnUnknownKey_IsNamedAsAnUnexpectedProperty_WithoutTheInternalType()
    {
        var e = Assert.Throws<RunFailedException>(() => ProductQuench.LoadPackage<object>(() => throw new Newtonsoft.Json.JsonSerializationException(
            @"Error parsing C:\pkg\Templates\Main\Template.json: Could not find member 'ScriptFoldrs' on object of type 'MySqlTemplate'. Path 'ScriptFoldrs', line 1, position 80.")));

        Assert.That(e!.Message, Is.EqualTo(@"Error parsing C:\pkg\Templates\Main\Template.json: unexpected property 'ScriptFoldrs'. Path 'ScriptFoldrs', line 1, position 80."));
    }

    // A table file's error comes already wrapped, naming the file; the key in it is worded the same way.
    [Test]
    public void AnUnknownKeyInATableFile_IsNamedAsAnUnexpectedProperty_WithoutTheInternalType()
    {
        const string parse = @"Error parsing C:\pkg\Templates\Main\Tables\t.json: Could not find member 'Nulable' on object of type 'MySqlColumn'. Path 'Nulable', line 1, position 92.";
        var e = Assert.Throws<RunFailedException>(() => ProductQuench.LoadPackage<object>(() => throw new RunFailedException(
            "Error loading table from C:\\pkg\\Templates\\Main\\Tables\\t.json\r\n" + parse, new Newtonsoft.Json.JsonSerializationException(parse))));

        Assert.That(e!.Message, Is.EqualTo("Error loading table from C:\\pkg\\Templates\\Main\\Tables\\t.json\r\n"
            + @"Error parsing C:\pkg\Templates\Main\Tables\t.json: unexpected property 'Nulable'. Path 'Nulable', line 1, position 92."));
    }

    [Test]
    public void AFaultInTheTool_IsNotReportedAsAPackageError()
    {
        Assert.Throws<InvalidOperationException>(() => ProductQuench.LoadPackage(() => Array.Empty<int>().First()));
    }
}

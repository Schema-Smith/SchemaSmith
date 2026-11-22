// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Utility;

namespace Schema.UnitTests.Utility;

[TestFixture]
public class LongPathSupportTests
{
    // The \\?\ long-path prefix is only valid on a fully-qualified path. Prefixing a RELATIVE
    // path (e.g. "Package\Product.json") produces "\\?\Package\Product.json", which the Windows
    // file APIs treat as non-existent — the root cause of relative --Source/Product:Path failing
    // for SchemaShears and SchemaTongs. overrideIsLinux:false exercises the Windows logic on any
    // runtime so this is covered on the Linux CI too.

    [Test]
    public void RelativePathWithBackslashSeparator_IsNotGivenLongPathPrefix()
    {
        var result = LongPathSupport.MakeSafeLongFilePath(@"Package\Product.json", overrideIsLinux: false);

        Assert.That(result, Does.Not.StartWith(@"\\?\"), "a relative path must not receive the \\\\?\\ prefix");
        Assert.That(result, Is.EqualTo(@"Package\Product.json"));
    }

    [Test]
    public void RelativePathWithForwardSlashSeparator_IsNotGivenLongPathPrefix()
    {
        var result = LongPathSupport.MakeSafeLongFilePath("sub/dir/file.json", overrideIsLinux: false);

        Assert.That(result, Does.Not.StartWith(@"\\?\"));
    }

    [Test]
    public void DriveRelativePath_IsNotGivenLongPathPrefix()
    {
        // "C:file" is drive-relative (no root separator) — also not fully qualified.
        var result = LongPathSupport.MakeSafeLongFilePath(@"C:file.json", overrideIsLinux: false);

        Assert.That(result, Does.Not.StartWith(@"\\?\"));
    }

    [Test]
    public void AbsoluteDrivePath_GetsLongPathPrefix()
    {
        var result = LongPathSupport.MakeSafeLongFilePath(@"C:\dir\file.json", overrideIsLinux: false);

        Assert.That(result, Is.EqualTo(@"\\?\C:\dir\file.json"));
    }

    // Windows does not collapse "." / ".." / doubled separators inside a \\?\ path, so they must be resolved first.
    [TestCase(@"C:\dir\.\Ex", @"\\?\C:\dir\Ex")]
    [TestCase(@"C:\dir\sub\..\Ex", @"\\?\C:\dir\Ex")]
    [TestCase(@"C:\dir\sub\.\..\Ex\.", @"\\?\C:\dir\Ex")]
    [TestCase(@"C:\dir\\Ex", @"\\?\C:\dir\Ex")]
    [TestCase(@"C:\..\Ex", @"\\?\C:\Ex")]
    [TestCase("C:/dir/./Ex", @"\\?\C:\dir\Ex")]
    [TestCase(@"C:\dir\.hidden\Ex", @"\\?\C:\dir\.hidden\Ex")]
    [TestCase(@"C:\dir\.\", @"\\?\C:\dir\")]
    [TestCase(@"C:\", @"\\?\C:\")]
    [TestCase(@"\\server\share\x\..\y\.\f.txt", @"\\?\UNC\server\share\y\f.txt")]
    public void DotSegments_AreResolvedBeforeTheLongPathPrefix(string path, string expected)
    {
        Assert.That(LongPathSupport.MakeSafeLongFilePath(path, overrideIsLinux: false), Is.EqualTo(expected));
    }

    [Test]
    [Platform("Win")]
    public void AnAbsolutePathWithDotSegments_FindsTheDirectory()
    {
        var dir = System.IO.Directory.CreateTempSubdirectory("lps").FullName;
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.Join(dir, "Ex"));
            Assert.That(System.IO.Directory.Exists(LongPathSupport.MakeSafeLongFilePath($@"{dir}\.\Ex")), Is.True, "with a . segment");
            Assert.That(System.IO.Directory.Exists(LongPathSupport.MakeSafeLongFilePath($@"{dir}\sub\..\Ex")), Is.True, "with a .. segment");
        }
        finally
        {
            System.IO.Directory.Delete(dir, true);
        }
    }

    [Test]
    public void UncPath_GetsUncLongPathPrefix()
    {
        var result = LongPathSupport.MakeSafeLongFilePath(@"\\server\share\file.txt", overrideIsLinux: false);

        Assert.That(result, Is.EqualTo(@"\\?\UNC\server\share\file.txt"));
    }

    [Test]
    public void AlreadyPrefixedPath_IsUnchanged()
    {
        var result = LongPathSupport.MakeSafeLongFilePath(@"\\?\C:\dir\file.json", overrideIsLinux: false);

        Assert.That(result, Is.EqualTo(@"\\?\C:\dir\file.json"));
    }

    [Test]
    public void DotRelativePath_IsUnchanged()
    {
        var result = LongPathSupport.MakeSafeLongFilePath(@".\Package\Product.json", overrideIsLinux: false);

        Assert.That(result, Is.EqualTo(@".\Package\Product.json"));
    }

    [Test]
    public void PathWithoutSeparators_IsUnchanged()
    {
        var result = LongPathSupport.MakeSafeLongFilePath("Package", overrideIsLinux: false);

        Assert.That(result, Is.EqualTo("Package"));
    }

    [Test]
    public void LinuxMode_IsUnchanged()
    {
        var result = LongPathSupport.MakeSafeLongFilePath(@"C:\dir\file.json", overrideIsLinux: true);

        Assert.That(result, Is.EqualTo(@"C:\dir\file.json"));
    }
}

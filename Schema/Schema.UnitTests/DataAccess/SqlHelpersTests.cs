// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using Schema.DataAccess;

namespace Schema.UnitTests.DataAccess;

[TestFixture]
public class SqlHelpersTests
{
    [Test]
    public void SplitIntoBatches_SingleBatch_ReturnsSingleItem()
    {
        var script = "SELECT 1";
        var batches = SqlHelpers.SplitIntoBatches(script);

        Assert.That(batches, Has.Count.EqualTo(1));
        Assert.That(batches[0].Trim(), Is.EqualTo("SELECT 1"));
    }

    [Test]
    public void SplitIntoBatches_TwoBatches_ReturnsTwoItems()
    {
        var script = "SELECT 1\nGO\nSELECT 2";
        var batches = SqlHelpers.SplitIntoBatches(script);

        Assert.That(batches, Has.Count.EqualTo(2));
    }

    [Test]
    public void SplitIntoBatches_EmptyBatches_AreSkipped()
    {
        var script = "GO\nGO\nSELECT 1\nGO\nGO";
        var batches = SqlHelpers.SplitIntoBatches(script);

        Assert.That(batches, Has.Count.EqualTo(1));
    }

    [Test]
    public void SplitIntoBatches_GoInComment_NotTreatedAsBatchSeparator()
    {
        var script = "SELECT 1 -- GO\nSELECT 2";
        var batches = SqlHelpers.SplitIntoBatches(script);

        Assert.That(batches, Has.Count.EqualTo(1));
    }

    [Test]
    public void SplitIntoBatches_GoInMultilineComment_NotTreatedAsBatchSeparator()
    {
        var script = "SELECT 1\n/* GO */\nSELECT 2";
        var batches = SqlHelpers.SplitIntoBatches(script);

        Assert.That(batches, Has.Count.EqualTo(1));
    }

    [Test]
    public void SplitIntoBatches_GoInString_NotTreatedAsBatchSeparator()
    {
        var script = "SELECT 'GO'";
        var batches = SqlHelpers.SplitIntoBatches(script);

        Assert.That(batches, Has.Count.EqualTo(1));
    }

    [Test]
    public void SplitIntoBatches_GoInDoubleQuotedString_NotTreatedAsBatchSeparator()
    {
        var script = "SELECT \"GO\"";
        var batches = SqlHelpers.SplitIntoBatches(script);

        Assert.That(batches, Has.Count.EqualTo(1));
    }

    [Test]
    public void SplitIntoBatches_GoInBracketedIdentifier_NotTreatedAsBatchSeparator()
    {
        var script = "SELECT [GO]";
        var batches = SqlHelpers.SplitIntoBatches(script);

        Assert.That(batches, Has.Count.EqualTo(1));
    }

    // ]] inside a bracketed name is one literal ]: the name goes on, so a quote after it is part of the name.
    [Test]
    public void SplitIntoBatches_AnEscapedBracketBeforeAQuote_StaysInTheIdentifier()
    {
        var batches = SqlHelpers.SplitIntoBatches("SELECT 1 AS [a]]'b]\nGO\nSELECT 2");

        Assert.That(batches, Is.EqualTo(new[] { "SELECT 1 AS [a]]'b]" + Environment.NewLine, "SELECT 2" + Environment.NewLine }));
    }

    // The name SchemaTongs writes for a sequence called s]odd'name, across lines, with a GO inside the name.
    [Test]
    public void SplitIntoBatches_AnEscapedBracket_KeepsTheNameOpenAcrossLines()
    {
        var batches = SqlHelpers.SplitIntoBatches("CREATE SEQUENCE [dbo].[s]]odd'name\nGO\n]]x]\nGO\nSELECT 2");

        Assert.That(batches, Has.Count.EqualTo(2), "a GO inside a bracketed name does not end the batch");
    }

    [Test]
    public void SplitIntoBatches_CaseInsensitiveGo()
    {
        var script = "SELECT 1\ngo\nSELECT 2";
        var batches = SqlHelpers.SplitIntoBatches(script);

        Assert.That(batches, Has.Count.EqualTo(2));
    }

    [Test]
    public void SplitIntoBatches_GoWithWhitespace()
    {
        var script = "SELECT 1\n  GO  \nSELECT 2";
        var batches = SqlHelpers.SplitIntoBatches(script);

        Assert.That(batches, Has.Count.EqualTo(2));
    }

    [Test]
    public void SplitIntoBatches_UnterminatedString_Throws()
    {
        var script = "SELECT 'unterminated";

        Assert.Throws<Exception>(() => SqlHelpers.SplitIntoBatches(script));
    }

    [Test]
    public void SplitIntoBatches_UnterminatedMultilineComment_Throws()
    {
        var script = "SELECT /* unterminated";

        Assert.Throws<Exception>(() => SqlHelpers.SplitIntoBatches(script));
    }

    [Test]
    public void SplitIntoBatches_WindowsLineEndings_Handled()
    {
        var script = "SELECT 1\r\nGO\r\nSELECT 2";
        var batches = SqlHelpers.SplitIntoBatches(script);

        Assert.That(batches, Has.Count.EqualTo(2));
    }

    // DataTongs writes all rows of a table on one line. Each quote used to copy the rest of that line.
    [Test]
    public void SplitIntoBatches_AVeryLongLine_IsReadWithoutCopyingItsRestAtEveryQuote()
    {
        var script = "SELECT N'[" + string.Concat(Enumerable.Repeat("{\"n\":\"it''s [one] /* row */ -- of many\"},", 4000)) + "]'\nGO\nSELECT 2";
        SqlHelpers.SplitIntoBatches(script);
        var before = GC.GetAllocatedBytesForCurrentThread();

        var batches = SqlHelpers.SplitIntoBatches(script);

        Assert.That(batches, Has.Count.EqualTo(2));
        Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.LessThan(40L * script.Length), "bytes allocated");
    }

    [TestCase("SELECT 'a\nb' GO\nSELECT 2", 2)]
    [TestCase("SELECT 1 /* a\nb */ go -- it's\nSELECT 2", 2)]
    [TestCase("SELECT 1 AS [a]]\n] GO\nSELECT 2", 2)]
    [TestCase("SELECT 1 AS [a]]\nGO\nb]", 1)]
    [TestCase("SELECT 1 - 2 / 3\nGO\nSELECT 2", 2)]
    [TestCase("SELECT 'a--\nGO\n/*'", 1)]
    [TestCase("SELECT 1 /* it's [ \"\nGO */\n\tGO \nSELECT 2", 2)]
    [TestCase("SELECT 1 -\nGO -\nSELECT 2", 1)]
    public void SplitIntoBatches_ATerminatorIsRead_WhereTheLineStandsOutsideStringsNamesAndComments(string script, int batches) =>
        Assert.That(SqlHelpers.SplitIntoBatches(script), Has.Count.EqualTo(batches));
}

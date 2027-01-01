// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using Microsoft.Data.SqlClient;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// The deploy refuses a FILESTREAM column on a table without a usable ROWGUIDCOL, and the preview said nothing. The step is
/// called with its own staged tables: a server on Linux has no FILESTREAM, so a whole deploy there never reaches it.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
public class FileStreamPreviewTests : ObjectScriptDeployFixture
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "FileStreamPreview";

    [TestCase("UNIQUEIDENTIFIER ROWGUIDCOL", 0, 1, "[g]", 0)]
    [TestCase("UNIQUEIDENTIFIER ROWGUIDCOL", 0, 1, "[g] DESC", 0)]
    [TestCase("UNIQUEIDENTIFIER", 0, 1, "[g]", 1)]
    [TestCase("UNIQUEIDENTIFIER ROWGUIDCOL", 1, 1, "[g]", 1)]
    [TestCase("UNIQUEIDENTIFIER ROWGUIDCOL", 0, 0, "[g]", 1)]
    [TestCase("UNIQUEIDENTIFIER ROWGUIDCOL", 0, 1, "[g], [h]", 1)]
    public void ANewTable_IsJudgedFromItsDeclaration(string type, int nullable, int uniqueConstraint, string key, int refused)
    {
        var messages = new List<string>();
        void Collect(object sender, SqlInfoMessageEventArgs e) => messages.Add(e.Message);
        ((SqlConnection)Connection).InfoMessage += Collect;
        var rows = Scalar($"""
            SET NOCOUNT ON
            IF OBJECT_ID('tempdb..#Tables') IS NOT NULL DROP TABLE #Tables
            IF OBJECT_ID('tempdb..#Columns') IS NOT NULL DROP TABLE #Columns
            IF OBJECT_ID('tempdb..#Indexes') IS NOT NULL DROP TABLE #Indexes
            DELETE FROM SchemaSmith.ChangeAudit WHERE SessionId = @@SPID
            SELECT [Schema] = CONVERT(NVARCHAR(200), '[dbo]'), [Name] = CONVERT(NVARCHAR(200), '[fsp_t]'), [FileStreamFileGroup] = CONVERT(NVARCHAR(200), NULL) INTO #Tables
            SELECT [_RowId] = 1, [Schema] = CONVERT(NVARCHAR(200), '[dbo]'), [TableName] = CONVERT(NVARCHAR(200), '[fsp_t]'), [ColumnName] = CONVERT(NVARCHAR(200), '[g]'),
                   [DataType] = CONVERT(NVARCHAR(MAX), '{type}'), [Nullable] = CONVERT(BIT, {nullable}), [FileStream] = CONVERT(BIT, 0), [ColumnScript] = CONVERT(NVARCHAR(MAX), '') INTO #Columns
            INSERT INTO #Columns VALUES (2, '[dbo]', '[fsp_t]', '[doc]', 'VARBINARY(MAX)', 1, 1, '[doc] VARBINARY(MAX) FILESTREAM NULL')
            SELECT [Schema] = CONVERT(NVARCHAR(200), '[dbo]'), [TableName] = CONVERT(NVARCHAR(200), '[fsp_t]'), [PrimaryKey] = CONVERT(BIT, 0),
                   [UniqueConstraint] = CONVERT(BIT, {uniqueConstraint}), [IndexColumns] = CONVERT(NVARCHAR(MAX), '{key}') INTO #Indexes
            EXEC SchemaSmith.FileStreamColumnQuench @WhatIf = 1
            DECLARE @n INT = (SELECT COUNT(*) FROM SchemaSmith.ChangeAudit WHERE SessionId = @@SPID AND ActionType = 'wouldRefuse' AND ObjectName = '[dbo].[fsp_t].[doc]')
            DELETE FROM SchemaSmith.ChangeAudit WHERE SessionId = @@SPID
            SELECT @n
            """);
        ((SqlConnection)Connection).InfoMessage -= Collect;

        Assert.Multiple(() =>
        {
            Assert.That(rows, Is.EqualTo(refused));
            Assert.That(messages.Count(m => m.Contains("WARNING: Would refuse [dbo].[fsp_t].[doc]")), Is.EqualTo(refused), "the log says so: " + string.Join(" | ", messages));
        });
    }
}

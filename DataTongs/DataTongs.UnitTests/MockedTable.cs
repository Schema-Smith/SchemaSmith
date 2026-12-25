// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Data;
using NSubstitute;

namespace DataTongs.UnitTests;

/// <summary>What a mocked SQL Server command answers when a merge script asks for the table's columns: one, <c>Id INT</c>.</summary>
internal static class MockedTable
{
    internal static void HasAnIdColumn(IDbCommand command) => command.ExecuteReader().Returns(_ => OneIdColumn());

    private static IDataReader OneIdColumn()
    {
        var reader = Substitute.For<IDataReader>();
        var row = -1;
        reader.Read().Returns(_ => ++row < 1);
        reader.GetValue(0).Returns(0);
        reader.GetString(1).Returns("Id");
        reader.GetString(2).Returns("int");
        reader.GetString(3).Returns("int");
        foreach (var column in new[] { 4, 5, 6, 7, 10, 12 }) reader.IsDBNull(column).Returns(true);
        reader.GetString(8).Returns("NO");
        reader.GetValue(9).Returns(false);
        reader.GetValue(11).Returns(false);
        return reader;
    }
}

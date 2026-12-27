// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Schema.Utility;

namespace Schema.UnitTests;

/// <summary>PostgreSQL keeps the first 63 bytes of a name, so a longer declared name has to be looked for as it is stored.</summary>
public class PostgreSqlStoredNamesTests
{
    private static readonly string Sixty = new('x', 60);

    [Test]
    public void ANameOf63Bytes_IsLeftAlone_AndALongerOneIsCut()
    {
        Assert.Multiple(() =>
        {
            Assert.That(PostgreSqlStoredNames.Of(Sixty + "abc"), Is.EqualTo(Sixty + "abc"));
            Assert.That(PostgreSqlStoredNames.Of(Sixty + "abcd"), Is.EqualTo(Sixty + "abc"));
            Assert.That(PostgreSqlStoredNames.Of(null), Is.Null);
        });
    }

    [Test]
    public void ALetterOfSeveralBytes_IsNotCutInTwo()
    {
        Assert.Multiple(() =>
        {
            Assert.That(PostgreSqlStoredNames.Of(Sixty + "abé"), Is.EqualTo(Sixty + "ab"), "two bytes from the 63rd on");
            Assert.That(PostgreSqlStoredNames.Of(Sixty + "a😀"), Is.EqualTo(Sixty + "a"), "a letter of four bytes, two chars in .NET");
            Assert.That(PostgreSqlStoredNames.Of(Sixty + "aé"), Is.EqualTo(Sixty + "aé"), "63 bytes exactly");
        });
    }

    [Test]
    public void EveryNameInAModel_IsCut_AndExpressionsAndOtherTextAreNot()
    {
        var name = Sixty + "abcdef";
        var stored = Sixty + "abc";
        var json = new JArray(new JObject
        {
            ["Schema"] = name, ["Name"] = name, ["OldName"] = $"\"{name}\"", ["Description"] = name, ["ReplicaIdentityIndex"] = name,
            ["Columns"] = new JArray(new JObject { ["Name"] = name, ["CheckExpression"] = $"\"{name}\" > 0" }),
            ["Indexes"] = new JArray(new JObject { ["Name"] = name, ["IndexColumns"] = $"\"{name}\" DESC,lower({name}),short,'{name}'" }),
            ["ForeignKeys"] = new JArray(new JObject { ["Name"] = name, ["Columns"] = $"a,{name}", ["RelatedTableSchema"] = name, ["RelatedTable"] = name, ["RelatedColumns"] = name }),
            ["Partitioning"] = new JObject { ["Partitions"] = new JArray(new JObject { ["Name"] = name }) }
        }).ToString();

        var cut = new HashSet<(string, string)>();
        var table = (JObject)JArray.Parse(PostgreSqlStoredNames.InModel(json, (d, s) => cut.Add((d, s))))[0];

        Assert.Multiple(() =>
        {
            foreach (var path in new[] { "Schema", "Name", "ReplicaIdentityIndex", "Columns[0].Name", "Indexes[0].Name", "ForeignKeys[0].Name", "ForeignKeys[0].RelatedTableSchema", "ForeignKeys[0].RelatedTable", "ForeignKeys[0].RelatedColumns", "Partitioning.Partitions[0].Name" })
                Assert.That((string)table.SelectToken(path), Is.EqualTo(stored), path);
            Assert.That((string)table["OldName"], Is.EqualTo($"\"{stored}\""));
            Assert.That((string)table.SelectToken("Indexes[0].IndexColumns"), Is.EqualTo($"\"{stored}\" DESC,lower({stored}),short,'{name}'"));
            Assert.That((string)table.SelectToken("ForeignKeys[0].Columns"), Is.EqualTo($"a,{stored}"));
            Assert.That((string)table["Description"], Is.EqualTo(name));
            Assert.That((string)table.SelectToken("Columns[0].CheckExpression"), Is.EqualTo($"\"{name}\" > 0"), "the server cuts the names in an expression itself");
            Assert.That(cut, Is.EquivalentTo(new[] { (name, stored) }));
        });
    }

    [Test]
    public void AModelWithNoLongName_IsReturnedAsItIs()
    {
        const string json = "[ {\"Name\":\"t\", \"Description\":\"xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx\"} ]";
        Assert.That(PostgreSqlStoredNames.InModel(json, (_, _) => Assert.Fail("nothing is cut")), Is.SameAs(json));
    }
}

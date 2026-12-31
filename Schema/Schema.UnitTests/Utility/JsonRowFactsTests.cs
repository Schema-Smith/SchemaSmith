// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using Newtonsoft.Json;
using NUnit.Framework;
using Schema.Utility;

namespace Schema.UnitTests.Utility;

public class JsonRowFactsTests
{
    [Test]
    public void Of_SaysWhatTheRowsHold()
    {
        var facts = JsonRowFacts.Of("""
            [ {"id": 1, "a": null, "B": {"id": [2.5]}}, /* a comment */ {},
              {"id": "2", "a": 10e1, "c": [1]}, {"id": -3, "a": 1.0, "c": 1234567890123456}, {"id": null, "d": true, "d": 5} ]
            """);

        Assert.Multiple(() =>
        {
            Assert.That(facts.Names, Is.EquivalentTo(new[] { "id", "a", "B", "c", "d" }), "a key inside a value is no key of the row");
            Assert.That(facts.NotWhole, Is.EquivalentTo(new[] { "a", "B", "c" }), "the last value of a key that is there twice counts");
            Assert.That(facts.Structures, Is.EqualTo(new[] { "B", "c" }));
            Assert.That(facts.Rows.Select(r => r.Named), Is.EqualTo(new[] { 3, 0, 3, 3, 2 }));
            Assert.That(facts.Rows.Select(r => string.Join(",", r.Carried)), Is.EqualTo(new[] { "id,B", "", "id,a,c", "id,a,c", "d" }));
            Assert.That(facts.Rows[0].Carried.Contains("ID"), Is.True, "a key in another case");
            Assert.That(facts.HoldsOther, Is.False);
        });
    }

    // A file of 100,000 rows takes seconds to read, and a delivery asks several questions about it.
    [Test]
    public void Of_ReadsATextOnce()
    {
        var content = "[{\"id\":1}]\n";
        var first = JsonRowFacts.Of(content);

        Assert.That(JsonRowFacts.Of(content), Is.SameAs(first));
    }

    [Test]
    public void Of_TakesABlankStartAndAByteOrderMark_AndSaysWhenAnElementIsNoRow()
    {
        Assert.That(JsonRowFacts.Of("\uFEFF [{\"id\":1}, [2], 3]").HoldsOther, Is.True);
        Assert.That(JsonRowFacts.Of("[]").Rows, Is.Empty);
    }

    [TestCase("")]
    [TestCase("{\"id\":1}")]
    [TestCase("[{\"id\":1}")]
    [TestCase("[{\"id\":1")]
    [TestCase("[{\"id\":")]
    [TestCase("[{\"id\":[1")]
    [TestCase("[{\"id\":1}] x")]
    [TestCase("[{\"id\":1}] []")]
    public void Of_RefusesTextThatIsNoJsonArray(string content) =>
        Assert.That(() => JsonRowFacts.Of(content), Throws.InstanceOf<JsonReaderException>());
}

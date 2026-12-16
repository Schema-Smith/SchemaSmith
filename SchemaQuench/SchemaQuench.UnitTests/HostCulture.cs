// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Globalization;
using NUnit.Framework;

namespace SchemaQuench.UnitTests;

/// <summary>
/// Runs a fixture under a named culture as well as the machine's own: <c>[TestFixture("")]</c> and
/// <c>[TestFixture("tr-TR")]</c> on a class whose constructor takes the name. Turkish is the culture that matters: i and I
/// are different letters there, so a case mapping or case-insensitive match that follows the host's culture reads "int"
/// as "İNT".
/// </summary>
internal static class HostCulture
{
    /// <summary>Puts <paramref name="name"/> in force for this thread (none for an empty name); returns the culture to restore.</summary>
    internal static CultureInfo Use(string name)
    {
        var saved = CultureInfo.CurrentCulture;
        if (string.IsNullOrEmpty(name)) return saved;
        CultureInfo.CurrentCulture = new CultureInfo(name);
        if (name == "tr-TR")
            Assert.That("i".ToUpper(), Is.EqualTo("İ"), "sentinel: the Turkish culture must be in force, or this run proves nothing");
        return saved;
    }
}

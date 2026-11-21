// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.IO;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;

namespace DataTongs.UnitTests;

[TestFixture]
public class ShippedSettingsTests
{
    // The settings file the installers ship turned content files and tokenized scripts off, so a first run produced
    // inline-data scripts and no .tabledata files, the opposite of the documented defaults.
    [TestCase("ShouldCast:OutputContentFiles")]
    [TestCase("ShouldCast:TokenizeScripts")]
    public void TheShippedSettingsFile_KeepsTheDocumentedDefault(string key)
    {
        var config = new ConfigurationBuilder()
            .AddJsonFile(Path.Join(AppContext.BaseDirectory, "DataTongs.settings.json"), optional: false)
            .Build();

        Assert.That(config[key], Is.Not.EqualTo("false").IgnoreCase, $"{key} is on by default; the shipped file must not turn it off");
    }
}

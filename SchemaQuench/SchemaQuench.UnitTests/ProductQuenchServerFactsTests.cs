// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Data;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using NUnit.Framework;
using Schema.Isolators;
using Schema.Utility;

namespace SchemaQuench.UnitTests;

/// <summary>
/// A fan-out deploys hundreds of databases on one server, and the edition belongs to the server: it is read once per server,
/// not once per target.
/// </summary>
[TestFixture]
public class ProductQuenchServerFactsTests
{
    private static ProductQuench NewQuench()
    {
        const string packagePath = "Product";
        var productPath = System.IO.Path.Join(packagePath, "Product.json");
        var file = Substitute.For<IFile>();
        var directory = Substitute.For<IDirectory>();
        directory.Exists(packagePath).Returns(true);
        file.Exists(productPath).Returns(true);
        file.ReadAllText(productPath).Returns("""{ "Name": "FactsProduct", "Platform": "SqlServer", "ScriptFolders": [] }""");
        FactoryContainer.Register<IConfigurationRoot>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["SchemaPackagePath"] = packagePath,
            ["Target:Server"] = "primary-server",
            ["MaxThreads"] = "1"
        }).Build());
        FactoryContainer.Register(file);
        FactoryContainer.Register(directory);
        return new ProductQuench();
    }

    [Test]
    public void TheEdition_IsReadOncePerServer()
    {
        lock (FactoryContainer.SharedLockObject)
        {
            FactoryContainer.Clear();
            try
            {
                var quench = NewQuench();
                var command = Substitute.For<IDbCommand>();
                command.ExecuteScalar().Returns("2 Standard Edition (64-bit)", "3 Developer Edition (64-bit)");

                var first = quench.ServerFactsFor("server-a", command);
                var again = quench.ServerFactsFor("SERVER-A", command);
                var other = quench.ServerFactsFor("server-b", command);

                Assert.Multiple(() =>
                {
                    Assert.That(first, Is.EqualTo(new ServerEngineFacts(null, "Standard", "Standard Edition (64-bit)")));
                    Assert.That(again, Is.SameAs(first), "the same server, however it is spelled, is not asked again");
                    Assert.That(other.Edition, Is.EqualTo("Developer"), "another server is asked for its own");
                    command.Received(2).ExecuteScalar();
                });
            }
            finally
            {
                FactoryContainer.Clear();
            }
        }
    }
}

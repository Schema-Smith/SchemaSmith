// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.DataAccess;

namespace Schema.UnitTests.DataAccess;

[TestFixture]
public class ScriptStatementHostTests
{
    // Whether the session a script's stop would kill comes from this client: PROCESSLIST's HOST against USER()'s host. The
    // comparison split at the first colon, so a client on IPv6 never matched and its scripts could never be stopped.
    [TestCase("172.17.0.1:54321", "172.17.0.1", true)]
    [TestCase("localhost", "localhost", true)]
    [TestCase("::1:50432", "::1", true)]
    [TestCase("fe80::1c2b:3aff:fe4d:12:61022", "fe80::1c2b:3aff:fe4d:12", true)]
    [TestCase("[::1]:50432", "::1", true)]
    [TestCase("172.17.0.2:54321", "172.17.0.1", false)]
    [TestCase("::2:50432", "::1", false)]
    [TestCase(null, "::1", false)]
    public void TheClientHost_IsComparedWithoutItsPort(string processHost, string userHost, bool same) =>
        Assert.That(ScriptStatement.SameClientHost(processHost, userHost), Is.EqualTo(same));
}

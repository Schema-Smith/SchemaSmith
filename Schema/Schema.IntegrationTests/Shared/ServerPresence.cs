// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using Schema.IntegrationTests.Shared;

[assembly: ServerPresence]

namespace Schema.IntegrationTests.Shared;

/// <summary>
/// Fails each remaining test of an engine once this process has lost its place on that engine's server: from then on
/// another process may set a server global beside it, and what the tests report could be that.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class ServerPresenceAttribute : Attribute, ITestAction
{
    public ActionTargets Targets => ActionTargets.Test;

    public void BeforeTest(ITest test)
    {
        var platform = CommandTimeoutCaptureAttribute.PlatformOf(test);
        var lost = platform == null ? null : ServerGlobalGuard.LostPresence(platform.Value);
        if (lost != null) throw new InvalidOperationException(lost);
    }

    public void AfterTest(ITest test) { }
}

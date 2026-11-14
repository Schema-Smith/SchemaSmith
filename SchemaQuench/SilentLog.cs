// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using log4net;
using log4net.Core;

namespace SchemaQuench;

// A logger that writes nothing, for work whose messages are repeated by the real pass that follows it.
internal static class SilentLog
{
    public static readonly ILog Instance = Create();

    private static ILog Create()
    {
        const string name = "SchemaSmith.Silent";
        var repository = LogManager.CreateRepository(name);
        repository.Threshold = Level.Off;
        repository.Configured = true;
        return LogManager.GetLogger(name, name);
    }
}

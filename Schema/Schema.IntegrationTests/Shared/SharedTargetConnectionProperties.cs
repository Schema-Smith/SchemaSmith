// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Configuration;

namespace Schema.IntegrationTests.Shared;

/// <summary>
/// The four engine fixtures publish their target into one shared Target:* section. Each publish replaces the connection
/// properties whole: a sibling engine's key left behind reaches this engine's connections, where its driver may refuse it
/// (Npgsql's "Connection Idle Lifetime" in SqlClient) or, worse, accept it and change behaviour silently ("Pooling").
/// Caller holds FactoryContainer.SharedLockObject.
/// </summary>
public static class SharedTargetConnectionProperties
{
    public const string Section = "Target:ConnectionProperties";

    public static void Replace(IConfiguration config, IReadOnlyDictionary<string, string> properties)
    {
        foreach (var key in config.GetSection(Section).GetChildren().Select(c => c.Key).ToList())
            if (!properties.ContainsKey(key))
                config[$"{Section}:{key}"] = null;
        foreach (var property in properties)
            config[$"{Section}:{property.Key}"] = property.Value;
    }
}

// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
using System.Data;
using Schema.Domain;
using Schema.Utility;

namespace SchemaQuench;

/// <summary>Checks, for a run without kindling, that the helpers already on the target are the ones this build kindles.</summary>
public interface IHelperVerifier
{
    void Verify(IDbCommand command, Platform platform, ForgeKindler.NoKindleRun run, string databaseName, IngestEncoding encoding,
        int serverMajorVersion, string policy);
}

public sealed class HelperVerifier : IHelperVerifier
{
    public void Verify(IDbCommand command, Platform platform, ForgeKindler.NoKindleRun run, string databaseName, IngestEncoding encoding,
        int serverMajorVersion, string policy) =>
        ForgeKindler.VerifyWithoutKindling(command, platform, run, databaseName, encoding, serverMajorVersion, policy);
}

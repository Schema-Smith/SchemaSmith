// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

namespace Schema.IntegrationTests.Shared;

// Before PostgreSQL 15, CREATE DATABASE copies the template file by file and syncs each one to disk. On container
// storage under the suite's load that took up to 68 s on PostgreSQL 12, past the 30 s command default.
public static class DatabaseDdlTimeout
{
    public const int Seconds = 300;
}

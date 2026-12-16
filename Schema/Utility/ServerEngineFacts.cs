// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

namespace Schema.Utility
{
    /// <summary>
    /// What a server says about itself beyond the version detection: <see cref="VersionText"/> on PostgreSQL only (its
    /// detection reads the number), and the edition as a token (<see cref="Edition"/>, null where the engine has none or
    /// names none) and in the engine's own words (<see cref="EditionText"/>).
    /// </summary>
    public sealed record ServerEngineFacts(string VersionText, string Edition, string EditionText);
}

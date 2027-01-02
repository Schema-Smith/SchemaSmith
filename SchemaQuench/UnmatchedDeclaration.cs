// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

namespace SchemaQuench;

/// <summary>A table or event (<paramref name="Kind"/> as the ownership rows name it) that only a template matching no database declares.</summary>
public sealed record UnmatchedDeclaration(string Template, string Kind, string Schema, string Name);

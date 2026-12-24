// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

namespace SchemaQuench;

/// <summary>A preview that found changes a deploy would refuse under DestructiveChangePolicy fail.</summary>
internal sealed class WouldRefuseException(string message) : Schema.Utility.RunFailedException(message);

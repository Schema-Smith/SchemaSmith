// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

namespace SchemaQuench;

/// <summary>A deploy refused because another deploy of the same product holds the target; there is no SQL to debug.</summary>
internal sealed class DeployLockedException(string message) : Schema.Utility.RunFailedException(message);

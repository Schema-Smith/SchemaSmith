// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;

namespace Schema.Delivery;

/// <summary>
/// One or more tables' data could not be delivered. The inner exception is the first failed table's own error, so a caller
/// can tell a lock or command timeout from a data error.
/// </summary>
public sealed class DataDeliveryFailedException(string message, Exception firstFailure) : InvalidOperationException(message, firstFailure);
